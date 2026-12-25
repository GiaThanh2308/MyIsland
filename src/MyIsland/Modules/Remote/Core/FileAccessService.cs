using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace MyIsland.Modules.Remote.Core;

public sealed record ResolvedPullFile(
    string Handle,
    string FullPath,
    string Name,
    long Size,
    string Mime,
    string ETag,
    DateTimeOffset ModifiedAt);

/// <summary>
/// Whitelisted file pull (opaque handles, PathGuard, strong ETag, HTTP Range) and bitmap-verified
/// resumable Inbox upload. Zero WPF dependency.
/// </summary>
public sealed class FileAccessService : IDisposable
{
    public const string TrayRootId = "tray";
    public const int DefaultChunkSize = 4 * 1024 * 1024; // 4 MB (spec v1 7.4)
    public const int MinChunkSize = 64 * 1024;           // 64 KB
    public const int MaxChunkSize = 16 * 1024 * 1024;    // 16 MB
    public const long DefaultMaxUploadBytes = 4L * 1024 * 1024 * 1024; // 4 GB
    public const long DiskReserveBytes = 64L * 1024 * 1024; // 64 MB reserve
    public const int MaxInboxTextBytes = 256 * 1024; // 256 KB
    public const int MaxPageLimit = 50;
    public const int DefaultPageLimit = 50;
    public static readonly TimeSpan UploadTtl = TimeSpan.FromHours(12);

    readonly IRemoteFileCatalog _catalog;
    readonly IRemoteTransferHistorySink? _history;
    readonly Func<DateTimeOffset> _now;
    readonly long _maxUploadBytes;
    readonly object _handleGate = new();
    readonly Dictionary<string, HandleTarget> _handles = new(StringComparer.Ordinal);
    readonly Dictionary<string, UploadSession> _uploads = new(StringComparer.Ordinal);
    readonly object _uploadGate = new();

    sealed record HandleTarget(string RootId, string FullPath, string? DisplayName, bool IsPinned);

    sealed class UploadSession : IDisposable
    {
        public required string UploadId { get; init; }
        public required string OwnerDeviceId { get; init; }
        public required string SanitizedName { get; init; }
        public required string PartPath { get; init; }
        public required string InboxDir { get; init; }
        public required long ExpectedSize { get; init; }
        public required int ChunkSize { get; init; }
        public required int TotalChunks { get; init; }
        public required bool[] Received { get; init; }
        public required string? ExpectedSha256 { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public SemaphoreSlim Lock { get; } = new(1, 1);

        public int ExpectedChunkLength(int index)
        {
            if (ExpectedSize == 0) return 0;
            var offset = (long)index * ChunkSize;
            return (int)Math.Min(ChunkSize, ExpectedSize - offset);
        }

        public long BytesReceivedContiguous()
        {
            long bytes = 0;
            for (var i = 0; i < TotalChunks; i++)
            {
                if (!Received[i]) break;
                bytes += ExpectedChunkLength(i);
            }
            return bytes;
        }

        public List<int> ReceivedIndices()
        {
            var list = new List<int>();
            for (var i = 0; i < TotalChunks; i++)
                if (Received[i]) list.Add(i);
            return list;
        }

        public List<int> MissingIndices()
        {
            var list = new List<int>();
            for (var i = 0; i < TotalChunks; i++)
                if (!Received[i]) list.Add(i);
            return list;
        }

        public bool IsComplete()
        {
            for (var i = 0; i < TotalChunks; i++)
                if (!Received[i]) return false;
            return true;
        }

        public void Dispose() => Lock.Dispose();
    }

    public FileAccessService(
        IRemoteFileCatalog catalog,
        IRemoteTransferHistorySink? history = null,
        long maxUploadBytes = DefaultMaxUploadBytes,
        Func<DateTimeOffset>? now = null)
    {
        _catalog = catalog;
        _history = history;
        _maxUploadBytes = maxUploadBytes > 0 ? maxUploadBytes : DefaultMaxUploadBytes;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string ComputeWhitelistRootId(string canonicalPath)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath.ToUpperInvariant()), hash);
        return "wl_" + Convert.ToHexStringLower(hash[..6]);
    }

    public static string ComputeFileHandle(string rootId, string fullPath)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{rootId}|{fullPath.ToUpperInvariant()}"), hash);
        return "fh_" + Convert.ToHexStringLower(hash[..8]);
    }

    public FileRootsResponse GetRoots()
    {
        var pinned = GetValidPinnedFiles();
        var roots = new List<FileRootDto>
        {
            new(TrayRootId, "FileTray Pinned", "tray", pinned.Count, true),
        };

        foreach (var wl in _catalog.GetWhitelistFolders())
        {
            if (!PathGuard.TryValidateWhitelistRoot(wl.Path, _catalog.DataDir, out var canonical, out _))
                continue;
            var rootId = string.IsNullOrWhiteSpace(wl.RootId) ? ComputeWhitelistRootId(canonical) : wl.RootId;
            var label = string.IsNullOrWhiteSpace(wl.Label) ? Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar)) : wl.Label;
            if (string.IsNullOrWhiteSpace(label)) label = "Shared Folder";
            roots.Add(new FileRootDto(rootId, label, "folder", null, true));
        }

        var inbox = _catalog.GetInboxFolder();
        var inboxEnabled = !string.IsNullOrWhiteSpace(inbox)
            && PathGuard.TryValidateInboxFolder(inbox, _catalog.DataDir, out _, out _);

        return new FileRootsResponse(RemoteJson.SchemaVersion, roots, inboxEnabled);
    }

    public FileEntriesResponse GetEntries(string rootId, string? rawPath, string? cursor, int limit)
    {
        if (limit <= 0) limit = DefaultPageLimit;
        if (limit > MaxPageLimit) limit = MaxPageLimit;
        var offset = DecodeCursor(cursor);

        if (string.Equals(rootId, TrayRootId, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(rawPath))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Pinned tray root does not support subpaths.");

            var pinned = GetValidPinnedFiles();
            var page = new List<FileEntryDto>();
            for (var i = offset; i < pinned.Count && page.Count < limit; i++)
            {
                var p = pinned[i];
                var handle = RegisterHandle(TrayRootId, p.CanonicalPath, p.DisplayName, isPinned: true);
                page.Add(BuildEntry(handle, p.CanonicalPath, p.DisplayName));
            }
            var nextCursor = offset + page.Count < pinned.Count ? EncodeCursor(offset + page.Count) : null;
            return new FileEntriesResponse(RemoteJson.SchemaVersion, TrayRootId, "", page, nextCursor);
        }

        var wl = FindWhitelistRoot(rootId)
            ?? throw new RemoteApiException(RemoteErrorCodes.NotFound, "Root not found.");

        if (!PathGuard.TryResolveInsideRoot(wl.CanonicalPath, rawPath, _catalog.DataDir, out var resolvedDir, out var normalizedRel, out var reason))
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, reason);

        if (!Directory.Exists(resolvedDir))
            throw new RemoteApiException(RemoteErrorCodes.NotFound, "Folder not found.");

        var entries = new List<(string Name, string FullPath, bool IsDir)>();
        var di = new DirectoryInfo(resolvedDir);
        foreach (var child in di.EnumerateFileSystemInfos())
        {
            var isDir = (child.Attributes & FileAttributes.Directory) != 0;
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue; // block symlink escape
            if (PathGuard.IsDeniedEntryName(child.Name, isDir)) continue;
            if (PathGuard.IsInsideOrEqual(child.FullName, _catalog.DataDir)) continue;
            if (PathGuard.IsInsideOrEqual(child.FullName, PathGuard.DefaultMyIslandDataDir())) continue;
            entries.Add((child.Name, child.FullName, isDir));
        }

        entries.Sort((a, b) =>
        {
            var dirCmp = b.IsDir.CompareTo(a.IsDir);
            return dirCmp != 0 ? dirCmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        var pageEntries = new List<FileEntryDto>();
        for (var i = offset; i < entries.Count && pageEntries.Count < limit; i++)
        {
            var item = entries[i];
            var handle = item.IsDir ? "" : RegisterHandle(wl.RootId, item.FullPath, item.Name, isPinned: false);
            pageEntries.Add(BuildEntry(handle, item.FullPath, item.Name));
        }
        var next = offset + pageEntries.Count < entries.Count ? EncodeCursor(offset + pageEntries.Count) : null;
        return new FileEntriesResponse(RemoteJson.SchemaVersion, wl.RootId, normalizedRel, pageEntries, next);
    }

    public ResolvedPullFile ResolvePullHandle(string handle)
    {
        if (string.IsNullOrWhiteSpace(handle) || !handle.StartsWith("fh_", StringComparison.Ordinal))
            throw new RemoteApiException(RemoteErrorCodes.NotFound, "File handle not found.");

        HandleTarget? target;
        lock (_handleGate) _handles.TryGetValue(handle, out target);

        if (target is null)
        {
            // Refresh pinned index once in case handle was requested before listing.
            foreach (var p in GetValidPinnedFiles())
                RegisterHandle(TrayRootId, p.CanonicalPath, p.DisplayName, isPinned: true);
            lock (_handleGate) _handles.TryGetValue(handle, out target);
        }

        if (target is null)
            throw new RemoteApiException(RemoteErrorCodes.NotFound, "File handle not found.");

        string canonical;
        if (target.IsPinned)
        {
            // Ensure file is still pinned in FileTray!
            var stillPinned = GetValidPinnedFiles()
                .Any(p => string.Equals(p.CanonicalPath, target.FullPath, StringComparison.OrdinalIgnoreCase));
            if (!stillPinned)
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "File is no longer pinned in FileTray.");
            if (!PathGuard.IsPinnedFileAllowed(target.FullPath, _catalog.DataDir, out canonical, out var reason))
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, reason);
        }
        else
        {
            var wl = FindWhitelistRoot(target.RootId)
                ?? throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Whitelist folder is no longer shared.");
            var rel = Path.GetRelativePath(wl.CanonicalPath, target.FullPath).Replace('\\', '/');
            if (!PathGuard.TryResolveInsideRoot(wl.CanonicalPath, rel, _catalog.DataDir, out canonical, out _, out var reason))
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, reason);
        }

        if (!File.Exists(canonical))
            throw new RemoteApiException(RemoteErrorCodes.NotFound, "File not found.");

        var fi = new FileInfo(canonical);
        var name = string.IsNullOrWhiteSpace(target.DisplayName) ? fi.Name : target.DisplayName;
        var etag = RemoteHttpHelpers.ComputeETag(handle, fi.Length, fi.LastWriteTimeUtc.Ticks);
        return new ResolvedPullFile(
            handle,
            canonical,
            name,
            fi.Length,
            RemoteHttpHelpers.MimeType(name),
            etag,
            new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero));
    }

    public CreateUploadResponse CreateUpload(CreateUploadRequest req, string deviceId)
    {
        SweepExpiredUploads();
        var inbox = RequireValidInboxFolder();

        if (req.Size < 0)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "size must be >= 0.");
        if (req.Size > _maxUploadBytes)
            throw new RemoteApiException(RemoteErrorCodes.PayloadTooLarge, $"File exceeds max upload size ({_maxUploadBytes} bytes).");

        var chunkSize = req.ChunkSize is { } cs && cs > 0 ? Math.Clamp(cs, MinChunkSize, MaxChunkSize) : DefaultChunkSize;
        if (!HasEnoughDiskSpace(inbox, req.Size + DiskReserveBytes))
            throw new RemoteApiException(RemoteErrorCodes.InsufficientStorage, "Insufficient free disk space in Inbox folder.");

        var safeName = PathGuard.SanitizeUploadName(req.Name);
        var uploadId = "up_" + TokenService.GenerateOpaqueToken(9);
        var tempDir = Path.Combine(inbox, ".remote-uploads");
        Directory.CreateDirectory(tempDir);
        var partPath = Path.Combine(tempDir, uploadId + ".part");
        using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            if (req.Size > 0) fs.SetLength(req.Size);
        }

        var totalChunks = req.Size == 0 ? 0 : (int)((req.Size + chunkSize - 1) / chunkSize);
        var expiresAt = _now() + UploadTtl;

        var session = new UploadSession
        {
            UploadId = uploadId,
            OwnerDeviceId = deviceId,
            SanitizedName = safeName,
            PartPath = partPath,
            InboxDir = inbox,
            ExpectedSize = req.Size,
            ChunkSize = chunkSize,
            TotalChunks = totalChunks,
            Received = new bool[totalChunks],
            ExpectedSha256 = NormalizeSha256(req.Sha256),
            ExpiresAt = expiresAt,
        };

        lock (_uploadGate) _uploads[uploadId] = session;

        return new CreateUploadResponse(
            RemoteJson.SchemaVersion,
            uploadId,
            chunkSize,
            _maxUploadBytes,
            expiresAt.UtcDateTime.ToString("O"),
            []);
    }

    public UploadStatusResponse GetUploadStatus(string uploadId, string deviceId)
    {
        var session = RequireUpload(uploadId, deviceId);
        lock (session.Received)
        {
            return new UploadStatusResponse(
                RemoteJson.SchemaVersion,
                session.UploadId,
                session.SanitizedName,
                session.ExpectedSize,
                session.ChunkSize,
                session.TotalChunks,
                session.ReceivedIndices(),
                session.BytesReceivedContiguous(),
                session.IsComplete(),
                session.ExpiresAt.UtcDateTime.ToString("O"));
        }
    }

    public async Task<UploadPartResponse> WriteUploadPartAsync(
        string uploadId,
        string deviceId,
        int index,
        long offset,
        Stream body,
        long contentLength,
        CancellationToken ct)
    {
        var session = RequireUpload(uploadId, deviceId);
        if (session.TotalChunks == 0)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Empty file upload expects no parts.");
        if (index < 0 || index >= session.TotalChunks)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Chunk index out of range.");
        var expectedOffset = (long)index * session.ChunkSize;
        if (offset != expectedOffset)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, $"Expected offset {expectedOffset} for chunk {index}.");
        var expectedLen = session.ExpectedChunkLength(index);
        if (contentLength != expectedLen)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, $"Expected Content-Length {expectedLen} for chunk {index}.");

        await session.Lock.WaitAsync(ct);
        try
        {
            var buf = ArrayPool<byte>.Shared.Rent(Math.Min(128 * 1024, Math.Max(4096, expectedLen)));
            try
            {
                await using var fs = new FileStream(session.PartPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 64 * 1024, useAsync: true);
                fs.Position = offset;
                long remaining = expectedLen;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buf.Length, remaining);
                    var read = await body.ReadAsync(buf.AsMemory(0, toRead), ct);
                    if (read <= 0)
                        throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Unexpected end of chunk body.");
                    await fs.WriteAsync(buf.AsMemory(0, read), ct);
                    remaining -= read;
                }
                await fs.FlushAsync(ct);
                fs.Flush(flushToDisk: true);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            long contiguous;
            bool complete;
            lock (session.Received)
            {
                session.Received[index] = true;
                contiguous = session.BytesReceivedContiguous();
                complete = session.IsComplete();
            }
            return new UploadPartResponse(index, contiguous, complete);
        }
        finally
        {
            session.Lock.Release();
        }
    }

    public async Task<CommitUploadResponse> CommitUploadAsync(
        string uploadId,
        string deviceId,
        string deviceName,
        CancellationToken ct)
    {
        var session = RequireUpload(uploadId, deviceId);
        await session.Lock.WaitAsync(ct);
        try
        {
            List<int> missing;
            lock (session.Received) missing = session.MissingIndices();
            if (missing.Count > 0)
            {
                throw new RemoteApiException(
                    RemoteErrorCodes.Conflict,
                    "Upload is missing chunks.",
                    details: new Dictionary<string, object?> { ["missing_chunks"] = missing });
            }

            string shaHex;
            await using (var fs = new FileStream(session.PartPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                if (fs.Length != session.ExpectedSize)
                    throw new RemoteApiException(RemoteErrorCodes.Conflict, "Upload file size mismatch.");
                var digest = await SHA256.HashDataAsync(fs, ct);
                shaHex = Convert.ToHexStringLower(digest);
            }

            if (session.ExpectedSha256 is not null && !TokenService.FixedTimeEquals(session.ExpectedSha256, shaHex))
            {
                lock (_uploadGate) _uploads.Remove(uploadId);
                TryDelete(session.PartPath);
                throw new RemoteApiException(RemoteErrorCodes.Unprocessable, "SHA-256 checksum mismatch.");
            }

            var finalPath = UniquePath(session.InboxDir, session.SanitizedName);
            File.Move(session.PartPath, finalPath, overwrite: false);
            var savedName = Path.GetFileName(finalPath);

            lock (_uploadGate) _uploads.Remove(uploadId);

            _history?.Record(new RemoteTransferRecord(
                Id: TokenService.GenerateOpaqueToken(6),
                Direction: "receive",
                Kind: "file",
                Name: savedName,
                SizeBytes: session.ExpectedSize,
                DeviceId: deviceId,
                DeviceName: deviceName,
                TimestampUtc: _now(),
                Success: true));

            return new CommitUploadResponse(savedName, session.ExpectedSize, shaHex);
        }
        finally
        {
            session.Lock.Release();
            if (!File.Exists(session.PartPath))
                session.Dispose();
        }
    }

    public bool CancelUpload(string uploadId, string deviceId)
    {
        UploadSession? session;
        lock (_uploadGate)
        {
            if (!_uploads.TryGetValue(uploadId, out session) || !string.Equals(session.OwnerDeviceId, deviceId, StringComparison.Ordinal))
                return false;
            _uploads.Remove(uploadId);
        }
        TryDelete(session.PartPath);
        session.Dispose();
        return true;
    }

    public InboxTextResponse AcceptInboxText(InboxTextRequest req, string deviceId, string deviceName)
    {
        if (req.Text is null)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "text is required.");
        var byteLen = Encoding.UTF8.GetByteCount(req.Text);
        if (byteLen > MaxInboxTextBytes)
            throw new RemoteApiException(RemoteErrorCodes.PayloadTooLarge, $"Text exceeds {MaxInboxTextBytes} bytes.");

        var id = "txt_" + TokenService.GenerateOpaqueToken(6);
        var title = string.IsNullOrWhiteSpace(req.Title) ? "Text message" : req.Title.Trim();
        if (title.Length > 80) title = title[..80];

        _history?.Record(new RemoteTransferRecord(
            Id: id,
            Direction: "receive",
            Kind: "text",
            Name: title,
            SizeBytes: req.Text.Length,
            DeviceId: deviceId,
            DeviceName: deviceName,
            TimestampUtc: _now(),
            Success: true,
            Detail: req.Text.Length > 120 ? req.Text[..120] + "..." : req.Text));

        return new InboxTextResponse(RemoteJson.SchemaVersion, id, req.Text.Length);
    }

    public void RecordPullCompleted(ResolvedPullFile file, string deviceId, string deviceName, long bytesSent)
    {
        _history?.Record(new RemoteTransferRecord(
            Id: TokenService.GenerateOpaqueToken(6),
            Direction: "send",
            Kind: "file",
            Name: file.Name,
            SizeBytes: bytesSent,
            DeviceId: deviceId,
            DeviceName: deviceName,
            TimestampUtc: _now(),
            Success: true));
    }

    public void Dispose()
    {
        List<UploadSession> sessions;
        lock (_uploadGate)
        {
            sessions = _uploads.Values.ToList();
            _uploads.Clear();
        }
        foreach (var s in sessions)
        {
            TryDelete(s.PartPath);
            s.Dispose();
        }
    }

    List<(string CanonicalPath, string? DisplayName)> GetValidPinnedFiles()
    {
        var result = new List<(string, string?)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _catalog.GetPinnedFiles())
        {
            if (!PathGuard.IsPinnedFileAllowed(item.Path, _catalog.DataDir, out var canonical, out _))
                continue;
            if (Directory.Exists(canonical)) continue; // tray pins files only for Remote pull v1
            if (!seen.Add(canonical)) continue;
            result.Add((canonical, item.DisplayName));
        }
        return result;
    }

    (string RootId, string CanonicalPath)? FindWhitelistRoot(string rootId)
    {
        foreach (var wl in _catalog.GetWhitelistFolders())
        {
            if (!PathGuard.TryValidateWhitelistRoot(wl.Path, _catalog.DataDir, out var canonical, out _))
                continue;
            var id = string.IsNullOrWhiteSpace(wl.RootId) ? ComputeWhitelistRootId(canonical) : wl.RootId;
            if (string.Equals(id, rootId, StringComparison.Ordinal))
                return (id, canonical);
        }
        return null;
    }

    string RequireValidInboxFolder()
    {
        var inbox = _catalog.GetInboxFolder();
        if (string.IsNullOrWhiteSpace(inbox))
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Inbox upload folder is not configured.");
        if (!PathGuard.TryValidateInboxFolder(inbox, _catalog.DataDir, out var canonical, out var reason))
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, reason);
        Directory.CreateDirectory(canonical);
        return canonical;
    }

    UploadSession RequireUpload(string uploadId, string deviceId)
    {
        SweepExpiredUploads();
        lock (_uploadGate)
        {
            if (!_uploads.TryGetValue(uploadId, out var session))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Upload not found or expired.");
            if (!string.Equals(session.OwnerDeviceId, deviceId, StringComparison.Ordinal))
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Upload belongs to another device.");
            return session;
        }
    }

    void SweepExpiredUploads()
    {
        var t = _now();
        List<UploadSession>? expired = null;
        lock (_uploadGate)
        {
            foreach (var (id, s) in _uploads)
            {
                if (s.ExpiresAt <= t)
                {
                    expired ??= [];
                    expired.Add(s);
                }
            }
            if (expired is not null)
                foreach (var s in expired) _uploads.Remove(s.UploadId);
        }
        if (expired is null) return;
        foreach (var s in expired)
        {
            TryDelete(s.PartPath);
            s.Dispose();
        }
    }

    string RegisterHandle(string rootId, string fullPath, string? displayName, bool isPinned)
    {
        var handle = ComputeFileHandle(rootId, fullPath);
        lock (_handleGate)
            _handles[handle] = new HandleTarget(rootId, fullPath, displayName, isPinned);
        return handle;
    }

    static FileEntryDto BuildEntry(string handle, string fullPath, string? displayName)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(fullPath) : displayName;
        if (Directory.Exists(fullPath))
        {
            var di = new DirectoryInfo(fullPath);
            return new FileEntryDto(
                Handle: "",
                Name: name,
                IsDir: true,
                Size: 0,
                Mime: "inode/directory",
                ModifiedAt: new DateTimeOffset(di.LastWriteTimeUtc, TimeSpan.Zero).UtcDateTime.ToString("O"),
                Etag: "",
                Missing: false);
        }
        if (!File.Exists(fullPath))
        {
            return new FileEntryDto(
                Handle: handle,
                Name: name,
                IsDir: false,
                Size: 0,
                Mime: RemoteHttpHelpers.MimeType(name),
                ModifiedAt: "",
                Etag: "",
                Missing: true);
        }
        var fi = new FileInfo(fullPath);
        var etag = RemoteHttpHelpers.ComputeETag(handle, fi.Length, fi.LastWriteTimeUtc.Ticks);
        return new FileEntryDto(
            Handle: handle,
            Name: name,
            IsDir: false,
            Size: fi.Length,
            Mime: RemoteHttpHelpers.MimeType(name),
            ModifiedAt: new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).UtcDateTime.ToString("O"),
            Etag: etag,
            Missing: false);
    }

    static string UniquePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 10_000; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(dir, $"{stem}_{TokenService.GenerateOpaqueToken(4)}{ext}");
    }

    static bool HasEnoughDiskSpace(string dir, long needed)
    {
        try
        {
            var root = Path.GetPathRoot(dir);
            if (string.IsNullOrEmpty(root)) return true;
            var di = new DriveInfo(root);
            return di.IsReady && di.AvailableFreeSpace >= needed;
        }
        catch { return true; }
    }

    static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        if (s.Length != 64 || !s.All(c => char.IsAsciiHexDigit(c)))
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "sha256 must be a 64-character hex string.");
        return s;
    }

    static int DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return 0;
        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            var text = Encoding.UTF8.GetString(bytes);
            if (int.TryParse(text, out var val) && val >= 0) return val;
        }
        catch { }
        throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid pagination cursor.");
    }

    static string EncodeCursor(int offset) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

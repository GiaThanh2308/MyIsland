using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MyIsland.Core;

namespace MyIsland.Modules.FileTray;

/// <summary>What the server reports, from thread-pool threads. Implementations must not block.</summary>
interface IPhoneShareEvents
{
    /// <summary>A device loaded the page or the file list.</summary>
    void Seen(IPAddress device);
    /// <summary>A transfer started; the returned id names it in the calls below.</summary>
    int Begin(string name, bool upload, long total);
    /// <summary>Called only when the whole percentage changes.</summary>
    void Progress(int id, int percent);
    /// <summary>Finished. <paramref name="savedPath"/> is the received file for an upload.</summary>
    void Done(int id, string? savedPath);
    void Failed(int id, string reason);
    /// <summary>A phone sent a text snippet or URL to the PC.</summary>
    void TextReceived(string text) { }
}

/// <summary>
/// The phone sharing endpoint: a minimal HTTP/1.1 server, alive only while its session is. Every session route sits under
/// <c>/s/&lt;token&gt;/</c>; when PIN protection is enabled, <c>/</c> serves the PIN entry gate and <c>/api/auth</c> verifies the
/// 6-digit PIN with rate limiting. Files are streamed in 128 KB chunks directly to/from disk and never loaded whole into RAM.
/// </summary>
sealed class PhoneShareServer(PhoneShareSession session, IPhoneShareEvents events)
{
    const int MaxHead = 16 * 1024, HeadTimeoutMs = 10_000, IdleMs = 45_000, Chunk = 128 * 1024, MaxConnections = 32;
    const int MaxTextBodyBytes = 256 * 1024, MaxAuthBodyBytes = 1024;
    const int UploadChunkLimit = 32 * 1024 * 1024;
    /// <summary>Range responses smaller than this are probes (Safari asks for the first bytes of a video): no transfer row.</summary>
    const long ProbeBytes = 64 * 1024;
    /// <summary>Keep this much free on the target drive after an upload.</summary>
    const long DiskReserve = 64L * 1024 * 1024;

    int _connections;

    public int Port { get; private set; }

    /// <summary>Binds a free port (all IPv4 interfaces for LAN, or loopback for 4G tunnel / tests). Throws <see cref="SocketException"/> when impossible.</summary>
    public void Start(IPAddress? bind = null)
    {
        var l = new TcpListener(bind ?? IPAddress.Any, 0);
        l.Start();
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        session.Stopping.Register(l.Stop);
        _ = Task.Run(() => AcceptLoop(l));
    }

    async Task AcceptLoop(TcpListener l)
    {
        while (true)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(session.Stopping); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                c.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await Serve(c); }
                finally { Interlocked.Decrement(ref _connections); }
            });
        }
    }

    async Task Serve(TcpClient c)
    {
        using (c)
        using (session.Stopping.Register(c.Dispose))
        {
            try
            {
                c.NoDelay = true;
                var s = c.GetStream();
                var remote = (c.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
                var buf = new byte[MaxHead];
                int len = 0, end = -1;
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Stopping))
                {
                    cts.CancelAfter(HeadTimeoutMs);
                    while (end < 0)
                    {
                        if (len == buf.Length) { await Send(s, 431, "Headers too large"); return; }
                        var n = await s.ReadAsync(buf.AsMemory(len), cts.Token);
                        if (n == 0) return;
                        len += n;
                        end = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8);
                    }
                }
                if (PhoneShareHttp.ParseHead(buf.AsSpan(0, end)) is not { } req) { await Send(s, 400, "Bad request"); return; }
                var device = PhoneShareHttp.ResolveClientIp(req, remote);
                await Route(req, s, device, buf.AsMemory(end + 4, len - end - 4));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { /* gone */ }
            catch (Exception ex) { Log.Warn("Phone sharing request failed", ex); }
        }
    }

    async Task Route(HttpHead req, NetworkStream s, IPAddress device, ReadOnlyMemory<byte> early)
    {
        var path = req.Path;
        var get = req.Method is "GET" or "HEAD";

        // PIN-protected manual entry gate (enabled in 4G Tunnel or when LAN PIN is turned on).
        if (session.RequirePin)
        {
            if (path == "/" && get)
            {
                if (!session.IsLive) { await Send(s, 410, "Phiên chia sẻ đã kết thúc"); return; }
                session.Idle.Touch();
                await Send(s, 200, PhoneSharePage.PinGateHtml(Environment.MachineName, session.Mode == TransferMode.Tunnel, Theme.ThemeManager.CurrentAccentHex),
                    "text/html; charset=utf-8", req.Method == "HEAD", PhoneSharePage.Policy);
                return;
            }
            if (path == "/api/auth" && req.Method == "POST")
            {
                if (!session.IsLive) { await Send(s, 410, "{\"error\":\"gone\"}", "application/json; charset=utf-8"); return; }
                await HandleAuth(req, s, device, early);
                return;
            }
        }

        if (!path.StartsWith("/s/", StringComparison.Ordinal)) { await Send(s, 404, "Not found"); return; }
        var slash = path.IndexOf('/', 3);
        var token = slash < 0 ? path[3..] : path[3..slash];
        if (!PhoneShareHttp.TokenMatches(session.Token, token)) { await Send(s, 404, "Not found"); return; }
        if (!session.IsLive) { await Send(s, 410, "Sharing has ended"); return; }

        var sub = slash < 0 ? "" : path[slash..];
        if (sub == "" && get)
        {
            var q = string.IsNullOrEmpty(req.Query) ? "" : "?" + req.Query;
            await Send(s, 301, "", extra: $"Location: /s/{session.Token}/{q}\r\n");
            return;
        }

        if (!session.IsAuthorized(req))
        {
            if (sub == "/" && get)
            {
                await Send(s, 302, "", extra: "Location: /\r\n");
                return;
            }
            await Send(s, 401, "PIN required");
            return;
        }

        switch (sub)
        {
            case "/" when get:
            {
                session.Idle.Touch();
                events.Seen(device);
                var extra = PhoneSharePage.Policy;
                if (session.RequirePin && req.QueryValue("k") is { Length: > 0 })
                    extra += BuildAuthCookieHeader(req);
                await Send(s, 200, PhoneSharePage.MainHtml(Theme.ThemeManager.CurrentAccentHex), "text/html; charset=utf-8", req.Method == "HEAD", extra);
                return;
            }
            case "/api/files" when req.Method == "GET":
                if (req.QueryValue("poll") != "1") session.Idle.Touch();
                events.Seen(device);
                await Send(s, 200, FileList(), "application/json; charset=utf-8");
                return;
            case "/api/text" when req.Method == "POST":
                session.Idle.Touch();
                await ReceiveText(req, s, early);
                return;
            case "/u" when req.Method == "PUT":
                await Upload(req, s, early);
                return;
            case "/u/begin" when req.Method == "POST":
                await BeginChunkUpload(req, s);
                return;
            case "/u/part" when req.Method == "PUT":
                await PutChunkPart(req, s, early);
                return;
            case "/u/part" when req.Method == "DELETE":
                AbortChunkUpload(req);
                await Send(s, 204, "");
                return;
            case "/u/commit" when req.Method == "POST":
                await CommitChunkUpload(req, s);
                return;
        }

        if (get && sub.StartsWith("/d/", StringComparison.Ordinal) && session.Find(sub[3..]) is { } file)
        {
            await Download(req, s, file);
            return;
        }
        await Send(s, 404, "Not found");
    }

    string BuildAuthCookieHeader(HttpHead req)
    {
        var isHttps = string.Equals(req.Header("X-Forwarded-Proto"), "https", StringComparison.OrdinalIgnoreCase)
            || (req.Header("CF-Visitor")?.Contains("https", StringComparison.OrdinalIgnoreCase) == true);
        var secure = isHttps ? "; Secure" : "";
        return $"Set-Cookie: mi_share_auth={session.AuthCookie}; Path=/; HttpOnly; SameSite=Lax{secure}\r\n";
    }

    async Task HandleAuth(HttpHead req, NetworkStream s, IPAddress device, ReadOnlyMemory<byte> early)
    {
        session.Idle.Touch();
        var clientKey = device.ToString();
        if (!session.RateLimiter.TryAllow(clientKey, out var waitSec))
        {
            await Send(s, 429, JsonSerializer.Serialize(new { error = "rate_limited", retryAfter = waitSec }),
                "application/json; charset=utf-8", extra: $"Retry-After: {waitSec}\r\n");
            return;
        }

        var bodyBytes = await ReadBoundedBodyAsync(req, s, early, MaxAuthBodyBytes);
        if (bodyBytes is null)
        {
            await Send(s, 400, "{\"error\":\"bad_body\"}", "application/json; charset=utf-8");
            return;
        }

        string? pin = null;
        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            if (doc.RootElement.TryGetProperty("pin", out var p) && p.ValueKind == JsonValueKind.String)
                pin = p.GetString()?.Trim();
        }
        catch { }

        if (session.VerifyPin(pin))
        {
            session.RateLimiter.RecordSuccess(clientKey);
            events.Seen(device);
            var json = JsonSerializer.Serialize(new { ok = true, url = $"/s/{session.Token}/" });
            await Send(s, 200, json, "application/json; charset=utf-8", extra: BuildAuthCookieHeader(req));
            return;
        }

        var remaining = session.RateLimiter.RecordFailure(clientKey, out var lockSec);
        if (remaining == 0)
        {
            await Send(s, 429, JsonSerializer.Serialize(new { error = "rate_limited", retryAfter = lockSec }),
                "application/json; charset=utf-8", extra: $"Retry-After: {lockSec}\r\n");
            return;
        }

        await Send(s, 401, JsonSerializer.Serialize(new { error = "invalid_pin", remaining }), "application/json; charset=utf-8");
    }

    async Task ReceiveText(HttpHead req, NetworkStream s, ReadOnlyMemory<byte> early)
    {
        var bodyBytes = await ReadBoundedBodyAsync(req, s, early, MaxTextBodyBytes);
        if (bodyBytes is null)
        {
            await Send(s, 413, "Text payload too large");
            return;
        }

        string text = "";
        var contentType = req.Header("Content-Type") ?? "";
        if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    text = t.GetString() ?? "";
            }
            catch
            {
                await Send(s, 400, "Invalid JSON");
                return;
            }
        }
        else
        {
            text = Encoding.UTF8.GetString(bodyBytes);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            await Send(s, 400, "Empty text");
            return;
        }

        events.TextReceived(text);
        await Send(s, 200, "{\"ok\":true}", "application/json; charset=utf-8");
    }

    async Task<byte[]?> ReadBoundedBodyAsync(HttpHead req, NetworkStream s, ReadOnlyMemory<byte> early, int maxBytes)
    {
        if (req.Header("Transfer-Encoding") is not null || !long.TryParse(req.Header("Content-Length"), out var size) || size < 0 || size > maxBytes)
            return null;

        var buf = new byte[(int)size];
        var got = Math.Min((int)size, early.Length);
        if (got > 0) early[..got].Span.CopyTo(buf);

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Stopping);
        while (got < size)
        {
            idle.CancelAfter(IdleMs);
            var n = await s.ReadAsync(buf.AsMemory(got, (int)size - got), idle.Token);
            if (n == 0) return null;
            got += n;
        }
        return buf;
    }

    string FileList()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("pc", Environment.MachineName);
            w.WriteString("mode", session.Mode == TransferMode.Tunnel ? "Tunnel" : "Lan");
            w.WriteNumber("expiresIn", Math.Max(0, (int)(session.Deadline - DateTime.UtcNow).TotalSeconds));
            w.WriteStartArray("files");
            foreach (var f in session.Files)
            {
                long size;
                try { size = new FileInfo(f.Path) is { Exists: true } fi ? fi.Length : -1; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { size = -1; }
                w.WriteStartObject();
                w.WriteString("id", f.Id);
                w.WriteString("name", f.Name);
                w.WriteNumber("size", size);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("texts");
            foreach (var t in session.Texts)
            {
                w.WriteStartObject();
                w.WriteString("id", t.Id);
                w.WriteString("text", t.Text);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    // ---------- PC to phone ----------

    async Task Download(HttpHead req, NetworkStream s, SharedFile file)
    {
        FileStream fs;
        try { fs = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { await Send(s, 404, "This file is no longer on the PC"); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Send(s, 500, "The PC could not open this file"); return; }

        await using (fs)
        {
            var length = fs.Length;
            var range = PhoneShareHttp.ParseRange(req.Header("Range"), length, out var start, out var end);
            if (range == RangeKind.Unsatisfiable)
            {
                await Send(s, 416, "", extra: $"Content-Range: bytes */{length}\r\n");
                return;
            }
            var partial = range == RangeKind.Satisfiable;
            var count = length == 0 ? 0 : end - start + 1;
            var head = new StringBuilder();
            head.Append($"Content-Type: {PhoneShareHttp.MimeType(file.Name)}\r\n");
            head.Append($"Content-Disposition: {PhoneShareHttp.ContentDisposition(file.Name)}\r\n");
            head.Append("Accept-Ranges: bytes\r\n");
            if (partial) head.Append($"Content-Range: bytes {start}-{end}/{length}\r\n");
            await WriteHead(s, partial ? 206 : 200, count, head.ToString());
            if (req.Method == "HEAD" || count == 0) return;

            var track = !partial || count >= ProbeBytes;
            var id = track ? events.Begin(file.Name, false, count) : 0;
            if (track) session.Idle.BeginTransfer();
            var buf = ArrayPool<byte>.Shared.Rent(Chunk);
            try
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Stopping);
                fs.Position = start;
                long sent = 0;
                var last = 0;
                while (sent < count)
                {
                    var n = await fs.ReadAsync(buf.AsMemory(0, (int)Math.Min(Chunk, count - sent)), session.Stopping);
                    if (n == 0) throw new IOException("The file got shorter while it was being sent");
                    idle.CancelAfter(IdleMs);
                    await s.WriteAsync(buf.AsMemory(0, n), idle.Token);
                    sent += n;
                    session.Idle.Touch();
                    var pct = (int)(sent * 100 / count);
                    if (id != 0 && pct != last) { last = pct; events.Progress(id, pct); }
                }
                if (id != 0) events.Done(id, null);
            }
            catch (Exception ex)
            {
                if (id != 0) events.Failed(id, Why(ex, "Interrupted"));
                if (ex is IOException { InnerException: null } && !session.IsStopped) Log.Warn($"Phone sharing: sending {file.Name} failed", ex);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
                if (track) session.Idle.EndTransfer();
            }
        }
    }

    // ---------- phone to PC (direct PUT streaming) ----------

    async Task Upload(HttpHead req, NetworkStream s, ReadOnlyMemory<byte> early)
    {
        var name = PhoneShareHttp.SanitizeName(req.QueryValue("name"));
        if (req.Header("Transfer-Encoding") is not null || !long.TryParse(req.Header("Content-Length"), out var size) || size < 0)
        {
            await Send(s, 411, "Content-Length is required");
            return;
        }
        var folder = session.UploadFolder;
        if (!await EnsureSpaceOrReply(s, folder, size)) return;

        if (req.Header("Expect") is { } expect && expect.StartsWith("100", StringComparison.Ordinal))
            await s.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), session.Stopping);

        var (part, fs) = ClaimPartFile(folder, name);
        session.BeginUpload(part);
        var id = events.Begin(name, true, size);
        string? saved = null;
        var buf = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            await using (fs)
            {
                long got = Math.Min(size, early.Length);
                await fs.WriteAsync(early[..(int)got], session.Stopping);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Stopping);
                var last = -1;
                while (got < size)
                {
                    idle.CancelAfter(IdleMs);
                    var n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(Chunk, size - got)), idle.Token);
                    if (n == 0) throw new EndOfStreamException();
                    await fs.WriteAsync(buf.AsMemory(0, n), session.Stopping);
                    got += n;
                    session.Idle.Touch();
                    var pct = (int)(got * 100 / Math.Max(1, size));
                    if (pct != last) { last = pct; events.Progress(id, pct); }
                }
                await fs.FlushAsync(session.Stopping);
            }
            session.Stopping.ThrowIfCancellationRequested();
            saved = MovePartToUnique(folder, part, name);
        }
        catch (Exception ex)
        {
            await fs.DisposeAsync();
            TryDelete(part);
            events.Failed(id, Why(ex, "Interrupted: the partial file was deleted"));
            if (ex is not (EndOfStreamException or OperationCanceledException or IOException or SocketException or ObjectDisposedException))
                Log.Warn($"Phone sharing: receiving {name} failed", ex);
            if (!session.IsStopped && ex is not (EndOfStreamException or OperationCanceledException)) await Send(s, 500, "The PC could not save this file");
            return;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            session.EndUpload(part);
        }
        events.Done(id, saved);
        await Send(s, 201, JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = Path.GetFileName(saved) }), "application/json; charset=utf-8");
    }

    // ---------- phone to PC (chunked streaming for large files over Cloudflare 4G Tunnel) ----------

    async Task BeginChunkUpload(HttpHead req, NetworkStream s)
    {
        var name = PhoneShareHttp.SanitizeName(req.QueryValue("name"));
        if (!long.TryParse(req.QueryValue("size"), out var size) || size < 0)
        {
            await Send(s, 400, "Valid size query parameter is required");
            return;
        }
        var folder = session.UploadFolder;
        if (!await EnsureSpaceOrReply(s, folder, size)) return;

        var (part, fs) = ClaimPartFile(folder, name);
        await fs.DisposeAsync(); // opened per-chunk so no stale open handle lingers if a chunk stalls

        var uploadId = Guid.NewGuid().ToString("N")[..16];
        var eventId = events.Begin(name, true, size);
        var st = new ChunkUploadState
        {
            Id = uploadId,
            SanitizedName = name,
            PartPath = part,
            ExpectedSize = size,
            TransferEventId = eventId,
        };
        session.RegisterChunkUpload(st);
        await Send(s, 200, JsonSerializer.Serialize(new { id = uploadId, chunkSize = UploadChunkLimit }), "application/json; charset=utf-8");
    }

    async Task PutChunkPart(HttpHead req, NetworkStream s, ReadOnlyMemory<byte> early)
    {
        var uploadId = req.QueryValue("id");
        if (string.IsNullOrEmpty(uploadId) || session.GetChunkUpload(uploadId) is not { } st)
        {
            await Send(s, 404, "Upload session not found");
            return;
        }
        if (!long.TryParse(req.QueryValue("offset"), out var offset) || offset < 0)
        {
            await Send(s, 400, "Invalid offset");
            return;
        }
        if (req.Header("Transfer-Encoding") is not null || !long.TryParse(req.Header("Content-Length"), out var chunkSize) || chunkSize < 0)
        {
            await Send(s, 411, "Content-Length is required");
            return;
        }
        if (offset + chunkSize > st.ExpectedSize)
        {
            await Send(s, 400, "Chunk exceeds expected file size");
            return;
        }

        var buf = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            await using var fs = new FileStream(st.PartPath, FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            fs.Position = offset;
            long got = Math.Min(chunkSize, early.Length);
            if (got > 0) await fs.WriteAsync(early[..(int)got], session.Stopping);
            long chunkReported = got;
            ReportChunkProgress(st, got);

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Stopping);
            while (got < chunkSize)
            {
                idle.CancelAfter(IdleMs);
                var n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(Chunk, chunkSize - got)), idle.Token);
                if (n == 0) throw new EndOfStreamException();
                await fs.WriteAsync(buf.AsMemory(0, n), session.Stopping);
                got += n;
                session.Idle.Touch();
                ReportChunkProgress(st, n);
            }
            await fs.FlushAsync(session.Stopping);
            await Send(s, 200, "{\"ok\":true}", "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            if (session.IsStopped || ex is OperationCanceledException)
            {
                if (session.TryRemoveChunkUpload(uploadId, out var removed) && removed is not null)
                {
                    TryDelete(removed.PartPath);
                    events.Failed(removed.TransferEventId, Why(ex, "Interrupted"));
                }
            }
            else if (!session.IsStopped)
            {
                await Send(s, 500, "Failed to write chunk");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    void ReportChunkProgress(ChunkUploadState st, long delta)
    {
        if (delta <= 0) return;
        int? notifyPct = null;
        lock (st.WriteGate)
        {
            st.BytesWritten += delta;
            var pct = Math.Clamp((int)(st.BytesWritten * 100 / Math.Max(1, st.ExpectedSize)), 0, 100);
            if (pct != st.LastPercent)
            {
                st.LastPercent = pct;
                notifyPct = pct;
            }
        }
        if (notifyPct is { } p) events.Progress(st.TransferEventId, p);
    }

    async Task CommitChunkUpload(HttpHead req, NetworkStream s)
    {
        var uploadId = req.QueryValue("id");
        if (string.IsNullOrEmpty(uploadId) || !session.TryRemoveChunkUpload(uploadId, out var st) || st is null)
        {
            await Send(s, 404, "Upload session not found");
            return;
        }
        try
        {
            var actualLength = new FileInfo(st.PartPath).Length;
            if (actualLength != st.ExpectedSize)
            {
                TryDelete(st.PartPath);
                events.Failed(st.TransferEventId, "Incomplete upload");
                await Send(s, 409, "Uploaded size mismatch");
                return;
            }
            var saved = MovePartToUnique(session.UploadFolder, st.PartPath, st.SanitizedName);
            events.Done(st.TransferEventId, saved);
            await Send(s, 201, JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = Path.GetFileName(saved) }), "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            TryDelete(st.PartPath);
            events.Failed(st.TransferEventId, Why(ex, "Could not finalize upload"));
            if (!session.IsStopped) await Send(s, 500, "Could not finalize upload");
        }
    }

    void AbortChunkUpload(HttpHead req)
    {
        var uploadId = req.QueryValue("id");
        if (string.IsNullOrEmpty(uploadId)) return;
        if (session.TryRemoveChunkUpload(uploadId, out var st) && st is not null)
        {
            TryDelete(st.PartPath);
            events.Failed(st.TransferEventId, "Cancelled on the phone");
        }
    }

    async Task<bool> EnsureSpaceOrReply(NetworkStream s, string folder, long size)
    {
        try
        {
            Directory.CreateDirectory(folder);
            if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace < size + DiskReserve)
            {
                await Send(s, 507, "Not enough free space on the PC");
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"Phone sharing: {folder} is not writable", ex);
            await Send(s, 500, "The PC cannot save files to the receive folder");
            return false;
        }
    }

    static (string PartPath, FileStream Stream) ClaimPartFile(string folder, string name)
    {
        string part = "";
        FileStream? fs = null;
        for (var attempt = 0; fs is null; attempt++)
        {
            part = FileTrayService.Unique(folder, name + ".part", false);
            try { fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous); }
            catch (IOException) when (attempt < 20 && File.Exists(part)) { }
        }
        return (part, fs!);
    }

    static string MovePartToUnique(string folder, string part, string name)
    {
        for (var attempt = 0; ; attempt++)
        {
            var dest = FileTrayService.Unique(folder, name, false);
            try { File.Move(part, dest); return dest; }
            catch (IOException) when (attempt < 20 && File.Exists(dest)) { }
        }
    }

    string Why(Exception ex, string otherwise) => session.IsStopped ? "Stopped" : ex switch
    {
        OperationCanceledException => "Timed out: the phone stopped sending",
        EndOfStreamException => "Cancelled on the phone",
        _ => otherwise,
    };

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Log.Warn($"Phone sharing: could not delete {path}", ex); }
    }

    // ---------- responses ----------

    static Task Send(NetworkStream s, int status, string body, string type = "text/plain; charset=utf-8", bool headOnly = false, string? extra = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        return SendBytes(s, status, bytes, type, headOnly, extra);
    }

    static async Task SendBytes(NetworkStream s, int status, byte[] body, string type, bool headOnly, string? extra)
    {
        await WriteHead(s, status, body.Length, $"Content-Type: {type}\r\n{extra}");
        if (!headOnly && body.Length > 0) await s.WriteAsync(body);
    }

    static Task WriteHead(NetworkStream s, int status, long length, string headers)
    {
        var head = $"HTTP/1.1 {status} {PhoneShareHttp.Reason(status)}\r\n{headers}Content-Length: {length}\r\n"
            + "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
        return s.WriteAsync(Encoding.UTF8.GetBytes(head)).AsTask();
    }
}

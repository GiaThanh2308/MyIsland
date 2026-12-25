using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Lightweight HTTP/1.1 + minimal RFC 6455 WebSocket v1 server on TcpListener.
/// Zero ASP.NET Core / Kestrel overhead, zero WPF dependency, clean CancellationToken shutdown.
/// Strictly binds only 127.0.0.1 or a configured Tailscale IP.
/// </summary>
public sealed class RemoteBridgeServer : IDisposable
{
    public const int MaxHeaderBytes = 16 * 1024;      // 16 KB
    public const int MaxJsonBodyBytes = 64 * 1024;    // 64 KB
    public const int MaxTextBodyBytes = 256 * 1024;   // 256 KB
    public const int MaxWsFrameBytes = 64 * 1024;     // 64 KB
    public const int MaxConcurrentConnections = 32;
    const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0C5B11";

    readonly PairingService _pairing;
    readonly IRemoteDeviceStore _devices;
    readonly FileAccessService _files;
    readonly RemoteEventHub _events;
    readonly RateLimiter _apiLimiter;
    readonly Func<string> _pcLabel;
    readonly Func<bool> _requireE2ee;
    readonly IRemoteAgentBridge? _agents;
    readonly IRemoteSessionRunner? _sessions;
    readonly RemoteHostCommandQueue? _commands;
    readonly WakeOnLanService? _wol;
    readonly Func<bool> _isDesktopOnline;
    readonly RemoteWebAssets _webAssets;

    readonly object _lifecycleGate = new();
    TcpListener? _listener;
    CancellationTokenSource? _cts;
    Task? _acceptLoop;
    SemaphoreSlim? _connSlots;
    HashSet<string> _allowedHosts = new(StringComparer.OrdinalIgnoreCase);

    public int BoundPort { get; private set; }
    public IPAddress? BoundAddress { get; private set; }
    public bool IsRunning { get { lock (_lifecycleGate) return _listener is not null; } }
    public string? ActiveBaseUrl => IsRunning && BoundAddress is not null
        ? (BoundAddress.AddressFamily == AddressFamily.InterNetworkV6 ? $"http://[{BoundAddress}]:{BoundPort}" : $"http://{BoundAddress}:{BoundPort}")
        : null;

    public event Action<string>? LogWarning;
    public event Action? DevicesChanged;

    public RemoteBridgeServer(
        PairingService pairing,
        IRemoteDeviceStore devices,
        FileAccessService files,
        RemoteEventHub events,
        Func<string>? pcLabel = null,
        Func<bool>? requireE2ee = null,
        IRemoteAgentBridge? agents = null,
        RateLimiter? apiLimiter = null,
        RemoteWebAssets? webAssets = null,
        IRemoteSessionRunner? sessions = null,
        RemoteHostCommandQueue? commands = null,
        WakeOnLanService? wol = null,
        Func<bool>? isDesktopOnline = null)
    {
        _pairing = pairing;
        _devices = devices;
        _files = files;
        _events = events;
        _pcLabel = pcLabel ?? (() => "MYISLAND-PC");
        _requireE2ee = requireE2ee ?? (() => false);
        _agents = agents;
        _sessions = sessions;
        _commands = commands;
        _wol = wol;
        _isDesktopOnline = isDesktopOnline ?? (() => true);
        _webAssets = webAssets ?? new RemoteWebAssets();
        _apiLimiter = apiLimiter ?? new RateLimiter(
            maxPerKey: 240,
            globalMax: 600,
            window: TimeSpan.FromMinutes(1),
            lockout: TimeSpan.FromSeconds(15));
    }

    public void Start(string bindAddress, int port)
    {
        if (!RemoteNetworkGuard.TryValidateBind(bindAddress, port, out var ip, out var reason))
            throw new InvalidOperationException(reason);

        lock (_lifecycleGate)
        {
            if (_listener is not null)
                throw new InvalidOperationException("Remote bridge server is already running.");

            var listener = new TcpListener(ip, port);
            listener.Start(backlog: 32);
            var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "127.0.0.1",
                "localhost",
                ip.ToString(),
            };

            _allowedHosts = allowed;
            _listener = listener;
            BoundAddress = ip;
            BoundPort = actualPort;
            _cts = new CancellationTokenSource();
            _connSlots = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _connSlots, _cts.Token));
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? loop;
        SemaphoreSlim? slots;
        lock (_lifecycleGate)
        {
            listener = _listener;
            cts = _cts;
            loop = _acceptLoop;
            slots = _connSlots;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
            _connSlots = null;
            BoundPort = 0;
            BoundAddress = null;
        }
        if (listener is null) return;

        _events.DisconnectAll("server_stopping");
        try { cts?.Cancel(); } catch { }
        try { listener.Stop(); } catch { }
        try { loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        cts?.Dispose();
        slots?.Dispose();
    }

    public void Dispose() => Stop();

    async Task AcceptLoopAsync(TcpListener listener, SemaphoreSlim slots, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }

            if (!slots.Wait(0))
            {
                try { client.Dispose(); } catch { }
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    client.NoDelay = true;
                    using (client)
                        await HandleClientAsync(client, ct);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (SocketException) { }
                catch (Exception ex)
                {
                    LogWarning?.Invoke($"RemoteBridge client error: {ex.Message}");
                }
                finally
                {
                    try { slots.Release(); } catch (ObjectDisposedException) { }
                }
            }, ct);
        }
    }

    sealed class PrefixedReadStream(Stream inner, byte[] prefix) : Stream
    {
        int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < prefix.Length)
            {
                var copy = Math.Min(count, prefix.Length - _pos);
                Buffer.BlockCopy(prefix, _pos, buffer, offset, copy);
                _pos += copy;
                return copy;
            }
            return inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < prefix.Length)
            {
                var copy = Math.Min(buffer.Length, prefix.Length - _pos);
                prefix.AsMemory(_pos, copy).CopyTo(buffer);
                _pos += copy;
                return copy;
            }
            return await inner.ReadAsync(buffer, ct);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        await using var netStream = client.GetStream();

        var (head, leftover) = await ReadHeadAsync(netStream, ct);
        if (head is null)
        {
            await SendErrorAsync(netStream, RemoteErrorCodes.BadRequest, "Malformed HTTP request.", null, null, ct);
            return;
        }
        Stream stream = leftover.Length > 0 ? new PrefixedReadStream(netStream, leftover) : netStream;

        // DNS rebinding / CSRF protection against Host and Origin headers.
        if (!RemoteNetworkGuard.IsAllowedHostHeader(head.Header("Host"), _allowedHosts))
        {
            await SendErrorAsync(netStream, RemoteErrorCodes.Forbidden, "Host header is not allowed.", null, null, ct);
            return;
        }
        if (!RemoteNetworkGuard.IsAllowedOriginHeader(head.Header("Origin"), _allowedHosts))
        {
            await SendErrorAsync(netStream, RemoteErrorCodes.Forbidden, "Origin header is not allowed.", null, null, ct);
            return;
        }

        // WebSocket upgrade route (/ws/v1).
        if (string.Equals(head.Path, "/ws/v1", StringComparison.Ordinal)
            && string.Equals(head.Method, "GET", StringComparison.OrdinalIgnoreCase)
            && IsWebSocketUpgrade(head))
        {
            // Spec v1: NEVER accept Bearer token in query string!
            if (head.QueryValue("token") is not null || head.QueryValue("access_token") is not null)
            {
                await SendErrorAsync(netStream, RemoteErrorCodes.BadRequest, "Do not pass tokens in WebSocket query string.", null, null, ct);
                return;
            }
            await HandleWebSocketAsync(stream, head, ct);
            return;
        }

        try
        {
            await RouteHttpAsync(stream, head, remoteIp, ct);
        }
        catch (RemoteApiException ex)
        {
            await SendErrorAsync(netStream, ex.Code, ex.Message, ex.RetryAfterSeconds, ex.Details, ct);
        }
    }

    async Task RouteHttpAsync(Stream stream, RemoteHttpHead head, string remoteIp, CancellationToken ct)
    {
        var method = head.Method.ToUpperInvariant();
        var path = head.Path;

        // Global + per-IP rate limit (direct socket IP, never trusting X-Forwarded-For without managed tunnel).
        if (path != "/api/v1/health" && !_apiLimiter.TryConsume(remoteIp, out var retry))
            throw new RemoteApiException(RemoteErrorCodes.RateLimited, "Rate limit exceeded.", retry);

        // 1. GET /api/v1/health (public, minimal info)
        if (path == "/api/v1/health" && method == "GET")
        {
            var resp = new HealthResponse(
                RemoteJson.SchemaVersion,
                "ok",
                DesktopOnline: _isDesktopOnline(),
                E2eeRequired: _requireE2ee(),
                PairingOpen: _pairing.IsPairingOpen);
            await SendJsonAsync(stream, 200, resp, ct);
            return;
        }

        // 1b. Public PWA routes (/, /pair, and static assets) — never require Bearer auth.
        if (!path.StartsWith("/api/", StringComparison.Ordinal)
            && !path.StartsWith("/ws/", StringComparison.Ordinal)
            && method is "GET" or "HEAD")
        {
            await SendWebAssetAsync(stream, head, headOnly: method == "HEAD", ct);
            return;
        }

        // 2. POST /api/v1/pair/complete (public, strictly rate-limited)
        if (path == "/api/v1/pair/complete" && method == "POST")
        {
            var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<PairCompleteRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            var resp = _pairing.CompletePairing(req, remoteIp, _pcLabel());
            DevicesChanged?.Invoke();
            await SendJsonAsync(stream, 201, resp, ct);
            return;
        }

        // 3. POST /api/v1/auth/refresh
        if (path == "/api/v1/auth/refresh" && method == "POST")
        {
            var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<RefreshRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            var resp = _pairing.Refresh(req, remoteIp);
            await SendJsonAsync(stream, 200, resp, ct);
            return;
        }

        // --- All routes below require Authorization: Bearer <token> ---
        var token = head.BearerToken();

        // 4. POST /api/v1/auth/logout
        if (path == "/api/v1/auth/logout" && method == "POST")
        {
            var dev = _pairing.Authenticate(token);
            _pairing.RevokeDevice(dev.DeviceId);
            _events.DisconnectDevice(dev.DeviceId, "logout");
            DevicesChanged?.Invoke();
            await SendEmptyAsync(stream, 204, ct);
            return;
        }

        // 5. GET /api/v1/devices
        if (path == "/api/v1/devices" && method == "GET")
        {
            var dev = _pairing.Authenticate(token);
            var canSeeAll = dev.Scopes.Contains(RemoteScopes.DevicesRead, StringComparer.Ordinal);
            var list = _devices.GetAll()
                .Where(d => canSeeAll || string.Equals(d.DeviceId, dev.DeviceId, StringComparison.Ordinal))
                .Select(d => new DeviceDto(
                    d.DeviceId,
                    d.DeviceName,
                    d.Scopes,
                    d.CreatedAt.UtcDateTime.ToString("O"),
                    d.LastSeenAt.UtcDateTime.ToString("O"),
                    d.RevokedAt?.UtcDateTime.ToString("O")))
                .ToList();
            await SendJsonAsync(stream, 200, new DevicesResponse(RemoteJson.SchemaVersion, list), ct);
            return;
        }

        // 6. DELETE /api/v1/devices/{device_id}
        if (path.StartsWith("/api/v1/devices/", StringComparison.Ordinal) && method == "DELETE")
        {
            var dev = _pairing.Authenticate(token);
            var targetId = path["/api/v1/devices/".Length..];
            if (string.IsNullOrWhiteSpace(targetId) || targetId.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid device id.");
            if (!string.Equals(targetId, dev.DeviceId, StringComparison.Ordinal)
                && !dev.Scopes.Contains(RemoteScopes.DevicesRead, StringComparer.Ordinal))
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Cannot revoke another device.");
            if (!_pairing.RevokeDevice(targetId))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Device not found or already revoked.");
            _events.DisconnectDevice(targetId, "revoked");
            DevicesChanged?.Invoke();
            await SendEmptyAsync(stream, 204, ct);
            return;
        }

        // 7. GET /api/v1/files/roots
        if (path == "/api/v1/files/roots" && method == "GET")
        {
            _pairing.Authenticate(token, RemoteScopes.FilesRead);
            await SendJsonAsync(stream, 200, _files.GetRoots(), ct);
            return;
        }

        // 8. GET /api/v1/files/roots/{root_id}/entries?path=&cursor=&limit=50
        if (path.StartsWith("/api/v1/files/roots/", StringComparison.Ordinal) && path.EndsWith("/entries", StringComparison.Ordinal) && method == "GET")
        {
            _pairing.Authenticate(token, RemoteScopes.FilesRead);
            var mid = path["/api/v1/files/roots/".Length..^"/entries".Length];
            if (string.IsNullOrWhiteSpace(mid) || mid.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid root id.");
            var relPath = head.QueryValue("path");
            var cursor = head.QueryValue("cursor");
            var limit = int.TryParse(head.QueryValue("limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit)
                ? parsedLimit
                : FileAccessService.DefaultPageLimit;
            await SendJsonAsync(stream, 200, _files.GetEntries(mid, relPath, cursor, limit), ct);
            return;
        }

        // 9. HEAD / GET /api/v1/files/pull/{handle}
        if (path.StartsWith("/api/v1/files/pull/", StringComparison.Ordinal) && method is "GET" or "HEAD")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.FilesRead);
            var handle = path["/api/v1/files/pull/".Length..];
            if (string.IsNullOrWhiteSpace(handle) || handle.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid file handle.");
            var file = _files.ResolvePullHandle(handle);
            await SendPullFileAsync(stream, head, file, dev, headOnly: method == "HEAD", ct);
            return;
        }

        // 10. POST /api/v1/inbox/uploads
        if (path == "/api/v1/inbox/uploads" && method == "POST")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.FilesWrite);
            var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<CreateUploadRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            await SendJsonAsync(stream, 201, _files.CreateUpload(req, dev.DeviceId), ct);
            return;
        }

        // 11. PUT /api/v1/inbox/uploads/{upload_id}/parts?offset=&index=
        if (path.StartsWith("/api/v1/inbox/uploads/", StringComparison.Ordinal) && path.EndsWith("/parts", StringComparison.Ordinal) && method == "PUT")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.FilesWrite);
            var uploadId = path["/api/v1/inbox/uploads/".Length..^"/parts".Length];
            if (!long.TryParse(head.QueryValue("offset"), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                || !int.TryParse(head.QueryValue("index"), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "offset and index query parameters are required.");
            if (!long.TryParse(head.Header("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var len) || len < 0)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Valid Content-Length header is required.");
            var resp = await _files.WriteUploadPartAsync(uploadId, dev.DeviceId, index, offset, stream, len, ct);
            await SendJsonAsync(stream, 200, resp, ct);
            return;
        }

        // 12. POST /api/v1/inbox/uploads/{upload_id}/commit
        if (path.StartsWith("/api/v1/inbox/uploads/", StringComparison.Ordinal) && path.EndsWith("/commit", StringComparison.Ordinal) && method == "POST")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.FilesWrite);
            var uploadId = path["/api/v1/inbox/uploads/".Length..^"/commit".Length];
            var resp = await _files.CommitUploadAsync(uploadId, dev.DeviceId, dev.DeviceName, ct);
            _events.Publish("file.transfer", new { direction = "receive", name = resp.SavedName, size = resp.Size, state = "done" });
            await SendJsonAsync(stream, 201, resp, ct);
            return;
        }

        // 13. GET / DELETE /api/v1/inbox/uploads/{upload_id}
        if (path.StartsWith("/api/v1/inbox/uploads/", StringComparison.Ordinal) && method is "GET" or "DELETE")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.FilesWrite);
            var uploadId = path["/api/v1/inbox/uploads/".Length..];
            if (string.IsNullOrWhiteSpace(uploadId) || uploadId.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid upload id.");
            if (method == "GET")
            {
                await SendJsonAsync(stream, 200, _files.GetUploadStatus(uploadId, dev.DeviceId), ct);
                return;
            }
            if (!_files.CancelUpload(uploadId, dev.DeviceId))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Upload not found.");
            await SendEmptyAsync(stream, 204, ct);
            return;
        }

        // 14. POST /api/v1/inbox/text
        if (path == "/api/v1/inbox/text" && method == "POST")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.FilesWrite);
            var body = await ReadFixedBodyAsync(stream, head, MaxTextBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<InboxTextRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            var resp = _files.AcceptInboxText(req, dev.DeviceId, dev.DeviceName);
            await SendJsonAsync(stream, 201, resp, ct);
            return;
        }

        // 15. Agent approvals (scope: agents:approve)
        if (path.StartsWith("/api/v1/approvals", StringComparison.Ordinal))
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.AgentsApprove);
            if (_agents is null || !_agents.IsDesktopOnline)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Agent approvals bridge is not available.");

            // 15a. GET /api/v1/approvals
            if (path == "/api/v1/approvals" && method == "GET")
            {
                await SendJsonAsync(stream, 200, _agents.GetPendingApprovals(), ct);
                return;
            }

            // 15b. POST /api/v1/approvals/{request_id}/respond
            if (path.StartsWith("/api/v1/approvals/", StringComparison.Ordinal)
                && path.EndsWith("/respond", StringComparison.Ordinal)
                && method == "POST")
            {
                var requestId = path["/api/v1/approvals/".Length..^"/respond".Length];
                if (string.IsNullOrWhiteSpace(requestId) || requestId.Contains('/'))
                    throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid approval request id.");
                var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
                if (!RemoteJson.TryDeserializeStrict<ApprovalRespondRequest>(body, out var req, out var err) || req is null)
                    throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
                var resp = _agents.RespondApproval(requestId, req, dev.DeviceId);
                await SendJsonAsync(stream, 200, resp, ct);
                return;
            }

            throw new RemoteApiException(RemoteErrorCodes.NotFound, "Approval endpoint not found.");
        }

        // 16. GET /api/v1/projects (scope: sessions:start or sessions:read)
        if (path == "/api/v1/projects" && method == "GET")
        {
            var dev = _pairing.Authenticate(token);
            if (!dev.Scopes.Contains(RemoteScopes.SessionsStart, StringComparer.Ordinal)
                && !dev.Scopes.Contains(RemoteScopes.SessionsRead, StringComparer.Ordinal))
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Missing required scope: sessions:read or sessions:start");
            if (_sessions is null || !_sessions.IsAvailable)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is not available.");
            await SendJsonAsync(stream, 200, _sessions.GetProjects(), ct);
            return;
        }

        // 17. POST /api/v1/sessions/start (scope: sessions:start)
        if (path == "/api/v1/sessions/start" && method == "POST")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.SessionsStart);
            if (_sessions is null || !_sessions.IsAvailable)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is not available.");
            var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<StartSessionRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            var resp = _sessions.StartSession(req, dev.DeviceId);
            await SendJsonAsync(stream, 202, resp, ct);
            return;
        }

        // 18. GET /api/v1/sessions (scope: sessions:read) — merges Modules/Agents/ and active remote runs with cursor pagination
        if (path == "/api/v1/sessions" && method == "GET")
        {
            _pairing.Authenticate(token, RemoteScopes.SessionsRead);
            var hasSessions = _sessions is not null && _sessions.IsAvailable;
            var hasAgents = _agents is not null && _agents.IsDesktopOnline;
            if (!hasSessions && !hasAgents)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is not available.");

            var status = head.QueryValue("status");
            var provider = head.QueryValue("provider");
            var projectId = head.QueryValue("project_id");
            var cursor = head.QueryValue("cursor");
            var offset = DecodeSessionCursor(cursor);
            var limit = int.TryParse(head.QueryValue("limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit)
                ? Math.Clamp(parsedLimit <= 0 ? 20 : parsedLimit, 1, 50)
                : 20;

            var merged = new List<SessionSummaryDto>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (hasSessions)
            {
                foreach (var s in _sessions!.ListSessions(status, provider, projectId, limit: 50).Sessions)
                {
                    if (seen.Add(s.SessionId))
                        merged.Add(s);
                }
            }
            if (hasAgents)
            {
                foreach (var s in _agents!.GetSessions())
                {
                    if (!seen.Add(s.SessionId)) continue;
                    if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(s.Status, status, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrWhiteSpace(provider) && !string.Equals(provider, "all", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(s.Provider, provider, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(s.ProjectId, projectId, StringComparison.Ordinal))
                        continue;
                    merged.Add(s);
                }
            }

            merged.Sort((a, b) =>
            {
                var ta = DateTimeOffset.TryParse(a.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var da) ? da : DateTimeOffset.MinValue;
                var tb = DateTimeOffset.TryParse(b.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var db) ? db : DateTimeOffset.MinValue;
                return tb.CompareTo(ta);
            });

            var page = offset >= merged.Count
                ? new List<SessionSummaryDto>()
                : merged.Skip(offset).Take(limit).ToList();
            var nextCursor = offset + page.Count < merged.Count ? EncodeSessionCursor(offset + page.Count) : null;
            var coverage = hasAgents && hasSessions
                ? "whitelisted_projects_remote_runs_and_agent_sessions"
                : hasAgents
                    ? "agent_sessions_and_known_transcripts"
                    : "whitelisted_projects_and_remote_runs";

            await SendJsonAsync(stream, 200, new SessionsListResponse(RemoteJson.SchemaVersion, coverage, page, nextCursor), ct);
            return;
        }

        // 18b. GET /api/v1/sessions/{session_id}/transcript (scope: sessions:read)
        if (path.StartsWith("/api/v1/sessions/", StringComparison.Ordinal) && path.EndsWith("/transcript", StringComparison.Ordinal) && method == "GET")
        {
            _pairing.Authenticate(token, RemoteScopes.SessionsRead);
            if (_agents is null || !_agents.IsDesktopOnline)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Agent transcript source is not available.");
            var sessionId = path["/api/v1/sessions/".Length..^"/transcript".Length];
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid session id.");
            var cursor = head.QueryValue("cursor");
            var direction = head.QueryValue("direction") ?? "backward";
            var limit = int.TryParse(head.QueryValue("limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit)
                ? Math.Clamp(parsedLimit <= 0 ? 30 : parsedLimit, 1, 50)
                : 30;
            var page = await _agents.ReadTranscriptAsync(sessionId, cursor, limit, direction, ct);
            await SendJsonAsync(stream, 200, page, ct);
            return;
        }

        // 19. POST /api/v1/sessions/{session_id}/messages (scope: chat:write)
        if (path.StartsWith("/api/v1/sessions/", StringComparison.Ordinal) && path.EndsWith("/messages", StringComparison.Ordinal) && method == "POST")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.ChatWrite);
            if (_sessions is null || !_sessions.IsAvailable)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is not available.");
            var sessionId = path["/api/v1/sessions/".Length..^"/messages".Length];
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid session id.");
            var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<SendMessageRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            var resp = _sessions.SendMessage(sessionId, req, dev.DeviceId);
            await SendJsonAsync(stream, 202, resp, ct);
            return;
        }

        // 20. POST /api/v1/sessions/{session_id}/cancel (scope: chat:write)
        if (path.StartsWith("/api/v1/sessions/", StringComparison.Ordinal) && path.EndsWith("/cancel", StringComparison.Ordinal) && method == "POST")
        {
            var dev = _pairing.Authenticate(token, RemoteScopes.ChatWrite);
            if (_sessions is null || !_sessions.IsAvailable)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is not available.");
            var sessionId = path["/api/v1/sessions/".Length..^"/cancel".Length];
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid session id.");
            var resp = _sessions.CancelSession(sessionId, dev.DeviceId);
            await SendJsonAsync(stream, 200, resp, ct);
            return;
        }

        // 21. GET /api/v1/sessions/{session_id} (scope: sessions:read)
        if (path.StartsWith("/api/v1/sessions/", StringComparison.Ordinal) && method == "GET")
        {
            _pairing.Authenticate(token, RemoteScopes.SessionsRead);
            var hasSessions = _sessions is not null && _sessions.IsAvailable;
            var hasAgents = _agents is not null && _agents.IsDesktopOnline;
            if (!hasSessions && !hasAgents)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is not available.");
            var sessionId = path["/api/v1/sessions/".Length..];
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Contains('/'))
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid session id.");
            if (hasSessions)
            {
                try
                {
                    await SendJsonAsync(stream, 200, _sessions!.GetSession(sessionId), ct);
                    return;
                }
                catch (RemoteApiException ex) when (ex.StatusCode == 404 && hasAgents) { }
            }
            if (hasAgents && _agents!.GetSession(sessionId) is { } agentSession)
            {
                await SendJsonAsync(stream, 200, agentSession, ct);
                return;
            }
            throw new RemoteApiException(RemoteErrorCodes.NotFound, "Session not found.");
        }

        // 22. Phase 5: GET /api/v1/host/commands (scope: sessions:read or files:read)
        if (path == "/api/v1/host/commands" && method == "GET")
        {
            var dev = _pairing.Authenticate(token);
            if (!dev.Scopes.Contains(RemoteScopes.SessionsRead, StringComparer.Ordinal)
                && !dev.Scopes.Contains(RemoteScopes.FilesRead, StringComparer.Ordinal))
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Missing required scope: sessions:read or files:read");
            if (_commands is null)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Host command queue is not available.");
            var limit = int.TryParse(head.QueryValue("limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit)
                ? parsedLimit
                : 50;
            await SendJsonAsync(stream, 200, new HostCommandsResponse(RemoteJson.SchemaVersion, _commands.ListRecent(limit).ToList()), ct);
            return;
        }

        // 23. Phase 5: POST /api/v1/host/wol (scope: sessions:start)
        if (path == "/api/v1/host/wol" && method == "POST")
        {
            _pairing.Authenticate(token, RemoteScopes.SessionsStart);
            if (_wol is null)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Wake-on-LAN service is not available.");
            var body = await ReadFixedBodyAsync(stream, head, MaxJsonBodyBytes, ct);
            if (!RemoteJson.TryDeserializeStrict<WakeOnLanRequest>(body, out var req, out var err) || req is null)
                throw new RemoteApiException(RemoteErrorCodes.BadRequest, err ?? "Invalid request.");
            var resp = await _wol.SendAsync(req, _commands, ct);
            await SendJsonAsync(stream, 200, resp, ct);
            return;
        }

        throw new RemoteApiException(RemoteErrorCodes.NotFound, "Endpoint not found.");
    }

    async Task SendWebAssetAsync(Stream stream, RemoteHttpHead head, bool headOnly, CancellationToken ct)
    {
        var acceptGzip = RemoteWebAssets.AcceptsGzip(head.Header("Accept-Encoding"));
        var result = _webAssets.Resolve(head.Path, acceptGzip);
        if (result.Status == RemoteWebAssetStatus.Forbidden)
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, result.ErrorMessage);
        if (result.Status == RemoteWebAssetStatus.NotFound)
            throw new RemoteApiException(RemoteErrorCodes.NotFound, result.ErrorMessage);

        var extra = new StringBuilder(256);
        extra.Append("Content-Security-Policy: ").Append(RemoteWebAssets.ContentSecurityPolicy).Append("\r\n");
        extra.Append("X-Frame-Options: DENY\r\n");
        if (result.SupportsGzip)
            extra.Append("Vary: Accept-Encoding\r\n");
        if (result.IsGzipped)
            extra.Append("Content-Encoding: gzip\r\n");
        if (result.IsServiceWorker)
            extra.Append("Service-Worker-Allowed: /\r\n");
        if (result.IsDevOverride)
            extra.Append("X-Remote-Web-Source: dev\r\n");

        await stream.WriteAsync(BuildHeader(200, result.ContentType, result.Bytes.Length, extra.ToString()), ct);
        if (!headOnly && result.Bytes.Length > 0)
            await stream.WriteAsync(result.Bytes, ct);
        await stream.FlushAsync(ct);
    }

    async Task SendPullFileAsync(
        Stream stream,
        RemoteHttpHead head,
        ResolvedPullFile file,
        RemoteDeviceRecord dev,
        bool headOnly,
        CancellationToken ct)
    {
        // RFC 9110 If-Match: fail with 412 if client expects a specific ETag that changed.
        var ifMatch = head.Header("If-Match");
        if (!string.IsNullOrWhiteSpace(ifMatch) && !RemoteHttpHelpers.ETagMatches(ifMatch, file.ETag))
            throw new RemoteApiException(RemoteErrorCodes.PreconditionFailed, "File changed on PC (ETag mismatch).");

        var rangeHeader = head.Header("Range");
        var ifRange = head.Header("If-Range");
        var applyRange = true;
        if (!string.IsNullOrWhiteSpace(rangeHeader) && !string.IsNullOrWhiteSpace(ifRange))
        {
            // If-Range mismatch -> ignore Range and return 200 full file so client doesn't stitch corrupt bytes.
            applyRange = RemoteHttpHelpers.ETagMatches(ifRange, file.ETag);
        }

        long start = 0;
        long end = Math.Max(0, file.Size - 1);
        var status = 200;
        string? contentRange = null;

        if (applyRange && !string.IsNullOrWhiteSpace(rangeHeader))
        {
            var kind = RemoteHttpHelpers.ParseRange(rangeHeader, file.Size, out start, out end);
            if (kind == RemoteRangeKind.Unsatisfiable)
            {
                var errBytes = RemoteJson.SerializeUtf8(RemoteErrorCodes.Envelope(RemoteErrorCodes.RangeNotSatisfiable, "Range not satisfiable."));
                var hdr = BuildHeader(416, "application/json; charset=utf-8", errBytes.Length,
                    $"Content-Range: bytes */{file.Size}\r\n");
                await stream.WriteAsync(hdr, ct);
                if (!headOnly) await stream.WriteAsync(errBytes, ct);
                await stream.FlushAsync(ct);
                return;
            }
            if (kind == RemoteRangeKind.Satisfiable)
            {
                status = 206;
                contentRange = $"bytes {start}-{end}/{file.Size}";
            }
        }

        var contentLength = file.Size == 0 ? 0 : end - start + 1;
        var extra = new StringBuilder();
        extra.Append("Accept-Ranges: bytes\r\n");
        extra.Append("ETag: ").Append(file.ETag).Append("\r\n");
        extra.Append("Content-Disposition: ").Append(RemoteHttpHelpers.ContentDisposition(file.Name)).Append("\r\n");
        if (contentRange is not null)
            extra.Append("Content-Range: ").Append(contentRange).Append("\r\n");

        await stream.WriteAsync(BuildHeader(status, file.Mime, contentLength, extra.ToString()), ct);
        if (headOnly || contentLength == 0)
        {
            await stream.FlushAsync(ct);
            return;
        }

        var buf = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long sent = 0;
        try
        {
            await using var fs = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, useAsync: true);
            fs.Position = start;
            var remaining = contentLength;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buf.Length, remaining);
                var read = await fs.ReadAsync(buf.AsMemory(0, toRead), ct);
                if (read <= 0) break;
                await stream.WriteAsync(buf.AsMemory(0, read), ct);
                remaining -= read;
                sent += read;
            }
            await stream.FlushAsync(ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        _files.RecordPullCompleted(file, dev.DeviceId, dev.DeviceName, sent);
    }

    // ---------- Minimal RFC 6455 WebSocket v1 ----------

    async Task HandleWebSocketAsync(Stream stream, RemoteHttpHead head, CancellationToken ct)
    {
        var key = head.Header("Sec-WebSocket-Key");
        if (string.IsNullOrWhiteSpace(key))
        {
            await SendErrorAsync(stream, RemoteErrorCodes.BadRequest, "Missing Sec-WebSocket-Key.", null, null, ct);
            return;
        }

        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WsGuid)));
        var handshake = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\n" +
            $"Upgrade: websocket\r\n" +
            $"Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n" +
            $"X-Remote-Schema: {RemoteJson.SchemaVersion}\r\n\r\n");
        await stream.WriteAsync(handshake, ct);
        await stream.FlushAsync(ct);

        using var wsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var writeLock = new SemaphoreSlim(1, 1);

        // First frame must be auth within 5 seconds (close code 4001 otherwise).
        string? firstText = null;
        using (var authTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(wsCts.Token, authTimeout.Token))
        {
            try
            {
                while (firstText is null)
                {
                    var frame = await ReadWsFrameAsync(stream, linked.Token);
                    if (frame is null) return;
                    if (frame.Opcode == 0x09)
                    {
                        await WriteWsControlFrameAsync(stream, writeLock, 0x8A, frame.Payload, linked.Token);
                        continue;
                    }
                    if (frame.Opcode == 0x0A) continue;
                    if (frame.Opcode != 0x01) return;
                    firstText = Encoding.UTF8.GetString(frame.Payload);
                }
            }
            catch (OperationCanceledException)
            {
                await WriteWsCloseAsync(stream, writeLock, 4001, "auth_timeout", CancellationToken.None);
                return;
            }
        }

        RemoteDeviceRecord dev;
        string? reqId = null;
        long? lastSeq = null;
        var subscriptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasSubscriptionsField = false;
        try
        {
            using var doc = JsonDocument.Parse(firstText);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tProp) || tProp.GetString() != "auth")
            {
                await WriteWsCloseAsync(stream, writeLock, 4001, "auth_required", CancellationToken.None);
                return;
            }
            if (root.TryGetProperty("id", out var idProp)) reqId = idProp.GetString();
            if (!root.TryGetProperty("payload", out var payload)
                || !payload.TryGetProperty("access_token", out var tokProp))
            {
                await WriteWsCloseAsync(stream, writeLock, 4001, "invalid_auth", CancellationToken.None);
                return;
            }
            if (payload.TryGetProperty("last_seq", out var seqProp) && seqProp.TryGetInt64(out var parsedSeq))
                lastSeq = parsedSeq;
            if (payload.TryGetProperty("subscriptions", out var subProp) && subProp.ValueKind == JsonValueKind.Array)
            {
                hasSubscriptionsField = true;
                foreach (var item in subProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                        subscriptions.Add(s);
                }
            }
            dev = _pairing.Authenticate(tokProp.GetString());
        }
        catch (RemoteApiException)
        {
            await WriteWsTextFrameAsync(stream, writeLock, RemoteJson.Serialize(new
            {
                v = RemoteJson.SchemaVersion,
                type = "auth.error",
                id = reqId,
                payload = new { code = RemoteErrorCodes.Unauthorized, message = "Authentication failed." },
            }), CancellationToken.None);
            await WriteWsCloseAsync(stream, writeLock, 4001, "unauthorized", CancellationToken.None);
            return;
        }
        catch (JsonException)
        {
            await WriteWsCloseAsync(stream, writeLock, 4001, "bad_json", CancellationToken.None);
            return;
        }

        var connId = "ws_" + TokenService.GenerateOpaqueToken(6);
        var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(RemoteEventHub.MaxClientQueueFrames)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

        if (!hasSubscriptionsField)
        {
            subscriptions.Add("approvals");
            subscriptions.Add("sessions");
            subscriptions.Add("chat");
            subscriptions.Add("files");
        }
        var deviceScopes = new HashSet<string>(dev.Scopes, StringComparer.Ordinal);
        var clientHandle = new RemoteEventHub.WsClientHandle(
            connId,
            dev.DeviceId,
            deviceScopes,
            subscriptions,
            msg => queue.Writer.TryWrite(msg),
            _ => { try { wsCts.Cancel(); } catch { } });
        _events.Register(clientHandle);
        Timer? keepaliveTimer = null;

        try
        {
            List<SequencedRemoteEvent> replay = [];
            var resumed = lastSeq is null || _events.TryGetEventsSince(lastSeq.Value, out replay);

            await WriteWsTextFrameAsync(stream, writeLock, RemoteJson.Serialize(new
            {
                v = RemoteJson.SchemaVersion,
                type = "auth.ok",
                id = reqId,
                ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                payload = new
                {
                    device_id = dev.DeviceId,
                    current_seq = _events.CurrentSeq,
                    resumed,
                    desktop_online = _isDesktopOnline(),
                },
            }), wsCts.Token);

            if (!resumed)
            {
                await WriteWsTextFrameAsync(stream, writeLock, RemoteJson.Serialize(new
                {
                    v = RemoteJson.SchemaVersion,
                    type = "sync.required",
                    seq = _events.CurrentSeq,
                    ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                    payload = new { reason = "buffer_overflow", current_seq = _events.CurrentSeq },
                }), wsCts.Token);
            }
            else
            {
                foreach (var ev in replay)
                {
                    if (clientHandle.Accepts(ev))
                        queue.Writer.TryWrite(ev.Json);
                }
            }

            var writerTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var msg in queue.Reader.ReadAllAsync(wsCts.Token))
                        await WriteWsTextFrameAsync(stream, writeLock, msg, wsCts.Token);
                }
                catch { }
            }, wsCts.Token);

            // Per-connection RFC 6455 Ping keepalive (zero timers when no WS client is connected)
            // so iOS Safari / Tailscale NAT proxies do not silently drop backgrounded sockets.
            keepaliveTimer = new Timer(_ =>
            {
                if (wsCts.IsCancellationRequested) return;
                _ = Task.Run(async () =>
                {
                    try { await WriteWsControlFrameAsync(stream, writeLock, 0x89, [], wsCts.Token); }
                    catch { try { wsCts.Cancel(); } catch { } }
                });
            }, null, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25));

            while (!wsCts.IsCancellationRequested)
            {
                var frame = await ReadWsFrameAsync(stream, wsCts.Token);
                if (frame is null) break;
                if (frame.Opcode == 0x09)
                {
                    // RFC 6455 §5.5.3: reply with Pong (0x0A) echoing the Ping application data.
                    await WriteWsControlFrameAsync(stream, writeLock, 0x8A, frame.Payload, wsCts.Token);
                    continue;
                }
                if (frame.Opcode == 0x0A) continue; // Pong received
                if (frame.Opcode != 0x01) break;

                var text = Encoding.UTF8.GetString(frame.Payload);
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    var type = doc.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() : null;
                    if (type == "ping")
                    {
                        var clientTs = doc.RootElement.TryGetProperty("payload", out var pl) && pl.TryGetProperty("client_ts", out var ctProp)
                            ? ctProp.GetString()
                            : null;
                        queue.Writer.TryWrite(RemoteJson.Serialize(new
                        {
                            v = RemoteJson.SchemaVersion,
                            type = "pong",
                            ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                            payload = new { client_ts = clientTs, server_ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O") },
                        }));
                    }
                    else if (type is "chat.subscribe" or "chat.unsubscribe")
                    {
                        var sid = doc.RootElement.TryGetProperty("payload", out var pl) && pl.TryGetProperty("session_id", out var sidProp)
                            ? sidProp.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(sid))
                        {
                            if (type == "chat.subscribe") clientHandle.SubscribeChat(sid);
                            else clientHandle.UnsubscribeChat(sid);
                            queue.Writer.TryWrite(RemoteJson.Serialize(new
                            {
                                v = RemoteJson.SchemaVersion,
                                type = type == "chat.subscribe" ? "chat.subscribed" : "chat.unsubscribed",
                                ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                                payload = new { session_id = sid },
                            }));
                        }
                    }
                }
                catch (JsonException) { }
            }

            keepaliveTimer.Dispose();
            keepaliveTimer = null;
            queue.Writer.TryComplete();
            await writerTask;
            await WriteWsCloseAsync(stream, writeLock, 1000, "closed", CancellationToken.None);
        }
        finally
        {
            keepaliveTimer?.Dispose();
            _events.Unregister(connId);
            queue.Writer.TryComplete();
        }
    }

    static bool IsWebSocketUpgrade(RemoteHttpHead head) =>
        string.Equals(head.Header("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase)
        && (head.Header("Connection")?.Contains("upgrade", StringComparison.OrdinalIgnoreCase) ?? false);

    sealed record WsFrame(int Opcode, byte[] Payload);

    static async Task<WsFrame?> ReadWsFrameAsync(Stream stream, CancellationToken ct)
    {
        var hdr = new byte[2];
        if (!await ReadExactAsync(stream, hdr, ct)) return null;
        var opcode = hdr[0] & 0x0F;
        var masked = (hdr[1] & 0x80) != 0;
        long len = hdr[1] & 0x7F;
        if (opcode == 0x08) return null; // Close
        if (!masked) return null; // RFC 6455: client-to-server frames MUST be masked

        if (len == 126)
        {
            var ext = new byte[2];
            if (!await ReadExactAsync(stream, ext, ct)) return null;
            len = (ext[0] << 8) | ext[1];
        }
        else if (len == 127)
        {
            var ext = new byte[8];
            if (!await ReadExactAsync(stream, ext, ct)) return null;
            len = 0;
            for (var i = 0; i < 8; i++) len = (len << 8) | ext[i];
        }

        if (len < 0 || len > MaxWsFrameBytes) return null;
        if ((opcode == 0x09 || opcode == 0x0A) && len > 125) return null; // RFC 6455 §5.5: control frames <= 125 bytes
        var mask = new byte[4];
        if (!await ReadExactAsync(stream, mask, ct)) return null;
        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, ct)) return null;
        for (var i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

        return new WsFrame(opcode, payload);
    }

    static async Task WriteWsTextFrameAsync(Stream stream, SemaphoreSlim writeLock, string text, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var hdr = BuildWsHeader(0x81, payload.Length);
        await writeLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(hdr, ct);
            if (payload.Length > 0) await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            writeLock.Release();
        }
    }

    static async Task WriteWsControlFrameAsync(Stream stream, SemaphoreSlim writeLock, byte firstByte, byte[] payload, CancellationToken ct)
    {
        var len = Math.Min(payload.Length, 125);
        var hdr = BuildWsHeader(firstByte, len);
        await writeLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(hdr, ct);
            if (len > 0) await stream.WriteAsync(payload.AsMemory(0, len), ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            writeLock.Release();
        }
    }

    static async Task WriteWsCloseAsync(Stream stream, SemaphoreSlim writeLock, int code, string reason, CancellationToken ct)
    {
        var entered = false;
        try
        {
            entered = await writeLock.WaitAsync(TimeSpan.FromSeconds(1), ct);
            if (!entered) return;
            var reasonBytes = Encoding.UTF8.GetBytes(reason);
            var payload = new byte[2 + reasonBytes.Length];
            payload[0] = (byte)((code >> 8) & 0xFF);
            payload[1] = (byte)(code & 0xFF);
            Buffer.BlockCopy(reasonBytes, 0, payload, 2, reasonBytes.Length);
            var hdr = BuildWsHeader(0x88, payload.Length);
            await stream.WriteAsync(hdr, ct);
            await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        catch { }
        finally
        {
            if (entered) writeLock.Release();
        }
    }

    static int DecodeSessionCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return 0;
        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            var text = Encoding.UTF8.GetString(bytes);
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var val) && val >= 0)
                return val;
        }
        catch { }
        throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid pagination cursor.");
    }

    static string EncodeSessionCursor(int offset) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(offset.ToString(CultureInfo.InvariantCulture)));

    static byte[] BuildWsHeader(byte firstByte, int length)
    {
        if (length <= 125) return [firstByte, (byte)length];
        if (length <= 65535) return [firstByte, 126, (byte)(length >> 8), (byte)(length & 0xFF)];
        var hdr = new byte[10];
        hdr[0] = firstByte;
        hdr[1] = 127;
        for (var i = 0; i < 8; i++) hdr[9 - i] = (byte)((length >> (i * 8)) & 0xFF);
        return hdr;
    }

    static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    // ---------- HTTP wire helpers ----------

    static async Task<(RemoteHttpHead? Head, byte[] Leftover)> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[MaxHeaderBytes];
        var filled = 0;
        while (filled < buf.Length)
        {
            var read = await stream.ReadAsync(buf.AsMemory(filled, buf.Length - filled), ct);
            if (read <= 0) return (null, []);
            filled += read;
            var span = buf.AsSpan(0, filled);
            var end = span.IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                var head = RemoteHttpHelpers.ParseHead(span[..end]);
                var tailStart = end + 4;
                var tail = tailStart < filled ? buf[tailStart..filled] : [];
                return (head, tail);
            }
        }
        return (null, []);
    }

    static async Task<byte[]> ReadFixedBodyAsync(Stream stream, RemoteHttpHead head, int maxBytes, CancellationToken ct)
    {
        var lenHeader = head.Header("Content-Length");
        if (string.IsNullOrWhiteSpace(lenHeader))
            return [];
        if (!long.TryParse(lenHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var len) || len < 0)
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Invalid Content-Length header.");
        if (len > maxBytes)
            throw new RemoteApiException(RemoteErrorCodes.PayloadTooLarge, $"Payload exceeds {maxBytes} bytes.");
        var result = new byte[len];
        var offset = 0;
        while (offset < result.Length)
        {
            var read = await stream.ReadAsync(result.AsMemory(offset, result.Length - offset), ct);
            if (read <= 0) throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Unexpected end of request body.");
            offset += read;
        }
        return result;
    }

    static byte[] BuildHeader(int status, string contentType, long contentLength, string? extraHeaders = null)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(RemoteHttpHelpers.Reason(status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(contentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Remote-Schema: ").Append(RemoteJson.SchemaVersion).Append("\r\n");
        if (!string.IsNullOrEmpty(extraHeaders)) sb.Append(extraHeaders);
        sb.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    static async Task SendJsonAsync<T>(Stream stream, int status, T value, CancellationToken ct)
    {
        var bytes = RemoteJson.SerializeUtf8(value);
        await stream.WriteAsync(BuildHeader(status, "application/json; charset=utf-8", bytes.Length), ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    static async Task SendEmptyAsync(Stream stream, int status, CancellationToken ct)
    {
        await stream.WriteAsync(BuildHeader(status, "text/plain", 0), ct);
        await stream.FlushAsync(ct);
    }

    static async Task SendErrorAsync(
        Stream stream,
        string code,
        string message,
        int? retryAfterSeconds,
        Dictionary<string, object?>? details,
        CancellationToken ct)
    {
        var status = RemoteErrorCodes.StatusOf(code);
        var bytes = RemoteJson.SerializeUtf8(RemoteErrorCodes.Envelope(code, message, retryAfterSeconds, details));
        var extra = retryAfterSeconds is { } ra ? $"Retry-After: {ra}\r\n" : null;
        await stream.WriteAsync(BuildHeader(status, "application/json; charset=utf-8", bytes.Length, extra), ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
}

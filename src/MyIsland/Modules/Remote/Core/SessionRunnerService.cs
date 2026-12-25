using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MyIsland.Modules.Remote.Core;

/// <summary>
/// Manages whitelisted remote agent sessions (`claude` / `codex`): strict project whitelist checks,
/// safe ArgumentList launches via Job Objects, idempotency, bounded output ring/buffers,
/// 50 ms chat.delta coalescing, secret redaction, cancel/grace-period kill, and run timeouts.
/// Zero WPF dependency.
/// </summary>
public sealed partial class SessionRunnerService : IRemoteSessionRunner, IDisposable
{
    public const int DefaultMaxConcurrentRuns = 2;
    public const int MaxTrackedSessions = 64;
    public const int MaxPromptBytes = 32 * 1024;
    public const int MaxLineBytes = 16 * 1024;
    public const int MaxOutputBufferBytes = 256 * 1024;
    public const int MaxIdempotencyEntries = 256;
    public static readonly TimeSpan DefaultRunTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultCancelGracePeriod = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultDeltaCoalesceWindow = TimeSpan.FromMilliseconds(50);
    public static readonly TimeSpan IdempotencyTtl = TimeSpan.FromMinutes(5);

    public static readonly IReadOnlySet<string> AllowedProviders = new HashSet<string>(StringComparer.Ordinal)
    {
        "claude",
        "codex",
    };

    public static readonly IReadOnlySet<string> AllowedPermissionModes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ask",
        "plan",
    };

    [GeneratedRegex(@"^[a-zA-Z0-9._:/-]{1,64}$")]
    private static partial Regex SafeModelRegex();

    [GeneratedRegex(@"(sk-[a-zA-Z0-9_\-]{12,}|ghp_[a-zA-Z0-9]{16,}|github_pat_[a-zA-Z0-9_]{20,}|AKIA[0-9A-Z]{16})")]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[a-zA-Z0-9\-._~+/]+=*")]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"(?i)(Cookie:\s*)[^\r\n]+")]
    private static partial Regex CookieRegex();

    [GeneratedRegex(@"(?i)(Authorization:\s*)[^\r\n]+")]
    private static partial Regex AuthHeaderRegex();

    readonly IRemoteProjectCatalog _projects;
    readonly IRemoteSessionProcessFactory _processFactory;
    readonly RemoteEventHub _events;
    readonly RemoteHostCommandQueue? _commandQueue;
    readonly int _maxConcurrentRuns;
    readonly TimeSpan _runTimeout;
    readonly TimeSpan _cancelGracePeriod;
    readonly TimeSpan _deltaCoalesceWindow;
    readonly Func<DateTimeOffset> _now;

    readonly object _gate = new();
    readonly Dictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);
    readonly Dictionary<string, IdempotencyEntry> _startIdempotency = new(StringComparer.Ordinal);
    int _activeRuns;
    bool _disposed;

    public bool IsAvailable => !_disposed;
    public int ActiveRunCount { get { lock (_gate) return _activeRuns; } }
    public event Action<int>? ActiveRunsChanged;
    public event Action<string>? LogWarning;

    sealed record IdempotencyEntry(string SessionId, string RunId, string Status, DateTimeOffset ExpiresAt);

    sealed class SessionRecord
    {
        public required string SessionId { get; init; }
        public required string Provider { get; init; }
        public required string ProjectId { get; init; }
        public required string ProjectAlias { get; init; }
        public required string WorkingDirectory { get; init; }
        public required string PermissionMode { get; init; }
        public string? Model { get; init; }
        public required string Title { get; set; }
        public required string Status { get; set; }
        public string? LastError { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
        public int RunSequence { get; set; }
        public ActiveRun? CurrentRun { get; set; }
        public readonly Dictionary<string, (string RunId, DateTimeOffset ExpiresAt)> MessageIdempotency = new(StringComparer.Ordinal);
        public readonly BoundedTextBuffer OutputBuffer = new(MaxOutputBufferBytes);
    }

    sealed class ActiveRun
    {
        public required string RunId { get; init; }
        public required string MessageId { get; init; }
        public required IRemoteSessionProcess Process { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public readonly object BufferGate = new();
        public readonly StringBuilder PendingDelta = new();
        public Timer? FlushTimer;
        public Timer? TimeoutTimer;
        public int ChunkIndex;
        public int CancelState; // 0 = running, 1 = user_cancelled, 2 = timed_out
        public int Finished;
        public bool Truncated;
        public long TotalOutputBytes;
    }

    /// <summary>Bounded UTF-8 text buffer that evicts oldest text when exceeding capacity.</summary>
    public sealed class BoundedTextBuffer
    {
        readonly int _maxBytes;
        readonly object _gate = new();
        readonly StringBuilder _sb = new();
        int _byteCount;

        public bool Truncated { get; private set; }
        public int ByteCount { get { lock (_gate) return _byteCount; } }

        public BoundedTextBuffer(int maxBytes)
        {
            _maxBytes = Math.Max(256, maxBytes);
        }

        public void Append(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var chunkBytes = Encoding.UTF8.GetByteCount(text);
            lock (_gate)
            {
                if (chunkBytes >= _maxBytes)
                {
                    _sb.Clear();
                    var tail = TruncateUtf8Tail(text, _maxBytes);
                    _sb.Append(tail);
                    _byteCount = Encoding.UTF8.GetByteCount(tail);
                    Truncated = true;
                    return;
                }

                _sb.Append(text);
                _byteCount += chunkBytes;
                while (_byteCount > _maxBytes && _sb.Length > 0)
                {
                    var dropChars = Math.Min(_sb.Length, Math.Max(1, _sb.Length / 4));
                    var removed = _sb.ToString(0, dropChars);
                    _sb.Remove(0, dropChars);
                    _byteCount -= Encoding.UTF8.GetByteCount(removed);
                    Truncated = true;
                }
            }
        }

        public string Snapshot()
        {
            lock (_gate) return _sb.ToString();
        }

        static string TruncateUtf8Tail(string text, int maxBytes)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length <= maxBytes) return text;
            var start = bytes.Length - maxBytes;
            // Skip UTF-8 continuation bytes so we never split a multibyte sequence.
            while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
            return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        }
    }

    public SessionRunnerService(
        IRemoteProjectCatalog projects,
        RemoteEventHub events,
        IRemoteSessionProcessFactory? processFactory = null,
        RemoteHostCommandQueue? commandQueue = null,
        int maxConcurrentRuns = DefaultMaxConcurrentRuns,
        TimeSpan? runTimeout = null,
        TimeSpan? cancelGracePeriod = null,
        TimeSpan? deltaCoalesceWindow = null,
        Func<DateTimeOffset>? now = null)
    {
        _projects = projects;
        _events = events;
        _processFactory = processFactory ?? new CliAgentProcessFactory();
        _commandQueue = commandQueue;
        _maxConcurrentRuns = Math.Clamp(maxConcurrentRuns, 1, 8);
        _runTimeout = runTimeout is { } rt && rt > TimeSpan.Zero ? rt : DefaultRunTimeout;
        _cancelGracePeriod = cancelGracePeriod is { } cg && cg > TimeSpan.Zero ? cg : DefaultCancelGracePeriod;
        _deltaCoalesceWindow = deltaCoalesceWindow is { } cw && cw >= TimeSpan.Zero ? cw : DefaultDeltaCoalesceWindow;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string ComputeProjectId(string canonicalPath)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath.ToUpperInvariant()), hash);
        return "prj_" + Convert.ToHexStringLower(hash[..6]);
    }

    public ProjectsResponse GetProjects()
    {
        var list = new List<ProjectDto>();
        foreach (var p in GetValidProjectEntries())
        {
            var providers = p.AllowedProviders
                .Where(AllowedProviders.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            int active;
            lock (_gate)
                active = _sessions.Values.Count(s => string.Equals(s.ProjectId, p.ProjectId, StringComparison.Ordinal) && s.CurrentRun is not null);
            list.Add(new ProjectDto(p.ProjectId, p.Alias, providers, active));
        }
        return new ProjectsResponse(RemoteJson.SchemaVersion, list);
    }

    public SessionsListResponse ListSessions(string? status = null, string? provider = null, string? projectId = null, int limit = 20)
    {
        var cap = Math.Clamp(limit <= 0 ? 20 : limit, 1, 50);
        List<SessionSummaryDto> items;
        lock (_gate)
        {
            items = _sessions.Values
                .Where(s => string.IsNullOrWhiteSpace(status) || status == "all" || string.Equals(s.Status, status, StringComparison.OrdinalIgnoreCase))
                .Where(s => string.IsNullOrWhiteSpace(provider) || provider == "all" || string.Equals(s.Provider, provider, StringComparison.OrdinalIgnoreCase))
                .Where(s => string.IsNullOrWhiteSpace(projectId) || string.Equals(s.ProjectId, projectId, StringComparison.Ordinal))
                .OrderByDescending(s => s.UpdatedAt)
                .Take(cap)
                .Select(ToSummary)
                .ToList();
        }
        return new SessionsListResponse(RemoteJson.SchemaVersion, "whitelisted_projects_and_remote_runs", items, NextCursor: null);
    }

    public SessionSummaryDto GetSession(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var rec))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Session not found.");
            return ToSummary(rec);
        }
    }

    /// <summary>Gets the bounded buffered output snapshot for diagnostics and tests.</summary>
    public (string Output, bool Truncated) GetSessionOutputSnapshot(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var rec))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Session not found.");
            return (rec.OutputBuffer.Snapshot(), rec.OutputBuffer.Truncated);
        }
    }

    public StartSessionResponse StartSession(StartSessionRequest req, string deviceId)
    {
        ThrowIfDisposed();

        // 1. Validate client_request_id idempotency before launching anything.
        var reqKey = string.IsNullOrWhiteSpace(req.ClientRequestId) ? null : $"{deviceId}:{req.ClientRequestId.Trim()}";
        if (reqKey is not null)
        {
            var now = _now();
            lock (_gate)
            {
                SweepIdempotencyLocked(now);
                if (_startIdempotency.TryGetValue(reqKey, out var cached))
                    return new StartSessionResponse(RemoteJson.SchemaVersion, cached.SessionId, cached.RunId, cached.Status);
            }
        }

        // 2. Reject raw OS paths or traversal masquerading as project_id.
        if (string.IsNullOrWhiteSpace(req.ProjectId))
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "project_id is required.");
        if (LooksLikeRawPath(req.ProjectId))
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Arbitrary filesystem paths are forbidden. Select a whitelisted project_id.");

        var project = GetValidProjectEntries()
            .FirstOrDefault(p => string.Equals(p.ProjectId, req.ProjectId.Trim(), StringComparison.Ordinal))
            ?? throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Project is not in the configured whitelist.");

        // 3. Validate provider strictly (only claude / codex; never cmd/powershell/bash/sh).
        var provider = (req.Provider ?? "").Trim().ToLowerInvariant();
        if (!AllowedProviders.Contains(provider))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, $"Provider '{provider}' is not allowed. Use 'claude' or 'codex'.");
        if (!project.AllowedProviders.Contains(provider, StringComparer.OrdinalIgnoreCase))
            throw new RemoteApiException(RemoteErrorCodes.Forbidden, $"Provider '{provider}' is not enabled for this project.");

        // 4. Validate permission_mode strictly (never bypassPermissions / yolo / full-auto).
        var permMode = string.IsNullOrWhiteSpace(req.PermissionMode) ? "ask" : req.PermissionMode.Trim().ToLowerInvariant();
        if (!AllowedPermissionModes.Contains(permMode))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, $"Permission mode '{permMode}' is forbidden. Only 'ask' and 'plan' are allowed.");

        // 5. Validate model & prompt.
        var model = ValidateModel(req.Model);
        var prompt = ValidatePrompt(req.Prompt);

        if (!_processFactory.IsProviderAvailable(provider))
            throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, $"Agent provider '{provider}' is not available on this machine.");

        var createdAt = _now();
        var sessionId = "ses_remote_" + TokenService.GenerateOpaqueToken(6);
        var runId = "run_001";
        var title = MakeTitle(prompt);

        SessionRecord record;
        lock (_gate)
        {
            if (_activeRuns >= _maxConcurrentRuns)
                throw new RemoteApiException(RemoteErrorCodes.Conflict, $"Maximum concurrent remote sessions ({_maxConcurrentRuns}) reached.");

            EvictOldSessionsLocked();
            record = new SessionRecord
            {
                SessionId = sessionId,
                Provider = provider,
                ProjectId = project.ProjectId,
                ProjectAlias = project.Alias,
                WorkingDirectory = project.Path,
                PermissionMode = permMode,
                Model = model,
                Title = title,
                Status = "starting",
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
                RunSequence = 1,
            };
            _sessions[sessionId] = record;
            _activeRuns++;
            if (reqKey is not null)
                _startIdempotency[reqKey] = new IdempotencyEntry(sessionId, runId, "starting", createdAt + IdempotencyTtl);
        }

        RaiseActiveRunsChanged();
        var cmd = _commandQueue?.Enqueue(RemoteHostCommandKinds.SessionStart, sessionId: sessionId);

        var spec = new RemoteSessionLaunchSpec(sessionId, runId, provider, project.Path, prompt, model, permMode, IsResume: false);
        try
        {
            LaunchRun(record, runId, spec, cmd?.CommandId);
        }
        catch
        {
            lock (_gate)
            {
                _sessions.Remove(sessionId);
                if (reqKey is not null) _startIdempotency.Remove(reqKey);
                _activeRuns = Math.Max(0, _activeRuns - 1);
            }
            if (cmd is not null) _commandQueue?.MarkFailed(cmd.CommandId, "Failed to launch process.");
            RaiseActiveRunsChanged();
            throw;
        }

        return new StartSessionResponse(RemoteJson.SchemaVersion, sessionId, runId, "starting");
    }

    public SendMessageResponse SendMessage(string sessionId, SendMessageRequest req, string deviceId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "session_id is required.");

        var text = ValidatePrompt(req.Text);
        var msgKey = string.IsNullOrWhiteSpace(req.ClientMessageId) ? null : $"{deviceId}:{req.ClientMessageId.Trim()}";

        SessionRecord record;
        string runId;
        ActiveRun? liveRun;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out record!))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Session not found.");

            var now = _now();
            SweepMessageIdempotencyLocked(record, now);
            if (msgKey is not null && record.MessageIdempotency.TryGetValue(msgKey, out var cached))
                return new SendMessageResponse(cached.RunId, "queued");

            // Re-verify project is still whitelisted before sending follow-up or resuming.
            var stillAllowed = GetValidProjectEntries()
                .Any(p => string.Equals(p.ProjectId, record.ProjectId, StringComparison.Ordinal));
            if (!stillAllowed)
                throw new RemoteApiException(RemoteErrorCodes.Forbidden, "Project is no longer in the whitelist.");

            liveRun = record.CurrentRun;
            if (liveRun is not null)
            {
                // Live interactive session: write line to stdin directly.
                runId = liveRun.RunId;
                if (msgKey is not null)
                    record.MessageIdempotency[msgKey] = (runId, now + IdempotencyTtl);
                record.UpdatedAt = now;
            }
            else
            {
                // Completed/idle session: start a resume run if concurrency slot permits.
                if (_activeRuns >= _maxConcurrentRuns)
                    throw new RemoteApiException(RemoteErrorCodes.Conflict, $"Maximum concurrent remote sessions ({_maxConcurrentRuns}) reached.");
                if (!_processFactory.IsProviderAvailable(record.Provider))
                    throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, $"Agent provider '{record.Provider}' is not available on this machine.");

                record.RunSequence++;
                runId = $"run_{record.RunSequence:D3}";
                record.Status = "starting";
                record.LastError = null;
                record.UpdatedAt = now;
                if (msgKey is not null)
                    record.MessageIdempotency[msgKey] = (runId, now + IdempotencyTtl);
                _activeRuns++;
            }
        }

        if (liveRun is not null)
        {
            try
            {
                liveRun.Process.SendLineAsync(text, liveRun.Cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                var safeMsg = RedactSecrets(ex.Message);
                LogWarning?.Invoke($"Remote session '{sessionId}' stdin write failed: {safeMsg}");
                lock (_gate)
                {
                    if (msgKey is not null) record.MessageIdempotency.Remove(msgKey);
                    record.LastError = $"Failed to send message: {safeMsg}";
                    record.UpdatedAt = _now();
                }
                _events.PublishSessionEvent(
                    "chat.error",
                    new { session_id = record.SessionId, run_id = runId, code = "stdin_write_failed", message = $"Failed to send message: {safeMsg}" },
                    record.SessionId);
                throw new RemoteApiException(RemoteErrorCodes.Conflict, "Failed to deliver message to running session.");
            }
            return new SendMessageResponse(runId, "queued");
        }

        RaiseActiveRunsChanged();
        var cmd = _commandQueue?.Enqueue(RemoteHostCommandKinds.SessionMessage, sessionId: sessionId);
        var spec = new RemoteSessionLaunchSpec(
            record.SessionId,
            runId,
            record.Provider,
            record.WorkingDirectory,
            text,
            record.Model,
            record.PermissionMode,
            IsResume: true);
        try
        {
            LaunchRun(record, runId, spec, cmd?.CommandId);
        }
        catch
        {
            lock (_gate)
            {
                record.Status = "error";
                record.LastError = "Failed to resume session.";
                if (msgKey is not null) record.MessageIdempotency.Remove(msgKey);
                _activeRuns = Math.Max(0, _activeRuns - 1);
            }
            if (cmd is not null) _commandQueue?.MarkFailed(cmd.CommandId, "Failed to resume process.");
            RaiseActiveRunsChanged();
            throw;
        }

        return new SendMessageResponse(runId, "queued");
    }

    public CancelSessionResponse CancelSession(string sessionId, string deviceId)
    {
        ActiveRun? run;
        SessionRecord record;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out record!))
                throw new RemoteApiException(RemoteErrorCodes.NotFound, "Session not found.");

            run = record.CurrentRun;
            if (run is null)
                return new CancelSessionResponse(sessionId, record.Status);

            Interlocked.CompareExchange(ref run.CancelState, 1, 0);
            record.Status = "cancelling";
            record.UpdatedAt = _now();
        }

        var cmd = _commandQueue?.Enqueue(RemoteHostCommandKinds.SessionCancel, sessionId: sessionId);
        PublishStatus(record);
        try { run.Cts.Cancel(); } catch { }
        run.Process.RequestCancel(_cancelGracePeriod);
        if (cmd is not null) _commandQueue?.MarkCompleted(cmd.CommandId);

        return new CancelSessionResponse(sessionId, "cancelling");
    }

    public void Dispose()
    {
        List<ActiveRun> running;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            running = _sessions.Values
                .Where(s => s.CurrentRun is not null)
                .Select(s => s.CurrentRun!)
                .ToList();
        }

        foreach (var run in running)
        {
            Interlocked.CompareExchange(ref run.CancelState, 1, 0);
            try { run.FlushTimer?.Dispose(); } catch { }
            try { run.TimeoutTimer?.Dispose(); } catch { }
            try { run.Cts.Cancel(); } catch { }
            try { run.Process.Dispose(); } catch { }
            run.Cts.Dispose();
        }
    }

    void LaunchRun(SessionRecord record, string runId, RemoteSessionLaunchSpec spec, string? commandId)
    {
        var proc = _processFactory.Start(spec);
        var cts = new CancellationTokenSource();
        var run = new ActiveRun
        {
            RunId = runId,
            MessageId = "msg_" + TokenService.GenerateOpaqueToken(6),
            Process = proc,
            Cts = cts,
        };

        lock (_gate)
        {
            record.CurrentRun = run;
            record.Status = "working";
            record.UpdatedAt = _now();
        }

        proc.OutputReceived += line => HandleProcessLine(record, run, line, isError: false);
        proc.ErrorReceived += line => HandleProcessLine(record, run, line, isError: true);

        run.TimeoutTimer = new Timer(_ => OnRunTimeout(record, run), null, _runTimeout, Timeout.InfiniteTimeSpan);
        PublishStatus(record);

        _ = Task.Run(async () =>
        {
            var exitCode = -1;
            string? launchErr = null;
            try
            {
                await proc.WaitForExitAsync(run.Cts.Token);
                exitCode = proc.ExitCode;
            }
            catch (OperationCanceledException)
            {
                // Ensure the process exits or is terminated after cancel grace period.
                var waitEnd = DateTime.UtcNow + _cancelGracePeriod + TimeSpan.FromMilliseconds(500);
                while (!proc.HasExited && DateTime.UtcNow < waitEnd)
                    await Task.Delay(25);
                exitCode = proc.HasExited ? proc.ExitCode : -1;
            }
            catch (Exception ex)
            {
                launchErr = RedactSecrets(ex.Message);
            }
            finally
            {
                CompleteRun(record, run, exitCode, launchErr, commandId);
            }
        });
    }

    void OnRunTimeout(SessionRecord record, ActiveRun run)
    {
        if (Volatile.Read(ref run.Finished) != 0) return;
        if (Interlocked.CompareExchange(ref run.CancelState, 2, 0) != 0) return;

        lock (_gate)
        {
            record.Status = "cancelling";
            record.LastError = "Run timed out.";
            record.UpdatedAt = _now();
        }

        _events.PublishSessionEvent(
            "chat.error",
            new { session_id = record.SessionId, run_id = run.RunId, code = "timeout", message = $"Session run exceeded timeout ({(int)_runTimeout.TotalSeconds}s)." },
            record.SessionId);
        PublishStatus(record);
        try { run.Cts.Cancel(); } catch { }
        run.Process.RequestCancel(_cancelGracePeriod);
    }

    void HandleProcessLine(SessionRecord record, ActiveRun run, string rawLine, bool isError)
    {
        if (Volatile.Read(ref run.Finished) != 0) return;
        var clean = RedactSecrets(rawLine);
        var truncatedLine = false;
        var bytes = Encoding.UTF8.GetByteCount(clean);
        if (bytes > MaxLineBytes)
        {
            clean = TruncateUtf8(clean, MaxLineBytes);
            truncatedLine = true;
            bytes = MaxLineBytes;
        }

        var lineWithNewline = clean + "\n";
        record.OutputBuffer.Append(lineWithNewline);

        lock (run.BufferGate)
        {
            run.TotalOutputBytes += bytes;
            if (truncatedLine || run.TotalOutputBytes > MaxOutputBufferBytes)
                run.Truncated = true;

            if (isError)
            {
                _events.PublishSessionEvent(
                    "chat.error",
                    new { session_id = record.SessionId, run_id = run.RunId, code = "stderr", message = clean },
                    record.SessionId);
                return;
            }

            // Cap pending coalescing buffer so a flood cannot grow RAM before the 50 ms flush.
            if (run.PendingDelta.Length < MaxLineBytes * 2)
                run.PendingDelta.Append(lineWithNewline);
            else
                run.Truncated = true;

            if (_deltaCoalesceWindow == TimeSpan.Zero)
            {
                FlushDeltaLocked(record, run);
                return;
            }
            if (run.FlushTimer is null)
            {
                run.FlushTimer = new Timer(_ => FlushDelta(record, run), null, _deltaCoalesceWindow, Timeout.InfiniteTimeSpan);
            }
        }
    }

    void FlushDelta(SessionRecord record, ActiveRun run)
    {
        lock (run.BufferGate)
        {
            run.FlushTimer?.Dispose();
            run.FlushTimer = null;
            FlushDeltaLocked(record, run);
        }
    }

    void FlushDeltaLocked(SessionRecord record, ActiveRun run)
    {
        if (run.PendingDelta.Length == 0) return;
        var text = run.PendingDelta.ToString();
        run.PendingDelta.Clear();
        var chunkIndex = run.ChunkIndex++;
        _events.PublishSessionEvent(
            "chat.delta",
            new
            {
                session_id = record.SessionId,
                run_id = run.RunId,
                message_id = run.MessageId,
                chunk_index = chunkIndex,
                text,
            },
            record.SessionId);
    }

    void CompleteRun(SessionRecord record, ActiveRun run, int exitCode, string? launchError, string? commandId)
    {
        if (Interlocked.Exchange(ref run.Finished, 1) != 0) return;

        try { run.TimeoutTimer?.Dispose(); } catch { }
        lock (run.BufferGate)
        {
            run.FlushTimer?.Dispose();
            run.FlushTimer = null;
            FlushDeltaLocked(record, run);
        }

        var cancelState = Volatile.Read(ref run.CancelState);
        var finishReason = cancelState switch
        {
            1 => "cancelled",
            2 => "timeout",
            _ when launchError is not null => "error",
            _ when exitCode == 0 => "stop",
            _ => "error",
        };
        var finalStatus = finishReason switch
        {
            "cancelled" => "done",
            "timeout" => "error",
            "error" => "error",
            _ => "done",
        };

        lock (_gate)
        {
            if (ReferenceEquals(record.CurrentRun, run))
                record.CurrentRun = null;
            record.Status = finalStatus;
            record.LastError = launchError ?? (finishReason == "timeout" ? "Run timed out." : exitCode != 0 && cancelState == 0 ? $"Process exited with code {exitCode}." : null);
            record.UpdatedAt = _now();
            _activeRuns = Math.Max(0, _activeRuns - 1);
        }

        if (commandId is not null)
        {
            if (finishReason == "stop" || finishReason == "cancelled")
                _commandQueue?.MarkCompleted(commandId);
            else
                _commandQueue?.MarkFailed(commandId, record.LastError ?? finishReason);
        }

        _events.PublishSessionEvent(
            "chat.message.complete",
            new
            {
                session_id = record.SessionId,
                run_id = run.RunId,
                message_id = run.MessageId,
                finish_reason = finishReason,
                truncated = run.Truncated || record.OutputBuffer.Truncated,
            },
            record.SessionId);
        PublishStatus(record);
        RaiseActiveRunsChanged();

        try { run.Process.Dispose(); } catch { }
        run.Cts.Dispose();
    }

    void PublishStatus(SessionRecord record)
    {
        _events.PublishSessionEvent(
            "session.status",
            new
            {
                session_id = record.SessionId,
                provider = record.Provider,
                project_id = record.ProjectId,
                status = record.Status,
                title = record.Title,
                updated_at = record.UpdatedAt.UtcDateTime.ToString("O"),
            },
            record.SessionId);
    }

    void RaiseActiveRunsChanged() => ActiveRunsChanged?.Invoke(ActiveRunCount);

    List<RemoteProjectWhitelistEntry> GetValidProjectEntries()
    {
        var result = new List<RemoteProjectWhitelistEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in _projects.GetProjects())
        {
            if (!PathGuard.TryValidateWhitelistRoot(raw.Path, _projects.DataDir, out var canonical, out _))
                continue;
            if (!Directory.Exists(canonical))
                continue;
            if (!seen.Add(canonical))
                continue;
            var id = string.IsNullOrWhiteSpace(raw.ProjectId) ? ComputeProjectId(canonical) : raw.ProjectId;
            var alias = string.IsNullOrWhiteSpace(raw.Alias)
                ? Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar))
                : raw.Alias.Trim();
            if (string.IsNullOrWhiteSpace(alias)) alias = "Project";
            var providers = raw.AllowedProviders.Count > 0
                ? raw.AllowedProviders.Where(AllowedProviders.Contains).Distinct(StringComparer.Ordinal).ToList()
                : AllowedProviders.ToList();
            result.Add(new RemoteProjectWhitelistEntry(id, alias, canonical, providers));
        }
        return result;
    }

    void EvictOldSessionsLocked()
    {
        if (_sessions.Count < MaxTrackedSessions) return;
        var candidate = _sessions.Values
            .Where(s => s.CurrentRun is null)
            .OrderBy(s => s.UpdatedAt)
            .FirstOrDefault();
        if (candidate is not null)
            _sessions.Remove(candidate.SessionId);
    }

    void SweepIdempotencyLocked(DateTimeOffset now)
    {
        if (_startIdempotency.Count == 0) return;
        List<string>? dead = null;
        foreach (var (k, v) in _startIdempotency)
        {
            if (v.ExpiresAt <= now)
            {
                dead ??= [];
                dead.Add(k);
            }
        }
        if (dead is not null)
            foreach (var k in dead) _startIdempotency.Remove(k);
        while (_startIdempotency.Count >= MaxIdempotencyEntries)
        {
            var oldest = _startIdempotency.MinBy(kv => kv.Value.ExpiresAt).Key;
            _startIdempotency.Remove(oldest);
        }
    }

    static void SweepMessageIdempotencyLocked(SessionRecord rec, DateTimeOffset now)
    {
        if (rec.MessageIdempotency.Count == 0) return;
        var dead = rec.MessageIdempotency.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList();
        foreach (var k in dead) rec.MessageIdempotency.Remove(k);
        while (rec.MessageIdempotency.Count >= 64)
        {
            var oldest = rec.MessageIdempotency.MinBy(kv => kv.Value.ExpiresAt).Key;
            rec.MessageIdempotency.Remove(oldest);
        }
    }

    void ThrowIfDisposed()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new RemoteApiException(RemoteErrorCodes.DesktopOffline, "Session runner is shutting down.");
        }
    }

    static bool LooksLikeRawPath(string projectId) =>
        projectId.Contains('\\')
        || projectId.Contains('/')
        || projectId.Contains(':')
        || projectId.Contains("..", StringComparison.Ordinal)
        || projectId.Contains('\0');

    static string? ValidateModel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (!SafeModelRegex().IsMatch(trimmed))
            throw new RemoteApiException(RemoteErrorCodes.Unprocessable, "Model identifier contains forbidden characters.");
        return trimmed;
    }

    static string ValidatePrompt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Prompt text is required.");
        if (raw.Contains('\0'))
            throw new RemoteApiException(RemoteErrorCodes.BadRequest, "Prompt cannot contain null bytes.");
        if (Encoding.UTF8.GetByteCount(raw) > MaxPromptBytes)
            throw new RemoteApiException(RemoteErrorCodes.PayloadTooLarge, $"Prompt exceeds {MaxPromptBytes} bytes.");
        return raw.Trim();
    }

    static string MakeTitle(string prompt)
    {
        var single = prompt.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > 60 ? single[..57] + "..." : single;
    }

    public static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var redacted = ApiKeyRegex().Replace(text, "[REDACTED]");
        redacted = BearerRegex().Replace(redacted, "$1[REDACTED]");
        redacted = CookieRegex().Replace(redacted, "$1[REDACTED]");
        redacted = AuthHeaderRegex().Replace(redacted, "$1[REDACTED]");
        return redacted;
    }

    static string TruncateUtf8(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var len = maxBytes;
        while (len > 0 && (bytes[len] & 0xC0) == 0x80) len--;
        return Encoding.UTF8.GetString(bytes, 0, len);
    }

    static SessionSummaryDto ToSummary(SessionRecord r) => new(
        r.SessionId,
        r.Provider,
        r.ProjectId,
        r.ProjectAlias,
        r.Title,
        r.Status,
        "remote_runner",
        r.UpdatedAt.UtcDateTime.ToString("O"),
        HasTranscript: r.OutputBuffer.ByteCount > 0,
        CanContinue: true,
        ActiveRunCount: r.CurrentRun is null ? 0 : 1,
        LastError: r.LastError);
}

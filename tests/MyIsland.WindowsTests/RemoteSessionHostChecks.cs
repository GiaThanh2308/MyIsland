using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Remote;
using MyIsland.Modules.Remote.Core;
using MyIsland.Shell;

internal static class RemoteSessionHostChecks
{
    sealed class MemorySecretStore : IRemoteSecretStore
    {
        readonly Dictionary<string, byte[]> _map = new(StringComparer.Ordinal);
        public bool TryGet(string key, out byte[] value)
        {
            if (_map.TryGetValue(key, out var raw)) { value = raw.ToArray(); return true; }
            value = [];
            return false;
        }
        public void Set(string key, ReadOnlySpan<byte> value) => _map[key] = value.ToArray();
        public void Delete(string key) => _map.Remove(key);
    }

    sealed class TestFileCatalog(string dataDir, List<RemoteWhitelistFolder> whitelist, string inbox) : IRemoteFileCatalog
    {
        public string DataDir { get; } = dataDir;
        public IReadOnlyList<RemotePinnedFile> GetPinnedFiles() => [];
        public IReadOnlyList<RemoteWhitelistFolder> GetWhitelistFolders() => whitelist;
        public string? GetInboxFolder() => inbox;
    }

    sealed class TestProjectCatalog(string dataDir, List<RemoteProjectWhitelistEntry> projects) : IRemoteProjectCatalog
    {
        public string DataDir { get; } = dataDir;
        public List<RemoteProjectWhitelistEntry> Items { get; } = projects;
        public IReadOnlyList<RemoteProjectWhitelistEntry> GetProjects() => Items.ToList();
    }

    sealed class FakeSessionProcess(RemoteSessionLaunchSpec spec, Func<FakeSessionProcess, CancellationToken, Task> behavior) : IRemoteSessionProcess
    {
        readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly CancellationTokenSource _internalCts = new();
        int _disposed;

        public RemoteSessionLaunchSpec Spec { get; } = spec;
        public List<string> SentLines { get; } = [];
        public bool InputClosed { get; private set; }
        public bool CancelRequested { get; private set; }
        public int ExitCode { get; private set; }
        public bool HasExited => _exitTcs.Task.IsCompleted;

        public event Action<string>? OutputReceived;
        public event Action<string>? ErrorReceived;

        public void Begin()
        {
            _ = Task.Run(async () =>
            {
                try { await behavior(this, _internalCts.Token); }
                catch (OperationCanceledException) { ExitCode = 130; }
                catch (Exception ex) { ErrorReceived?.Invoke(ex.Message); ExitCode = 1; }
                finally { _exitTcs.TrySetResult(); }
            });
        }

        public void EmitOutput(string line) => OutputReceived?.Invoke(line);
        public void EmitError(string line) => ErrorReceived?.Invoke(line);
        public void Complete(int exitCode = 0) { ExitCode = exitCode; _exitTcs.TrySetResult(); }

        public Task WaitForExitAsync(CancellationToken ct) => _exitTcs.Task.WaitAsync(ct);

        public Task SendLineAsync(string line, CancellationToken ct)
        {
            lock (SentLines) SentLines.Add(line);
            OutputReceived?.Invoke($"echo:{line}");
            return Task.CompletedTask;
        }

        public void CloseInput() => InputClosed = true;

        public void RequestCancel(TimeSpan gracePeriod)
        {
            CancelRequested = true;
            CloseInput();
            try { _internalCts.Cancel(); } catch { }
            _ = Task.Run(async () =>
            {
                await Task.Delay(Math.Min(50, (int)Math.Max(10, gracePeriod.TotalMilliseconds)));
                ExitCode = 130;
                _exitTcs.TrySetResult();
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _internalCts.Cancel(); } catch { }
            _exitTcs.TrySetResult();
            _internalCts.Dispose();
        }
    }

    sealed class FakeProcessFactory(Func<FakeSessionProcess, CancellationToken, Task> behavior) : IRemoteSessionProcessFactory
    {
        public ConcurrentQueue<FakeSessionProcess> Started { get; } = new();
        public int StartCount => Started.Count;
        public bool IsProviderAvailable(string provider) => provider is "claude" or "codex";

        public IRemoteSessionProcess Start(RemoteSessionLaunchSpec spec)
        {
            var proc = new FakeSessionProcess(spec, behavior);
            Started.Enqueue(proc);
            proc.Begin();
            return proc;
        }
    }

    public static void Run()
    {
        VerifyBuildArgumentsAndShellRejection();
        VerifyCommandQueuePersistenceAndAllowlist();
        VerifyWakeOnLanValidationAndMagicPacket();
        VerifyRemoteHostSessionLifecycleRestAndWebSocket().GetAwaiter().GetResult();
        VerifyCancelTimeoutConcurrencyAndBoundedBuffer().GetAwaiter().GetResult();
        VerifyHeadlessDesktopOfflineMode().GetAwaiter().GetResult();
        VerifyReadOnlyDoesNotCreateRemoteHost();
    }

    static void VerifyBuildArgumentsAndShellRejection()
    {
        // Claude normal ask mode: uses -- before prompt and never adds bypass flags.
        var claudeArgs = CliAgentProcessFactory.BuildArguments(
            new RemoteSessionLaunchSpec("ses_1", "run_001", "claude", @"C:\proj", "--dangerously-skip-permissions whoami", "claude-sonnet-4", "ask", IsResume: false));
        Require(claudeArgs[0] == "-p");
        Require(claudeArgs.Contains("--output-format") && claudeArgs.Contains("stream-json"));
        Require(claudeArgs.Contains("--model") && claudeArgs.Contains("claude-sonnet-4"));
        Require(!claudeArgs.Contains("--dangerously-skip-permissions"));
        Require(!claudeArgs.Contains("--resume"));
        var sepIdx = claudeArgs.ToList().IndexOf("--");
        Require(sepIdx >= 0 && sepIdx == claudeArgs.Count - 2 && claudeArgs[^1] == "--dangerously-skip-permissions whoami");

        // Claude plan + resume mode
        var claudeResume = CliAgentProcessFactory.BuildArguments(
            new RemoteSessionLaunchSpec("ses_42", "run_002", "claude", @"C:\proj", "follow up", null, "plan", IsResume: true));
        Require(claudeResume.Contains("--permission-mode") && claudeResume.Contains("plan"));
        Require(claudeResume.Contains("--resume") && claudeResume.Contains("ses_42"));

        // Codex plan + resume mode: never adds --full-auto or bypass flags.
        var codexArgs = CliAgentProcessFactory.BuildArguments(
            new RemoteSessionLaunchSpec("ses_99", "run_002", "codex", @"C:\proj", "check tests", "o3", "plan", IsResume: true));
        Require(codexArgs[0] == "exec" && codexArgs.Contains("--json"));
        Require(codexArgs.Contains("--sandbox") && codexArgs.Contains("read-only"));
        Require(codexArgs.Contains("resume") && codexArgs.Contains("ses_99"));
        Require(!codexArgs.Any(a => a.Contains("bypass", StringComparison.OrdinalIgnoreCase)));
        Require(!codexArgs.Any(a => a.Contains("full-auto", StringComparison.OrdinalIgnoreCase)));

        // Unsupported provider and permission mode throw immediately.
        ExpectThrows<ArgumentException>(() => CliAgentProcessFactory.BuildArguments(
            new RemoteSessionLaunchSpec("s", "r", "powershell", @"C:\proj", "hi", null, "ask", false)));
        ExpectThrows<ArgumentException>(() => CliAgentProcessFactory.BuildArguments(
            new RemoteSessionLaunchSpec("s", "r", "claude", @"C:\proj", "hi", null, "bypassPermissions", false)));
        ExpectThrows<ArgumentException>(() => CliAgentProcessFactory.BuildArguments(
            new RemoteSessionLaunchSpec("s", "r", "codex", @"C:\proj", "hi", null, "yolo", false)));
    }

    static void VerifyCommandQueuePersistenceAndAllowlist()
    {
        var temp = CreateTempDir();
        try
        {
            var queuePath = Path.Combine(temp, "commands.json");
            var now = DateTimeOffset.UtcNow;
            var q = new RemoteHostCommandQueue(queuePath, maxEntries: 8, ttl: TimeSpan.FromMinutes(10), now: () => now);

            // Reject arbitrary shell command kinds.
            ExpectApiError(() => q.Enqueue("shell_exec"), RemoteErrorCodes.Unprocessable);
            ExpectApiError(() => q.Enqueue("powershell"), RemoteErrorCodes.Unprocessable);

            // FIFO enqueue + dequeue + complete.
            var c1 = q.Enqueue(RemoteHostCommandKinds.WakeOnLan, targetMac: "AA:BB:CC:DD:EE:FF");
            var c2 = q.Enqueue(RemoteHostCommandKinds.SessionStart, sessionId: "ses_1");
            var dq1 = q.TryDequeueNext();
            Require(dq1 is not null && dq1.CommandId == c1.CommandId && dq1.Status == RemoteHostCommandStatuses.Dispatched);
            Require(q.MarkCompleted(c1.CommandId));

            // Reload from disk preserves completed and queued items.
            var reloaded = new RemoteHostCommandQueue(queuePath, maxEntries: 8, ttl: TimeSpan.FromMinutes(10), now: () => now);
            var recent = reloaded.ListRecent();
            Require(recent.Count == 2);
            Require(recent.Single(r => r.CommandId == c1.CommandId).Status == RemoteHostCommandStatuses.Completed);
            Require(recent.Single(r => r.CommandId == c2.CommandId).Status == RemoteHostCommandStatuses.Queued);

            // Advance clock past TTL -> queued command expires cleanly.
            now = now.AddMinutes(11);
            Require(reloaded.TryDequeueNext() is null);
            Require(reloaded.ListRecent().Single(r => r.CommandId == c2.CommandId).Status == RemoteHostCommandStatuses.Expired);

            // Bound cap enforced.
            for (var i = 0; i < 20; i++)
                reloaded.Enqueue(RemoteHostCommandKinds.FileSync);
            Require(reloaded.Count <= 8);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static void VerifyWakeOnLanValidationAndMagicPacket()
    {
        Require(WakeOnLanService.TryParseMac("aa-bb-cc-11-22-33", out var mac, out var canonical, out _));
        Require(canonical == "AA:BB:CC:11:22:33");
        var pkt = WakeOnLanService.BuildMagicPacket(mac);
        Require(pkt.Length == 102);
        Require(pkt.Take(6).All(b => b == 0xFF));
        for (var i = 0; i < 16; i++)
            Require(pkt.Skip(6 + i * 6).Take(6).SequenceEqual(mac));

        // Reject invalid/broadcast/zero MACs.
        Require(!WakeOnLanService.TryParseMac("00:00:00:00:00:00", out _, out _, out _));
        Require(!WakeOnLanService.TryParseMac("FF:FF:FF:FF:FF:FF", out _, out _, out _));
        Require(!WakeOnLanService.TryParseMac("not-a-mac", out _, out _, out _));

        // Reject public IPs and privileged non-WoL ports.
        Require(WakeOnLanService.TryValidateBroadcastEndpoint(null, null, out var epDef, out _) && epDef.Port == 9);
        Require(WakeOnLanService.TryValidateBroadcastEndpoint("192.168.1.255", 7, out _, out _));
        Require(!WakeOnLanService.TryValidateBroadcastEndpoint("8.8.8.8", 9, out _, out _));
        Require(!WakeOnLanService.TryValidateBroadcastEndpoint("255.255.255.255", 80, out _, out _));

        byte[]? sentPacket = null;
        IPEndPoint? sentEp = null;
        var wol = new WakeOnLanService((p, ep, _) => { sentPacket = p; sentEp = ep; return Task.CompletedTask; });
        var q = new RemoteHostCommandQueue();
        var resp = wol.SendAsync(new WakeOnLanRequest("aa:bb:cc:dd:ee:ff", "192.168.1.255", 9), q).GetAwaiter().GetResult();
        Require(resp.Sent && resp.MacAddress == "AA:BB:CC:DD:EE:FF" && sentPacket is { Length: 102 } && sentEp?.Port == 9);
        Require(q.ListRecent().Any(c => c.CommandId == resp.CommandId && c.Kind == RemoteHostCommandKinds.WakeOnLan));
    }

    static async Task VerifyRemoteHostSessionLifecycleRestAndWebSocket()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "MyIslandData");
            var projDir = Path.Combine(temp, "MyProj");
            var outsideDir = Path.Combine(temp, "Outside");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(projDir);
            Directory.CreateDirectory(outsideDir);

            var projId = SessionRunnerService.ComputeProjectId(projDir);
            var projects = new TestProjectCatalog(dataDir, [new RemoteProjectWhitelistEntry(projId, "MyProj", projDir, ["claude", "codex"])]);
            var files = new TestFileCatalog(dataDir, [], Path.Combine(temp, "Inbox"));
            var factory = new FakeProcessFactory(async (p, ct) =>
            {
                p.EmitOutput($"hello secret=sk-ant-1234567890abcdefghijklmnop resume={p.Spec.IsResume}");
                if (!p.Spec.IsResume)
                {
                    // Stay briefly open so live stdin message test or immediate finish works cleanly.
                    await Task.Delay(120, ct);
                }
                p.Complete(0);
            });

            using var host = new RemoteHost(
                new RemoteHostConfig
                {
                    DataDir = dataDir,
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    PcLabel = "TEST-HOST",
                    DeltaCoalesceWindow = TimeSpan.FromMilliseconds(15),
                },
                files,
                projects,
                secretStore: new MemorySecretStore(),
                processFactory: factory);
            host.Start();

            using var http = new HttpClient { BaseAddress = new Uri(host.ActiveBindUrl!) };

            // Pair a read-only device WITHOUT sessions:start or chat:write.
            var roPair = host.Pairing.OpenPairing(host.ActiveBindUrl!, [RemoteScopes.FilesRead, RemoteScopes.SessionsRead]);
            var roParts = roPair.CompactPayload.Split('.');
            var roResp = await http.PostAsync("/api/v1/pair/complete", JsonBody(new PairCompleteRequest(roParts[1], roParts[2], "RO-Phone", null, null)));
            var roTokens = JsonSerializer.Deserialize<PairCompleteResponse>(await roResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;

            using (var roReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sessions/start"))
            {
                roReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", roTokens.AccessToken);
                roReq.Content = JsonBody(new StartSessionRequest(projId, "claude", "hi", null, "ask", null));
                var roStart = await http.SendAsync(roReq);
                Require(roStart.StatusCode == HttpStatusCode.Forbidden);
            }

            // Pair a full device WITH sessions:start + chat:write + sessions:read.
            var pairInfo = host.Pairing.OpenPairing(host.ActiveBindUrl!, RemoteScopes.All);
            var parts = pairInfo.CompactPayload.Split('.');
            var pairResp = await http.PostAsync("/api/v1/pair/complete", JsonBody(new PairCompleteRequest(parts[1], parts[2], "iPhone", null, RemoteScopes.All.ToList())));
            var paired = JsonSerializer.Deserialize<PairCompleteResponse>(await pairResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.AccessToken);

            // 1. GET /api/v1/projects returns opaque id without OS path.
            var projJson = await http.GetStringAsync("/api/v1/projects");
            Require(projJson.Contains(projId) && !projJson.Contains(projDir, StringComparison.OrdinalIgnoreCase));

            // 2. Reject raw path, unknown project, shell provider, bypass permission, unmapped JSON field, bad model.
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(outsideDir, "claude", "hi", null, "ask", null)))).StatusCode == HttpStatusCode.Forbidden);
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest("prj_unknown", "claude", "hi", null, "ask", null)))).StatusCode == HttpStatusCode.Forbidden);
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "powershell", "whoami", null, "ask", null)))).StatusCode == HttpStatusCode.UnprocessableEntity);
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "cmd", "dir", null, "ask", null)))).StatusCode == HttpStatusCode.UnprocessableEntity);
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "claude", "hi", null, "bypassPermissions", null)))).StatusCode == HttpStatusCode.UnprocessableEntity);
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "codex", "hi", null, "yolo", null)))).StatusCode == HttpStatusCode.UnprocessableEntity);
            Require((await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "claude", "hi", "claude;whoami", "ask", null)))).StatusCode == HttpStatusCode.UnprocessableEntity);
            var rawShellJson = new StringContent("""{"project_id":"x","provider":"claude","prompt":"hi","shell":"cmd.exe"}""", Encoding.UTF8, "application/json");
            Require((await http.PostAsync("/api/v1/sessions/start", rawShellJson)).StatusCode == HttpStatusCode.BadRequest);

            // 3. Connect WebSocket v1, subscribe to chat deltas.
            using var wsClient = new TcpClient();
            await wsClient.ConnectAsync("127.0.0.1", host.BoundPort);
            await using var wsStream = wsClient.GetStream();
            await wsStream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /ws/v1 HTTP/1.1\r\nHost: 127.0.0.1:{host.BoundPort}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n"));
            var hsBuf = new byte[512];
            var hsLen = await wsStream.ReadAsync(hsBuf);
            Require(Encoding.ASCII.GetString(hsBuf, 0, hsLen).StartsWith("HTTP/1.1 101 "));

            await SendMaskedTextAsync(wsStream, RemoteJson.Serialize(new
            {
                v = 1,
                type = "auth",
                id = "a1",
                payload = new { access_token = paired.AccessToken, subscriptions = new[] { "sessions", "chat" } },
            }));
            var authOk = await ReadServerTextAsync(wsStream);
            Require(authOk.Contains("\"type\":\"auth.ok\""));

            // 4. Start session -> 202 Accepted + idempotency check.
            var startResp = await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "claude", "build it", null, "ask", "cr_dup_1")));
            Require(startResp.StatusCode == HttpStatusCode.Accepted);
            var started = JsonSerializer.Deserialize<StartSessionResponse>(await startResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            Require(started.SessionId.StartsWith("ses_remote_") && started.RunId == "run_001");

            var dupResp = await http.PostAsync("/api/v1/sessions/start", JsonBody(new StartSessionRequest(projId, "claude", "build it", null, "ask", "cr_dup_1")));
            Require(dupResp.StatusCode == HttpStatusCode.Accepted);
            var dup = JsonSerializer.Deserialize<StartSessionResponse>(await dupResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            Require(dup.SessionId == started.SessionId && dup.RunId == started.RunId && factory.StartCount == 1);

            // Explicit chat.subscribe ack.
            await SendMaskedTextAsync(wsStream, RemoteJson.Serialize(new
            {
                v = 1,
                type = "chat.subscribe",
                payload = new { session_id = started.SessionId },
            }));

            // Collect WS events until chat.message.complete arrives.
            var frames = new List<string>();
            var sawComplete = false;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !sawComplete)
            {
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var frame = await ReadServerTextAsync(wsStream, readCts.Token);
                frames.Add(frame);
                if (frame.Contains("\"type\":\"chat.message.complete\"")) sawComplete = true;
            }
            Require(sawComplete);
            Require(frames.Any(f => f.Contains("\"type\":\"chat.subscribed\"")));
            // Secret must be redacted from chat.delta!
            var deltaFrames = frames.Where(f => f.Contains("\"type\":\"chat.delta\"")).ToList();
            Require(deltaFrames.Count > 0);
            Require(deltaFrames.All(f => !f.Contains("sk-ant-1234567890", StringComparison.Ordinal)));
            Require(deltaFrames.Any(f => f.Contains("[REDACTED]", StringComparison.Ordinal)));

            // 5. Wait until run finishes, then send follow-up message -> resumes session!
            var waitDone = DateTime.UtcNow.AddSeconds(3);
            while (host.Sessions.ActiveRunCount > 0 && DateTime.UtcNow < waitDone)
                await Task.Delay(25);

            var msgResp = await http.PostAsync($"/api/v1/sessions/{started.SessionId}/messages", JsonBody(new SendMessageRequest("explain step 2", "cm_1")));
            Require(msgResp.StatusCode == HttpStatusCode.Accepted);
            var msgResult = JsonSerializer.Deserialize<SendMessageResponse>(await msgResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            Require(msgResult.RunId == "run_002" && factory.StartCount == 2);
            var secondProc = factory.Started.Last();
            Require(secondProc.Spec.IsResume && secondProc.Spec.SessionId == started.SessionId);

            // Wait for completion and verify sessions list & command queue recorded entries.
            waitDone = DateTime.UtcNow.AddSeconds(3);
            while (host.Sessions.ActiveRunCount > 0 && DateTime.UtcNow < waitDone)
                await Task.Delay(25);

            var listResp = JsonSerializer.Deserialize<SessionsListResponse>(await http.GetStringAsync("/api/v1/sessions"), RemoteJson.Relaxed)!;
            Require(listResp.Sessions.Count == 1 && listResp.Sessions[0].SessionId == started.SessionId && listResp.Sessions[0].Status == "done");

            var cmdsResp = JsonSerializer.Deserialize<HostCommandsResponse>(await http.GetStringAsync("/api/v1/host/commands"), RemoteJson.Relaxed)!;
            Require(cmdsResp.Commands.Any(c => c.Kind == RemoteHostCommandKinds.SessionStart));
            Require(cmdsResp.Commands.Any(c => c.Kind == RemoteHostCommandKinds.SessionMessage));

            // Removing project from whitelist blocks further resume messages.
            projects.Items.Clear();
            var blockedMsg = await http.PostAsync($"/api/v1/sessions/{started.SessionId}/messages", JsonBody(new SendMessageRequest("after removal", "cm_2")));
            Require(blockedMsg.StatusCode == HttpStatusCode.Forbidden);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static async Task VerifyCancelTimeoutConcurrencyAndBoundedBuffer()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "MyIslandData");
            var projDir = Path.Combine(temp, "Proj");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(projDir);
            var projId = SessionRunnerService.ComputeProjectId(projDir);
            var projects = new TestProjectCatalog(dataDir, [new RemoteProjectWhitelistEntry(projId, "Proj", projDir, ["claude"])]);
            var events = new RemoteEventHub();

            // 1. Concurrency cap = 1 + explicit cancel.
            var hangFactory = new FakeProcessFactory(async (p, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            });
            using (var runner = new SessionRunnerService(
                projects,
                events,
                hangFactory,
                maxConcurrentRuns: 1,
                runTimeout: TimeSpan.FromSeconds(30),
                cancelGracePeriod: TimeSpan.FromMilliseconds(150),
                deltaCoalesceWindow: TimeSpan.Zero))
            {
                var s1 = runner.StartSession(new StartSessionRequest(projId, "claude", "long task", null, "ask", null), "dev_1");
                ExpectApiError(() => runner.StartSession(new StartSessionRequest(projId, "claude", "second", null, "ask", null), "dev_1"), RemoteErrorCodes.Conflict);

                var cancel = runner.CancelSession(s1.SessionId, "dev_1");
                Require(cancel.Status == "cancelling");

                var waitEnd = DateTime.UtcNow.AddSeconds(3);
                while (runner.ActiveRunCount > 0 && DateTime.UtcNow < waitEnd)
                    await Task.Delay(25);
                Require(runner.ActiveRunCount == 0);
                Require(hangFactory.Started.First().CancelRequested);
            }

            // 2. Timeout automatically cancels hanging run and emits chat.error code=timeout.
            var timeoutFactory = new FakeProcessFactory(async (p, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            });
            var timeoutEvents = new RemoteEventHub();
            using (var timeoutRunner = new SessionRunnerService(
                projects,
                timeoutEvents,
                timeoutFactory,
                maxConcurrentRuns: 1,
                runTimeout: TimeSpan.FromMilliseconds(180),
                cancelGracePeriod: TimeSpan.FromMilliseconds(100),
                deltaCoalesceWindow: TimeSpan.Zero))
            {
                var s = timeoutRunner.StartSession(new StartSessionRequest(projId, "claude", "hang forever", null, "ask", null), "dev_1");
                var waitEnd = DateTime.UtcNow.AddSeconds(4);
                while (timeoutRunner.ActiveRunCount > 0 && DateTime.UtcNow < waitEnd)
                    await Task.Delay(25);

                Require(timeoutRunner.ActiveRunCount == 0);
                Require(timeoutRunner.GetSession(s.SessionId).Status == "error");
                Require(timeoutEvents.TryGetEventsSince(0, out var evs));
                Require(evs.Any(e => e.Type == "chat.error" && e.Json.Contains("\"timeout\"")));
                Require(evs.Any(e => e.Type == "chat.message.complete" && e.Json.Contains("\"timeout\"")));
            }

            // 3. Bounded output buffer caps memory under noisy output.
            var noisyFactory = new FakeProcessFactory((p, _) =>
            {
                var bigLine = new string('X', 8000);
                for (var i = 0; i < 60; i++) // ~480 KB > 256 KB cap
                    p.EmitOutput(bigLine);
                p.Complete(0);
                return Task.CompletedTask;
            });
            using (var noisyRunner = new SessionRunnerService(
                projects,
                new RemoteEventHub(),
                noisyFactory,
                deltaCoalesceWindow: TimeSpan.Zero))
            {
                var s = noisyRunner.StartSession(new StartSessionRequest(projId, "claude", "noisy", null, "ask", null), "dev_1");
                var waitEnd = DateTime.UtcNow.AddSeconds(3);
                while (noisyRunner.ActiveRunCount > 0 && DateTime.UtcNow < waitEnd)
                    await Task.Delay(25);
                var (output, truncated) = noisyRunner.GetSessionOutputSnapshot(s.SessionId);
                Require(truncated);
                Require(Encoding.UTF8.GetByteCount(output) <= SessionRunnerService.MaxOutputBufferBytes);
            }
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static async Task VerifyHeadlessDesktopOfflineMode()
    {
        var temp = CreateTempDir();
        try
        {
            var dataDir = Path.Combine(temp, "ServiceData");
            var wlDir = Path.Combine(temp, "LockedDocs");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wlDir);
            var docPath = Path.Combine(wlDir, "readme.txt");
            await File.WriteAllTextAsync(docPath, "accessible-while-locked");

            var wlId = FileAccessService.ComputeWhitelistRootId(wlDir);
            using var host = new RemoteHost(
                new RemoteHostConfig
                {
                    DataDir = dataDir,
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    IsDesktopOnline = false, // simulates Session 0 Windows Service / lock screen
                },
                new TestFileCatalog(dataDir, [new RemoteWhitelistFolder(wlId, "LockedDocs", wlDir)], Path.Combine(temp, "Inbox")),
                new TestProjectCatalog(dataDir, []),
                secretStore: new MemorySecretStore());

            using var cts = new CancellationTokenSource();
            var hostTask = host.RunHeadlessAsync(cts.Token);
            var waitStart = DateTime.UtcNow.AddSeconds(3);
            while (!host.IsRunning && DateTime.UtcNow < waitStart)
                await Task.Delay(15);
            Require(host.IsRunning && !host.IsDesktopOnline);

            using var http = new HttpClient { BaseAddress = new Uri(host.ActiveBindUrl!) };
            var health = await http.GetStringAsync("/api/v1/health");
            Require(health.Contains("\"desktop_online\":false"));

            var pairInfo = host.Pairing.OpenPairing(host.ActiveBindUrl!, RemoteScopes.All);
            var parts = pairInfo.CompactPayload.Split('.');
            var pairResp = await http.PostAsync("/api/v1/pair/complete", JsonBody(new PairCompleteRequest(parts[1], parts[2], "Phone", null, RemoteScopes.All.ToList())));
            var paired = JsonSerializer.Deserialize<PairCompleteResponse>(await pairResp.Content.ReadAsStringAsync(), RemoteJson.Relaxed)!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.AccessToken);

            // Whitelist file pull still works while desktop is offline.
            var entries = JsonSerializer.Deserialize<FileEntriesResponse>(await http.GetStringAsync($"/api/v1/files/roots/{wlId}/entries"), RemoteJson.Relaxed)!;
            Require(entries.Entries.Count == 1);
            var body = await http.GetStringAsync($"/api/v1/files/pull/{entries.Entries[0].Handle}");
            Require(body == "accessible-while-locked");

            // Desktop-only approvals route returns clean 503 desktop_offline.
            var approvals = await http.GetAsync("/api/v1/approvals");
            Require(approvals.StatusCode == HttpStatusCode.ServiceUnavailable);

            cts.Cancel();
            await hostTask;
            Require(!host.IsRunning);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    static void VerifyReadOnlyDoesNotCreateRemoteHost()
    {
        WpfTestApp.Run(app =>
        {
            var store = new SettingsStore { ReadOnly = true };
            var cfg = store.Get<RemoteSettings>("remote");
            cfg.Enabled = true;
            cfg.ProjectWhitelist.Add(new RemoteProjectSetting { Alias = "Demo", Path = @"C:\nonexistent" });

            var w = new NotchWindow { Offscreen = true };
            w.InitHandle();
            var hotkeys = new HotkeyService(w.Source);
            var fg = new ForegroundWatcher();
            try
            {
                var gs = store.Get<GeneralSettings>("general");
                var bus = new EventBus(app.Dispatcher);
                var cards = new Registry<CardDescriptor>();
                var tabs = new Registry<TabDescriptor>();
                var sections = new Registry<SettingsSectionDescriptor>();
                var segments = new Registry<SegmentDescriptor>();
                var shortcuts = new Shortcuts(hotkeys, store);
                var sounds = new Sounds(store);
                var layout = new CardLayout(cards, gs);
                var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                var ctx = new ModuleContext
                {
                    Bus = bus,
                    Settings = store,
                    Hotkeys = hotkeys,
                    Shortcuts = shortcuts,
                    Sounds = sounds,
                    Shell = shell,
                    Dispatcher = app.Dispatcher,
                    Cards = cards,
                    Tabs = tabs,
                    SettingsSections = sections,
                    Segments = segments,
                    Search = new Registry<SearchSource>(),
                    Diagnostic = true,
                };
                var state = new RemoteState();
                using var svc = new RemoteService(ctx, state);
                Require(svc.IsReadOnly);
                Require(svc.Host is null);
                Require(!svc.IsRunning);
                Require(state.HasProjects);
            }
            finally
            {
                fg.Dispose();
                w.Close();
            }
        });
    }

    static StringContent JsonBody<T>(T value) =>
        new(RemoteJson.Serialize(value), Encoding.UTF8, "application/json");

    static async Task SendMaskedTextAsync(NetworkStream s, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var mask = new byte[] { 0x11, 0x22, 0x33, 0x44 };
        var frame = new List<byte> { 0x81 };
        if (payload.Length <= 125) frame.Add((byte)(0x80 | payload.Length));
        else { frame.Add(0xFE); frame.Add((byte)(payload.Length >> 8)); frame.Add((byte)(payload.Length & 0xFF)); }
        frame.AddRange(mask);
        for (var i = 0; i < payload.Length; i++) frame.Add((byte)(payload[i] ^ mask[i & 3]));
        await s.WriteAsync(frame.ToArray());
        await s.FlushAsync();
    }

    static async Task<string> ReadServerTextAsync(NetworkStream s, CancellationToken ct = default)
    {
        var hdr = new byte[2];
        await s.ReadExactlyAsync(hdr, ct);
        var len = hdr[1] & 0x7F;
        if (len == 126)
        {
            var ext = new byte[2];
            await s.ReadExactlyAsync(ext, ct);
            len = (ext[0] << 8) | ext[1];
        }
        var payload = new byte[len];
        if (len > 0) await s.ReadExactlyAsync(payload, ct);
        return Encoding.UTF8.GetString(payload);
    }

    static void ExpectApiError(Action action, string expectedCode)
    {
        try { action(); }
        catch (RemoteApiException ex) when (ex.Code == expectedCode) { return; }
        throw new InvalidOperationException($"Expected RemoteApiException({expectedCode}).");
    }

    static void ExpectThrows<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "myisland-remote-host-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void TryDeleteDir(string dir)
    {
        for (var i = 0; i < 4 && Directory.Exists(dir); i++)
        {
            try { Directory.Delete(dir, true); }
            catch { Thread.Sleep(50); }
        }
    }

    static void Require(bool condition, string? msg = null)
    {
        if (!condition) throw new InvalidOperationException(msg ?? "assertion failed");
    }
}

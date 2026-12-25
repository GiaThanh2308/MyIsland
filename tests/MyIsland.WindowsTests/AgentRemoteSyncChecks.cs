using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Agents;
using MyIsland.Shell;

internal static class AgentRemoteSyncChecks
{
    public static void Run()
    {
        RequestIdPairingAndMultiPending();
        TimeoutAndLateResponse();
        SingleWinnerCasAndConcurrentRace();
        HighRiskAndFallbackRules();
        AskUserQuestionPayloadAndStdout();
        TwoWaySyncViaAgentsModule();
        TranscriptReaderCases().GetAwaiter().GetResult();
        ReadOnlyModeGuards();
    }

    static void RequestIdPairingAndMultiPending()
    {
        using var coord = new AgentApprovalCoordinator();
        var tcs1 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new List<AgentApprovalSnapshot>();
        var resolved = new List<AgentApprovalResolvedEvent>();
        coord.ApprovalCreated += s => created.Add(s);
        coord.ApprovalResolved += e => resolved.Add(e);

        coord.Register("req-1", "ses-1", "claude", "api", "Edit", "Edit: a.cs", null, true, tcs1, armTimer: false);
        coord.Register("req-2", "ses-2", "codex", "web", "Write", "Write: b.ts", null, true, tcs2, armTimer: false);
        Require(created.Count == 2);
        Require(coord.GetPending().Count == 2);

        // Unknown requestId -> NotFound
        var missing = coord.TryResolve(new("req-unknown", "allow", Source: "remote:phone1"));
        Require(missing.Status == AgentApprovalResolveStatus.NotFound);

        // Respond to req-2 first: must wake tcs2 ONLY, leaving tcs1 pending
        var r2 = coord.TryResolve(new("req-2", "deny", "Not now", Source: "remote:phone1"));
        Require(r2.Status == AgentApprovalResolveStatus.Applied && r2.Resolution == "deny" && r2.ResolvedBy == "remote:phone1");
        Require(tcs2.Task.IsCompleted && tcs2.Task.Result.Decision == "deny" && tcs2.Task.Result.Reason == "Not now");
        Require(!tcs1.Task.IsCompleted);
        Require(coord.GetPending().Select(p => p.RequestId).SequenceEqual(["req-1"]));

        // Respond to req-1 with invalid decision -> InvalidDecision (still pending)
        var bad = coord.TryResolve(new("req-1", "yolo", Source: "remote:phone1"));
        Require(bad.Status == AgentApprovalResolveStatus.InvalidDecision);
        Require(!tcs1.Task.IsCompleted);

        // Version mismatch -> Conflict (still pending)
        var badVer = coord.TryResolve(new("req-1", "allow", ExpectedVersion: 99, Source: "remote:phone1"));
        Require(badVer.Status == AgentApprovalResolveStatus.Conflict);
        Require(!tcs1.Task.IsCompleted);

        // Respond to req-1 validly
        var r1 = coord.TryResolve(new("req-1", "allow", ExpectedVersion: 1, Source: "pc_glance"));
        Require(r1.Status == AgentApprovalResolveStatus.Applied && r1.ResolvedBy == "pc_glance");
        Require(tcs1.Task.IsCompleted && tcs1.Task.Result.Decision == "allow");
        Require(resolved.Count == 2);
        Require(coord.GetPending().Count == 0);
    }

    static void TimeoutAndLateResponse()
    {
        var now = DateTimeOffset.UtcNow;
        using var coord = new AgentApprovalCoordinator(() => now);
        var tcs = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolved = new List<AgentApprovalResolvedEvent>();
        coord.ApprovalResolved += e => resolved.Add(e);

        // Even if caller asks for 600s, coordinator caps strictly <= 290s (below AgentHook.ReplyTimeoutMs = 295s).
        var snap = coord.Register("req-cap", "ses-cap", "claude", "proj", "Edit", "Edit: x.cs", null, true, tcs, timeout: TimeSpan.FromSeconds(600), armTimer: false);
        Require((snap.ExpiresAt - snap.CreatedAt).TotalSeconds <= AgentApprovalCoordinator.MaxTimeoutSeconds);
        Require((snap.ExpiresAt - snap.CreatedAt).TotalSeconds <= 290);

        // Advance clock past deadline -> lazy expiry resolves as timeout with "ask"
        now = now.AddSeconds(291);
        var late = coord.TryResolve(new("req-cap", "allow", Source: "remote:phone1"));
        Require(late.Status == AgentApprovalResolveStatus.Expired && late.ResolvedBy == "timeout" && late.Resolution == "ask");
        Require(tcs.Task.IsCompleted && tcs.Task.Result.Decision == "ask");
        Require(resolved.Count == 1 && resolved[0].ResolvedBy == "timeout");

        // Second late response still reports Expired
        var late2 = coord.TryResolve(new("req-cap", "deny", Source: "remote:phone2"));
        Require(late2.Status == AgentApprovalResolveStatus.Expired && late2.ResolvedBy == "timeout");

        // Active timer timeout fires automatically without polling
        var tcsTimer = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var liveCoord = new AgentApprovalCoordinator();
        liveCoord.Register("req-timer", "ses-t", "claude", "proj", "Edit", "Edit: y.cs", null, true, tcsTimer, timeout: TimeSpan.FromMilliseconds(120), armTimer: true);
        Require(tcsTimer.Task.Wait(TimeSpan.FromSeconds(3)));
        Require(tcsTimer.Task.Result.Decision == "ask");
        var afterTimer = liveCoord.TryResolve(new("req-timer", "allow", Source: "remote:phone1"));
        Require(afterTimer.Status == AgentApprovalResolveStatus.Expired);
    }

    static void SingleWinnerCasAndConcurrentRace()
    {
        using var coord = new AgentApprovalCoordinator();
        var tcs = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolvedCount = 0;
        coord.ApprovalResolved += _ => Interlocked.Increment(ref resolvedCount);

        coord.Register("req-race", "ses-r", "claude", "proj", "Edit", "Edit: z.cs", null, true, tcs, armTimer: false);

        var sources = new[] { "pc_glance", "remote:phone1", "remote:phone2", "remote:phone3", "ide_foreground", "hook_disconnected" };
        var results = new AgentApprovalResolveResult[sources.Length];
        var gate = new ManualResetEventSlim(false);
        var tasks = sources.Select((src, idx) => Task.Run(() =>
        {
            gate.Wait();
            results[idx] = coord.TryResolve(new("req-race", idx % 2 == 0 ? "allow" : "deny", Source: src));
        })).ToArray();

        gate.Set();
        Task.WaitAll(tasks);

        var winners = results.Where(r => r.Status == AgentApprovalResolveStatus.Applied).ToList();
        var conflicts = results.Where(r => r.Status == AgentApprovalResolveStatus.Conflict).ToList();
        Require(winners.Count == 1);
        Require(conflicts.Count == sources.Length - 1);
        Require(resolvedCount == 1);
        Require(conflicts.All(c => c.ResolvedBy == winners[0].ResolvedBy && c.Resolution == winners[0].Resolution));
    }

    static void HighRiskAndFallbackRules()
    {
        using var coord = new AgentApprovalCoordinator();
        var tcsHigh = new TaskCompletionSource<AgentDecisionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapHigh = coord.Register("req-high", "ses-h", "claude", "proj", "Bash", "Bash: rm -rf bin", null, true, tcsHigh, armTimer: false);
        Require(snapHigh.RiskLevel == "high");

        // Remote allow without confirm_high_risk is rejected without closing request
        var blocked = coord.TryResolve(new("req-high", "allow", ConfirmHighRisk: false, Source: "remote:phone1"));
        Require(blocked.Status == AgentApprovalResolveStatus.HighRiskConfirmationRequired);
        Require(!tcsHigh.Task.IsCompleted);

        // Allow with confirm_high_risk succeeds
        var ok = coord.TryResolve(new("req-high", "allow", ConfirmHighRisk: true, Source: "remote:phone1"));
        Require(ok.Status == AgentApprovalResolveStatus.Applied);
        Require(tcsHigh.Task.Result.Decision == "allow");

        // Non-2-way Antigravity fallback: reject allow/deny, permit ask (focus on PC)
        var fb = coord.Register("req-fb", "ses-fb", "antigravity", "proj", "run_command", "Needs confirm", null, false, null, armTimer: false);
        Require(!fb.CanRespond2Way);
        Require(coord.TryResolve(new("req-fb", "allow", ConfirmHighRisk: true, Source: "remote:phone1")).Status == AgentApprovalResolveStatus.NotTwoWay);
        Require(coord.TryResolve(new("req-fb", "deny", Source: "remote:phone1")).Status == AgentApprovalResolveStatus.NotTwoWay);
        Require(coord.TryResolve(new("req-fb", "ask", Source: "remote:phone1")).Status == AgentApprovalResolveStatus.Applied);
    }

    static void AskUserQuestionPayloadAndStdout()
    {
        using var doc = JsonDocument.Parse("""
            {
              "hook_event_name": "PermissionRequest",
              "session_id": "ses-q1",
              "cwd": "C:\\work\\my-app",
              "tool_name": "AskUserQuestion",
              "tool_input": {
                "questions": [
                  {
                    "id": "q1",
                    "header": "Migration",
                    "question": "Keep backward compatibility?",
                    "multiSelect": false,
                    "allowOther": true,
                    "options": [
                      { "label": "Yes (dual-write)", "description": "Safe rollback" },
                      { "label": "No (cutover)", "description": "Simpler" }
                    ]
                  },
                  {
                    "id": "q2",
                    "header": "Targets",
                    "question": "Which platforms?",
                    "multiSelect": true,
                    "options": [
                      { "label": "Windows" },
                      { "label": "Mobile PWA" }
                    ]
                  }
                ]
              }
            }
            """);
        var (agent, evt, wait, bytes) = AgentHook.BuildPayload(doc.RootElement, "claude");
        Require(agent == "claude" && evt == "PermissionRequest" && wait);
        var ev = JsonSerializer.Deserialize<AgentEvent>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Require(ev.Questions is { Length: 2 });
        Require(ev.Questions![0].Id == "q1" && ev.Questions[0].Header == "Migration" && !ev.Questions[0].MultiSelect && ev.Questions[0].Options.Count == 2);
        Require(ev.Questions[1].Id == "q2" && ev.Questions[1].MultiSelect && ev.Questions[1].Options[1].Label == "Mobile PWA");

        // FormatStdoutDecision emits updatedInput.answers for Claude/Codex PermissionRequest
        var answers = new[]
        {
            new AgentQuestionAnswer("q1", ["Yes (dual-write)"]),
            new AgentQuestionAnswer("q2", ["Windows", "Mobile PWA"]),
        };
        var stdoutJson = AgentHook.FormatStdoutDecision("claude", "PermissionRequest", "allow", null, answers)!;
        using var outDoc = JsonDocument.Parse(stdoutJson);
        var updated = outDoc.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("updatedInput").GetProperty("answers");
        Require(updated.GetProperty("q1").GetString() == "Yes (dual-write)");
        Require(updated.GetProperty("q2").GetString() == "Windows, Mobile PWA");

        // OtherText overrides selected labels when provided
        var otherJson = AgentHook.FormatStdoutDecision("codex", "PermissionRequest", "allow", null,
            [new AgentQuestionAnswer("q1", ["Yes (dual-write)"], OtherText: "Custom plan")])!;
        Require(otherJson.Contains("\"Custom plan\""));

        // Reply DTO stays backward compatible when Answers is null
        var simpleJson = JsonSerializer.Serialize(new AgentDecisionReply("allow"), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Require(!simpleJson.Contains("answers", StringComparison.OrdinalIgnoreCase));
    }

    static void TwoWaySyncViaAgentsModule()
    {
        var mod = new AgentsModule();
        var createdEvents = new List<AgentApprovalSnapshot>();
        var resolvedEvents = new List<AgentApprovalResolvedEvent>();
        mod.Approvals.ApprovalCreated += s => createdEvents.Add(s);
        mod.Approvals.ApprovalResolved += e => resolvedEvents.Add(e);

        // 1) Remote wins -> wakes exact pending hook Task with answers
        var tcs1 = mod.ApplyPendingForTest(new AgentEvent(
            "claude", "PermissionRequest", "sync-s1", @"C:\code\api",
            "Keep backward compatibility?", "permission_prompt", "AskUserQuestion",
            0, 0, DateTime.UtcNow.Ticks, Wait: true, RequestId: "sync-r1",
            Questions: [new AgentQuestionItem("q1", "DB", "Keep backward compatibility?", false, true, [new("Yes"), new("No")])]));

        Require(mod.GetPendingApprovals().Count == 1);
        Require(createdEvents.Count == 1 && createdEvents[0].Kind == "ask_user_question" && createdEvents[0].RiskLevel == "low");
        Require(mod.State.ActiveApproval is { RequestId: "sync-r1" });

        var remoteRes = mod.TryResolveApproval(new("sync-r1", "allow", Answers: [new("q1", ["Yes"])], Source: "remote:dev_1"));
        Require(remoteRes.Status == AgentApprovalResolveStatus.Applied);
        Require(tcs1.Task.IsCompleted && tcs1.Task.Result.Decision == "allow" && tcs1.Task.Result.Answers?[0].SelectedLabels[0] == "Yes");
        Require(resolvedEvents.Count == 1 && resolvedEvents[0].ResolvedBy == "remote:dev_1");

        // PC Glance trying to click afterwards sees Conflict (never double-resolves)
        var pcConflict = mod.TryResolveApproval(new("sync-r1", "deny", Source: "pc_glance"));
        Require(pcConflict.Status == AgentApprovalResolveStatus.Conflict && pcConflict.ResolvedBy == "remote:dev_1");

        // 2) PC Glance wins -> closes card and notifies remote
        var tcs2 = mod.ApplyPendingForTest(new AgentEvent(
            "claude", "PermissionRequest", "sync-s2", @"C:\code\web",
            "Run build", "permission_prompt", "Bash",
            0, 0, DateTime.UtcNow.Ticks + 10, Summary: "Bash: dotnet build", Wait: true, RequestId: "sync-r2"));
        // Bypass safety lock for deterministic test
        mod.State.ActiveApproval!.SafetyLock = new ApprovalSafetyLock(Environment.TickCount64 - 1000);
        mod.RespondApproval(mod.State.ActiveApproval!, "deny");
        Require(tcs2.Task.IsCompleted && tcs2.Task.Result.Decision == "deny");
        Require(mod.State.ActiveApproval is null);
        Require(resolvedEvents.Count == 2 && resolvedEvents[1].ResolvedBy == "pc_glance" && resolvedEvents[1].Resolution == "deny");

        // 3) Session progression (PostToolUse/Stop) closes pending approval
        var tcs3 = mod.ApplyPendingForTest(new AgentEvent(
            "codex", "PermissionRequest", "sync-s3", @"C:\code\ui",
            "Edit file", "permission_prompt", "Edit",
            0, 0, DateTime.UtcNow.Ticks + 20, Wait: true, RequestId: "sync-r3"));
        mod.ApplyForTest(new AgentEvent("codex", "Stop", "sync-s3", @"C:\code\ui", null, null, null, 0, 0, DateTime.UtcNow.Ticks + 30));
        Require(tcs3.Task.IsCompleted && tcs3.Task.Result.Decision == "ask");
        Require(mod.State.ActiveApproval is null);
        Require(resolvedEvents.Count == 3 && resolvedEvents[2].RequestId == "sync-r3");
        mod.Dispose();
    }

    static async Task TranscriptReaderCases()
    {
        var root = Path.Combine(Path.GetTempPath(), "myisland-transcripts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var roots = new[] { root };

            // 1) Missing file
            var missing = await AgentTranscriptReader.ReadPageAsync("s0", "claude", Path.Combine(root, "nope.jsonl"), allowedRoots: roots);
            Require(missing.Status == "missing" && missing.Items.Count == 0 && !missing.HasMore);

            // 2) Path traversal / outside allowed root blocked
            var traversal = await AgentTranscriptReader.ReadPageAsync("s0", "claude", Path.Combine(root, "..", "secret.jsonl"), allowedRoots: roots);
            Require(traversal.Status == "unavailable");
            var outside = await AgentTranscriptReader.ReadPageAsync("s0", "claude", Path.Combine(Path.GetTempPath(), "outside.jsonl"), allowedRoots: roots);
            Require(outside.Status == "unavailable");

            // 3) Empty file
            var emptyPath = Path.Combine(root, "empty.jsonl");
            await File.WriteAllTextAsync(emptyPath, "");
            var empty = await AgentTranscriptReader.ReadPageAsync("s1", "claude", emptyPath, allowedRoots: roots);
            Require(empty.Status == "ok" && empty.Items.Count == 0 && !empty.HasMore && empty.SkippedInvalidLines == 0);

            // 4) Claude Code JSONL with invalid JSON, partial trailing line, secrets, and pagination
            var claudePath = Path.Combine(root, "claude.jsonl");
            var claudeLines = new[]
            {
                """{"type":"custom-title","customTitle":"Refactor auth"}""",
                """{"type":"user","uuid":"u1","timestamp":"2026-12-25T10:00:00Z","message":{"role":"user","content":"Hello, my key is sk-ant-1234567890abcdefghijklmnop and token ghp_1234567890abcdefghijklmnopqrstuv"}}""",
                """{not valid json""",
                """{"type":"assistant","uuid":"a1","timestamp":"2026-12-25T10:00:02Z","message":{"role":"assistant","content":[{"type":"text","text":"Using Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.abc.def"},{"type":"tool_use","name":"Bash","input":{"command":"dotnet test"}}]}}""",
                """{"type":"user","uuid":"tr1","timestamp":"2026-12-25T10:00:05Z","message":{"role":"user","content":[{"type":"tool_result","content":"All tests passed! Cookie: session_id=supersecretcookie"}]}}""",
                """{"type":"assistant","uuid":"a2","timestamp":"2026-12-25T10:00:06Z","message":{"role":"assistant","content":[{"type":"text","text":"Done!"}]}}""",
            };
            // Trailing partial line WITHOUT newline (simulates active write)
            await File.WriteAllTextAsync(claudePath, string.Join("\n", claudeLines) + "\n{\"type\":\"assistant\",\"partial\":");

            var page1 = await AgentTranscriptReader.ReadPageAsync("s-claude", "claude", claudePath, limit: 2, direction: "backward", allowedRoots: roots);
            Require(page1.Status == "ok" && page1.SkippedInvalidLines == 1 && page1.Items.Count == 2 && page1.HasMore && page1.PrevCursor is not null);
            Require(page1.Items[^1].Text == "Done!");
            Require(!page1.Items[0].Text!.Contains("supersecretcookie") && page1.Items[0].Text!.Contains("[REDACTED]"));

            // Walk backward through remaining items without duplicates or gaps
            var allBackward = new List<TranscriptItem>(page1.Items);
            var cursor = page1.PrevCursor;
            while (cursor is not null)
            {
                var p = await AgentTranscriptReader.ReadPageAsync("s-claude", "claude", claudePath, cursor: cursor, limit: 2, direction: "backward", allowedRoots: roots);
                Require(p.Status == "ok");
                allBackward.InsertRange(0, p.Items);
                cursor = p.PrevCursor;
            }
            Require(allBackward.Count == 5);
            Require(allBackward.Select(i => i.ItemId).Distinct().Count() == 5);
            Require(!allBackward[0].Text!.Contains("sk-ant-") && !allBackward[0].Text!.Contains("ghp_") && allBackward[0].Text!.Contains("[REDACTED]"));
            Require(!allBackward[1].Text!.Contains("eyJhbGciOi") && allBackward[1].Text!.Contains("[REDACTED]"));
            Require(allBackward[2].Kind == "tool_use" && allBackward[2].Tool == "Bash");

            // Forward pagination produces the exact same 5 items in order
            var allForward = new List<TranscriptItem>();
            string? fCursor = null;
            do
            {
                var fp = await AgentTranscriptReader.ReadPageAsync("s-claude", "claude", claudePath, cursor: fCursor, limit: 2, direction: "forward", allowedRoots: roots);
                Require(fp.Status == "ok");
                allForward.AddRange(fp.Items);
                fCursor = fp.NextCursor;
            } while (fCursor is not null);
            Require(allForward.Count == 5 && allForward.Select(i => i.Text).SequenceEqual(allBackward.Select(i => i.Text)));

            // 5) Oversized line (> 1 MB) + oversized message (> 16 KB) + emoji surrogate safety
            var bigPath = Path.Combine(root, "big.jsonl");
            var hugeLine = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"" + new string('x', AgentTranscriptReader.MaxLineBytes + 2048) + "\"}}";
            var longMsg = string.Concat(Enumerable.Repeat("😀hello", 4000)); // > 16 KB UTF-8 with 4-byte surrogate pairs
            var longLine = JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = longMsg } });
            await File.WriteAllTextAsync(bigPath, hugeLine + "\n" + longLine + "\n");

            var bigPage = await AgentTranscriptReader.ReadPageAsync("s-big", "claude", bigPath, allowedRoots: roots);
            Require(bigPage.Status == "ok" && bigPage.SkippedInvalidLines == 1 && bigPage.Items.Count == 1);
            Require(bigPage.Items[0].Truncated && bigPage.Items[0].OriginalBytes > AgentTranscriptReader.MaxItemBytes);
            Require(Encoding.UTF8.GetByteCount(bigPage.Items[0].Text!) <= AgentTranscriptReader.MaxItemBytes);

            // 6) Oversized response (> 256 KB) capped by pagination
            var manyPath = Path.Combine(root, "many.jsonl");
            var sb = new StringBuilder();
            var chunk15k = new string('a', 15 * 1024);
            for (var i = 0; i < 25; i++)
                sb.AppendLine(JsonSerializer.Serialize(new { type = "assistant", uuid = $"m{i}", message = new { role = "assistant", content = chunk15k } }));
            await File.WriteAllTextAsync(manyPath, sb.ToString());
            var capped = await AgentTranscriptReader.ReadPageAsync("s-many", "claude", manyPath, limit: 50, direction: "forward", allowedRoots: roots);
            Require(capped.Status == "ok" && capped.Items.Count < 25 && capped.HasMore && capped.NextCursor is not null);

            // 7) Codex JSONL format
            var codexPath = Path.Combine(root, "codex.jsonl");
            await File.WriteAllTextAsync(codexPath, string.Join("\n", new[]
            {
                """{"type":"event_msg","timestamp":"2026-12-25T11:00:00Z","payload":{"type":"user_message","message":"Run checks"}}""",
                """{"type":"response_item","timestamp":"2026-12-25T11:00:01Z","payload":{"type":"function_call","name":"shell","arguments":"{\"cmd\":\"dotnet test\"}"}}""",
                """{"type":"response_item","timestamp":"2026-12-25T11:00:02Z","payload":{"type":"function_call_output","output":"ok"}}""",
                """{"type":"response_item","timestamp":"2026-12-25T11:00:03Z","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"All green"}]}}""",
            }) + "\n");
            var codexPage = await AgentTranscriptReader.ReadPageAsync("s-codex", "codex", codexPath, allowedRoots: roots);
            Require(codexPage.Status == "ok" && codexPage.Items.Count == 4);
            Require(codexPage.Items[0].Role == "user" && codexPage.Items[1].Kind == "tool_use" && codexPage.Items[2].Kind == "tool_result" && codexPage.Items[3].Text == "All green");

            // 8) Antigravity JSONL format
            var agyPath = Path.Combine(root, "agy.jsonl");
            await File.WriteAllTextAsync(agyPath, string.Join("\n", new[]
            {
                """{"role":"user","text":"Fix bug","ts":"2026-12-25T12:00:00Z"}""",
                """{"toolCall":{"name":"edit_file","args":{"TargetFile":"C:\\app\\Program.cs"}},"ts":"2026-12-25T12:00:01Z"}""",
                """{"role":"model","content":"Fixed it!","ts":"2026-12-25T12:00:05Z"}""",
            }) + "\n");
            var agyPage = await AgentTranscriptReader.ReadPageAsync("s-agy", "antigravity", agyPath, allowedRoots: roots);
            Require(agyPage.Status == "ok" && agyPage.Items.Count == 3);
            Require(agyPage.Items[0].Role == "user" && agyPage.Items[1].Kind == "tool_use" && agyPage.Items[1].Tool == "edit_file" && agyPage.Items[2].Role == "assistant");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    static void ReadOnlyModeGuards()
    {
        WpfTestApp.Run(app =>
        {
            var w = new NotchWindow { Offscreen = true };
            w.InitHandle();
            var hotkeys = new HotkeyService(w.Source);
            var fg = new ForegroundWatcher();
            var mod = new AgentsModule();
            try
            {
                var store = new SettingsStore { ReadOnly = true };
                var gs = store.Get<GeneralSettings>("general");
                var cards = new Registry<CardDescriptor>();
                var tabs = new Registry<TabDescriptor>();
                var sections = new Registry<SettingsSectionDescriptor>();
                var segments = new Registry<SegmentDescriptor>();
                var shortcuts = new Shortcuts(hotkeys, store);
                var sounds = new Sounds(store);
                var layout = new CardLayout(cards, gs);
                var shell = new ShellController(w, gs, store, shortcuts, fg, layout, tabs, sections, segments);
                var bus = new EventBus(app.Dispatcher);
                var created = 0;
                bus.Subscribe<AgentApprovalCreatedEvent>(_ => created++);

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
                    Consumers = new MyIsland.Core.Consumers.ConsumerRegistry(),
                    Diagnostic = true,
                };

                mod.Initialize(ctx);
                // Demo state is seeded; no pending approval listener is open and ReadOnly suppresses bus events.
                Require(mod.State.Sessions.Count > 0);
                Require(mod.GetPendingApprovals().Count == 0);
                Require(created == 0);
            }
            finally
            {
                mod.Dispose();
                fg.Dispose();
                w.Close();
            }
        });
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}

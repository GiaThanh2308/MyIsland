using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Agents;
using MyIsland.Modules.Notifications;

internal static class AgentTwoWayChecks
{
    public static void Run()
    {
        SafetyLockGuard();
        AntigravityPayloadParsingAndStdout();
        AntigravityHybridFallbackAndClassification();
        DuplexPipeRoundTripProcesses().GetAwaiter().GetResult();
        GlancePriorityAndThemeRendering();
    }

    static void SafetyLockGuard()
    {
        var guard = new ApprovalSafetyLock(shownAtMs: 10_000, lockMs: 700);
        Require(guard.IsLocked(10_000));
        Require(guard.IsLocked(10_699));
        Require(guard.RemainingMs(10_500) == 200);
        Require(!guard.IsLocked(10_700));
        Require(guard.RemainingMs(10_700) == 0);
        Require(!guard.IsLocked(12_000));
    }

    static void AntigravityPayloadParsingAndStdout()
    {
        // Antigravity PreToolUse run_command MUST NOT block (fire-and-forget Working only)
        using var runDoc = JsonDocument.Parse("""
            {
              "conversationId": "conv-123",
              "workspacePaths": ["C:\\work\\my-app"],
              "hookEventName": "PreToolUse",
              "lastUserInput": "Build the project",
              "toolCall": {
                "name": "run_command",
                "args": { "CommandLine": "dotnet build QNotch.sln" }
              }
            }
            """);
        var (agent1, evt1, wait1, bytes1) = AgentHook.BuildPayload(runDoc.RootElement, "antigravity");
        var ev1 = JsonSerializer.Deserialize<AgentEvent>(bytes1, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Require(agent1 == "antigravity" && evt1 == "PreToolUse" && !wait1 && !ev1.Wait);
        Require(ev1.Session == "conv-123" && ev1.Cwd == @"C:\work\my-app" && ev1.Tool == "run_command");
        Require(ev1.Summary == "run_command: dotnet build QNotch.sln" && ev1.Message is null);

        // Antigravity BeforeTool read_file (non-blocking Working only, read-only allowlisted)
        using var readDoc = JsonDocument.Parse("""
            {
              "conversationId": "conv-123",
              "cwd": "C:\\work\\my-app",
              "hookEventName": "BeforeTool",
              "toolCall": {
                "name": "read_file",
                "args": { "AbsolutePath": "C:\\work\\my-app\\AiTab.xaml.cs" }
              }
            }
            """);
        var (agent2, evt2, wait2, bytes2) = AgentHook.BuildPayload(readDoc.RootElement, "antigravity");
        var ev2 = JsonSerializer.Deserialize<AgentEvent>(bytes2, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Require(agent2 == "antigravity" && evt2 == "PreToolUse" && !wait2 && !ev2.Wait && ev2.Message is null);
        Require(ev2.Summary == "read_file: AiTab.xaml.cs");

        // Real PermissionRequest with run_command blocks for 2-way approval
        using var permDoc = JsonDocument.Parse("""
            {
              "conversationId": "conv-123",
              "cwd": "C:\\work\\my-app",
              "hookEventName": "PermissionRequest",
              "toolCall": {
                "name": "run_command",
                "args": { "CommandLine": "dotnet build QNotch.sln" }
              }
            }
            """);
        var (_, evtPerm, waitPerm, bytesPerm) = AgentHook.BuildPayload(permDoc.RootElement, "antigravity");
        var evPerm = JsonSerializer.Deserialize<AgentEvent>(bytesPerm, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Require(evtPerm == "PermissionRequest" && waitPerm && evPerm.Wait && evPerm.Message is not null);

        // Read-only safety allowlist: even PermissionRequest for read_file/grep_search/glob never prompts
        foreach (var roTool in new[] { "read_file", "view_file", "grep_search", "glob", "Read", "Grep", "Glob", "LS", "Search" })
        {
            Require(AgentHook.IsReadOnlyTool(roTool));
            using var roPerm = JsonDocument.Parse($$"""{"session_id":"s1","hook_event_name":"PermissionRequest","tool_name":"{{roTool}}"}""");
            var (_, _, roWait, _) = AgentHook.BuildPayload(roPerm.RootElement, "claude");
            Require(!roWait);
        }

        // AgentsModule state machine: PreToolUse/BeforeTool read_file -> Working & NO popup; PermissionRequest -> NeedsYou & popup
        var mod = new AgentsModule();
        mod.ApplyForTest(ev2); // PreToolUse read_file
        var sess = mod.State.Sessions.Single(s => s.Id == "conv-123");
        Require(sess.Status == AgentStatus.Working && mod.State.ActiveApproval is null);

        mod.ApplyForTest(ev1); // PreToolUse run_command
        Require(sess.Status == AgentStatus.Working && mod.State.ActiveApproval is null);

        mod.ApplyForTest(new AgentEvent("claude", "PermissionRequest", "conv-123", @"C:\work\my-app", "read", null, "read_file", 0, 0, DateTime.UtcNow.Ticks + 1));
        Require(sess.Status == AgentStatus.Working && mod.State.ActiveApproval is null);

        mod.ApplyForTest(new AgentEvent("claude", "PermissionRequest", "conv-123", @"C:\work\my-app", "Claude needs your permission to use Bash", "permission_prompt", "Bash", 0, 0, DateTime.UtcNow.Ticks + 2, Summary: "Bash: npm test", Wait: true, RequestId: "req-1"));
        Require(sess.Status == AgentStatus.NeedsYou && mod.State.ActiveApproval is { Summary: "Bash: npm test" });

        // Antigravity Stop with USER_CANCELED vs normal completion
        using var stopDoc = JsonDocument.Parse("""
            {
              "conversationId": "conv-123",
              "cwd": "C:\\work\\my-app",
              "hookEventName": "Stop",
              "terminationReason": "USER_CANCELED"
            }
            """);
        var (_, evt3, wait3, bytes3) = AgentHook.BuildPayload(stopDoc.RootElement, "antigravity");
        var ev3 = JsonSerializer.Deserialize<AgentEvent>(bytes3, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Require(evt3 == "Stop" && !wait3 && ev3.Type == "user_canceled");

        // Exact stdout formatting across all 3 agents (PreToolUse ask defaults to allow so Antigravity is never locked out)
        Require(AgentHook.FormatStdoutDecision("antigravity", "PreToolUse", "allow", null) == """{"decision":"allow"}""");
        Require(AgentHook.FormatStdoutDecision("antigravity", "PreToolUse", "deny", "Blocked")!.Contains("\"decision\":\"deny\""));
        Require(AgentHook.FormatStdoutDecision("antigravity", "PreToolUse", "ask", null) == """{"decision":"allow"}""");
        Require(AgentHook.FormatStdoutDecision("antigravity", "PermissionRequest", "ask", null) == """{"decision":"ask"}""");
        Require(AgentHook.FormatStdoutDecision("antigravity", "Stop", "ask", null) == "{}");

        Require(AgentHook.FormatStdoutDecision("claude", "PermissionRequest", "allow", null)!.Contains("\"behavior\":\"allow\""));
        Require(AgentHook.FormatStdoutDecision("claude", "PermissionRequest", "deny", "No")!.Contains("\"behavior\":\"deny\""));
        Require(AgentHook.FormatStdoutDecision("claude", "PermissionRequest", "ask", null) is null);

        Require(AgentHook.FormatStdoutDecision("codex", "PermissionRequest", "allow", null)!.Contains("\"behavior\":\"allow\""));
        Require(AgentHook.FormatStdoutDecision("codex", "PermissionRequest", "deny", "No")!.Contains("\"behavior\":\"deny\""));
        Require(AgentHook.FormatStdoutDecision("codex", "PermissionRequest", "ask", null) is null);
    }

    static void AntigravityHybridFallbackAndClassification()
    {
        Require(AntigravityWatch.IsAntigravityToast("electron.app.Antigravity", "Antigravity"));
        Require(AntigravityWatch.IsAntigravityToast("com.google.gemini.windows", "Gemini"));
        Require(!AntigravityWatch.IsAntigravityToast("Zalo.Desktop", "Zalo"));

        var needs = AntigravityWatch.ClassifyToast("Antigravity", "Waiting for your permission to run_command");
        Require(needs.Kind == AntigravityToastKind.NeedsYou);

        var done = AntigravityWatch.ClassifyToast("Antigravity", "Agent finished: Build MyIsland");
        Require(done.Kind == AntigravityToastKind.Done && done.Title == "Build MyIsland");

        Require(AntigravityWatch.MapDbStatus("CASCADE_RUN_STATUS_RUNNING") == AgentStatus.Working);
        Require(AntigravityWatch.MapDbStatus("CASCADE_RUN_STATUS_WAITING_FOR_USER") == AgentStatus.NeedsYou);
        Require(AntigravityWatch.MapDbStatus("CASCADE_RUN_STATUS_IDLE") == AgentStatus.Done);
        Require(string.Equals(AntigravityWatch.ParseWorkspacePath("""["file:///c%3A/qnotch-main"]"""), @"c:\qnotch-main", StringComparison.OrdinalIgnoreCase));
        Require(string.Equals(AntigravityWatch.ParseWorkspacePath("""["file:///c%3A/my%20repo/"]"""), @"c:\my repo", StringComparison.OrdinalIgnoreCase));
    }

    static async Task DuplexPipeRoundTripProcesses()
    {
        var exe = Path.Combine(Path.GetDirectoryName(typeof(AgentHook).Assembly.Location)!, "MyIsland.exe");
        Require(File.Exists(exe));
        var instance = "agents-2way-" + Guid.NewGuid().ToString("N");
        var pipeName = "MyIsland.Agents." + instance;

        async Task<(AgentEvent Received, string Stdout)> RunHookOverPipe(string[] hookArgs, string stdinJson, string replyDecision, bool viaCmd = false)
        {
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var acceptTask = server.WaitForConnectionAsync();

            ProcessStartInfo psi;
            if (viaCmd)
            {
                var cmdLine = AntigravityHooks.FormatCommand(exe);
                psi = new ProcessStartInfo("cmd.exe", $"/c {cmdLine}")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
            }
            else
            {
                psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (var a in hookArgs) psi.ArgumentList.Add(a);
            }
            psi.Environment["MYISLAND_INSTANCE"] = instance;

            using var proc = Process.Start(psi)!;
            await proc.StandardInput.WriteAsync(stdinJson);
            proc.StandardInput.Close();

            await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Require(!string.IsNullOrWhiteSpace(line));
            var ev = JsonSerializer.Deserialize<AgentEvent>(line!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

            if (ev.Wait)
            {
                var replyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { decision = replyDecision, reason = "Test reason" }) + "\n");
                await server.WriteAsync(replyBytes);
                await server.FlushAsync();
            }

            var stdout = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Require(proc.ExitCode == 0);
            return (ev, stdout.Trim());
        }

        // 1) Antigravity PreToolUse via cmd /c is non-blocking (fire-and-forget) and returns allow so Antigravity is never blocked
        var (evPre, outPre) = await RunHookOverPipe(
            ["agent", "antigravity"],
            """{"conversationId":"agy-1","workspacePaths":["C:\\code\\qnotch-main"],"hookEventName":"PreToolUse","toolCall":{"name":"read_file","args":{"AbsolutePath":"C:\\code\\qnotch-main\\AiTab.xaml.cs"}}}""",
            "allow",
            viaCmd: true);
        Require(evPre.Agent == "antigravity" && !evPre.Wait && evPre.Summary == "read_file: AiTab.xaml.cs");
        Require(outPre == """{"decision":"allow"}""");

        // 2) Antigravity PermissionRequest deny via cmd /c (2-way)
        var (evDeny, outDeny) = await RunHookOverPipe(
            ["agent", "antigravity"],
            """{"conversationId":"agy-2","cwd":"C:\\code\\qnotch-main","hookEventName":"PermissionRequest","toolCall":{"name":"edit_file","args":{"TargetFile":"C:\\code\\qnotch-main\\Program.cs"}}}""",
            "deny",
            viaCmd: true);
        Require(evDeny.Summary == "edit_file: Program.cs" && evDeny.Wait);
        Require(outDeny.Contains("\"decision\":\"deny\""));

        // 3) Claude Code PermissionRequest allow
        var (evClaude, outClaude) = await RunHookOverPipe(
            ["agent"],
            """{"hook_event_name":"PermissionRequest","session_id":"claude-1","cwd":"C:\\code\\api","tool_name":"Bash","tool_input":{"command":"npm test"}}""",
            "allow");
        Require(evClaude.Agent == "claude" && evClaude.Wait && evClaude.Summary == "Bash: npm test");
        Require(outClaude.Contains("\"behavior\":\"allow\""));

        // 4) Codex PermissionRequest deny
        var (evCodex, outCodex) = await RunHookOverPipe(
            ["agent", "codex"],
            """{"hook_event_name":"PermissionRequest","session_id":"codex-1","cwd":"C:\\code\\ui","tool_name":"Bash","tool_input":{"command":"rm -rf tmp"}}""",
            "deny");
        Require(evCodex.Agent == "codex" && evCodex.Wait && evCodex.Summary == "Bash: rm -rf tmp");
        Require(outCodex.Contains("\"behavior\":\"deny\""));
    }

    static void GlancePriorityAndThemeRendering()
    {
        try
        {
            WpfTestApp.Run(app =>
            {
                foreach (var theme in new[] { ThemeChoice.Dark, ThemeChoice.Light })
                {
                    app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"pack://application:,,,/MyIsland;component/Theme/Theme.{theme}.xaml") };

                    var agentState = new AgentsState();
                    var module = new AgentsModule();
                    var agentGlance = AgentsViews.Glance(module, agentState);

                    var notifyState = new NotificationsState();
                    var chatMorph = NotificationSegments.MorphAlert(notifyState);

                    // Initially collapsed, Default priority
                    Require(agentGlance.Visibility == Visibility.Collapsed);
                    Require(GlanceSlot.GetPriority(agentGlance) == GlancePriority.Default);

                    // ChatPopup active -> MorphAlert displays message with ChatPopup (10) priority
                    notifyState.Toast = new Note { Id = "c1", App = "Zalo", Title = "Minh Anh", Body = "Hello", IsChatMessage = true, Priority = GlancePriority.ChatPopup };
                    chatMorph.Measure(new Size(388, 140));
                    Require(chatMorph.DesiredSize.Width > 0 && chatMorph.DesiredSize.Height > 0);
                    Require(GlancePriority.AgentPriority > notifyState.Toast.Priority);

                    // Agent Situation A active -> priority AgentPriority (20) > ChatPopup (10)
                    var session = new AgentSession("s1") { Agent = "antigravity", Cwd = @"C:\code\qnotch-main", Status = AgentStatus.NeedsYou };
                    agentState.ActiveApproval = new AgentApprovalRequest
                    {
                        RequestId = "r1",
                        Session = session,
                        Agent = "antigravity",
                        Project = "qnotch-main",
                        Summary = "run_command: dotnet build",
                        CanRespond2Way = true,
                        SafetyLock = new ApprovalSafetyLock(Environment.TickCount64, 700),
                    };
                    agentState.ApprovalButtonsEnabled = false;
                    Require(agentGlance.Visibility == Visibility.Visible);
                    Require(GlanceSlot.GetPriority(agentGlance) == GlancePriority.AgentPriority);
                    Require(GlanceSlot.GetPriority(agentGlance) > notifyState.Toast.Priority);
                    Require(GlanceSlot.GetSuppressHoverOpen(agentGlance));

                    // Verify shell priority selection keeps AgentPriority visible over Default Glance segments
                    var segments = new[] { agentGlance };
                    var max = segments.Where(s => s.Visibility == Visibility.Visible).Max(GlanceSlot.GetPriority);
                    Require(max == GlancePriority.AgentPriority);
                    var shown = segments.Where(s => s.Visibility == Visibility.Visible && GlanceSlot.GetPriority(s) == max).ToList();
                    Require(shown.Count == 1 && ReferenceEquals(shown[0], agentGlance));

                    // Verify locked Allow/Deny buttons are disabled while Focus remains enabled
                    agentGlance.Measure(new Size(740, 200));
                    agentGlance.Arrange(new Rect(0, 0, Math.Min(740, agentGlance.DesiredSize.Width), agentGlance.DesiredSize.Height));
                    agentGlance.UpdateLayout();
                    var buttonsLocked = Descendants<Button>(agentGlance).Where(b => b.Visibility == Visibility.Visible).ToList();
                    Require(buttonsLocked.Any(b => AutomationProperties.GetName(b) == Loc.T("glance.agents.allow") && !b.IsEnabled));
                    Require(buttonsLocked.Any(b => AutomationProperties.GetName(b) == Loc.T("glance.agents.deny") && !b.IsEnabled));
                    Require(buttonsLocked.Any(b => AutomationProperties.GetName(b) == Loc.T("glance.agents.open_window") && b.IsEnabled));

                    // Unlock after 700ms and verify layout & accessible names
                    agentState.ApprovalButtonsEnabled = true;
                    agentGlance.Measure(new Size(740, 200));
                    agentGlance.Arrange(new Rect(0, 0, Math.Min(740, agentGlance.DesiredSize.Width), agentGlance.DesiredSize.Height));
                    agentGlance.UpdateLayout();
                    Require(agentGlance.DesiredSize.Width <= 700 && agentGlance.DesiredSize.Height > 30);
                    var buttonsUnlocked = Descendants<Button>(agentGlance).Where(b => b.Visibility == Visibility.Visible).ToList();
                    Require(buttonsUnlocked.All(b => !string.IsNullOrWhiteSpace(AutomationProperties.GetName(b))));
                    Require(buttonsUnlocked.Any(b => AutomationProperties.GetName(b) == Loc.T("glance.agents.allow") && b.IsEnabled));
                    Require(buttonsUnlocked.Any(b => AutomationProperties.GetName(b) == Loc.T("glance.agents.deny") && b.IsEnabled));

                    // Situation B: Done popup rendering
                    agentState.ActiveApproval = null;
                    agentState.ActiveDone = new AgentDoneNotice(session, "Antigravity", "qnotch-main", "Hoàn thành build", DateTime.UtcNow);
                    Require(agentGlance.Visibility == Visibility.Visible && GlanceSlot.GetPriority(agentGlance) == GlancePriority.AgentPriority);
                    agentGlance.Measure(new Size(740, 200));
                    agentGlance.Arrange(new Rect(0, 0, Math.Min(740, agentGlance.DesiredSize.Width), agentGlance.DesiredSize.Height));
                    agentGlance.UpdateLayout();
                    Require(agentGlance.DesiredSize.Width <= 700 && agentGlance.DesiredSize.Height > 30);
                    Require(Descendants<Button>(agentGlance).Where(b => b.Visibility == Visibility.Visible).All(b => !string.IsNullOrWhiteSpace(AutomationProperties.GetName(b))));
                }
            });
        }
        catch (Exception ex) { throw new InvalidOperationException("Glance rendering/priority check failed", ex); }
    }

    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}

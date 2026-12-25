using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MyIsland.Modules.Agents;

/// <summary>The pipe both ends agree on. <c>MYISLAND_INSTANCE</c> keeps parallel test runs apart, like the notify pipe.</summary>
internal static class AgentWire
{
    public static string PipeName => "MyIsland.Agents" + (Environment.GetEnvironmentVariable("MYISLAND_INSTANCE") is { Length: > 0 } s ? "." + s : "");
}

/// <summary>
/// <c>MyIsland.exe agent [codex|antigravity] [--wait]</c>: the hook Claude Code, Codex, or Antigravity runs on every session event.
/// Reads the event JSON from stdin, sends one line over the named pipe to the running instance, waits for a 2-way Allow/Deny/Ask
/// decision when <c>Wait</c> is set, writes the agent-specific decision JSON to stdout, and exits. Runs from Program.Main before WPF
/// starts, so it must not touch any WPF or shell type. Always exits 0: a hook must never break the agent.
/// </summary>
internal static class AgentHook
{
    const int MaxMessage = 200;
    const int MaxSummary = 220;
    const int ReplyTimeoutMs = 295_000;

    static readonly HashSet<string> ReadOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "view_file", "view_file_outline", "view_code_item", "list_dir", "find_by_name", "grep_search", "glob",
        "command_status", "read_terminal", "read_url_content", "search_web", "list_resources", "read_resource",
        "Read", "Grep", "Glob", "LS", "Search", "WebSearch", "WebFetch", "ViewFile", "ListDir", "GrepSearch",
    };

    static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public static int Run(string[] args)
    {
        var agentHint = args.FirstOrDefault(a => a is "codex" or "antigravity" or "claude");
        var forceWait = args.Contains("--wait", StringComparer.OrdinalIgnoreCase);
        var parsedAgent = agentHint ?? "claude";
        var evt = "";
        var wait = false;

        try
        {
            using var input = JsonDocument.Parse(Console.OpenStandardInput());
            var root = input.RootElement;
            (parsedAgent, evt, wait, var line) = BuildPayload(root, agentHint, forceWait);

            if (!PipeExists(AgentWire.PipeName))
            {
                WriteStdout(parsedAgent, evt, "ask", null);
                return 0;
            }

            using var pipe = new NamedPipeClientStream(".", AgentWire.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(500);
            pipe.Write(line);
            pipe.Flush();

            if (!wait)
            {
                WriteStdout(parsedAgent, evt, "ask", null);
                return 0;
            }

            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var readTask = reader.ReadLineAsync();
            var replyLine = readTask.Wait(ReplyTimeoutMs) ? readTask.Result : null;
            var reply = string.IsNullOrWhiteSpace(replyLine) ? null : JsonSerializer.Deserialize<AgentDecisionReply>(replyLine, WireJson);
            WriteStdout(parsedAgent, evt, reply?.Decision ?? "ask", reply?.Reason, reply?.Answers);
        }
        catch
        {
            WriteStdout(parsedAgent, evt, "ask", null);
        }
        return 0;
    }

    static bool PipeExists(string name)
    {
        // Avoid File.Exists(\\.\pipe\...), which can open and drop a client handle on NPFS.
        try { return Directory.EnumerateFiles(@"\\.\pipe\", name).Any(); }
        catch { return true; }
    }

    internal static bool IsReadOnlyTool(string? tool) => !string.IsNullOrWhiteSpace(tool) && ReadOnlyTools.Contains(tool.Trim());

    internal static (string Agent, string Event, bool Wait, byte[] Line) BuildPayload(JsonElement e, string? agentHint, bool forceWait = false)
    {
        string? Str(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var isAntigravity = agentHint == "antigravity"
            || (agentHint is null && (Str(e, "conversationId") is not null || Str(e, "hookEventName") is not null || e.TryGetProperty("toolCall", out _)));
        var agent = agentHint == "codex" ? "codex" : isAntigravity ? "antigravity" : "claude";

        var rawEvt = Str(e, "hook_event_name") ?? Str(e, "hookEventName") ?? "";
        var evt = NormalizeEvent(rawEvt);
        var session = Str(e, "session_id") ?? Str(e, "conversationId") ?? "";
        var cwd = Str(e, "cwd") ?? FirstArrayString(e, "workspacePaths") ?? "";

        string? tool = Str(e, "tool_name");
        JsonElement toolArgs = default;
        if (tool is null && e.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
        {
            tool = Str(tc, "name");
            tc.TryGetProperty("args", out toolArgs);
        }
        else if (e.TryGetProperty("tool_input", out var ti))
        {
            toolArgs = ti;
        }

        var message = Str(e, "message");
        AgentQuestionItem[]? questions = null;
        if (tool is "AskUserQuestion" or "ask_question" or "ask_user")
        {
            questions = ExtractQuestions(toolArgs);
            if (questions is { Length: > 0 } && string.IsNullOrWhiteSpace(message))
                message = questions[0].Prompt;
        }

        var type = Str(e, "notification_type") ?? Str(e, "type");
        if (agent == "codex" && evt == "PermissionRequest") type ??= "permission_prompt";
        else if (agent == "codex" && evt == "Interrupt") (evt, type) = ("Notification", "idle_prompt");
        else if (agent == "antigravity" && evt == "Stop" && string.Equals(Str(e, "terminationReason"), "USER_CANCELED", StringComparison.OrdinalIgnoreCase))
            type = "user_canceled";

        var isReadOnly = IsReadOnlyTool(tool);
        var isPermissionNotification = evt == "Notification"
            && (string.Equals(type, "permission_prompt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "ToolPermission", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "elicitation_dialog", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "approval_requested", StringComparison.OrdinalIgnoreCase));

        var summary = FormatToolSummary(tool, toolArgs, message);
        if (message is null && !isReadOnly && (evt == "PermissionRequest" || isPermissionNotification))
            message = summary ?? (tool is not null ? $"{DisplayName(agent)} needs your permission to use {tool}" : $"{DisplayName(agent)} needs your confirmation");
        if (message?.Length > MaxMessage) message = message[..MaxMessage] + "…";

        var title = evt is "PreInvocation" or "SessionStart" or "UserPromptSubmit" ? TrimTitle(Str(e, "lastUserInput")) : null;
        // PreToolUse / BeforeTool must never block or open an approval prompt (fire-and-forget Working status only).
        var wait = !isReadOnly && (evt == "PermissionRequest" || (forceWait && evt != "PreToolUse"));
        var reqId = wait ? Guid.NewGuid().ToString("N") : null;

        var agentPid = AgentNative.AgentProcess(Environment.ProcessId);
        var transcript = agent == "claude" ? Str(e, "transcript_path") : Str(e, "transcriptPath");
        var link = AppLink(agent, session, agentPid);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("agent", agent);
            w.WriteString("event", evt);
            w.WriteString("session", session);
            w.WriteString("cwd", cwd);
            if (transcript is not null) w.WriteString("transcript", transcript);
            if (message is not null) w.WriteString("message", message);
            if (summary is not null) w.WriteString("summary", summary);
            if (title is not null) w.WriteString("title", title);
            if (type is not null) w.WriteString("type", type);
            if (tool is not null) w.WriteString("tool", tool);
            if (questions is { Length: > 0 })
            {
                w.WritePropertyName("questions");
                JsonSerializer.Serialize(w, questions, WireJson);
            }
            if (wait) w.WriteBoolean("wait", true);
            if (reqId is not null) w.WriteString("requestId", reqId);
            if (agentPid > 0) w.WriteNumber("pid", agentPid);
            w.WriteNumber("hwnd", (long)AgentNative.Window(agentPid > 0 ? agentPid : Environment.ProcessId));
            if (link is not null) w.WriteString("link", link);
            w.WriteNumber("at", DateTime.UtcNow.Ticks);
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return (agent, evt, wait, ms.ToArray());
    }

    static string NormalizeEvent(string raw) => raw switch
    {
        "BeforeTool" => "PreToolUse",
        "AfterTool" => "PostToolUse",
        "BeforeAgent" => "PreInvocation",
        "AfterAgent" => "Stop",
        "approval_requested" => "PermissionRequest",
        _ => raw,
    };

    internal static string DisplayName(string agent) => agent switch
    {
        "codex" => "Codex",
        "antigravity" => "Antigravity",
        "claude" => "Claude",
        _ => agent,
    };

    static string? FirstArrayString(JsonElement root, string prop)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) return s;
        return null;
    }

    static string? TrimTitle(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var clean = CollapseWhitespace(input);
        return clean.Length > 80 ? clean[..80] + "…" : clean;
    }

    internal static string? FormatToolSummary(string? tool, JsonElement args, string? message)
    {
        if (string.IsNullOrWhiteSpace(tool))
            return string.IsNullOrWhiteSpace(message) ? null : CollapseWhitespace(message);

        string? detail = null;
        if (args.ValueKind == JsonValueKind.Object)
        {
            detail = FirstArg(args, "CommandLine", "command", "cmd")
                ?? ShortPath(FirstArg(args, "TargetFile", "AbsolutePath", "file_path", "path", "Path", "DirectoryPath", "SearchPath"))
                ?? FirstArg(args, "Url", "url", "Query", "query", "question");
            if (detail is null && args.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array && qs.GetArrayLength() > 0
                && qs[0].TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.String)
                detail = q.GetString();
        }
        if (string.IsNullOrWhiteSpace(detail) && !string.IsNullOrWhiteSpace(message) && tool is "AskUserQuestion" or "ask_question" or "ask_user")
            detail = message;

        var text = string.IsNullOrWhiteSpace(detail) ? tool : $"{tool}: {CollapseWhitespace(detail)}";
        return text.Length > MaxSummary ? text[..MaxSummary] + "…" : text;
    }

    static string? FirstArg(JsonElement args, params string[] names)
    {
        foreach (var n in names)
            if (args.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s;
        return null;
    }

    static string? ShortPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim().TrimEnd('\\', '/');
        var file = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(file) ? trimmed : file;
    }

    static string CollapseWhitespace(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static AgentQuestionItem[]? ExtractQuestions(JsonElement toolArgs)
    {
        if (toolArgs.ValueKind != JsonValueKind.Object || !toolArgs.TryGetProperty("questions", out var qs) || qs.ValueKind != JsonValueKind.Array)
            return null;

        string? S(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string Cap(string? s, int max) => string.IsNullOrWhiteSpace(s) ? "" : s.Trim() is var t && t.Length > max ? t[..max] + "…" : t;

        var list = new List<AgentQuestionItem>();
        var idx = 0;
        foreach (var q in qs.EnumerateArray())
        {
            if (q.ValueKind != JsonValueKind.Object) continue;
            if (list.Count >= 8) break;
            idx++;
            var prompt = Cap(S(q, "question") ?? S(q, "prompt"), 400);
            if (prompt.Length == 0) continue;
            var id = Cap(S(q, "id"), 48);
            if (id.Length == 0) id = $"q{idx}";
            var header = Cap(S(q, "header"), 80);
            var multi = q.TryGetProperty("multiSelect", out var ms) && ms.ValueKind == JsonValueKind.True
                || q.TryGetProperty("multi_select", out var ms2) && ms2.ValueKind == JsonValueKind.True;
            var allowOther = !(q.TryGetProperty("allowOther", out var ao) && ao.ValueKind == JsonValueKind.False
                || q.TryGetProperty("allow_other", out var ao2) && ao2.ValueKind == JsonValueKind.False);

            var options = new List<AgentQuestionOption>();
            if (q.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in opts.EnumerateArray())
                {
                    if (options.Count >= 12) break;
                    if (opt.ValueKind == JsonValueKind.String && Cap(opt.GetString(), 160) is { Length: > 0 } labelOnly)
                    {
                        options.Add(new AgentQuestionOption(labelOnly));
                    }
                    else if (opt.ValueKind == JsonValueKind.Object && Cap(S(opt, "label"), 160) is { Length: > 0 } label)
                    {
                        var desc = Cap(S(opt, "description"), 240);
                        options.Add(new AgentQuestionOption(label, desc.Length > 0 ? desc : null));
                    }
                }
            }
            list.Add(new AgentQuestionItem(id, header, prompt, multi, allowOther, options));
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    /// <summary>Formats and writes the agent-expected decision JSON to stdout. Exposed internally for deterministic testing.</summary>
    internal static string? FormatStdoutDecision(string agent, string evt, string decision, string? reason, IReadOnlyList<AgentQuestionAnswer>? answers = null)
    {
        var norm = decision.ToLowerInvariant();
        if (agent == "antigravity")
        {
            if (evt == "PreToolUse")
            {
                return norm switch
                {
                    "deny" => JsonSerializer.Serialize(new { decision = "deny", reason = reason ?? "Denied from MyIsland" }),
                    // Safety fallback: never block or lock out Antigravity if an older hooks.json still invokes PreToolUse/BeforeTool.
                    _ => """{"decision":"allow"}""",
                };
            }
            if (evt == "PermissionRequest")
            {
                return norm switch
                {
                    "allow" => """{"decision":"allow"}""",
                    "deny" => JsonSerializer.Serialize(new { decision = "deny", reason = reason ?? "Denied from MyIsland" }),
                    _ => """{"decision":"ask"}""",
                };
            }
            return "{}";
        }

        // Claude Code & Codex PermissionRequest / PreToolUse stdout JSON
        if (norm is not ("allow" or "deny")) return null; // "ask": exit 0 with empty stdout so native prompt appears

        if (evt == "PreToolUse")
        {
            return norm == "allow"
                ? """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"allow"}}"""
                : JsonSerializer.Serialize(new { hookSpecificOutput = new { hookEventName = "PreToolUse", permissionDecision = "deny", permissionDecisionReason = reason ?? "Denied from MyIsland" } });
        }

        if (norm == "allow" && answers is { Count: > 0 })
        {
            var answerMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var a in answers)
            {
                if (string.IsNullOrWhiteSpace(a.QuestionId)) continue;
                var value = !string.IsNullOrWhiteSpace(a.OtherText)
                    ? a.OtherText!.Trim()
                    : string.Join(", ", (a.SelectedLabels ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                if (value.Length > 0) answerMap[a.QuestionId] = value;
            }
            if (answerMap.Count > 0)
            {
                return JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        hookEventName = "PermissionRequest",
                        decision = new
                        {
                            behavior = "allow",
                            updatedInput = new { answers = answerMap },
                        },
                    },
                });
            }
        }

        return norm == "allow"
            ? """{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}"""
            : JsonSerializer.Serialize(new { hookSpecificOutput = new { hookEventName = "PermissionRequest", decision = new { behavior = "deny", message = reason ?? "Denied from MyIsland" } } });
    }

    static void WriteStdout(string agent, string evt, string decision, string? reason, IReadOnlyList<AgentQuestionAnswer>? answers = null)
    {
        var json = FormatStdoutDecision(agent, evt, decision, reason, answers);
        if (json is null) return;
        using var stdout = Console.OpenStandardOutput();
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        stdout.Write(bytes);
        stdout.Flush();
    }

    /// <summary>
    /// A link that opens the session in the app it runs in. Checked character by character: the button hands this string to the shell.
    /// </summary>
    static string? AppLink(string agent, string session, int pid)
    {
        if (pid <= 0 || agent == "antigravity") return null;
        var (parent, path) = AgentNative.PathInfo((uint)pid);
        if (agent == "codex")
            return Guid.TryParseExact(session, "D", out _) && path.Contains(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) ? "codex://threads/" + session : null;
        var app = AgentNative.PathInfo(parent).Path;
        if (!Path.GetFileName(app).Equals("claude.exe", StringComparison.OrdinalIgnoreCase) || app.Equals(path, StringComparison.OrdinalIgnoreCase)) return null;
        var id = Environment.GetEnvironmentVariable("CLAUDE_CODE_HOST_SESSION_ID");
        if (id is not { Length: > 6 and <= 70 } || !id.StartsWith("local_", StringComparison.Ordinal) || id.AsSpan(6).ContainsAnyExcept(UrlSafe)) return null;
        return "claude://code/continue?session=" + id;
    }

    static readonly System.Buffers.SearchValues<char> UrlSafe = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-");
}

/// <summary>Process tree and window lookups: which ancestor is the agent, and which window its "Show" / "Focus" button brings forward.</summary>
internal static class AgentNative
{
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const int GWL_EXSTYLE = -20, GW_OWNER = 4, SW_RESTORE = 9, SW_SHOW = 5;
    const long WS_EX_TOOLWINDOW = 0x80;

    delegate bool EnumProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, nint lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] static extern int GetWindowTextLengthW(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, nint pfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(nint hWinEventHook);

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION { public nint ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, ParentPid; }

    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(nint process, int flags, StringBuilder name, ref int size);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int cls, ref PROCESS_BASIC_INFORMATION info, int size, out int returned);

    /// <summary>
    /// The nearest ancestor of <paramref name="pid"/> that is the agent (<c>claude.exe</c>, <c>codex.exe</c>, <c>node.exe</c>,
    /// <c>language_server.exe</c>, <c>antigravity.exe</c>, or <c>agy.exe</c>). 0 when there is none within a few hops.
    /// </summary>
    public static int AgentProcess(int pid)
    {
        var id = (uint)pid;
        for (var hop = 0; hop < 8 && id > 4; hop++)
        {
            var (parent, name) = Info(id);
            if (hop > 0 && name is "claude.exe" or "codex.exe" or "node.exe" or "language_server.exe" or "antigravity.exe" or "agy.exe")
                return (int)id;
            id = parent;
        }
        return 0;
    }

    public static (uint Parent, string Name) Info(uint pid)
    {
        var (parent, path) = PathInfo(pid);
        return (parent, Path.GetFileName(path).ToLowerInvariant());
    }

    /// <summary>Parent pid and full exe path, (0, "") when the process is gone or out of reach.</summary>
    public static (uint Parent, string Path) PathInfo(uint pid)
    {
        var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (p == 0) return (0, "");
        try
        {
            var info = new PROCESS_BASIC_INFORMATION();
            var parent = NtQueryInformationProcess(p, 0, ref info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0 ? (uint)info.ParentPid : 0;
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return (parent, QueryFullProcessImageNameW(p, 0, sb, ref size) ? sb.ToString() : "");
        }
        finally { CloseHandle(p); }
    }

    /// <summary>The main window of <paramref name="pid"/> or of its nearest ancestor that has one: the terminal or editor the agent runs in.</summary>
    public static nint Window(int pid)
    {
        var id = (uint)pid;
        for (var hop = 0; hop < 8 && id > 4; hop++)
        {
            var h = MainWindow(id);
            if (h != 0) return h;
            id = Info(id).Parent;
        }
        return 0;
    }

    static nint MainWindow(uint pid)
    {
        nint found = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner != pid || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != 0 || GetWindowTextLengthW(h) == 0) return true;
            if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            found = h;
            return false;
        }, 0);
        return found;
    }

    /// <summary>Finds a visible top-level window for <paramref name="agent"/> when no cached HWND is available or valid.</summary>
    public static nint FindAppWindow(string agent, string cwd)
    {
        string[] procs = agent switch
        {
            "antigravity" => ["antigravity.exe", "agy.exe"],
            "codex" => ["codex.exe", "windowsterminal.exe", "code.exe"],
            _ => ["claude.exe", "windowsterminal.exe", "code.exe"],
        };
        var folder = string.IsNullOrWhiteSpace(cwd) ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd));
        nint best = 0;
        var bestScore = 0;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != 0) return true;
            var len = GetWindowTextLengthW(h);
            if (len <= 0 || (GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid <= 4) return true;
            var (_, name) = Info(pid);
            if (!procs.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;

            var score = 10;
            if (folder.Length > 0)
            {
                var sb = new StringBuilder(Math.Min(len + 1, 256));
                GetWindowTextW(h, sb, sb.Capacity);
                if (sb.ToString().Contains(folder, StringComparison.OrdinalIgnoreCase)) score = 100;
            }
            if (score > bestScore)
            {
                bestScore = score;
                best = h;
                if (score == 100) return false;
            }
            return true;
        }, 0);
        return best;
    }

    public static bool IsWindowValid(nint hwnd) => hwnd != 0 && IsWindow(hwnd);

    /// <summary>True when <paramref name="fgHwnd"/> belongs to the agent's window or process (for auto-closing manual IDE approvals).</summary>
    public static bool MatchesWindowOrAgent(nint fgHwnd, nint sessionWindow, int sessionPid, string agent)
    {
        if (fgHwnd == 0) return false;
        if (sessionWindow != 0 && fgHwnd == sessionWindow) return true;
        GetWindowThreadProcessId(fgHwnd, out var fgPid);
        if (fgPid <= 4) return false;
        if (sessionWindow != 0 && IsWindow(sessionWindow))
        {
            GetWindowThreadProcessId(sessionWindow, out var winPid);
            if (winPid == fgPid) return true;
        }
        if (sessionPid > 0 && fgPid == (uint)sessionPid) return true;
        if (agent == "antigravity")
        {
            var (_, procName) = Info(fgPid);
            if (procName is "antigravity.exe" or "agy.exe") return true;
        }
        return false;
    }

    /// <summary>Call from a click handler: Windows lets the process that received the last input set the foreground window.</summary>
    public static bool Focus(nint hwnd)
    {
        if (!IsWindow(hwnd)) return false;
        ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
        return SetForegroundWindow(hwnd);
    }

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003, WINEVENT_OUTOFCONTEXT = 0x0000;
    public static nint HookForeground(nint callbackPtr) =>
        SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, callbackPtr, 0, 0, WINEVENT_OUTOFCONTEXT);
    public static void UnhookForeground(nint hook) { if (hook != 0) UnhookWinEvent(hook); }
}

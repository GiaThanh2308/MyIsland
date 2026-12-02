using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Modules.Agents;

/// <summary>
/// Agent hook files and what they say, against temporary folders only: never ~/.claude, ~/.claude-*, ~/.codex or ~/.gemini.
/// Verifies Claude Code exec form + synchronous PermissionRequest, Codex Write-Output upgrade, Antigravity hooks.json named entries
/// + .bak backups, user-hook preservation, and waiting/receiving texts.
/// </summary>
static class AgentChecks
{
    const string Exe = @"C:\Apps\MyIsland\MyIsland.exe", Other = @"D:\Old Copy\MyIsland.exe";
    const string Legacy = "\"C:/Apps/MyIsland/MyIsland.exe\" agent", LegacyOther = "\"D:/Old Copy/MyIsland.exe\" agent";

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "myisland-agents-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            ExecForm(Dir(root, "exec"));
            LegacyForm(Dir(root, "legacy"));
            OtherCopies(Dir(root, "other"));
            UsersOwnHooks(Dir(root, "own"));
            CodexHooksCheck(Dir(root, "codex"));
            AntigravityHooksCheck(Dir(root, "antigravity"));
            AntigravityGeminiSettingsCheck(Dir(root, "gemini"));
        }
        finally { Directory.Delete(root, true); }
        Texts();
        SeenState();
    }

    static string Dir(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;

    static ClaudeHooks Hooks(string dir, string exe = Exe) => new(dir, "Default", exe);

    static JsonObject Read(string dir, string file = "settings.json") => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, file)))!;

    static void Write(string dir, string json, string file = "settings.json") => File.WriteAllText(Path.Combine(dir, file), json);

    /// <summary>Every hook of ours in a Claude settings.json: (event, hook, group).</summary>
    static List<(string Event, JsonObject Hook, JsonObject Group)> Ours(JsonObject root) =>
        ((JsonObject)root["hooks"]!).SelectMany(e => ((JsonArray)e.Value!).OfType<JsonObject>().SelectMany(g => ((JsonArray)g["hooks"]!).OfType<JsonObject>().Select(h => (e.Key, h, g))))
            .Where(x => (x.h["command"]!.GetValue<string>() + " " + string.Join(' ', (x.h["args"] as JsonArray)?.Select(a => a!.GetValue<string>()) ?? [])).Contains("MyIsland.exe", StringComparison.OrdinalIgnoreCase))
            .ToList();

    static string LegacyFile(string command) => $$"""
        { "hooks": {
            "SessionStart": [ { "hooks": [ { "type": "command", "command": {{JsonSerializer.Serialize(command)}}, "async": true } ] } ],
            "PreToolUse": [ { "matcher": "*", "hooks": [ { "type": "command", "command": {{JsonSerializer.Serialize(command)}}, "async": true } ] } ]
        } }
        """;

    /// <summary>All seven legacy events, as a pre-Chặng-2 connection of <paramref name="command"/> would have them.</summary>
    static string FullLegacyFile(string command, string? own = null)
    {
        var events = new[] { "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Notification", "Stop", "SessionEnd" };
        var hooks = new JsonObject();
        foreach (var e in events)
        {
            var group = new JsonObject { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command, ["async"] = true }) };
            if (e is "PreToolUse" or "PostToolUse") group.Insert(0, "matcher", "*");
            hooks[e] = new JsonArray(group);
        }
        if (own is not null) ((JsonArray)hooks["Stop"]!).Add(new JsonObject { ["hooks"] = new JsonArray(JsonNode.Parse(own)) });
        return new JsonObject { ["theme"] = "dark", ["hooks"] = hooks }.ToJsonString();
    }

    static void ExecForm(string dir)
    {
        var h = Hooks(dir);
        h.Connect();
        var ours = Ours(Read(dir));
        Require(ours.Count == 8 && h.Check().Status == HookStatus.Connected);
        foreach (var (evt, hook, group) in ours)
        {
            Require(hook["command"]!.GetValue<string>() == "C:/Apps/MyIsland/MyIsland.exe");
            Require(hook["args"] is JsonArray { Count: 1 } args && args[0]!.GetValue<string>() == "agent");
            Require(hook["type"]!.GetValue<string>() == "command");
            if (evt == "PermissionRequest")
                Require(hook["async"] is null && hook["timeout"]!.GetValue<int>() == 300);
            else
                Require(hook["async"]!.GetValue<bool>());
            Require((group["matcher"]?.GetValue<string>() == "*") == (evt is "PreToolUse" or "PostToolUse" or "PermissionRequest"));
        }
        // Connect again does not add a second set, and creates .bak when file already existed.
        h.Connect();
        Require(Ours(Read(dir)).Count == 8);
        Require(File.Exists(Path.Combine(dir, "settings.json.bak")));
        h.Disconnect();
        Require(h.Check().Status == HookStatus.NotInstalled && Read(dir)["hooks"] is JsonObject { Count: 0 });
    }

    static void LegacyForm(string dir)
    {
        var h = Hooks(dir);
        Write(dir, FullLegacyFile(Legacy));
        Require(h.Check().Status == HookStatus.Connected);
        Require(h.Upgrade());
        Require(File.Exists(Path.Combine(dir, "settings.json.bak")));
        var ours = Ours(Read(dir));
        Require(ours.Count == 8 && ours.All(o => o.Hook["args"] is JsonArray && o.Hook["command"]!.GetValue<string>() == "C:/Apps/MyIsland/MyIsland.exe"));
        Require(Read(dir)["theme"]!.GetValue<string>() == "dark" && h.Check().Status == HookStatus.Connected);
        Require(!h.Upgrade());

        Write(dir, FullLegacyFile(Legacy));
        h.Disconnect();
        Require(h.Check().Status == HookStatus.NotInstalled && Ours(Read(dir)).Count == 0);

        Write(dir, FullLegacyFile(Legacy));
        h.Connect();
        Require(Ours(Read(dir)).Count == 8 && Ours(Read(dir)).All(o => o.Hook["args"] is JsonArray));

        Write(dir, LegacyFile(Legacy));
        var before = File.ReadAllText(Path.Combine(dir, "settings.json"));
        Require(h.Check().Status == HookStatus.NotInstalled && !h.Upgrade() && File.ReadAllText(Path.Combine(dir, "settings.json")) == before);
        var empty = Hooks(Dir(Path.GetDirectoryName(dir)!, "missing"));
        Require(empty.Check().Status == HookStatus.NotInstalled && !empty.Upgrade() && !File.Exists(empty.FilePath));
    }

    static void OtherCopies(string dir)
    {
        var h = Hooks(dir);
        foreach (var other in new[] { LegacyOther, null })
        {
            if (other is null) { Hooks(dir, Other).Connect(); } else Write(dir, FullLegacyFile(other));
            var (status, detail) = h.Check();
            Require(status == HookStatus.OtherCopy && detail.Replace('\\', '/') == "D:/Old Copy/MyIsland.exe");
            Require(!h.Upgrade());
            h.Connect();
            Require(h.Check().Status == HookStatus.Connected && Ours(Read(dir)).Count == 8 && Ours(Read(dir)).All(o => o.Hook["command"]!.GetValue<string>() == "C:/Apps/MyIsland/MyIsland.exe"));
            Require(Hooks(dir, Other).Check().Status == HookStatus.OtherCopy);
        }
        Hooks(dir, Other).Connect();
        h.Disconnect();
        Require(Ours(Read(dir)).Count == 0);
    }

    static void UsersOwnHooks(string dir)
    {
        const string own = """{ "type": "command", "command": "node", "args": ["audit.js", "agent"] }""";
        Write(dir, FullLegacyFile(Legacy, own));
        var h = Hooks(dir);
        Require(h.Check().Status == HookStatus.Connected && h.Upgrade());
        Require(UserHooks(dir) == 1 && Ours(Read(dir)).Count == 8);
        h.Disconnect();
        Require(Ours(Read(dir)).Count == 0 && UserHooks(dir) == 1 && Read(dir)["theme"]!.GetValue<string>() == "dark");
        h.Connect();
        h.Disconnect();
        Require(UserHooks(dir) == 1);
    }

    static int UserHooks(string dir) => ((JsonObject)Read(dir)["hooks"]!).SelectMany(e => (JsonArray)e.Value!).OfType<JsonObject>()
        .SelectMany(g => (JsonArray)g["hooks"]!).Count(x => x!["command"]!.GetValue<string>() == "node");

    static void CodexHooksCheck(string dir)
    {
        var h = new CodexHooks(dir, Exe);
        h.Connect();
        Require(h.Check().Status == HookStatus.Connected);
        var root = Read(dir, "hooks.json");
        var perm = root["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!;
        Require(perm["command"]!.GetValue<string>().Contains("| Write-Output") && perm["timeout"]!.GetValue<int>() == 300 && perm["async"] is null);
        Require(!h.Upgrade());

        // Older Out-Null + async PermissionRequest hooks upgrade cleanly with .bak backup.
        var oldCmd = $"& '{Exe}' agent codex | Out-Null";
        foreach (var g in ((JsonObject)root["hooks"]!).Select(kv => kv.Value![0]!["hooks"]![0]!.AsObject()))
            g["command"] = oldCmd;
        root["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["async"] = true;
        Write(dir, root.ToJsonString(), "hooks.json");
        Require(h.Check().Status == HookStatus.Connected && h.Upgrade());
        Require(File.Exists(Path.Combine(dir, "hooks.json.bak")));
        var upgraded = Read(dir, "hooks.json")["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!;
        Require(upgraded["command"]!.GetValue<string>().Contains("| Write-Output") && upgraded["async"] is null);
    }

    static void AntigravityHooksCheck(string dir)
    {
        const string initial = """
            {
              "lint-checker": {
                "PostToolUse": [
                  {
                    "matcher": "run_command",
                    "hooks": [ { "type": "command", "command": "./scripts/lint.sh", "timeout": 10 } ]
                  }
                ]
              }
            }
            """;
        Write(dir, initial, "hooks.json");
        var h = new AntigravityHooks(dir, "hooks.json", Exe);
        Require(h.Check().Status == HookStatus.NotInstalled);
        h.Connect();
        Require(File.Exists(Path.Combine(dir, "hooks.json.bak")));
        Require(File.ReadAllText(Path.Combine(dir, "hooks.json.bak")).Contains("lint-checker"));
        Require(h.Check().Status == HookStatus.Connected);

        var root = Read(dir, "hooks.json");
        Require(root["lint-checker"] is JsonObject);
        var my = root["myisland"]!.AsObject();
        Require(my["enabled"]!.GetValue<bool>());
        Require(my["SessionStart"] is JsonArray { Count: 1 } ss && ss[0]!["command"]!.GetValue<string>().Contains("agent antigravity"));
        Require(my["PreInvocation"] is JsonArray { Count: 1 });
        Require(my["Stop"] is JsonArray { Count: 1 });
        Require(!my.ContainsKey("PreToolUse"));
        var post = my["PostToolUse"]![0]!.AsObject();
        Require(post["matcher"]!.GetValue<string>() == "*" && post["hooks"]![0]!["timeout"]!.GetValue<int>() == 5);

        // Legacy blocking PreToolUse (timeout 300s) upgrades cleanly by removing PreToolUse with .bak backup.
        my["PreToolUse"] = new JsonArray(new JsonObject
        {
            ["matcher"] = "*",
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = AntigravityHooks.FormatCommand(Exe),
                ["timeout"] = 300,
            }),
        });
        Write(dir, root.ToJsonString(), "hooks.json");
        Require(h.Upgrade());
        Require(File.Exists(Path.Combine(dir, "hooks.json.bak")));
        Require(!Read(dir, "hooks.json")["myisland"]!.AsObject().ContainsKey("PreToolUse"));
        Require(!h.Upgrade());

        // Other copy detection: check detects whichever exe path is currently registered in hooks.json
        var other = new AntigravityHooks(dir, "hooks.json", Other);
        var (otherStatus, otherDetail) = other.Check();
        Require(otherStatus == HookStatus.OtherCopy && otherDetail.Replace('\\', '/') == Exe.Replace('\\', '/'));
        other.Connect();
        (otherStatus, otherDetail) = h.Check();
        Require(otherStatus == HookStatus.OtherCopy && otherDetail.Replace('\\', '/') == Other.Replace('\\', '/'));
        h.Connect();

        // Disconnect removes only myisland and leaves user's lint-checker intact.
        h.Disconnect();
        Require(h.Check().Status == HookStatus.NotInstalled);
        var after = Read(dir, "hooks.json");
        Require(!after.ContainsKey("myisland") && after["lint-checker"] is JsonObject);
    }

    static void AntigravityGeminiSettingsCheck(string dir)
    {
        Write(dir, """{ "theme": "Default", "hooks": { "BeforeTool": [ { "matcher": "shell", "hooks": [ { "type": "command", "command": "echo hi" } ] } ] } }""", "settings.json");
        var h = new AntigravityHooks(dir, "settings.json", Exe);
        h.Connect();
        Require(File.Exists(Path.Combine(dir, "settings.json.bak")));
        Require(h.Check().Status == HookStatus.Connected);
        var root = Read(dir, "settings.json");
        Require(root["theme"]!.GetValue<string>() == "Default");
        Require(((JsonArray)root["hooks"]!["BeforeTool"]!).Count == 1);
        Require(((JsonArray)root["hooks"]!["AfterTool"]!).Count == 1);
        Require(((JsonArray)root["hooks"]!["Notification"]!).Count == 1);
        ((JsonArray)root["hooks"]!["BeforeTool"]!).Add(new JsonObject
        {
            ["matcher"] = "*",
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = AntigravityHooks.FormatCommand(Exe),
                ["timeout"] = 300,
            }),
        });
        Write(dir, root.ToJsonString(), "settings.json");
        Require(h.Upgrade());
        Require(((JsonArray)Read(dir, "settings.json")["hooks"]!["BeforeTool"]!).Count == 1);
        h.Disconnect();
        Require(h.Check().Status == HookStatus.NotInstalled);
        Require(((JsonArray)Read(dir, "settings.json")["hooks"]!["BeforeTool"]!).Count == 1);
    }

    static void Texts()
    {
        Require(AgentsStatus.Connected("claude", false) == ("Hooks added. Waiting for the first event: start a new Claude Code session.", "WarningBrush"));
        Require(AgentsStatus.Connected("codex", false) == ("Hooks added. Codex runs them once you trust them: /hooks in the CLI, or Settings, Hooks in the Codex app.", "WarningBrush"));
        Require(AgentsStatus.Connected("antigravity", false) == ("Hooks added. Waiting for the first event: run a prompt in Antigravity.", "WarningBrush"));
        Require(AgentsStatus.Connected("claude", true) == ("Connected. Receiving events.", "SuccessBrush")
            && AgentsStatus.Connected("codex", true) == AgentsStatus.Connected("claude", true)
            && AgentsStatus.Connected("antigravity", true) == AgentsStatus.Connected("claude", true));
        Require(AgentsStatus.Waiting(["claude", "codex"]) == "Hooks added. Waiting for the first event: start a new Claude Code session. Codex runs them once you trust them: /hooks in the CLI, or Settings, Hooks in the Codex app.");

        var none = AgentsStatus.Empty([]);
        Require(none.Title == "No agents running" && none.Detail.Contains("connect them in Settings, Agents"));
        var waiting = AgentsStatus.Empty([("claude", false)]);
        Require(waiting == ("Waiting for the first event", "Start a new Claude Code session."));
        var agyWait = AgentsStatus.Empty([("antigravity", false)]);
        Require(agyWait == ("Waiting for the first event", "Run a prompt in Antigravity."));
        var both = AgentsStatus.Empty([("claude", false), ("codex", false), ("claude", false)]);
        Require(both == ("Waiting for the first event", "Start a new Claude Code session. Trust the hooks in Codex: /hooks in the CLI, or Settings, Hooks in the Codex app."));
        Require(AgentsStatus.Empty([("codex", false)]).Detail == "Trust the hooks in Codex: /hooks in the CLI, or Settings, Hooks in the Codex app.");
        foreach (var seen in new[] { new[] { ("claude", true) }, new[] { ("claude", false), ("codex", true) }, new[] { ("antigravity", true) } })
        {
            var idle = AgentsStatus.Empty(seen);
            Require(idle.Title == "No agents running" && idle.Detail.StartsWith("Sessions appear here when Claude Code or Codex is working.") && idle.Detail.Contains("T3 Code") && idle.Detail.Contains("Antigravity"));
        }

        Require(AgentsStatus.Target("claude") == "agents_claude"
            && AgentsStatus.Target("codex") == "agents_codex"
            && AgentsStatus.Target("antigravity") == "agents_antigravity"
            && AgentsStatus.Target("gemini") is null
            && AgentsStatus.Target(null) is null);
    }

    static void SeenState()
    {
        var cfg = new AgentsConfig();
        Require(!cfg.Seen.Contains("claude") && !cfg.Seen.Contains("codex") && !cfg.Seen.Contains("antigravity"));
        Require(cfg.MarkSeen("claude", true) && !cfg.MarkSeen("claude", true));
        Require(cfg.MarkSeen("antigravity", true) && !cfg.MarkSeen("antigravity", true));
        Require(cfg.Seen.Contains("claude") && cfg.Seen.Contains("antigravity") && !cfg.Seen.Contains("codex"));
        Require(cfg.MarkSeen("codex", true) && cfg.MarkSeen("claude", false) && !cfg.MarkSeen("claude", false));
        Require(!cfg.Seen.Contains("claude") && cfg.Seen.Contains("codex") && cfg.Seen.Contains("antigravity"));
        var loaded = JsonSerializer.Deserialize<AgentsConfig>(JsonSerializer.Serialize(cfg, SettingsStore.Json), SettingsStore.Json)!;
        Require(loaded.Seen.SequenceEqual(["antigravity", "codex"]));
        Require(JsonSerializer.Deserialize<AgentsConfig>("""{"SoundDone":false}""", SettingsStore.Json)! is { Seen.Count: 0, SoundDone: false, PopupDone: true, DonePopupSeconds: 7, TwoWayApproval: true });
        var shared = ModuleList.All.Single(m => m.Id == "agents").Shared!.Fields;
        Require(!shared.Contains("Seen") && shared.Contains("SoundDone") && shared.Contains("PopupDone") && shared.Contains("TwoWayApproval"));
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyIsland.Modules.Agents;

internal enum HookStatus { NotInstalled, Connected, OtherCopy, Error }

/// <summary>
/// Adds and removes MyIsland's hooks in an agent's hooks file. Ours are recognized by what they run (a MyIsland exe followed by
/// <c>agent</c>), so Disconnect removes exactly those and leaves the user's own hooks alone. Always creates a <c>.bak</c> backup before editing.
/// </summary>
internal abstract class HookFile(string dir, string fileName)
{
    // Relaxed escaping keeps quotes and ampersands in a command readable for people who open the file.
    protected static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Dir => dir;
    public string FileName => fileName;
    public string FilePath => Path.Combine(dir, fileName);
    /// <summary>The row title in Settings, Agents.</summary>
    public abstract string Title { get; }
    /// <summary>"claude", "codex", or "antigravity": what the agent calls itself in a hook event, and the key of its "has an event arrived" state.</summary>
    public abstract string Kind { get; }
    /// <summary>Events the notch listens to.</summary>
    protected abstract string[] Events { get; }
    /// <summary>Minimum required events to count as connected (allows seamless background upgrade when adding optional events).</summary>
    protected virtual int MinConnectedEvents => Events.Length;
    protected abstract string Command { get; }
    /// <summary>What a hook runs, as one line (<see cref="Line"/>): ours ends in or contains our <c>agent</c> verb and names a MyIsland exe.</summary>
    protected abstract bool IsOurs(string? line);
    /// <summary>Whether one of our hooks points at this exe, whichever way it was written.</summary>
    protected virtual bool IsThisCopy(string line) => string.Equals(line, Command, StringComparison.OrdinalIgnoreCase);
    /// <summary>Our hook group for <paramref name="evt"/> in standard <c>hooks</c>-root files.</summary>
    protected abstract JsonObject Group(string evt);

    /// <summary>Snapshot run: <see cref="Check"/> reports this instead of reading the file, and <see cref="ShownPath"/> starts at ~.</summary>
    public HookStatus? Demo { get; set; }

    /// <summary>The file's path for people; a demo hides the profile folder.</summary>
    public string ShownPath => Demo is null ? FilePath : Path.Join("~", Path.GetRelativePath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), FilePath));

    public virtual (HookStatus Status, string Detail) Check()
    {
        if (Demo is { } demo) return (demo, "");
        try
        {
            var commands = AllHooks(Load()).Select(Line).Where(IsOurs).ToList();
            if (commands.Count == 0) return (HookStatus.NotInstalled, "");
            var other = commands.FirstOrDefault(c => !IsThisCopy(c!));
            if (other is not null) return (HookStatus.OtherCopy, ExtractExePath(other));
            return (commands.Count >= MinConnectedEvents ? HookStatus.Connected : HookStatus.NotInstalled, "");
        }
        catch (Exception ex) { return (HookStatus.Error, ex.Message); }
    }

    protected virtual string ExtractExePath(string line)
    {
        var idx = line.LastIndexOf(" agent", StringComparison.OrdinalIgnoreCase);
        var head = idx >= 0 ? line[..idx] : line;
        return head.TrimStart('&', ' ').Trim('"', '\'');
    }

    /// <summary>Replaces any MyIsland hooks with ones that point at this exe.</summary>
    public virtual void Connect() => Write(root =>
    {
        var hooks = Hooks(root) ?? (JsonObject)(root["hooks"] = new JsonObject());
        RemoveOurs(hooks);
        foreach (var evt in Events) (hooks[evt] as JsonArray ?? (JsonArray)(hooks[evt] = new JsonArray())).Add(Group(evt));
    });

    public virtual void Disconnect() => Write(root => { if (Hooks(root) is { } hooks) RemoveOurs(hooks); });

    protected static JsonObject? Hooks(JsonObject root) => root["hooks"] as JsonObject;

    protected virtual IEnumerable<JsonNode?> AllHooks(JsonObject root) => Hooks(root)?.Select(e => e.Value).OfType<JsonArray>()
        .SelectMany(groups => groups.OfType<JsonObject>())
        .SelectMany(g => g["hooks"] as JsonArray ?? []) ?? [];

    /// <summary>One of our hooks is still a shell command: it has no <c>args</c>.</summary>
    protected bool HasShellForm() => AllHooks(Load()).Any(h => IsOurs(Line(h)) && h?["args"] is null);

    protected bool HasEvent(string evt) => Hooks(Load())?[evt] is JsonArray groups
        && groups.OfType<JsonObject>().SelectMany(g => g["hooks"] as JsonArray ?? []).Any(h => IsOurs(Line(h)));

    /// <summary>True when our PreToolUse / BeforeTool hook still uses blocking timeout/wait flags or lacks async.</summary>
    protected bool HasBlockingToolHook(JsonObject? map, bool requireAsync)
    {
        if (map is null) return false;
        foreach (var evt in new[] { "PreToolUse", "BeforeTool" })
        {
            if (map[evt] is not JsonArray list) continue;
            foreach (var item in list.OfType<JsonObject>())
            {
                IEnumerable<JsonNode?> nodes = item["hooks"] is JsonArray hooks ? hooks : [item];
                foreach (var h in nodes)
                {
                    var line = Line(h);
                    if (!IsOurs(line)) continue;
                    if (line!.Contains("--wait", StringComparison.OrdinalIgnoreCase)) return true;
                    if (h?["timeout"] is JsonValue tv && tv.TryGetValue(out int t) && t > 10) return true;
                    if (requireAsync && (h?["async"] is not JsonValue av || !av.TryGetValue(out bool asyncOn) || !asyncOn)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>What a hook runs as one line: its command, and the <c>args</c> after it in the exec form.</summary>
    protected static string? Line(JsonNode? hook) =>
        hook?["command"]?.GetValue<string>() is { } command ? string.Join(' ', ((hook["args"] as JsonArray)?.Select(a => a?.GetValue<string>()) ?? []).Prepend(command)) : null;

    /// <summary>Drops our entries, then any group or event they leave empty.</summary>
    protected void RemoveOurs(JsonObject hooks)
    {
        foreach (var (evt, value) in hooks.ToList())
        {
            if (value is not JsonArray groups) continue;
            foreach (var g in groups.OfType<JsonObject>().ToList())
            {
                if (g["hooks"] is not JsonArray list) continue;
                foreach (var h in list.Where(h => IsOurs(Line(h))).ToList()) list.Remove(h);
                if (list.Count == 0) groups.Remove(g);
            }
            if (groups.Count == 0) hooks.Remove(evt);
        }
    }

    protected JsonObject Load()
    {
        if (!File.Exists(FilePath)) return new JsonObject();
        var text = File.ReadAllText(FilePath);
        return string.IsNullOrWhiteSpace(text) ? new JsonObject()
            : JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
              ?? throw new InvalidDataException($"{fileName} is not a JSON object.");
    }

    /// <summary>Always backs up to .bak before editing an existing file, then writes atomically through a temp file.</summary>
    protected void Write(Action<JsonObject> edit)
    {
        var root = Load();
        Directory.CreateDirectory(dir);
        if (File.Exists(FilePath))
        {
            File.Copy(FilePath, FilePath + ".bak", overwrite: true);
            // Keep the original pre-MyIsland file across Disconnect/Connect cycles.
            if (Check().Status == HookStatus.NotInstalled) File.Copy(FilePath, FilePath + ".myisland-backup", overwrite: true);
        }
        edit(root);
        var tmp = FilePath + ".myisland-tmp";
        File.WriteAllText(tmp, root.ToJsonString(Indented));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>MyIsland's hooks in a Claude Code settings.json. <paramref name="exe"/> is this app's exe; only tests give another.</summary>
internal sealed class ClaudeHooks(string dir, string account, string? exe = null) : HookFile(dir, "settings.json")
{
    static readonly HashSet<string> ToolEvents = ["PreToolUse", "PostToolUse", "PermissionRequest"];

    /// <summary>"Default" for ~/.claude, the folder suffix for ~/.claude-work and friends.</summary>
    public string Account => account;
    public override string Title => account == "Default" ? "Claude Code" : $"Claude Code ({account})";
    public override string Kind => "claude";
    protected override string[] Events => ["SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "PermissionRequest", "Notification", "Stop", "SessionEnd"];
    protected override int MinConnectedEvents => 7;

    /// <summary>
    /// The exe, with forward slashes. Claude Code 2.1.139 and later start a hook with <c>args</c> directly, with no shell.
    /// </summary>
    protected override string Command => (exe ?? Core.AppPackage.CommandPath).Replace('\\', '/');

    protected override bool IsOurs(string? line) =>
        line is not null && line.TrimEnd().EndsWith(" agent", StringComparison.Ordinal) && line.Contains("myisland", StringComparison.OrdinalIgnoreCase);

    /// <summary>The exe in the exec form (<c>C:/x/MyIsland.exe agent</c>) or the shell form older builds wrote (<c>"C:/x/MyIsland.exe" agent</c>).</summary>
    protected override bool IsThisCopy(string line) =>
        string.Equals(line[..line.LastIndexOf(" agent", StringComparison.Ordinal)].Trim('"').Replace('\\', '/'), Command, StringComparison.OrdinalIgnoreCase);

    // PermissionRequest runs synchronously (timeout 300s) to support 2-way Allow/Deny from Glance; the remaining hooks run async.
    protected override JsonObject Group(string evt)
    {
        var hook = new JsonObject { ["type"] = "command", ["command"] = Command, ["args"] = new JsonArray("agent") };
        if (evt == "PermissionRequest") hook["timeout"] = 300;
        else hook["async"] = true;
        var group = new JsonObject { ["hooks"] = new JsonArray(hook) };
        if (ToolEvents.Contains(evt)) group.Insert(0, "matcher", "*");
        return group;
    }

    /// <summary>
    /// Rewrites shell-form hooks or pre-Chặng-2 7-event hook sets into the current form with synchronous PermissionRequest.
    /// </summary>
    public bool Upgrade()
    {
        if (Check().Status != HookStatus.Connected) return false;
        var needs = HasShellForm() || !HasEvent("PermissionRequest") || HasBlockingToolHook(Hooks(Load()), requireAsync: true);
        if (!needs) return false;
        Connect();
        return true;
    }

    /// <summary>The default config folder (or CLAUDE_CONFIG_DIR), plus every signed-in ~/.claude-* folder, like the AI usage card.</summary>
    public static List<ClaudeHooks> Discover()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var main = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(main)) main = Path.Combine(home, ".claude");
        var list = new List<ClaudeHooks> { new(main, "Default") };
        try
        {
            foreach (var d in Directory.GetDirectories(home, ".claude-*").Order())
                if (!string.Equals(d, Path.TrimEndingDirectorySeparator(main), StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(d, ".credentials.json")))
                    list.Add(new(d, Path.GetFileName(d)[".claude-".Length..]));
        }
        catch (Exception ex) { Core.Log.Warn("Looking for Claude Code folders failed", ex); }
        return list;
    }
}

/// <summary>
/// MyIsland's hooks in Codex's user-level hooks.json: its own file, so config.toml is never rewritten. Codex skips a new or changed
/// hook until the user trusts it in Codex, and that stays their decision.
/// </summary>
internal sealed class CodexHooks(string dir, string? exe = null) : HookFile(dir, "hooks.json")
{
    string ExePath => exe ?? Core.AppPackage.CommandPath;
    public override string Title => "Codex";
    public override string Kind => "codex";
    protected override string[] Events => ["SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "PermissionRequest", "Stop", "Interrupt", "SessionEnd"];

    /// <summary>
    /// Codex runs hooks through PowerShell on Windows: piping through <c>Write-Output</c> makes PowerShell wait for the GUI exe AND
    /// preserves stdout JSON for synchronous <c>PermissionRequest</c> approvals.
    /// </summary>
    protected override string Command => $"& '{ExePath.Replace("'", "''")}' agent codex | Write-Output";

    protected override bool IsOurs(string? line) =>
        line is not null && line.Contains("' agent codex", StringComparison.Ordinal) && line.Contains("myisland", StringComparison.OrdinalIgnoreCase);

    protected override bool IsThisCopy(string line) =>
        string.Equals(ExtractExePath(line).Replace('\\', '/'), ExePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    protected override JsonObject Group(string evt) => new()
    {
        ["hooks"] = new JsonArray(evt switch
        {
            "PermissionRequest" => new JsonObject { ["type"] = "command", ["command"] = Command, ["timeout"] = 300 },
            "SessionEnd" => new JsonObject { ["type"] = "command", ["command"] = Command, ["timeout"] = 3 },
            _ => new JsonObject { ["type"] = "command", ["command"] = Command, ["async"] = true },
        }),
    };

    /// <summary>Upgrades older <c>| Out-Null</c> or async PermissionRequest hooks pointing at this exe to 2-way output.</summary>
    public bool Upgrade()
    {
        if (Check().Status != HookStatus.Connected) return false;
        var root = Load();
        var needs = AllHooks(root).Any(h => IsOurs(Line(h)) && Line(h)?.Contains("| Out-Null", StringComparison.OrdinalIgnoreCase) == true);
        if (!needs && Hooks(root)?["PermissionRequest"] is JsonArray groups)
            needs = groups.OfType<JsonObject>().SelectMany(g => g["hooks"] as JsonArray ?? []).Any(h => IsOurs(Line(h)) && h?["async"]?.GetValue<bool>() == true);
        if (!needs) needs = HasBlockingToolHook(Hooks(root), requireAsync: true);
        if (!needs) return false;
        Connect();
        return true;
    }

    /// <summary>CODEX_HOME or ~/.codex, when Codex is installed (or <paramref name="always"/>).</summary>
    public static CodexHooks? Find(bool always = false)
    {
        var dir = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return always || Directory.Exists(dir) ? new(dir) : null;
    }
}

/// <summary>
/// MyIsland's hooks for Google Antigravity (<c>~/.gemini/config/hooks.json</c>) and optional Gemini CLI (<c>~/.gemini/settings.json</c>).
/// Inspects the actual file layout on disk before writing and always keeps a <c>.bak</c> backup.
/// </summary>
internal sealed class AntigravityHooks(string dir, string fileName = "hooks.json", string? exe = null) : HookFile(dir, fileName)
{
    const string EntryKey = "myisland";
    static readonly string[] FlatEvents = ["SessionStart", "PreInvocation", "Stop"];
    static readonly string[] ToolEvents = ["PostToolUse"];
    static readonly string[] GeminiSettingsFlatEvents = ["SessionStart", "SessionEnd", "BeforeAgent", "AfterAgent", "Notification"];
    static readonly string[] GeminiSettingsToolEvents = ["AfterTool"];

    string ExePath => exe ?? Core.AppPackage.CommandPath;
    bool IsHooksJson => string.Equals(FileName, "hooks.json", StringComparison.OrdinalIgnoreCase);

    public override string Title => IsHooksJson ? "Antigravity" : "Gemini CLI";
    public override string Kind => "antigravity";
    protected override string[] Events => IsHooksJson
        ? [.. FlatEvents, .. ToolEvents]
        : [.. GeminiSettingsFlatEvents, .. GeminiSettingsToolEvents];

    /// <summary>
    /// Antigravity executes command hooks via <c>cmd /c</c> on Windows. Wrapping with PowerShell UTF-8 stdin/stdout bridging guarantees
    /// that <c>WinExe</c> receives full stdin JSON and returns stdout decision JSON reliably through <c>cmd /c</c>.
    /// </summary>
    internal static string FormatCommand(string exePath) =>
        $"powershell -NoProfile -NonInteractive -Command \"[Console]::InputEncoding=[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; [Console]::In.ReadToEnd() | & '{exePath.Replace("'", "''")}' agent antigravity | Write-Output\"";

    protected override string Command => FormatCommand(ExePath);

    protected override bool IsOurs(string? line) =>
        line is not null && line.Contains("agent antigravity", StringComparison.OrdinalIgnoreCase)
        && line.Contains("myisland", StringComparison.OrdinalIgnoreCase);

    protected override bool IsThisCopy(string line) =>
        string.Equals(ExtractExePath(line).Replace('\\', '/'), ExePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    protected override string ExtractExePath(string line)
    {
        // PowerShell bridge format: ... & 'C:\path\MyIsland.exe' agent antigravity ...
        var amp = line.IndexOf("& '", StringComparison.Ordinal);
        if (amp >= 0)
        {
            var start = amp + 3;
            var end = line.IndexOf("' agent antigravity", start, StringComparison.OrdinalIgnoreCase);
            if (end > start) return line[start..end].Replace("''", "'");
        }
        return base.ExtractExePath(line);
    }

    protected override JsonObject Group(string evt) => new()
    {
        ["matcher"] = "*",
        ["hooks"] = new JsonArray(Handler(evt)),
    };

    // Fire-and-forget short timeout: PreToolUse/BeforeTool never block for approvals.
    JsonObject Handler(string evt) => new()
    {
        ["type"] = "command",
        ["command"] = Command,
        ["timeout"] = 5,
    };

    /// <summary>Rewrites legacy Antigravity/Gemini hooks that registered PreToolUse/BeforeTool (or lack Notification) with .bak backup.</summary>
    public bool Upgrade()
    {
        if (Check().Status != HookStatus.Connected) return false;
        var root = Load();
        var needs = UsesNamedEntries(root)
            ? root.Any(kv => kv.Value is JsonObject entry && HasPreOrBeforeTool(entry))
            : HasPreOrBeforeTool(Hooks(root)) || !HasEvent("Notification");
        if (!needs) return false;
        Connect();
        return true;
    }

    bool HasPreOrBeforeTool(JsonObject? map)
    {
        if (map is null) return false;
        foreach (var evt in new[] { "PreToolUse", "BeforeTool" })
        {
            if (map[evt] is not JsonArray list) continue;
            foreach (var item in list.OfType<JsonObject>())
            {
                IEnumerable<JsonNode?> nodes = item["hooks"] is JsonArray hooks ? hooks : [item];
                if (nodes.Any(h => IsOurs(Line(h)))) return true;
            }
        }
        return false;
    }

    /// <summary>Inspects the file structure: <c>hooks.json</c> uses named top-level entries; <c>settings.json</c> uses a <c>hooks</c> object unless already named.</summary>
    bool UsesNamedEntries(JsonObject root) => IsHooksJson || (!root.ContainsKey("hooks") && root.ContainsKey(EntryKey));

    protected override IEnumerable<JsonNode?> AllHooks(JsonObject root)
    {
        if (!UsesNamedEntries(root))
        {
            foreach (var h in EnumerateEventMap(Hooks(root))) yield return h;
            yield break;
        }
        foreach (var (_, value) in root)
        {
            if (value is not JsonObject entry) continue;
            foreach (var h in EnumerateEventMap(entry)) yield return h;
        }
    }

    static IEnumerable<JsonNode?> EnumerateEventMap(JsonObject? map)
    {
        if (map is null) yield break;
        foreach (var (_, value) in map)
        {
            if (value is not JsonArray list) continue;
            foreach (var item in list.OfType<JsonObject>())
            {
                if (item["hooks"] is JsonArray nested)
                {
                    foreach (var h in nested) yield return h;
                }
                else if (item.ContainsKey("command"))
                {
                    yield return item;
                }
            }
        }
    }

    public override (HookStatus Status, string Detail) Check()
    {
        if (Demo is { } demo) return (demo, "");
        try
        {
            var root = Load();
            var commands = AllHooks(root).Select(Line).Where(IsOurs).ToList();
            if (commands.Count == 0) return (HookStatus.NotInstalled, "");
            var other = commands.FirstOrDefault(c => !IsThisCopy(c!));
            if (other is not null) return (HookStatus.OtherCopy, ExtractExePath(other));
            if (UsesNamedEntries(root) && root[EntryKey] is JsonObject entry && entry["enabled"] is JsonValue ev && ev.TryGetValue(out bool en) && !en)
                return (HookStatus.NotInstalled, "");
            return (commands.Count >= Events.Length ? HookStatus.Connected : HookStatus.NotInstalled, "");
        }
        catch (Exception ex) { return (HookStatus.Error, ex.Message); }
    }

    public override void Connect() => Write(root =>
    {
        if (UsesNamedEntries(root))
        {
            RemoveFromNamedEntries(root);
            var entry = new JsonObject { ["enabled"] = true };
            foreach (var evt in FlatEvents) entry[evt] = new JsonArray(Handler(evt));
            foreach (var evt in ToolEvents) entry[evt] = new JsonArray(Group(evt));
            root[EntryKey] = entry;
            return;
        }
        var hooks = Hooks(root) ?? (JsonObject)(root["hooks"] = new JsonObject());
        RemoveFromEventMap(hooks);
        foreach (var evt in GeminiSettingsFlatEvents) (hooks[evt] as JsonArray ?? (JsonArray)(hooks[evt] = new JsonArray())).Add(Handler(evt));
        foreach (var evt in GeminiSettingsToolEvents) (hooks[evt] as JsonArray ?? (JsonArray)(hooks[evt] = new JsonArray())).Add(Group(evt));
    });

    public override void Disconnect() => Write(root =>
    {
        if (UsesNamedEntries(root)) RemoveFromNamedEntries(root);
        else if (Hooks(root) is { } hooks) RemoveFromEventMap(hooks);
    });

    void RemoveFromNamedEntries(JsonObject root)
    {
        foreach (var (key, value) in root.ToList())
        {
            if (value is not JsonObject entry) continue;
            RemoveFromEventMap(entry);
            var hasHooks = entry.Any(kv => kv.Key != "enabled" && kv.Value is JsonArray { Count: > 0 });
            if (!hasHooks && (key == EntryKey || entry.Count == 0)) root.Remove(key);
        }
    }

    void RemoveFromEventMap(JsonObject map)
    {
        foreach (var (evt, value) in map.ToList())
        {
            if (value is not JsonArray list) continue;
            foreach (var item in list.OfType<JsonObject>().ToList())
            {
                if (item["hooks"] is JsonArray nested)
                {
                    foreach (var h in nested.Where(h => IsOurs(Line(h))).ToList()) nested.Remove(h);
                    if (nested.Count == 0) list.Remove(item);
                }
                else if (IsOurs(Line(item)))
                {
                    list.Remove(item);
                }
            }
            if (list.Count == 0) map.Remove(evt);
        }
    }

    /// <summary>True when Antigravity IDE/App or ~/.gemini configuration is present on this machine.</summary>
    public static bool IsInstalled()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return Directory.Exists(Path.Combine(home, ".gemini", "config"))
            || Directory.Exists(Path.Combine(home, ".gemini", "antigravity"))
            || File.Exists(Path.Combine(local, "Programs", "antigravity", "Antigravity.exe"))
            || File.Exists(Path.Combine(programFiles, "Antigravity", "Antigravity.exe"));
    }

    /// <summary>Discovers Antigravity's <c>~/.gemini/config/hooks.json</c> and any existing <c>~/.gemini/settings.json</c>.</summary>
    public static List<AntigravityHooks> Discover(bool always = false)
    {
        var list = new List<AntigravityHooks>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configDir = Path.Combine(home, ".gemini", "config");
        if (always || IsInstalled()) list.Add(new AntigravityHooks(configDir, "hooks.json"));

        var geminiSettings = Path.Combine(home, ".gemini", "settings.json");
        if (!always && File.Exists(geminiSettings)) list.Add(new AntigravityHooks(Path.Combine(home, ".gemini"), "settings.json"));
        return list;
    }
}

using MyIsland.Core;

namespace MyIsland.Modules.Agents;

/// <summary>
/// What a connected hook file says. Writing the hooks is not the end: Codex runs a new or changed hook only once the user trusts it, and Claude
/// Code sessions that were already open never read the file again. So a connection is waiting until an event of its kind has arrived.
/// Pure text and brush choices, so they are testable without WPF.
/// </summary>
internal static class AgentsStatus
{
    public static string Receiving => Loc.T("agents.receiving");
    static string Added => Loc.T("agents.added");

    /// <summary>The analytics target of an agent kind (the fixed catalog), null for anything else.</summary>
    public static string? Target(string? kind) => kind switch { "claude" => "agents_claude", "codex" => "agents_codex", "antigravity" => "agents_antigravity", _ => null };

    static string Rest(string kind) => kind switch
    {
        "codex" => Loc.T("agents.rest_codex"),
        "antigravity" => Loc.T("agents.rest_agy"),
        _ => Loc.T("agents.rest_claude"),
    };

    /// <summary>What the empty tab says each waiting kind needs: the hooks are added, so this is what is left to do.</summary>
    static string Next(string kind) => kind switch
    {
        "codex" => Loc.T("agents.next_codex"),
        "antigravity" => Loc.T("agents.next_agy"),
        _ => Loc.T("agents.next_claude"),
    };

    /// <summary>What a connected hook file says while no event of these kinds has arrived since it was connected.</summary>
    public static string Waiting(IEnumerable<string> kinds) => Added + string.Join(" ", kinds.Select(Rest));

    /// <summary>What a connected hook file says, and in which brush.</summary>
    public static (string Text, string Brush) Connected(string kind, bool seen) => seen ? (Receiving, "SuccessBrush") : (Waiting([kind]), "WarningBrush");

    /// <summary>The Agents tab's placeholder when no session shows. <paramref name="connected"/> is each connected hook file's kind and whether an event arrived.</summary>
    public static (string Title, string Detail) Empty(IReadOnlyCollection<(string Kind, bool Seen)> connected)
    {
        if (connected.Count == 0)
            return (Loc.T("agents.empty_title"), Loc.T("agents.empty_none_detail"));
        if (connected.Any(c => c.Seen)) return (Loc.T("agents.empty_title"), Loc.T("agents.empty_connected_detail"));
        var kinds = connected.Select(c => c.Kind).Distinct().Order().ToList();
        return (Loc.T("agents.empty_wait_title"), string.Join(" ", kinds.Select(Next)));
    }
}

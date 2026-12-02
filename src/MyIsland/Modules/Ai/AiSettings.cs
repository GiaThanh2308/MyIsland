namespace MyIsland.Modules.Ai;

public sealed class CustomApp
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

/// <summary>ai.json. Slots holds app ids for Alt+1..6 (empty string = free).</summary>
public sealed class AiSettings
{
    public const int SlotCount = 6;

    public Dictionary<string, bool> Providers { get; set; } = new();
    /// <summary>Provider id of the Claude Code account shown on the usage row.</summary>
    public string ClaudeAccount { get; set; } = "";
    /// <summary>User-given account names by provider id.</summary>
    public Dictionary<string, string> AccountNames { get; set; } = new();
    public int RefreshMinutes { get; set; } = 10;
    public int AntigravityRefreshSeconds { get; set; } = 120;
    /// <summary>Selected Antigravity model label/id for card line 1 (empty = Auto, preferring Hydrogen 4 Weekly).</summary>
    public string AntigravityLine1 { get; set; } = "";
    /// <summary>Selected Antigravity model label/id for card line 2 (empty = Auto, preferring Hydrogen 4 5h or next distinct pool).</summary>
    public string AntigravityLine2 { get; set; } = "";
    public List<string> Slots { get; set; } = new();
    /// <summary>Apps already auto-placed into a slot once, so clearing a slot is never undone.</summary>
    public List<string> AutoPlaced { get; set; } = new();
    public List<CustomApp> Custom { get; set; } = new();

    public bool IsEnabled(string providerId) => !Providers.TryGetValue(providerId, out var on) || on;

    public void Normalize()
    {
        Slots ??= new(); AutoPlaced ??= new(); Custom ??= new(); Providers ??= new(); AccountNames ??= new(); ClaudeAccount ??= "";
        AntigravityLine1 ??= ""; AntigravityLine2 ??= "";
        while (Slots.Count < SlotCount) Slots.Add("");
        if (Slots.Count > SlotCount) Slots.RemoveRange(SlotCount, Slots.Count - SlotCount);
        for (var i = 0; i < Slots.Count; i++) Slots[i] ??= "";
        if (RefreshMinutes < 1) RefreshMinutes = 10;
        AntigravityRefreshSeconds = AntigravityRefreshSeconds <= 0 ? 120 : Math.Max(30, AntigravityRefreshSeconds);
    }
}

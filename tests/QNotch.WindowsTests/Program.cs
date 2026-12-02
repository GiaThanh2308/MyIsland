using System.Net.Http;
using System.Text.Json;
using System.Windows;
using QNotch.Core;
using QNotch.Modules;
using QNotch.Modules.Media;
using QNotch.Modules.Notifications;
using QNotch.Modules.Stats;
using QNotch.Shell;
using QNotch.Shell.Onboarding;
using QNotch.Shell.Settings;

var tests = new List<(string Name, Action Run)>
{
    ("Consumer CLI contracts, synthetic quota/transcripts, bounded pipes and WPF-free clients", ConsumerChecks.Run),
    ("Terminal defaults, local opt-in, bounded VT screen and input encoding", TerminalChecks.Deterministic),
    ("Taildrop LocalAPI parsing, escaped paths, safe inbox names and set-if-changed state", TaildropChecks.Deterministic),
    ("Agent hooks: Claude Code exec form, Codex Write-Output, Antigravity hooks.json, .bak backups, and waiting or receiving text", AgentChecks.Run),
    ("Agent 2-way pipe round-trip, 700ms safety lock, AgentPriority over ChatPopup, and Antigravity hybrid fallback", AgentTwoWayChecks.Run),
    ("AntigravityQuotaProvider: process/daemon parsing, GetUserStatus proto3 fallback, and local cache roundtrip", AntigravityQuotaChecks.Run),
    ("Drop screen targets: File tray and Taildrop tiles, and the reasons a tile is off", DropChecks.Run),
    ("Small and Medium bodies fit live, empty, loading and error states", CardRenderingChecks.Run),
    ("Lyrics parsing, cache lookup, eligibility rules and chat notification matching", LyricsAndChatChecks.Run),
    ("Phase 3: DPAPI clipboard, Quick Paste hold/security, Notes reminders/images, Bookmarks CRUD", Phase3Checks.Run),
    ("Phase 4: Capture geometry/DPI, Mosaic/Undo, Recording state machine, Library, and Live Activity priority", CaptureChecks.Run),
    ("Phase 5: PhoneShare settings, LAN adapters, Job Object cleanup, TransferGlance priority and Dark/Light views", PhoneShareChecks.Run),
    ("Home sizes preserve defaults, reject unsupported choices and survive reload", () =>
    {
        var cards = new Registry<CardDescriptor>();
        cards.Register(new("small", "Small only", 1, () => null!));
        cards.Register(new("wide", "Resizable", 2, () => null!, DefaultSize: CardSize.Medium));
        var gs = new GeneralSettings { CardSizes = new() { ["disabled"] = "Small", ["future"] = "Large" } };
        var layout = new CardLayout(cards, gs);
        var changes = 0;
        layout.Changed += () => changes++;
        Require(layout.SizeOf("wide") == CardSize.Medium && layout.SizeOf("small") == CardSize.Small);
        layout.SetSize("small", CardSize.Medium);
        layout.SetSize("wide", (CardSize)99);
        layout.SetSize("missing", CardSize.Small);
        Require(changes == 0);
        layout.SetSize("wide", CardSize.Small);
        layout.SetVisible("wide", false);
        var loaded = JsonSerializer.Deserialize<GeneralSettings>(JsonSerializer.Serialize(gs, SettingsStore.Json), SettingsStore.Json)!;
        var restored = new CardLayout(cards, loaded);
        Require(restored.SizeOf("wide") == CardSize.Small && !restored.IsVisible("wide"));
        Require(loaded.CardSizes["disabled"] == "Small" && loaded.CardSizes["future"] == "Large");
        cards.Register(new("disabled", "Enabled again", 3, () => null!, DefaultSize: CardSize.Medium));
        Require(restored.SizeOf("disabled") == CardSize.Small);
        restored.SetVisible("wide", true);
        restored.SetSize("wide", CardSize.Medium);
        Require(restored.SizeOf("wide") == CardSize.Medium);
        loaded.CardSizes["wide"] = "Large";
        loaded.CardSizes["small"] = "Medium";
        Require(restored.SizeOf("wide") == CardSize.Medium && restored.SizeOf("small") == CardSize.Small);
        Require(cards.Items.All(c => c.SupportedSizes.Contains(CardSize.Small)));
        Require(SetupCode.ShellSections.Single(s => s.Id == "general").Shared.Fields.Contains("CardSizes"));
    }),
    ("Open on travels in setup codes by its enum name, as Mac codes write it", OpenOnSetupCode),
    ("notification manual mute persists locally outside setup codes", () =>
    {
        Require(!new NotificationLocalSettings().Muted);
        var local = JsonSerializer.Deserialize<NotificationLocalSettings>(JsonSerializer.Serialize(new NotificationLocalSettings { Muted = true }, SettingsStore.Json), SettingsStore.Json)!;
        Require(local.Muted);
        Require(!SetupCode.All(ModuleList.All).Any(s => s.Id == "notifications.local"));
        Require(!ModuleList.All.Single(m => m.Id == "notifications").Shared!.Fields.Contains("Muted"));
    }),
    ("presentation round trip keeps unknown ids and Home recovery", () =>
    {
        var p = new WindowsPresentationSettings();
        p.SetTab("media", false);
        p.SetTab("home", false);
        p.SetSegments(["agents.pill", "future.pill"], false);
        var loaded = JsonSerializer.Deserialize<WindowsPresentationSettings>(JsonSerializer.Serialize(p, SettingsStore.Json), SettingsStore.Json)!;
        Require(!loaded.TabVisible("media") && loaded.TabVisible("home") && loaded.TabVisible("future"));
        Require(!loaded.SegmentVisible("future.pill"));
        loaded.SetTab("media", true);
        Require(loaded.TabVisible("media"));
        Require(!SetupCode.All(ModuleList.All).Any(s => s.Id == "windows-presentation"));
    }),
    ("hidden and disabled cards retain saved positions", () =>
    {
        var cards = new Registry<CardDescriptor>();
        var gs = new GeneralSettings { CardOrder = ["disabled", "b", "a"] };
        cards.Register(new("a", "A", 1, () => null!));
        cards.Register(new("b", "B", 2, () => null!));
        var layout = new CardLayout(cards, gs);
        layout.SetVisible("b", false);
        Require(layout.Visible.Select(c => c.Id).SequenceEqual(["a"]));
        layout.Move("a", "b");
        Require(gs.CardOrder.SequenceEqual(["disabled", "a", "b"]));
        cards.Register(new("disabled", "Disabled", 0, () => null!));
        layout.SetVisible("b", true);
        Require(layout.Visible.Select(c => c.Id).SequenceEqual(["disabled", "a", "b"]));
    }),
    ("welcome Search switch writes the existing restart contract", () =>
    {
        var gs = new GeneralSettings();
        var c = new TourChoices(TourMode.FirstRun, gs, ModuleList.All.Select(m => m.Id));
        c.SetOn("search", false);
        c.Apply(gs, TourEnd.Skipped);
        Require(gs.DisabledModules.Contains("search"));
        Require(ModuleList.All.Single(m => m.Id == "search").Create is not null);
        Require(ModuleList.TourGroups.Count(g => g.Ids.Contains("search")) == 1);
    }),
    ("IslandStyle default, setup code round-trip, and Dynamic Island 3-state transitions", IslandStyleAndDynamicIslandChecks),
};
var failures = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + ex); }
}
if (args.Contains("--conpty"))
{
    try { await TerminalChecks.ConPty(); }
    catch (Exception ex) { failures++; Console.Error.WriteLine("FAIL real ConPTY: " + ex); }
}
if (args.Contains("--taildrop-live"))
{
    try { await TaildropChecks.Live(); }
    catch (Exception ex) { failures++; Console.Error.WriteLine("FAIL Taildrop live: " + ex); }
}
return failures == 0 ? 0 : 1;

static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }

static void OpenOnSetupCode()
{
    var general = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
    Require(new GeneralSettings().OpenOn == PanelOpenTrigger.Hover && general[0].Shared.Fields.Contains("OpenOn"));
    static string Code(string json)
    {
        using var packed = new System.IO.MemoryStream();
        using (var z = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            z.Write(System.Text.Encoding.UTF8.GetBytes(json));
        return "myisland-setup-1:" + System.Buffers.Text.Base64Url.EncodeToString(packed.ToArray());
    }
    string? OpenOn(SetupCode.Plan? plan) => plan is null ? null : JsonDocument.Parse(plan.Files["general"]).RootElement.GetProperty("OpenOn").GetString();
    var store = new SettingsStore { ReadOnly = true };
    store.Get<GeneralSettings>("general").OpenOn = PanelOpenTrigger.Click;
    Require(OpenOn(SetupCode.Read(SetupCode.Export(store, general), new SettingsStore { ReadOnly = true }, general, out _)) == "Click");
    Require(OpenOn(SetupCode.Read(Code("""{"general":{"OpenOn":"Click"}}"""), new SettingsStore { ReadOnly = true }, general, out _)) == "Click");
    Require(SetupCode.Read(Code("""{"general":{"OpenOn":1}}"""), new SettingsStore { ReadOnly = true }, general, out var error) is null && error.Contains("cannot use"));
}

static void IslandStyleAndDynamicIslandChecks()
{
    var gs = new GeneralSettings();
    Require(gs.IslandStyle == IslandStyle.DynamicIsland);
    var generalSec = new[] { SetupCode.ShellSections.Single(s => s.Id == "general") };
    Require(generalSec[0].Shared.Fields.Contains("IslandStyle"));
    var store = new SettingsStore { ReadOnly = true };
    store.Get<GeneralSettings>("general").IslandStyle = IslandStyle.Notch;
    var plan = SetupCode.Read(SetupCode.Export(store, generalSec), new SettingsStore { ReadOnly = true }, generalSec, out _);
    Require(plan is not null && JsonDocument.Parse(plan.Files["general"]).RootElement.GetProperty("IslandStyle").GetString() == "Notch");

    WpfTestApp.Run(app =>
    {
        var w = new NotchWindow();
        var mediaState = new MediaState(new MediaModule()) { HasSession = true, IsPlaying = true, Title = "Midnight City", Artist = "M83" };
        var compactMedia = MediaSegments.Compact(mediaState);
        var compactClock = StatsSegments.CompactClock(new StatsState { Clock = "21:30" });
        w.CompactLeftHost.Children.Add(compactMedia);
        w.CompactFallbackLeft.Visibility = Visibility.Collapsed;
        w.CompactRightHost.Children.Add(compactClock);
        w.PillStrip.Children.Add(new System.Windows.Controls.Border { Width = 460, Height = 22 });

        // State 1: Compact Dynamic Island
        w.InitPill(IslandStyle.DynamicIsland);
        Require(w.CurrentIslandStyle == IslandStyle.DynamicIsland);
        Require(!w.IsHoverExpanded);
        Require(w.IsCompactDynamicIsland);
        Require(w.SurfaceTopOffset == NotchWindow.DynamicIslandTopGap);
        Require(w.GlanceTopOffset == NotchWindow.DynamicIslandTopGap + NotchWindow.PillH + 6);
        Require(w.Surface.Margin.Top == 8);
        Require(w.Glance.Margin.Top == 52);
        Require(w.Surface.CornerRadius == new CornerRadius(22));
        Require(w.Surface.Width is >= NotchWindow.CompactMinW and <= NotchWindow.CompactMaxW);
        Require(w.CompactPillStrip.Visibility == Visibility.Visible && w.PillStrip.Visibility == Visibility.Collapsed);

        // State 2: HoverExpanded
        w.SetHoverExpanded(true, animate: false);
        Require(w.IsHoverExpanded);
        Require(!w.IsCompactDynamicIsland);
        Require(w.CompactPillStrip.Visibility == Visibility.Collapsed && w.PillStrip.Visibility == Visibility.Visible);
        Require(w.Surface.Width > NotchWindow.CompactMaxW);
        Require(w.Surface.CornerRadius == new CornerRadius(22));

        // State 3: PanelOpen
        w.SetOpen(true, animate: false);
        Require(w.PanelLayer.Visibility == Visibility.Visible);
        Require(w.Surface.Width == NotchWindow.PanelW);
        Require(w.Surface.Height == NotchWindow.PanelH);
        Require(w.Surface.CornerRadius == new CornerRadius(26));
        Require(w.Surface.Margin.Top == 8);

        // Close -> State 1 Compact
        w.SetHoverExpanded(false, animate: false);
        w.SetOpen(false, animate: false);
        Require(w.PanelLayer.Visibility == Visibility.Collapsed);
        Require(w.CompactPillStrip.Visibility == Visibility.Visible && w.PillStrip.Visibility == Visibility.Collapsed);
        Require(w.Surface.CornerRadius == new CornerRadius(22));
        Require(w.Surface.Width is >= NotchWindow.CompactMinW and <= NotchWindow.CompactMaxW);

        // Switch immediately to classic Notch
        w.SetIslandStyle(IslandStyle.Notch);
        Require(w.CurrentIslandStyle == IslandStyle.Notch);
        Require(w.SurfaceTopOffset == 0);
        Require(w.GlanceTopOffset == 44);
        Require(w.Surface.Margin.Top == 0);
        Require(w.Glance.Margin.Top == 44);
        Require(w.Surface.CornerRadius == new CornerRadius(0, 0, NotchWindow.PillR, NotchWindow.PillR));
        Require(w.PillStrip.Visibility == Visibility.Visible && w.CompactPillStrip.Visibility == Visibility.Collapsed);

        w.SetOpen(true, animate: false);
        Require(w.Surface.CornerRadius == new CornerRadius(0, 0, NotchWindow.PanelR, NotchWindow.PanelR));
        w.Close();
    });
}

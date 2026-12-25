using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Shell;

namespace MyIsland.Modules;

/// <summary>How often a module should refresh. The SHELL decides: Fast while the panel is open, Slow otherwise (collapsed or game bar).</summary>
public enum Cadence { Fast, Slow }

public interface INotchModule
{
    /// <summary>Called once on the UI thread at startup, after the window handle exists. Register cards/tabs/sections and start providers here. Exceptions are caught and logged.</summary>
    void Initialize(ModuleContext ctx);
}

/// <summary>Optional. Called on the UI thread whenever the shell mode changes the refresh cadence, and once after startup.</summary>
public interface ICadenceAware
{
    void SetCadence(Cadence cadence);
}

public interface IRegistryItem { string Id { get; } int Order { get; } }

public enum CardSize { Small = 1, Medium = 2 }

/// <summary>Optional interface for a Home card body that places a compact control (like an external link button) in its CardHost header.</summary>
public interface ICardHeaderAction
{
    FrameworkElement? CreateHeaderAction();
}

/// <summary>A card on the Home grid. Factory runs once; the body adapts to its arranged width. Every card supports Small.</summary>
public sealed record CardDescriptor(string Id, string Title, int DefaultOrder, Func<FrameworkElement> Factory,
    bool DefaultVisible = true, CardSize DefaultSize = CardSize.Small, IReadOnlyList<CardSize>? Sizes = null) : IRegistryItem
{
    public int Order => DefaultOrder;
    public IReadOnlyList<CardSize> SupportedSizes { get; } = (Sizes ?? [DefaultSize]).Prepend(CardSize.Small)
        .Where(s => Enum.IsDefined(s)).Distinct().OrderBy(s => s).ToArray();
}

/// <summary>Where a segment is hosted: the pill (left or right cluster), the compact Dynamic Island pill, the glance strip under the collapsed pill, the game bar, or the lyric strip below the game bar.</summary>
public enum SegmentSlot { PillLeft, PillRight, CompactLeft, CompactRight, Glance, GameBar, GameBarLyrics }

/// <summary>Display priority for Glance strip content: Game mode &gt; Agent/Priority &gt; Note Reminder &gt; Transfer Toast &gt; Capture Toast &gt; Chat Message Popup &gt; Default Glance.</summary>
public enum GlancePriority
{
    Default = 0,
    ChatPopup = 10,
    CaptureToast = 12,
    TransferToast = 13,
    OfficeToast = 14,
    NoteReminder = 15,
    AgentPriority = 20,
    GameMode = 30,
}

/// <summary>Attached priority on pill/compact segment elements so high-priority live activities (e.g. active screen recording) supersede default segments.</summary>
public static class PillSlot
{
    public static readonly DependencyProperty PriorityProperty = DependencyProperty.RegisterAttached(
        "Priority", typeof(int), typeof(PillSlot), new PropertyMetadata(0));

    public static int GetPriority(DependencyObject element) => (int)element.GetValue(PriorityProperty);
    public static void SetPriority(DependencyObject element, int value) => element.SetValue(PriorityProperty, value);
}

/// <summary>Posted on EventBus by Capture to create/attach a screenshot directly in the Notes module without tight coupling.</summary>
public sealed record CaptureSendToNotesRequest(byte[] PngBytes, string SuggestedTitle, bool OpenNotesTab = true);

/// <summary>Posted on EventBus by Office to send output files directly to the PhoneShare / Transfer queue.</summary>
public sealed record OfficeSendToTransferRequest(string[] FilePaths, bool OpenTransferTab = true);

/// <summary>Attached properties on a <see cref="SegmentSlot.Glance"/> segment element to declare dynamic priority and hover behavior.</summary>
public static class GlanceSlot
{
    public static readonly DependencyProperty PriorityProperty = DependencyProperty.RegisterAttached(
        "Priority", typeof(GlancePriority), typeof(GlanceSlot), new PropertyMetadata(GlancePriority.Default));

    public static readonly DependencyProperty SuppressHoverOpenProperty = DependencyProperty.RegisterAttached(
        "SuppressHoverOpen", typeof(bool), typeof(GlanceSlot), new PropertyMetadata(false));

    public static GlancePriority GetPriority(DependencyObject element) => (GlancePriority)element.GetValue(PriorityProperty);
    public static void SetPriority(DependencyObject element, GlancePriority value) => element.SetValue(PriorityProperty, value);

    public static bool GetSuppressHoverOpen(DependencyObject element) => (bool)element.GetValue(SuppressHoverOpenProperty);
    public static void SetSuppressHoverOpen(DependencyObject element, bool value) => element.SetValue(SuppressHoverOpenProperty, value);
}

/// <summary>Attached properties on a panel tab button to show a glyph and subtle module indicator dot.</summary>
public static class TabSlot
{
    public static readonly DependencyProperty HasBadgeProperty = DependencyProperty.RegisterAttached(
        "HasBadge", typeof(bool), typeof(TabSlot), new PropertyMetadata(false));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(TabSlot), new PropertyMetadata(""));

    public static bool GetHasBadge(DependencyObject element) => (bool)element.GetValue(HasBadgeProperty);
    public static void SetHasBadge(DependencyObject element, bool value) => element.SetValue(HasBadgeProperty, value);

    public static string GetGlyph(DependencyObject element) => (string)element.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject element, string value) => element.SetValue(GlyphProperty, value);
}

/// <summary>Generic external Windows toast observed on the bus; subscribers filter the app they care about.</summary>
public sealed record SystemToastObserved(string AppId, string AppName, string Title, string Body, DateTimeOffset ArrivalTime);

/// <summary>
/// A small view the shell hosts outside the panel. Segments are read once: pill and glance segments at startup, game bar segments on the
/// first entry into game mode, so register them in <c>Initialize</c> of an Early module (pill, glance) or any module (game bar) and never
/// later. Factory: called once, UI thread; it sets its own DataContext (or binds with Source).
/// The element owns its Visibility for data availability ("no battery" collapses the battery). The shell owns Margin and, in the game bar,
/// the per-segment user toggle. Segments never set their own outer Margin. Ids are unique across slots (module.slot.name); game bar ids
/// are persisted keys. Title and Hint: game bar only (Settings, Game mode, Segments).
/// </summary>
public sealed record SegmentDescriptor(string Id, SegmentSlot Slot, int Order, Func<FrameworkElement> Factory,
    string Title = "", string? Hint = null, Func<bool>? Presented = null, Action<bool>? SetPresented = null) : IRegistryItem;

/// <summary>One entry of <see cref="ModuleList.All"/>. Create is called only when the module is enabled. Early: registers pill or glance segments, so it initializes before the first frame.
/// Shared: the fields of the module's settings file (named Id) that a setup code carries, or null for none.
/// Glyph: its icon in the welcome tour's feature tiles (Segoe Fluent Icons).
/// Setup: optional static factory for the tour's Connect step (see <see cref="SetupContext"/>); null when there is nothing to set up right now.
/// Tip: optional one-line tip for the tour's last step, with real gestures; null for none.</summary>
public sealed record ModuleInfo(string Id, string Title, string Description, Func<INotchModule> Create, bool Early = false, SharedSettings? Shared = null,
    string Glyph = "", Func<SetupContext, SetupRow?>? Setup = null, Func<SetupContext, string?>? Tip = null, bool DefaultEnabled = true)
{
    public bool IsEnabled(GeneralSettings settings) => DefaultEnabled
        ? !settings.DisabledModules.Contains(Id, StringComparer.OrdinalIgnoreCase)
        : settings.LocalEnabledModules.Contains(Id, StringComparer.OrdinalIgnoreCase);

    public void SetEnabled(GeneralSettings settings, bool on)
    {
        if (DefaultEnabled)
        {
            settings.DisabledModules.RemoveAll(id => string.Equals(id, Id, StringComparison.OrdinalIgnoreCase));
            if (!on) settings.DisabledModules.Add(Id);
        }
        else
        {
            var local = settings.LocalEnabledModules.Where(id => !string.Equals(id, Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (on) local.Add(Id);
            settings.LocalEnabledModules = local;
        }
    }
}

/// <summary>A tab with custom input. The shell restores focus after a keyboard summon.</summary>
public interface IPanelKeyboardInput { void FocusInput(); }
/// <summary>Module shortcuts are released while this custom input surface owns the keyboard.</summary>
public interface IExclusiveKeyboardInput
{
    string Text { get; }
    void InsertText(string text);
}

/// <summary>A control with its own middle-click action. The debug channel presses it through the action a real click would reach.</summary>
public interface IMiddleClickTarget { void MiddleClick(bool releasedInside); }

/// <summary>
/// What a setup row (<see cref="ModuleInfo.Setup"/>) and a tip may use. The welcome tour builds rows before the module exists, so a row
/// uses only static helpers, these settings and the credential store: no providers, bus, shell or timers. The running module picks up what
/// a row saved when it starts; a module that is already running learns about it through its own static event. UI thread only.
/// </summary>
public sealed class SetupContext
{
    public required SettingsStore Settings { get; init; }
    /// <summary>Gestures by shortcut id, also for modules that are not created yet (saved gesture or the given default).</summary>
    public required Shortcuts Shortcuts { get; init; }
    /// <summary>Snapshot run: show demo values (a connected account, a chosen place), never write files or go online.</summary>
    public bool Demo => Settings.ReadOnly;
}

/// <summary>
/// One row of the tour's Connect step. The module keeps Status current (text and foreground brush): "Not connected", "Connected as @login".
/// Action sits on the right (buttons, a box). Detail, if any, shows under the row (a sign-in code, search results) and the module collapses it
/// while it has nothing to show. Work a row starts must stop when its elements unload.
/// </summary>
public sealed record SetupRow(string Title, string Glyph, TextBlock Status, FrameworkElement Action, FrameworkElement? Detail = null)
{
    /// <summary>Raised by <see cref="Success"/>; the tour plays its success moment (a check spring, the hero card).</summary>
    public event Action? Succeeded;

    /// <summary>Call when the row just connected something (signed in, picked a place), not for a state that was already there.</summary>
    public void Success() => Succeeded?.Invoke();
}

/// <summary>
/// Settings fields a setup code may carry (Settings, General, Share your setup). A field is its property name, with "Name:min..max" for a
/// number. Only plain preferences: never personal data, paths, history, or anything that starts a program or opens a port.
/// </summary>
public sealed record SharedSettings(Type Type, params string[] Fields);

/// <summary>A panel tab. Glyph is a Segoe Fluent Icons string (see Theme/Glyphs.cs). Factory is called once, lazily.
/// IsEmpty: true while the tab has nothing to show; the panel then opens on Home instead of this tab.
/// HasBadge: optional indicator dot shown on the tab icon until viewed.</summary>
public sealed record TabDescriptor(string Id, string Title, string Glyph, int Order, Func<FrameworkElement> Factory, Func<bool>? IsEmpty = null, Func<bool>? HasBadge = null) : IRegistryItem;

/// <summary>A section in the Settings window left nav. Factory is called once, lazily.</summary>
public sealed record SettingsSectionDescriptor(string Id, string Title, string Glyph, int Order, Func<FrameworkElement> Factory) : IRegistryItem;

/// <summary>One place dragged files can go, a tile on the drop screen. Drop runs on the UI thread after the screen closed, with the
/// dropped paths. A disabled target is dimmed, shows Subtitle as its reason and refuses the drop.</summary>
public sealed record DropTarget(string Id, string Title, string Glyph, Action<string[]> Drop, string? Subtitle = null, bool Enabled = true);

/// <summary>
/// What a module offers on the drop screen, the view the shell shows while files are dragged over the notch (spec/drop-screen.md).
/// Targets gets the dragged paths (empty when the source app does not say yet) and runs on the UI thread every time the screen shows:
/// filter what is in memory, no I/O. A source that returns no targets is left out. Glyph and Title head the source's group.
/// </summary>
public sealed record DropSourceDescriptor(string Id, string Title, string Glyph, int Order, Func<IReadOnlyList<string>, IReadOnlyList<DropTarget>> Targets) : IRegistryItem;

/// <summary>Module-owned quick control in the panel header, optionally repeated in the tray menu. Factories run on the UI thread.</summary>
public sealed record QuickActionDescriptor(string Id, int Order, Func<FrameworkElement> Factory, Func<MenuItem>? TrayFactory = null) : IRegistryItem;

/// <summary>
/// A collapsed pill state a module shows with demo data in a snapshot run (spec/diagnostics.md, <c>pill-&lt;State&gt;.png</c>). State <c>idle</c>
/// hides what the module adds to the resting pill; any other (<c>running</c>, <c>capture</c>, <c>waiting</c>, <c>agent</c>) shows it. Show
/// applies the state and returns the action that undoes it. Register only when <c>Settings.ReadOnly</c>.
/// </summary>
public sealed record DemoState(string Id, string State, int Order, Func<Action> Show) : IRegistryItem;

/// <summary>Optional for a module: extra standalone windows/views to render during <c>--snapshot</c> (e.g. Quick Paste flyout).</summary>
public interface ISnapshotViews
{
    void RenderSnapshots(Action<FrameworkElement, string> save);
}

/// <summary>One search result. Run (UI thread) does the whole action when the user picks it, including SelectTab or ClosePanel.</summary>
public sealed record SearchHit(string Title, string Subtitle, Action Run)
{
    /// <summary>One line of <paramref name="text"/> around the first match of <paramref name="query"/>, for a hit title.</summary>
    public static string Snippet(string text, string query, int max = 90)
    {
        var at = Math.Max(0, text.IndexOf(query, StringComparison.OrdinalIgnoreCase));
        var from = at > max / 3 ? at - max / 3 : 0;
        var s = text.AsSpan(from, Math.Min(max, text.Length - from)).ToString().ReplaceLineEndings(" ").Trim();
        return (from > 0 ? "…" : "") + s + (from + max < text.Length ? "…" : "");
    }
}

/// <summary>
/// What a module offers to the Search tab (the search module reads the registry; without it nobody does). Find runs on the UI thread on
/// every keystroke with the trimmed query (never empty): filter what is already in memory, case-insensitive, no I/O. The search module
/// caps the count and draws Glyph and Title next to each hit.
/// </summary>
public sealed record SearchSource(string Id, string Title, string Glyph, int Order, Func<string, IEnumerable<SearchHit>> Find) : IRegistryItem;

public sealed class Registry<T> where T : class, IRegistryItem
{
    readonly List<T> _items = new();
    readonly Dictionary<string, string> _owners = new();
    internal string RegistrationOwner { get; set; } = "";
    public string OwnerOf(string id) => _owners.GetValueOrDefault(id, "");
    IReadOnlyList<T>? _sorted;

    /// <summary>Raised (UI thread) after any registration.</summary>
    public event Action? Changed;

    /// <summary>Registering an existing Id replaces it.</summary>
    public void Register(T item)
    {
        _items.RemoveAll(i => i.Id == item.Id);
        _items.Add(item);
        _owners[item.Id] = RegistrationOwner;
        _sorted = null;
        Changed?.Invoke();
    }

    /// <summary>A registered item has new content: whoever shows this registry should read it again. UI thread.</summary>
    public void Invalidate() => Changed?.Invoke();

    public IReadOnlyList<T> Items => _sorted ??= _items.OrderBy(i => i.Order).ToList();
    public T? Find(string id) => _items.FirstOrDefault(i => i.Id == id);
}

/// <summary>Everything a module may touch. Do not reach for App.Current or shell internals instead.</summary>
public sealed class ModuleContext
{
    public required EventBus Bus { get; init; }
    public required SettingsStore Settings { get; init; }
    /// <summary>Raw RegisterHotKey, for a key held only for a moment (Esc while picking a color). Anything lasting goes in <see cref="Shortcuts"/>.</summary>
    public required HotkeyService Hotkeys { get; init; }
    /// <summary>Global hotkeys the user can change in Settings, Hotkeys: declare each with <c>Shortcuts.Add</c> in <c>Initialize</c>.</summary>
    public required Shortcuts Shortcuts { get; init; }
    /// <summary>Sounds the user can replace with a file in Settings, Sounds: declare each with <c>Sounds.Add</c> in <c>Initialize</c>, play with <c>Sounds.Play</c>.</summary>
    public required Sounds Sounds { get; init; }
    public required IShell Shell { get; init; }
    public required Dispatcher Dispatcher { get; init; }
    public required Registry<CardDescriptor> Cards { get; init; }
    public required Registry<TabDescriptor> Tabs { get; init; }
    public required Registry<SettingsSectionDescriptor> SettingsSections { get; init; }
    /// <summary>Small views hosted by the shell outside the panel: pill clusters, glance strip, game bar. Read once, see <see cref="SegmentDescriptor"/>.</summary>
    public required Registry<SegmentDescriptor> Segments { get; init; }
    /// <summary>Content the Search tab can find, see <see cref="SearchSource"/>. Register in <c>Initialize</c>.</summary>
    public required Registry<SearchSource> Search { get; init; }
    /// <summary>Snapshot run only: pill states the snapshot shows one at a time, see <see cref="DemoState"/>.</summary>
    public Registry<DemoState> Demos { get; init; } = new();
    public Registry<QuickActionDescriptor> QuickActions { get; init; } = new();
    /// <summary>Where files dragged onto the notch can go: the drop screen lists every source's targets. Register in <c>Initialize</c>.</summary>
    public Registry<DropSourceDescriptor> Drops { get; init; } = new();
    /// <summary>Read-only local consumer snapshots. Register module-owned projections during Initialize.</summary>
    public Core.Consumers.ConsumerRegistry Consumers { get; init; } = new();
    /// <summary>Optional cross-module service contracts registered during Initialize (e.g. IAgentApprovalBridge).</summary>
    public Dictionary<Type, object> Services { get; init; } = new();
    /// <summary>A --snapshot, --smoke-test, --measure or --debug-control run: nothing may change files outside the app's own data folder.</summary>
    public bool Diagnostic { get; init; }
}

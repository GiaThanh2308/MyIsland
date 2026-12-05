using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using MyIsland.Core;
using MyIsland.Interop;
using MyIsland.Shell.Settings;
using MyIsland.Theme;

namespace MyIsland.Modules.Clipboard;

public sealed class ClipboardSettings
{
    /// <summary>Encrypted DPAPI history at clipboard.dat + clipboard_images/.</summary>
    public bool Persist { get; set; } = true;
    public bool PasteAsPlainTextDefault { get; set; }
    public bool QuickPasteEnabled { get; set; } = true;
    public QuickPasteButton QuickPasteTrigger { get; set; } = QuickPasteButton.MiddleButton;
    public int QuickPasteHoldMs { get; set; } = 500;
}

internal sealed record ClipReady(ClipEntry Entry);

/// <summary>
/// Smart Clipboard &amp; Quick Paste module:
/// - Encrypted DPAPI storage at %LocalAppData%\MyIsland\clipboard.dat + clipboard_images\ with atomic writes &amp; orphan GC.
/// - Sensitive format exclusion (ExcludeClipboardContentFromMonitorProcessing, CanIncludeInClipboardHistory, Clipboard Viewer Ignore).
/// - Foreground HWND tracking + Win32 SendInput Ctrl+V direct pasting.
/// - Low-level WH_MOUSE_LL Quick Paste flyout with 8px drag cancel, fullscreen/MyIsland filter, and ES_PASSWORD/UIA password blocking.
/// </summary>
public sealed class ClipboardModule : INotchModule, ICadenceAware, ISnapshotViews, IDisposable
{
    const int MaxEntries = 60;
    const int QuickPasteRecentLimit = 8;

    static ClipboardModule? _fgInstance;

    ModuleContext _ctx = null!;
    readonly ClipboardState _st = new();
    ClipboardSettings _cfg = null!;
    ClipboardStore _store = null!;
    HwndSourceHook? _hook;
    DispatcherTimer? _capTimer, _ageTimer, _holdTimer;
    readonly AutoResetEvent _wake = new(false);
    Thread? _worker;
    volatile bool _disposed;
    int _pending;
    uint _selfSeq, _lastSeq;
    bool _fast;

    // Foreground window tracking (last external non-MyIsland window)
    nint _fgHook;
    nint _lastExternalHwnd;

    // Quick Paste state
    readonly QuickPasteHoldTracker _hold = new();
    ClipboardNative.LowLevelMouseHook? _mouseHook;
    QuickPasteFlyout? _flyout;
    int _holdSeq;

    public void Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _cfg = ctx.Settings.Get<ClipboardSettings>("clipboard");
        _cfg.QuickPasteHoldMs = QuickPasteHoldTracker.ClampHoldMs(_cfg.QuickPasteHoldMs);
        _st.PlainTextMode = _cfg.PasteAsPlainTextDefault;
        _store = new ClipboardStore();
        _hold.HoldDurationMs = _cfg.QuickPasteHoldMs;

        ctx.Tabs.Register(new TabDescriptor("clipboard", "Clipboard", Glyphs.Clipboard, 20, () => new ClipboardTab(this, _st), () => _st.Entries.Count == 0));
        ctx.Cards.Register(new CardDescriptor("clipboard", "Clipboard", 30, () => new ClipboardCard(this, _st), DefaultVisible: false));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor("clipboard", "Clipboard", Glyphs.Clipboard, 30, BuildSettings));
        ctx.Search.Register(new SearchSource("clipboard", "Clipboard", Glyphs.Clipboard, 10, q => _st.Entries
            .Where(e => e.Text.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(e => new SearchHit(SearchHit.Snippet(e.Text, q), Loc.F("clipboard.search_paste", e.Meta), () => PasteIntoLastWindow(e, _st.PlainTextMode)))));

        ctx.Bus.Subscribe<ClipReady>(e => Add(e.Entry));
        ctx.Shell.TabChanged += _ => UpdateAgeTimer();
        Loc.LanguageChanged += OnLanguageChanged;

        if (ctx.Settings.ReadOnly) { Seed(); return; }

        LoadPersisted();
        StartForegroundTracking();

        _hook = Hook;
        ctx.Shell.AddHwndHook(_hook);
        _st.IsAvailable = ClipboardNative.AddClipboardFormatListener(ctx.Shell.Hwnd);
        if (!_st.IsAvailable) Log.Warn("AddClipboardFormatListener failed; clipboard history unavailable");

        SyncMouseHook();
    }

    public void SetCadence(Cadence cadence)
    {
        _fast = cadence == Cadence.Fast;
        if (_fast) _flyout?.HideFlyout();
        UpdateAgeTimer();
    }

    // ---------- foreground HWND tracking ----------

    unsafe void StartForegroundTracking()
    {
        CaptureCurrentForeground();
        _fgInstance = this;
        _fgHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, 0, &OnForegroundChanged, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
    }

    [UnmanagedCallersOnly]
    static void OnForegroundChanged(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try { _fgInstance?.RecordForeground(hwnd); } catch { }
    }

    void CaptureCurrentForeground()
    {
        var fg = Native.GetForegroundWindow();
        if (fg != 0) RecordForeground(fg);
    }

    void RecordForeground(nint hwnd)
    {
        if (hwnd == 0 || !Native.IsWindowVisible(hwnd)) return;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return;
        _lastExternalHwnd = hwnd;
    }

    // ---------- clipboard listener ----------

    nint Hook(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == ClipboardNative.WM_CLIPBOARDUPDATE) Arm(35);
        return 0;
    }

    void Arm(int ms)
    {
        if (_capTimer is null)
        {
            _capTimer = new DispatcherTimer(DispatcherPriority.Normal, _ctx.Dispatcher);
            _capTimer.Tick += (_, _) => Capture();
        }
        _capTimer.Stop();
        _capTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _capTimer.Start();
    }

    void Capture()
    {
        _capTimer?.Stop();
        if (_disposed) return;
        uint seq = ClipboardNative.GetClipboardSequenceNumber();
        if (seq == _selfSeq || seq == _lastSeq) return;
        _lastSeq = seq;
        Volatile.Write(ref _pending, (int)seq);
        if (_worker is null)
        {
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "MyIsland.Clipboard" };
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }
        _wake.Set();
    }

    void WorkerLoop()
    {
        while (!_disposed)
        {
            _wake.WaitOne();
            if (_disposed) break;
            while (!_disposed && Interlocked.Exchange(ref _pending, 0) != 0)
            {
                try
                {
                    string? text = null; byte[]? dib = null; string[]? files = null;
                    var r = ReadResult.Busy;
                    for (int i = 1; i <= 6 && r == ReadResult.Busy && !_disposed; i++)
                    {
                        r = ClipboardNative.Read(0, out text, out dib, out files);
                        if (r == ReadResult.Busy) Thread.Sleep(40 * i);
                    }
                    if (r != ReadResult.Ok) continue;

                    ClipEntry? entry = text is not null
                        ? ClipProcessor.FromText(text)
                        : files is not null
                            ? ClipProcessor.FromPaths(files)
                            : ClipProcessor.FromDib(dib!);
                    dib = null;

                    if (entry is not null)
                    {
                        if (entry.IsImage && entry.Png is { Length: > 0 } png && _cfg.Persist && !_ctx.Settings.ReadOnly)
                        {
                            entry.ImageFileName ??= entry.Id + ".png";
                            try { _store.SaveImageBytes(entry.ImageFileName, png); }
                            catch (Exception ex) { Log.Warn("Saving clipboard image failed", ex); }
                        }
                        _ctx.Bus.Post(new ClipReady(entry));
                    }
                }
                catch (Exception ex) { Log.Warn("Clipboard capture failed", ex); }
            }
        }
    }

    // ---------- history (UI thread) ----------

    int PinnedCount(ClipEntry? except = null) => _st.Entries.Count(e => e.Pinned && e != except);

    void Add(ClipEntry e)
    {
        var list = _st.Entries;
        var dup = list.FirstOrDefault(x => x.IsImage == e.IsImage && x.Key == e.Key);
        if (dup is not null)
        {
            if (e.IsImage && !string.IsNullOrEmpty(e.ImageFileName) && e.ImageFileName != dup.ImageFileName)
                _store.DeleteImage(e.ImageFileName);
            dup.Created = DateTime.Now;
            dup.Subtitle = Subtitle(dup);
            Reposition(dup);
            Changed();
            return;
        }
        e.Subtitle = Subtitle(e);
        list.Insert(PinnedCount(), e);
        while (list.Count > MaxEntries)
        {
            int i = list.Count - 1;
            while (i > 0 && list[i].Pinned) i--;
            if (i < 0 || list[i].Pinned) break;
            var removed = list[i];
            list.RemoveAt(i);
            if (removed.IsImage) _store.DeleteImage(removed.ImageFileName);
        }
        Changed();
        if (e.IsImage)
        {
            // Keep thumbnail in memory and load PNG from disk when needed to preserve < 80 MB working set
            if (_cfg.Persist && !string.IsNullOrEmpty(e.ImageFileName) && File.Exists(Path.Combine(_store.ImagesDir, e.ImageFileName)))
                e.Png = null;
            MemoryTrim.AfterActivity();
        }
    }

    void Reposition(ClipEntry e)
    {
        int to = e.Pinned ? 0 : PinnedCount(e);
        int from = _st.Entries.IndexOf(e);
        if (from >= 0 && from != to) _st.Entries.Move(from, to);
    }

    void Changed()
    {
        _st.Recount();
        Persist();
    }

    internal void Remove(ClipEntry e)
    {
        _st.Entries.Remove(e);
        if (e.IsImage) _store.DeleteImage(e.ImageFileName);
        Changed();
    }

    internal ContextMenu RowMenu(ClipEntry e)
    {
        IDisposable? hold = null;
        var menu = new ContextMenu();

        var paste = new MenuItem { Header = "Dán ngay" };
        paste.Click += (_, _) => PasteIntoLastWindow(e, _st.PlainTextMode);
        menu.Items.Add(paste);

        if (!e.IsImage)
        {
            var pastePlain = new MenuItem { Header = "Dán văn bản thuần" };
            pastePlain.Click += (_, _) => PasteIntoLastWindow(e, plainText: true);
            menu.Items.Add(pastePlain);
        }

        var copy = new MenuItem { Header = "Sao chép lại" };
        copy.Click += (_, _) => CopyAgain(e);
        menu.Items.Add(copy);

        var pin = new MenuItem { Header = e.Pinned ? "Bỏ ghim" : "Ghim lên đầu" };
        pin.Click += (_, _) => TogglePin(e);
        menu.Items.Add(pin);

        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = "Xóa mục này" };
        delete.Click += (_, _) => Remove(e);
        menu.Items.Add(delete);

        menu.Opened += (_, _) => hold ??= _ctx.Shell.HoldOpen();
        menu.Closed += (_, _) => { hold?.Dispose(); hold = null; };
        return menu;
    }

    /// <summary>Clears everything except pinned entries, cleaning up unreferenced image files.</summary>
    internal void Clear()
    {
        for (int i = _st.Entries.Count - 1; i >= 0; i--)
        {
            if (_st.Entries[i].Pinned) continue;
            var e = _st.Entries[i];
            _st.Entries.RemoveAt(i);
            if (e.IsImage) _store.DeleteImage(e.ImageFileName);
        }
        Changed();
    }

    internal void TogglePin(ClipEntry e) { e.Pinned = !e.Pinned; Reposition(e); Changed(); }

    internal void CopyAgain(ClipEntry e, bool plainText = false) => _ = WriteEntryToClipboardAsync(e, plainText, feedback: true);

    /// <summary>
    /// Closes MyIsland panel, restores focus to the last active external window, loads the entry into Clipboard
    /// (ignoring self-capture), checks password field safety, and sends Ctrl+V via SendInput.
    /// </summary>
    internal void PasteIntoLastWindow(ClipEntry e, bool plainText = false) => _ = PasteIntoWindowAsync(e, _lastExternalHwnd, plainText, closePanel: true);

    async Task PasteIntoWindowAsync(ClipEntry e, nint targetHwnd, bool plainText, bool closePanel)
    {
        if (_ctx.Settings.ReadOnly)
        {
            CopyAgain(e, plainText);
            return;
        }

        if (closePanel)
        {
            _ctx.Shell.ClosePanel();
            await Task.Delay(55);
        }

        if (targetHwnd != 0 && Native.IsWindowVisible(targetHwnd))
        {
            var fg = Native.GetForegroundWindow();
            if (fg != targetHwnd)
            {
                Native.SetForegroundWindow(targetHwnd);
                await Task.Delay(45);
            }
        }

        // Security check: never auto-paste into a password field
        if (await PasswordFieldDetector.IsFocusedElementPasswordAsync())
        {
            Log.Info("Direct paste blocked: focused control is a password field");
            return;
        }

        var written = await WriteEntryToClipboardAsync(e, plainText, feedback: !closePanel);
        if (!written) return;

        await Task.Delay(25);
        ClipboardNative.SendCtrlV();
    }

    async Task<bool> WriteEntryToClipboardAsync(ClipEntry e, bool plainText, bool feedback)
    {
        if (e.IsImage)
        {
            var png = e.Png ?? _store.LoadImageBytes(e.ImageFileName);
            if (png is null || png.Length == 0) return false;
            var dib = await Task.Run(() => ClipProcessor.PngToDib(png));
            var ok = ClipboardNative.WriteDib(_ctx.Shell.Hwnd, dib);
            MarkWritten(e, ok, feedback);
            return ok;
        }
        else
        {
            var text = plainText ? ClipProcessor.ToPlainText(e.Text) : e.Text;
            var ok = ClipboardNative.WriteText(_ctx.Shell.Hwnd, text);
            MarkWritten(e, ok, feedback);
            return ok;
        }
    }

    void MarkWritten(ClipEntry e, bool ok, bool feedback)
    {
        _selfSeq = ClipboardNative.GetClipboardSequenceNumber();
        if (!ok || !feedback) return;
        e.JustCopied = true;
        _st.NotifyFlash();
        Task.Delay(1200).ContinueWith(_ => _ctx.Bus.Run(() => { if (!_disposed) { e.JustCopied = false; _st.NotifyFlash(); } }));
    }

    // ---------- WH_MOUSE_LL Quick Paste ----------

    void SyncMouseHook()
    {
        if (_ctx.Settings.ReadOnly || _disposed) return;
        _hold.HoldDurationMs = QuickPasteHoldTracker.ClampHoldMs(_cfg.QuickPasteHoldMs);

        if (_cfg.QuickPasteEnabled)
        {
            if (_mouseHook is null)
            {
                _mouseHook = new ClipboardNative.LowLevelMouseHook(OnLowLevelMouse);
                _mouseHook.Install();
                if (!_mouseHook.IsInstalled) Log.Warn("WH_MOUSE_LL installation failed; Quick Paste unavailable");
            }
        }
        else
        {
            _holdTimer?.Stop();
            _hold.Cancel();
            _flyout?.HideFlyout();
            _mouseHook?.Uninstall();
            _mouseHook = null;
        }
    }

    bool OnLowLevelMouse(int msg, POINT pt, uint flags)
    {
        if (_disposed) return false;

        // Clicking outside the visible Quick Paste flyout dismisses it immediately
        if (_flyout is { IsVisible: true } && msg is ClipboardNative.WM_LBUTTONDOWN or ClipboardNative.WM_RBUTTONDOWN or ClipboardNative.WM_MBUTTONDOWN)
        {
            if (!_flyout.ContainsScreenPoint(pt.X, pt.Y))
                _ctx.Dispatcher.BeginInvoke(() => _flyout?.HideFlyout());
        }

        var downMsg = _cfg.QuickPasteTrigger == QuickPasteButton.RightButton ? ClipboardNative.WM_RBUTTONDOWN : ClipboardNative.WM_MBUTTONDOWN;
        var upMsg = _cfg.QuickPasteTrigger == QuickPasteButton.RightButton ? ClipboardNative.WM_RBUTTONUP : ClipboardNative.WM_MBUTTONUP;

        if (msg == downMsg)
        {
            _hold.HoldDurationMs = QuickPasteHoldTracker.ClampHoldMs(_cfg.QuickPasteHoldMs);
            _hold.OnButtonDown(pt.X, pt.Y, Environment.TickCount64);
            var seq = ++_holdSeq;
            StartHoldTimer(seq, pt);
            return false;
        }

        if (msg == ClipboardNative.WM_MOUSEMOVE)
        {
            if (_hold.IsHolding && !_hold.OnPointerMove(pt.X, pt.Y))
                _holdTimer?.Stop();
            return false;
        }

        if (msg == upMsg)
        {
            _holdTimer?.Stop();
            var triggered = _hold.OnButtonUp();
            // If Right-Button hold triggered Quick Paste, suppress trailing WM_RBUTTONUP so native context menu does not pop over the flyout
            return triggered && _cfg.QuickPasteTrigger == QuickPasteButton.RightButton;
        }

        return false;
    }

    void StartHoldTimer(int seq, POINT downPt)
    {
        if (_holdTimer is null)
        {
            _holdTimer = new DispatcherTimer(DispatcherPriority.Input, _ctx.Dispatcher);
            _holdTimer.Tick += (_, _) =>
            {
                _holdTimer.Stop();
                if (_holdTimer.Tag is (int s, POINT p) && s == _holdSeq)
                    _ = EvaluateAndOpenQuickPasteAsync(p);
            };
        }
        _holdTimer.Stop();
        _holdTimer.Interval = TimeSpan.FromMilliseconds(QuickPasteHoldTracker.ClampHoldMs(_cfg.QuickPasteHoldMs));
        _holdTimer.Tag = (seq, downPt);
        _holdTimer.Start();
    }

    async Task EvaluateAndOpenQuickPasteAsync(POINT pt)
    {
        if (_disposed || !_cfg.QuickPasteEnabled) return;
        if (!_hold.CanTriggerAt(Environment.TickCount64)) return;

        bool insideMyIsland = ClipboardNative.IsPointInCurrentProcessWindow(pt.X, pt.Y);
        bool fullscreen = _ctx.Shell.IsGameMode || ClipboardNative.IsFullscreenAppActive();
        if (QuickPasteHoldTracker.ShouldSuppressTrigger(insideMyIsland, fullscreen, isPasswordField: false))
        {
            _hold.Cancel();
            return;
        }

        // Asynchronous lightweight password check (Win32 ES_PASSWORD + UIA IsPasswordProperty with short timeout)
        bool isPassword = await PasswordFieldDetector.IsFocusedElementPasswordAsync();
        if (_disposed || !_hold.CanTriggerAt(Environment.TickCount64)) return;
        if (QuickPasteHoldTracker.ShouldSuppressTrigger(insideMyIsland, fullscreen, isPassword))
        {
            _hold.Cancel();
            if (isPassword) Log.Info("Quick Paste blocked: focused element is a password field");
            return;
        }

        if (!_hold.TryMarkTriggered(Environment.TickCount64)) return;

        var targetHwnd = Native.GetForegroundWindow();
        if (targetHwnd != 0) RecordForeground(targetHwnd);

        var items = GetQuickPasteItems();
        EnsureFlyout();
        _flyout!.ShowItems(items, _st.PlainTextMode, pt.X, pt.Y);
    }

    internal IReadOnlyList<ClipEntry> GetQuickPasteItems()
    {
        var pinned = _st.Entries.Where(e => e.Pinned).ToList();
        var recent = _st.Entries.Where(e => !e.Pinned).Take(QuickPasteRecentLimit).ToList();
        return pinned.Concat(recent).ToList();
    }

    void EnsureFlyout()
    {
        if (_flyout is not null) return;
        _flyout = new QuickPasteFlyout(
            onSelect: (entry, plain) => _ = PasteIntoWindowAsync(entry, _lastExternalHwnd != 0 ? _lastExternalHwnd : Native.GetForegroundWindow(), plain, closePanel: false),
            onPlainTextChanged: on => _st.PlainTextMode = on);
    }

    /// <summary>Snapshot helper: renders QuickPasteFlyout with demo items without installing hooks.</summary>
    internal QuickPasteFlyout ShowSnapshotFlyout()
    {
        EnsureFlyout();
        _flyout!.ShowItems(GetQuickPasteItems(), _st.PlainTextMode, 0, 0, offscreen: true);
        return _flyout;
    }

    public void RenderSnapshots(Action<FrameworkElement, string> save)
    {
        var flyout = ShowSnapshotFlyout();
        try
        {
            flyout.UpdateLayout();
            save((FrameworkElement)flyout.Content, "quickpaste-flyout");
        }
        finally
        {
            flyout.HideFlyout();
        }
    }

    // ---------- relative time ----------

    void UpdateAgeTimer()
    {
        if (_fast && _ctx.Shell.ActiveTab == "clipboard")
        {
            UpdateAges();
            _ageTimer ??= CreateAgeTimer();
            _ageTimer.Start();
        }
        else _ageTimer?.Stop();
    }

    DispatcherTimer CreateAgeTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background, _ctx.Dispatcher) { Interval = TimeSpan.FromSeconds(30) };
        t.Tick += (_, _) => UpdateAges();
        return t;
    }

    void UpdateAges() { foreach (var e in _st.Entries) e.Subtitle = Subtitle(e); }

    static string Subtitle(ClipEntry e)
    {
        var d = DateTime.Now - e.Created;
        var age = d.TotalSeconds < 60 ? Loc.T("clipboard.age.now")
            : d.TotalMinutes < 60 ? Loc.F("clipboard.age.min", (int)d.TotalMinutes)
            : d.TotalHours < 24 ? Loc.F("clipboard.age.hour", (int)d.TotalHours)
            : Loc.F("clipboard.age.day", (int)d.TotalDays);
        return $"{e.Meta} · {age}";
    }

    // ---------- DPAPI persistence ----------

    void Persist()
    {
        if (_ctx.Settings.ReadOnly) return;
        if (!_cfg.Persist)
        {
            _store.ClearPersisted();
            return;
        }
        try { _store.Save(_st.Entries, MaxEntries); }
        catch (Exception ex) { Log.Warn("Saving DPAPI clipboard.dat failed", ex); }
    }

    void SaveConfig() => _ctx.Settings.Save("clipboard", _cfg);

    void LoadPersisted()
    {
        if (!_cfg.Persist) return;
        foreach (var e in _store.Load(MaxEntries))
        {
            e.Subtitle = Subtitle(e);
            _st.Entries.Add(e);
        }
        _st.Recount();
    }

    // ---------- settings section ----------

    FrameworkElement BuildSettings()
    {
        var page = UiKit.Page(Loc.T("settings.clipboard.title"));

        var keep = UiKit.Toggle(_cfg.Persist, on =>
        {
            _cfg.Persist = on;
            SaveConfig();
            if (on) Persist(); else _store.ClearPersisted();
        });
        page.Children.Add(UiKit.Row(Loc.T("settings.clipboard.persist"), Loc.T("settings.clipboard.persist_hint"), keep));

        var plainDefault = UiKit.Toggle(_cfg.PasteAsPlainTextDefault, on =>
        {
            _cfg.PasteAsPlainTextDefault = on;
            _st.PlainTextMode = on;
            SaveConfig();
        });
        page.Children.Add(UiKit.Row(Loc.T("settings.clipboard.plain_default"), Loc.T("settings.clipboard.plain_default_hint"), plainDefault));

        var qpToggle = UiKit.Toggle(_cfg.QuickPasteEnabled, on =>
        {
            _cfg.QuickPasteEnabled = on;
            SaveConfig();
            SyncMouseHook();
        });
        page.Children.Add(UiKit.Row(Loc.T("settings.clipboard.quickpaste"), Loc.T("settings.clipboard.quickpaste_hint"), qpToggle));

        var triggerCombo = new ComboBox
        {
            Width = 180,
            Items = { Loc.T("settings.clipboard.middle"), Loc.T("settings.clipboard.right") },
            SelectedIndex = _cfg.QuickPasteTrigger == QuickPasteButton.RightButton ? 1 : 0
        };
        triggerCombo.SelectionChanged += (_, _) =>
        {
            _cfg.QuickPasteTrigger = triggerCombo.SelectedIndex == 1 ? QuickPasteButton.RightButton : QuickPasteButton.MiddleButton;
            SaveConfig();
        };
        page.Children.Add(UiKit.Row(Loc.T("settings.clipboard.trigger"), Loc.T("settings.clipboard.trigger_hint"), triggerCombo));

        var holdSlider = GeneralSection.SliderBox(
            QuickPasteHoldTracker.MinHoldMs,
            QuickPasteHoldTracker.MaxHoldMs,
            50,
            QuickPasteHoldTracker.ClampHoldMs(_cfg.QuickPasteHoldMs),
            v =>
            {
                _cfg.QuickPasteHoldMs = QuickPasteHoldTracker.ClampHoldMs(v);
                _hold.HoldDurationMs = _cfg.QuickPasteHoldMs;
                SaveConfig();
            },
            "ms");
        page.Children.Add(UiKit.Row(Loc.T("settings.clipboard.hold_ms"), Loc.T("settings.clipboard.hold_ms_hint"), holdSlider));

        var clear = new Button { Content = Loc.T("settings.clipboard.clear_btn"), Padding = new Thickness(12, 6, 12, 6) };
        clear.SetBinding(UIElement.IsEnabledProperty, new System.Windows.Data.Binding(nameof(ClipboardState.HasUnpinned)) { Source = _st });
        clear.Click += (_, _) => Clear();
        page.Children.Add(UiKit.Row(Loc.T("settings.clipboard.clear"), Loc.T("settings.clipboard.clear_hint"), clear));

        if (!_st.IsAvailable)
        {
            var w = UiKit.Text(Loc.T("settings.clipboard.unavailable"), "Muted");
            w.Margin = new Thickness(0, 8, 0, 0);
            page.Children.Add(w);
        }
        return page;
    }

    // ---------- snapshot demo data ----------

    void Seed()
    {
        string[] texts =
        [
            "https://github.com/dotnet/wpf/issues/1234",
            @"C:\Projects\MyIsland\src\MyIsland\Modules\Clipboard\ClipboardModule.cs",
            "public static int Fib(int n)\n{\n    return n < 2 ? n : Fib(n - 1) + Fib(n - 2);\n}",
            "Ghi chú họp: kiểm tra lại Quick Paste WH_MOUSE_LL và mã hóa DPAPI.",
        ];
        foreach (var t in texts)
        {
            if (ClipProcessor.FromText(t) is { } e)
            {
                e.Created = DateTime.Now.AddMinutes(-3 * (_st.Entries.Count + 1));
                e.Subtitle = Subtitle(e);
                _st.Entries.Add(e);
            }
        }
        if (ClipProcessor.FromDib(DemoDib()) is { } img)
        {
            img.Created = DateTime.Now.AddMinutes(-9);
            img.Subtitle = Subtitle(img);
            _st.Entries.Insert(2, img);
        }
        _st.Entries[0].Pinned = true;
        _st.Recount();
    }

    static byte[] DemoDib()
    {
        const int w = 320, h = 180;
        var dib = new byte[40 + w * h * 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), h);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = 40 + (y * w + x) * 4;
                dib[o] = (byte)(255 - y); dib[o + 1] = (byte)(x * 255 / w); dib[o + 2] = (byte)(90 + y / 2);
            }
        return dib;
    }

    void OnLanguageChanged()
    {
        _ctx?.Dispatcher.BeginInvoke(() => { UpdateAges(); _st.Recount(); });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loc.LanguageChanged -= OnLanguageChanged;
        _holdTimer?.Stop();
        _capTimer?.Stop();
        _ageTimer?.Stop();
        _mouseHook?.Dispose();
        _mouseHook = null;
        if (_fgHook != 0)
        {
            Native.UnhookWinEvent(_fgHook);
            _fgHook = 0;
        }
        if (_fgInstance == this) _fgInstance = null;
        try { if (_ctx?.Shell is { Hwnd: not 0 } s && !_ctx.Settings.ReadOnly) ClipboardNative.RemoveClipboardFormatListener(s.Hwnd); } catch { }
        _flyout?.Close();
        _flyout = null;
        try { _wake.Set(); } catch { }
    }
}

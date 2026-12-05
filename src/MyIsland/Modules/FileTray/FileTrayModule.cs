using System.Windows;
using System.Windows.Media;
using MyIsland.Theme;

namespace MyIsland.Modules.FileTray;

/// <summary>
/// File tray and two-way PhoneShare / Transfer module (LAN / Wi-Fi and 4G Cloudflare Quick Tunnel).
/// </summary>
public sealed class FileTrayModule : INotchModule, ICadenceAware, ISnapshotViews, IDisposable
{
    internal const string TransferTabId = "transfer";

    FileTrayService? _svc;
    PhoneShareService? _share;
    FileTrayState? _state;
    Shell.IShell? _shell;

    public void Initialize(ModuleContext ctx)
    {
        var state = _state = new FileTrayState();
        var svc = _svc = new FileTrayService(ctx, state);
        var share = _share = new PhoneShareService(ctx, state, svc);
        var shell = _shell = ctx.Shell;

        ctx.Tabs.Register(new TabDescriptor("files", "Files", Glyphs.Folder, 40, () => new FileTrayView(svc, state, shell, share), () => state.IsEmpty && !state.Share.IsActive));
        ctx.Tabs.Register(new TabDescriptor(TransferTabId, "Transfer", "\uE8EA", 42, () => new PhoneShareView(share, state.Share, shell)));
        ctx.Cards.Register(new CardDescriptor("files", "File tray", 80, () => new FileTrayCard(shell) { DataContext = state }, DefaultVisible: false));
        ctx.SettingsSections.Register(new SettingsSectionDescriptor(TransferTabId, "Transfer", "\uE8EA", 42,
            () => PhoneShareSettingsSection.Create(share, state.Share, ctx.Settings.ReadOnly)));

        // Dynamic Island Live Activity (LAN / 4G + transfer %) and 5s TransferGlance pop-up.
        ctx.Segments.Register(new SegmentDescriptor("phoneshare.compact.right", SegmentSlot.CompactRight, 5,
            () => PhoneShareSegments.CompactIndicator(state.Share)));
        ctx.Segments.Register(new SegmentDescriptor("phoneshare.pill.right", SegmentSlot.PillRight, 4,
            () => PhoneShareSegments.PillIndicator(state.Share)));
        ctx.Segments.Register(new SegmentDescriptor("phoneshare.glance", SegmentSlot.Glance, 14,
            () => PhoneShareSegments.Glance(
                state.Share,
                onOpenFile: share.OpenGlanceFile,
                onOpenFolder: share.OpenGlanceFolder,
                onCopy: share.CopyGlanceContent,
                onDismiss: share.DismissGlance)));

        ctx.Search.Register(new SearchSource("files", "File tray", Glyphs.Folder, 20, q => state.Items
            .Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(i => new SearchHit(i.Name, i.Path, () => { svc.Open(i); shell.ClosePanel(); }))));

        ctx.Bus.Subscribe<OfficeSendToTransferRequest>(req =>
        {
            if (req.FilePaths.Length == 0) return;
            share.AddFilesToShare(req.FilePaths);
            if (req.OpenTransferTab) shell.OpenPanelWithKeyboard(TransferTabId);
        });

        // Files dragged onto the notch: offer File tray + direct Send to phone.
        ctx.Drops.Register(new DropSourceDescriptor("files", "File tray & Transfer", Glyphs.Folder, 10, files =>
        [
            DropTarget(state, files, paths => { svc.Add(paths); shell.SelectTab("files"); }),
            new DropTarget("transfer", "Send to phone", "\uE8EA", paths =>
            {
                share.AddFilesToShare(paths);
                shell.SelectTab(TransferTabId);
            }, "Share via LAN or 4G Tunnel", Enabled: files.Count > 0),
        ]));

        if (ctx.Settings.ReadOnly)
        {
            ctx.Demos.Register(new DemoState("filetray.idle", "idle", 25, () =>
            {
                var prevPill = state.Share.ShowPillIndicator;
                state.Share.ShowPillIndicator = false;
                return () => state.Share.ShowPillIndicator = prevPill;
            }));
        }
    }

    /// <summary>The tray's one drop target: off when every dragged item is already in the tray.</summary>
    internal static DropTarget DropTarget(FileTrayState state, IReadOnlyList<string> files, Action<string[]> add)
    {
        var all = files.Count > 0 && files.All(f => state.Items.Any(i => string.Equals(i.Path, f, StringComparison.OrdinalIgnoreCase)));
        return new DropTarget("add", "Add to tray", Glyphs.Add, add, all ? "Already in the tray" : "Keep them within reach", Enabled: !all);
    }

    public void SetCadence(Cadence cadence)
    {
        if (cadence == Cadence.Fast) _svc?.Refresh();
        _share?.SetCadence(cadence);
    }

    public void RenderSnapshots(Action<FrameworkElement, string> save)
    {
        if (_share is null || _state is null || _shell is null) return;
        var st = _state.Share;

        // 1. 4G Tunnel mode snapshot of the Transfer tab (tab-transfer renders LAN mode).
        _share.SeedDemoForMode(TransferMode.Tunnel);
        var tab4g = new PhoneShareView(_share, st, _shell) { Width = 712, Height = 322 };
        var host4g = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            Child = tab4g,
        };
        host4g.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SurfaceBrush");
        host4g.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "StrokeBrush");
        RenderStandalone(host4g, el => save(el, "tab-transfer-4g"));

        // 2. TransferGlance 5-second pop-up card snapshot.
        st.GlanceTitle = "IMG_2041.HEIC";
        st.GlanceMeta = "2.4 MB · 4G Tunnel";
        st.GlanceGlyph = "\uE896";
        st.GlanceFilePath = @"C:\Users\demo\Downloads\MyIsland\IMG_2041.HEIC";
        st.GlanceTextContent = "";
        st.GlanceHasFile = true;
        st.GlanceIsText = false;
        st.GlancePriority = GlancePriority.TransferToast;
        st.HasGlance = true;

        var glanceView = PhoneShareSegments.Glance(st, () => { }, () => { }, () => { }, () => { });
        var glanceHost = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4, 12, 4),
            Child = glanceView,
        };
        glanceHost.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SurfaceBrush");
        glanceHost.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "StrokeBrush");
        RenderStandalone(glanceHost, el => save(el, "transfer-glance"));

        st.HasGlance = false;
        st.GlancePriority = GlancePriority.Default;
        _share.SeedDemoForMode(TransferMode.Lan);
        st.ShowPillIndicator = false;
    }

    static void RenderStandalone(FrameworkElement content, Action<FrameworkElement> render)
    {
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = 0,
            Content = content,
        };
        win.SetResourceReference(Window.ForegroundProperty, "TextPrimaryBrush");
        win.Show();
        try
        {
            win.UpdateLayout();
            render((FrameworkElement)win.Content);
        }
        finally
        {
            win.Close();
        }
    }

    public void Dispose() => _share?.Dispose();
}

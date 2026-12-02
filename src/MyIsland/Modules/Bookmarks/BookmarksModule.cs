using MyIsland.Theme;

namespace MyIsland.Modules.Bookmarks;

/// <summary>
/// Bookmarks module: unlimited bookmarks &amp; flexible folders persisted atomically at %LocalAppData%\MyIsland\bookmarks.json,
/// clipboard URL auto-fill, local favicon caching, and 1-click browser launch.
/// </summary>
public sealed class BookmarksModule : INotchModule
{
    internal const string TabId = "bookmarks";

    public void Initialize(ModuleContext ctx)
    {
        var state = new BookmarkState();
        var favicons = new FaviconCache();
        var store = new BookmarkStore(state, favicons, readOnly: ctx.Settings.ReadOnly, dispatchUi: a => ctx.Bus.Run(a));

        ctx.Tabs.Register(new TabDescriptor(TabId, "Bookmarks", Glyphs.Link, 24, () => new BookmarksTab(ctx, state, store)));
        ctx.Search.Register(new SearchSource("bookmarks", "Bookmarks", Glyphs.Link, 35, q => state.Bookmarks
            .Where(b => b.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || b.Url.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(b => new SearchHit(b.Title, $"{b.FolderName} · {b.Host}", () => { store.OpenInBrowser(b); ctx.Shell.ClosePanel(); }))));

        if (ctx.Settings.ReadOnly) store.Seed();
        else store.Load();
    }
}

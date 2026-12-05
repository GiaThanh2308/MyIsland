using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Bookmarks;

public partial class BookmarksTab : UserControl
{
    readonly ModuleContext _ctx;
    readonly BookmarkState _st;
    readonly BookmarkStore _store;

    BookmarkItem? _editingBookmark;
    BookmarkFolder? _editingFolder;
    BookmarkFolder? _deletingFolder;

    internal BookmarksTab(ModuleContext ctx, BookmarkState state, BookmarkStore store)
    {
        _ctx = ctx;
        _st = state;
        _store = store;
        InitializeComponent();
        DataContext = state;
        UiKit.Localize(this, ApplyLocalization);
    }

    void ApplyLocalization()
    {
        AddBookmarkBtn.Content = Loc.T("bookmarks.add_btn");
        AddBookmarkBtn.ToolTip = Loc.T("bookmarks.add_tip");
        AutomationProperties.SetName(AddBookmarkBtn, Loc.T("bookmarks.add_tip"));

        AddFolderBtn.Content = Loc.T("bookmarks.add_folder_btn");
        AddFolderBtn.ToolTip = Loc.T("bookmarks.add_folder_tip");
        AutomationProperties.SetName(AddFolderBtn, Loc.T("bookmarks.add_folder_tip"));

        SearchHint.Text = Loc.T("bookmarks.search_hint");
        AutomationProperties.SetName(SearchBox, Loc.T("bookmarks.search_name"));

        RenameFolderBtn.ToolTip = Loc.T("bookmarks.rename_folder_tip");
        AutomationProperties.SetName(RenameFolderBtn, Loc.T("bookmarks.rename_folder_tip"));
        DeleteFolderBtn.ToolTip = Loc.T("bookmarks.delete_folder_tip");
        AutomationProperties.SetName(DeleteFolderBtn, Loc.T("bookmarks.delete_folder_tip"));

        BmTitleHint.Text = Loc.T("bookmarks.title_hint");
        AutomationProperties.SetName(BmTitleBox, Loc.T("bookmarks.title_hint"));
        AutomationProperties.SetName(BmUrlBox, "URL");
        AutomationProperties.SetName(BmFolderCombo, Loc.T("bookmarks.menu_move"));
        BmSaveBtn.Content = Loc.T("bookmarks.save");
        BmCancelBtn.Content = Loc.T("bookmarks.cancel");

        FolderHint.Text = Loc.T("bookmarks.folder_hint");
        AutomationProperties.SetName(FolderNameBox, Loc.T("bookmarks.folder_hint"));
        FolderSaveBtn.Content = Loc.T("bookmarks.save_folder");
        FolderCancelBtn.Content = Loc.T("bookmarks.cancel");

        DelMoveDefaultBtn.Content = Loc.T("bookmarks.move_default");
        DelWithChildrenBtn.Content = Loc.T("bookmarks.del_all");
        DelCancelBtn.Content = Loc.T("bookmarks.cancel");

        EmptyTitleText.Text = Loc.T("bookmarks.empty_title");
        EmptyHintText.Text = Loc.T("bookmarks.empty_hint");

        foreach (var f in _st.Folders)
        {
            if (f.IsAll) f.Name = Loc.T("office.filter.all");
            else if (f.IsDefault) f.Name = Loc.T("settings.transfer.default_btn");
        }
        foreach (var bm in _st.Bookmarks)
            bm.RefreshLocalizedProperties();
        _st.Recount();
    }

    // ---------- Folder chips ----------

    void OnFolderChipLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.DataContext is not BookmarkFolder f) return;
        rb.IsChecked = string.Equals(f.Id, _st.SelectedFolderId, StringComparison.OrdinalIgnoreCase);
        if (f.IsCustom && rb.ContextMenu is null)
        {
            IDisposable? hold = null;
            var menu = new ContextMenu();
            var rename = new MenuItem { Header = Loc.T("bookmarks.menu_rename_folder") };
            rename.Click += (_, _) => OpenFolderEditor(f);
            var delMove = new MenuItem { Header = Loc.T("bookmarks.menu_del_move") };
            delMove.Click += (_, _) => _store.DeleteFolder(f, deleteBookmarks: false);
            var delAll = new MenuItem { Header = Loc.T("bookmarks.menu_del_all") };
            delAll.Click += (_, _) => PromptDeleteFolder(f);
            menu.Items.Add(rename);
            menu.Items.Add(delMove);
            menu.Items.Add(delAll);
            menu.Opened += (_, _) =>
            {
                hold ??= _ctx.Shell.HoldOpen();
                rename.Header = Loc.T("bookmarks.menu_rename_folder");
                delMove.Header = Loc.T("bookmarks.menu_del_move");
                delAll.Header = Loc.T("bookmarks.menu_del_all");
            };
            menu.Closed += (_, _) => { hold?.Dispose(); hold = null; };
            rb.ContextMenu = menu;
        }
    }

    void OnFolderChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string id }) _st.SelectedFolderId = id;
    }

    void OnOpenAddFolder(object sender, RoutedEventArgs e) => OpenFolderEditor(null);

    void OnRenameSelectedFolder(object sender, RoutedEventArgs e)
    {
        var folder = _st.Folders.FirstOrDefault(f => f.Id == _st.SelectedFolderId && f.IsCustom);
        if (folder is not null) OpenFolderEditor(folder);
    }

    void OnPromptDeleteSelectedFolder(object sender, RoutedEventArgs e)
    {
        var folder = _st.Folders.FirstOrDefault(f => f.Id == _st.SelectedFolderId && f.IsCustom);
        if (folder is not null) PromptDeleteFolder(folder);
    }

    void OpenFolderEditor(BookmarkFolder? existing)
    {
        BookmarkEditorBar.Visibility = Visibility.Collapsed;
        DeleteFolderBar.Visibility = Visibility.Collapsed;
        _editingFolder = existing;
        FolderNameBox.Text = existing?.Name ?? "";
        FolderEditorBar.Visibility = Visibility.Visible;
        FolderNameBox.Focus();
    }

    void OnSaveFolder(object sender, RoutedEventArgs e)
    {
        var name = FolderNameBox.Text.Trim();
        if (name.Length == 0) return;
        if (_editingFolder is not null)
        {
            _store.RenameFolder(_editingFolder, name);
        }
        else if (_store.CreateFolder(name) is { } created)
        {
            _st.SelectedFolderId = created.Id;
        }
        FolderEditorBar.Visibility = Visibility.Collapsed;
        _editingFolder = null;
    }

    void OnCancelFolderEdit(object sender, RoutedEventArgs e)
    {
        FolderEditorBar.Visibility = Visibility.Collapsed;
        _editingFolder = null;
    }

    void PromptDeleteFolder(BookmarkFolder folder)
    {
        BookmarkEditorBar.Visibility = Visibility.Collapsed;
        FolderEditorBar.Visibility = Visibility.Collapsed;
        _deletingFolder = folder;
        DeleteFolderPrompt.Text = Loc.F("bookmarks.del_prompt", folder.Name);
        DeleteFolderBar.Visibility = Visibility.Visible;
    }

    void OnDeleteFolderMoveChildren(object sender, RoutedEventArgs e)
    {
        if (_deletingFolder is not null) _store.DeleteFolder(_deletingFolder, deleteBookmarks: false);
        OnCancelDeleteFolder(sender, e);
    }

    void OnDeleteFolderWithChildren(object sender, RoutedEventArgs e)
    {
        if (_deletingFolder is not null) _store.DeleteFolder(_deletingFolder, deleteBookmarks: true);
        OnCancelDeleteFolder(sender, e);
    }

    void OnCancelDeleteFolder(object sender, RoutedEventArgs e)
    {
        _deletingFolder = null;
        DeleteFolderBar.Visibility = Visibility.Collapsed;
    }

    // ---------- Bookmark Add / Edit ----------

    void OnOpenAddBookmark(object sender, RoutedEventArgs e)
    {
        string? autoUrl = null;
        if (!_ctx.Settings.ReadOnly)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                    autoUrl = BookmarkStore.ExtractClipboardUrl(System.Windows.Clipboard.GetText());
            }
            catch { }
        }
        OpenBookmarkEditor(null, autoUrl);
    }

    void OpenBookmarkEditor(BookmarkItem? existing, string? prefillUrl = null)
    {
        FolderEditorBar.Visibility = Visibility.Collapsed;
        DeleteFolderBar.Visibility = Visibility.Collapsed;
        _editingBookmark = existing;
        BmErrorText.Text = "";

        var assignableFolders = _st.Folders.Where(f => !f.IsAll).ToList();
        BmFolderCombo.ItemsSource = assignableFolders;
        var targetFolderId = existing?.FolderId ?? (_st.SelectedFolderId != BookmarkFolder.AllId ? _st.SelectedFolderId : BookmarkFolder.DefaultId);
        BmFolderCombo.SelectedItem = assignableFolders.FirstOrDefault(f => f.Id == targetFolderId) ?? assignableFolders.FirstOrDefault();

        if (existing is not null)
        {
            BmTitleBox.Text = existing.Title;
            BmUrlBox.Text = existing.Url;
        }
        else
        {
            BmTitleBox.Text = prefillUrl is not null && Uri.TryCreate(prefillUrl, UriKind.Absolute, out var u) ? u.Host : "";
            BmUrlBox.Text = prefillUrl ?? "";
        }

        BookmarkEditorBar.Visibility = Visibility.Visible;
        if (string.IsNullOrEmpty(BmUrlBox.Text)) BmUrlBox.Focus(); else BmTitleBox.Focus();
    }

    void OnSaveBookmark(object sender, RoutedEventArgs e)
    {
        var url = BmUrlBox.Text.Trim();
        var title = BmTitleBox.Text.Trim();
        var folderId = (BmFolderCombo.SelectedItem as BookmarkFolder)?.Id ?? BookmarkFolder.DefaultId;

        bool ok = _editingBookmark is not null
            ? _store.UpdateBookmark(_editingBookmark, title, url, folderId)
            : _store.AddBookmark(title, url, folderId) is not null;

        if (!ok)
        {
            BmErrorText.Text = Loc.T("bookmarks.url_invalid");
            return;
        }
        BookmarkEditorBar.Visibility = Visibility.Collapsed;
        _editingBookmark = null;
    }

    void OnCancelBookmarkEdit(object sender, RoutedEventArgs e)
    {
        BookmarkEditorBar.Visibility = Visibility.Collapsed;
        _editingBookmark = null;
    }

    // ---------- Card interactions ----------

    static BookmarkItem? Item(object sender) => (sender as FrameworkElement)?.DataContext as BookmarkItem;

    void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (Item(sender) is { } b) _store.OpenInBrowser(b);
    }

    void OnRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border row || Item(row) is not { } b) return;
        IDisposable? hold = null;
        var menu = new ContextMenu();

        var open = new MenuItem();
        open.Click += (_, _) => _store.OpenInBrowser(b);
        menu.Items.Add(open);

        var copy = new MenuItem();
        copy.Click += (_, _) => CopyUrl(b);
        menu.Items.Add(copy);

        var edit = new MenuItem();
        edit.Click += (_, _) => OpenBookmarkEditor(b);
        menu.Items.Add(edit);

        var moveMenu = new MenuItem();
        menu.Items.Add(moveMenu);

        menu.Items.Add(new Separator());
        var del = new MenuItem();
        del.Click += (_, _) => _store.DeleteBookmark(b);
        menu.Items.Add(del);

        menu.Opened += (_, _) =>
        {
            hold ??= _ctx.Shell.HoldOpen();
            open.Header = Loc.T("bookmarks.menu_open");
            copy.Header = Loc.T("bookmarks.copy_url");
            edit.Header = Loc.T("bookmarks.menu_edit");
            moveMenu.Header = Loc.T("bookmarks.menu_move");
            del.Header = Loc.T("bookmarks.menu_delete");

            moveMenu.Items.Clear();
            foreach (var f in _st.Folders.Where(x => !x.IsAll))
            {
                var target = f;
                var mi = new MenuItem { Header = target.Name, IsChecked = target.Id == b.FolderId };
                mi.Click += (_, _) => _store.MoveBookmark(b, target.Id);
                moveMenu.Items.Add(mi);
            }
        };
        menu.Closed += (_, _) => { hold?.Dispose(); hold = null; };
        row.ContextMenu = menu;
    }

    void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Item(sender) is { } b) CopyUrl(b);
    }

    void CopyUrl(BookmarkItem b)
    {
        try
        {
            System.Windows.Clipboard.SetText(b.Url);
            b.JustCopied = true;
            Task.Delay(1200).ContinueWith(_ => _ctx.Bus.Run(() => b.JustCopied = false));
        }
        catch (Exception ex) { Log.Warn("Copy bookmark URL failed", ex); }
    }

    void OnEditBookmark(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Item(sender) is { } b) OpenBookmarkEditor(b);
    }

    void OnDeleteBookmark(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Item(sender) is { } b) _store.DeleteBookmark(b);
    }
}

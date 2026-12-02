using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyIsland.Core;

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
            var rename = new MenuItem { Header = "Đổi tên thư mục" };
            rename.Click += (_, _) => OpenFolderEditor(f);
            var delMove = new MenuItem { Header = "Xóa (chuyển bookmark về Mặc định)" };
            delMove.Click += (_, _) => _store.DeleteFolder(f, deleteBookmarks: false);
            var delAll = new MenuItem { Header = "Xóa thư mục và tất cả bookmark" };
            delAll.Click += (_, _) => PromptDeleteFolder(f);
            menu.Items.Add(rename);
            menu.Items.Add(delMove);
            menu.Items.Add(delAll);
            menu.Opened += (_, _) => hold ??= _ctx.Shell.HoldOpen();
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
        DeleteFolderPrompt.Text = $"Xóa thư mục \"{folder.Name}\"?";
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
            BmErrorText.Text = "URL không hợp lệ (hỗ trợ http:// hoặc https://).";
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

    // ---------- Row interactions ----------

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

        var open = new MenuItem { Header = "Mở trong trình duyệt" };
        open.Click += (_, _) => _store.OpenInBrowser(b);
        menu.Items.Add(open);

        var copy = new MenuItem { Header = "Sao chép URL" };
        copy.Click += (_, _) => CopyUrl(b);
        menu.Items.Add(copy);

        var edit = new MenuItem { Header = "Chỉnh sửa" };
        edit.Click += (_, _) => OpenBookmarkEditor(b);
        menu.Items.Add(edit);

        var moveMenu = new MenuItem { Header = "Di chuyển vào thư mục" };
        menu.Items.Add(moveMenu);

        menu.Items.Add(new Separator());
        var del = new MenuItem { Header = "Xóa bookmark" };
        del.Click += (_, _) => _store.DeleteBookmark(b);
        menu.Items.Add(del);

        menu.Opened += (_, _) =>
        {
            hold ??= _ctx.Shell.HoldOpen();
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

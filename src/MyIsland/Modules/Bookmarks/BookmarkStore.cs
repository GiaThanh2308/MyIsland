using System.Diagnostics;
using System.Text.Json;
using MyIsland.Core;

namespace MyIsland.Modules.Bookmarks;

internal sealed class StoredBookmarkArchive
{
    public int Version { get; set; } = 1;
    public List<StoredBookmarkFolder> Folders { get; set; } = new();
    public List<StoredBookmarkItem> Bookmarks { get; set; } = new();
}

internal sealed class StoredBookmarkFolder
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

internal sealed class StoredBookmarkItem
{
    public string Id { get; set; } = "";
    public string FolderId { get; set; } = BookmarkFolder.DefaultId;
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Manages unlimited bookmarks and folders with atomic persistence at %LocalAppData%\MyIsland\bookmarks.json.
/// </summary>
public sealed class BookmarkStore
{
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    readonly BookmarkState _s;
    readonly FaviconCache _favicons;
    readonly Action<Action>? _dispatchUi;
    readonly bool _readOnly;

    public string BookmarksFile { get; }

    internal BookmarkStore(BookmarkState state, FaviconCache favicons, string? dataDir = null, bool readOnly = false, Action<Action>? dispatchUi = null)
    {
        _s = state;
        _favicons = favicons;
        _readOnly = readOnly;
        _dispatchUi = dispatchUi;
        var root = string.IsNullOrWhiteSpace(dataDir) ? Paths.DataDir : Path.GetFullPath(dataDir);
        BookmarksFile = Path.Combine(root, "bookmarks.json");
    }

    public static string? NormalizeUrl(string raw)
    {
        var t = raw.Trim();
        if (t.Length == 0) return null;
        if (!t.Contains("://", StringComparison.Ordinal)) t = "https://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u)) return null;
        if (!u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return null;
        return u.AbsoluteUri;
    }

    public static string? ExtractClipboardUrl(string? clipboardText)
    {
        if (string.IsNullOrWhiteSpace(clipboardText)) return null;
        var t = clipboardText.Trim();
        if (t.IndexOfAny(['\r', '\n', ' ', '\t']) >= 0) return null;
        return t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? NormalizeUrl(t)
            : null;
    }

    public void Load()
    {
        EnsureCoreFolders();
        if (!File.Exists(BookmarksFile))
        {
            _s.Recount();
            return;
        }

        try
        {
            var json = File.ReadAllText(BookmarksFile);
            var archive = JsonSerializer.Deserialize<StoredBookmarkArchive>(json, JsonOpts);
            if (archive is null) return;

            foreach (var f in archive.Folders ?? [])
            {
                if (string.IsNullOrWhiteSpace(f.Id) || string.IsNullOrWhiteSpace(f.Name)) continue;
                if (f.Id is BookmarkFolder.AllId or BookmarkFolder.DefaultId) continue;
                if (_s.Folders.All(x => !x.Id.Equals(f.Id, StringComparison.OrdinalIgnoreCase)))
                    _s.Folders.Add(new BookmarkFolder { Id = f.Id, Name = f.Name.Trim() });
            }

            foreach (var b in archive.Bookmarks ?? [])
            {
                if (NormalizeUrl(b.Url) is not { } normalized) continue;
                var folder = ResolveFolder(b.FolderId);
                var item = new BookmarkItem
                {
                    Id = string.IsNullOrWhiteSpace(b.Id) ? Guid.NewGuid().ToString("N")[..12] : b.Id,
                    FolderId = folder.Id,
                    FolderName = folder.Name,
                    Title = string.IsNullOrWhiteSpace(b.Title) ? (Uri.TryCreate(normalized, UriKind.Absolute, out var u) ? u.Host : normalized) : b.Title.Trim(),
                    Url = normalized,
                    CreatedAt = b.CreatedAt == default ? DateTime.Now : b.CreatedAt,
                };
                _s.Bookmarks.Add(item);
                LoadFaviconAsync(item);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Loading bookmarks.json failed", ex);
        }
        _s.View.Refresh();
        _s.Recount();
    }

    public void EnsureCoreFolders()
    {
        if (_s.Folders.All(f => f.Id != BookmarkFolder.AllId))
            _s.Folders.Add(new BookmarkFolder { Id = BookmarkFolder.AllId, Name = Loc.T("office.filter.all") });
        if (_s.Folders.All(f => f.Id != BookmarkFolder.DefaultId))
            _s.Folders.Add(new BookmarkFolder { Id = BookmarkFolder.DefaultId, Name = Loc.T("settings.transfer.default_btn") });
    }

    public BookmarkFolder? CreateFolder(string name)
    {
        EnsureCoreFolders();
        var clean = name.Trim();
        if (clean.Length == 0) return null;
        if (_s.Folders.FirstOrDefault(f => f.Name.Equals(clean, StringComparison.OrdinalIgnoreCase)) is { } existing)
            return existing;

        var folder = new BookmarkFolder { Name = clean };
        _s.Folders.Add(folder);
        Save();
        return folder;
    }

    public bool RenameFolder(BookmarkFolder folder, string newName)
    {
        if (!folder.IsCustom) return false;
        var clean = newName.Trim();
        if (clean.Length == 0) return false;
        if (_s.Folders.Any(f => f != folder && f.Name.Equals(clean, StringComparison.OrdinalIgnoreCase)))
            return false;

        folder.Name = clean;
        foreach (var b in _s.Bookmarks.Where(b => b.FolderId == folder.Id))
            b.FolderName = clean;
        _s.View.Refresh();
        Save();
        return true;
    }

    public bool DeleteFolder(BookmarkFolder folder, bool deleteBookmarks)
    {
        if (!folder.IsCustom) return false;
        var def = ResolveFolder(BookmarkFolder.DefaultId);
        if (deleteBookmarks)
        {
            for (int i = _s.Bookmarks.Count - 1; i >= 0; i--)
                if (_s.Bookmarks[i].FolderId == folder.Id) _s.Bookmarks.RemoveAt(i);
        }
        else
        {
            foreach (var b in _s.Bookmarks.Where(b => b.FolderId == folder.Id))
            {
                b.FolderId = def.Id;
                b.FolderName = def.Name;
            }
        }
        _s.Folders.Remove(folder);
        if (_s.SelectedFolderId == folder.Id) _s.SelectedFolderId = BookmarkFolder.AllId;
        _s.View.Refresh();
        _s.Recount();
        Save();
        return true;
    }

    public BookmarkItem? AddBookmark(string title, string rawUrl, string? folderId = null)
    {
        EnsureCoreFolders();
        if (NormalizeUrl(rawUrl) is not { } url) return null;
        var folder = ResolveFolder(folderId);
        var cleanTitle = title.Trim();
        if (cleanTitle.Length == 0) cleanTitle = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

        var item = new BookmarkItem
        {
            FolderId = folder.Id,
            FolderName = folder.Name,
            Title = cleanTitle,
            Url = url,
            CreatedAt = DateTime.Now,
        };
        _s.Bookmarks.Insert(0, item);
        _s.View.Refresh();
        _s.Recount();
        Save();
        LoadFaviconAsync(item);
        return item;
    }

    public bool UpdateBookmark(BookmarkItem item, string title, string rawUrl, string? folderId)
    {
        if (NormalizeUrl(rawUrl) is not { } url) return false;
        var folder = ResolveFolder(folderId);
        var oldHost = item.Host;
        item.Title = string.IsNullOrWhiteSpace(title) ? (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url) : title.Trim();
        item.Url = url;
        item.FolderId = folder.Id;
        item.FolderName = folder.Name;
        _s.View.Refresh();
        _s.Recount();
        Save();
        if (!string.Equals(oldHost, item.Host, StringComparison.OrdinalIgnoreCase))
        {
            item.Favicon = null;
            LoadFaviconAsync(item);
        }
        return true;
    }

    public void MoveBookmark(BookmarkItem item, string targetFolderId)
    {
        var folder = ResolveFolder(targetFolderId);
        item.FolderId = folder.Id;
        item.FolderName = folder.Name;
        _s.View.Refresh();
        _s.Recount();
        Save();
    }

    public void DeleteBookmark(BookmarkItem item)
    {
        if (_s.Bookmarks.Remove(item))
        {
            _s.Recount();
            Save();
        }
    }

    public void OpenInBrowser(BookmarkItem item)
    {
        if (NormalizeUrl(item.Url) is not { } url) return;
        Task.Run(() =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warn($"Opening bookmark '{url}' failed", ex); }
        });
    }

    public BookmarkFolder ResolveFolder(string? folderId)
    {
        EnsureCoreFolders();
        if (!string.IsNullOrWhiteSpace(folderId) && folderId != BookmarkFolder.AllId
            && _s.Folders.FirstOrDefault(f => f.Id.Equals(folderId, StringComparison.OrdinalIgnoreCase)) is { } f)
            return f;
        return _s.Folders.First(f => f.Id == BookmarkFolder.DefaultId);
    }

    public void Save()
    {
        if (_readOnly) return;
        try
        {
            var archive = new StoredBookmarkArchive
            {
                Folders = _s.Folders.Where(f => f.IsCustom).Select(f => new StoredBookmarkFolder { Id = f.Id, Name = f.Name }).ToList(),
                Bookmarks = _s.Bookmarks.Select(b => new StoredBookmarkItem
                {
                    Id = b.Id,
                    FolderId = b.FolderId,
                    Title = b.Title,
                    Url = b.Url,
                    CreatedAt = b.CreatedAt,
                }).ToList(),
            };
            AtomicFile.WriteText(BookmarksFile, JsonSerializer.Serialize(archive, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Warn("Saving bookmarks.json failed", ex);
        }
    }

    void LoadFaviconAsync(BookmarkItem item)
    {
        if (_readOnly) return;
        _ = Task.Run(async () =>
        {
            var icon = await _favicons.GetOrFetchAsync(item.Url, _readOnly);
            if (icon is not null)
                _dispatchUi?.Invoke(() => item.Favicon = icon);
        });
    }

    internal void Seed()
    {
        EnsureCoreFolders();
        var work = new BookmarkFolder { Id = "demo-work", Name = "Công việc" };
        var docs = new BookmarkFolder { Id = "demo-docs", Name = "Tài liệu" };
        var ai = new BookmarkFolder { Id = "demo-ai", Name = "AI" };
        _s.Folders.Add(work);
        _s.Folders.Add(docs);
        _s.Folders.Add(ai);

        _s.Bookmarks.Add(new BookmarkItem { FolderId = ai.Id, FolderName = ai.Name, Title = "Claude Console", Url = "https://claude.ai/" });
        _s.Bookmarks.Add(new BookmarkItem { FolderId = docs.Id, FolderName = docs.Name, Title = "WPF Documentation (.NET 10)", Url = "https://learn.microsoft.com/dotnet/desktop/wpf/" });
        _s.Bookmarks.Add(new BookmarkItem { FolderId = work.Id, FolderName = work.Name, Title = "GitHub Issues - MyIsland", Url = "https://github.com/dotnet/wpf/issues" });
        _s.Bookmarks.Add(new BookmarkItem { FolderId = BookmarkFolder.DefaultId, FolderName = "Mặc định", Title = "Win32 API Index", Url = "https://learn.microsoft.com/windows/win32/api/" });
        _s.Recount();
    }
}

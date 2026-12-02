using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MyIsland.Modules.Bookmarks;

public sealed partial class BookmarkFolder : ObservableObject
{
    public const string AllId = "__all__";
    public const string DefaultId = "default";

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..10];
    [ObservableProperty] string _name = "";
    public bool IsDefault => Id == DefaultId;
    public bool IsAll => Id == AllId;
    public bool IsCustom => !IsDefault && !IsAll;
}

public sealed partial class BookmarkItem : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    [ObservableProperty] string _folderId = BookmarkFolder.DefaultId;
    [ObservableProperty] string _folderName = "Mặc định";
    [ObservableProperty] string _title = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Host))] string _url = "";
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFavicon))] ImageSource? _favicon;
    [ObservableProperty] bool _justCopied;

    public bool HasFavicon => Favicon is not null;
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : Url;
}

public sealed partial class BookmarkState : ObservableObject
{
    public ObservableCollection<BookmarkFolder> Folders { get; } = new();
    public ObservableCollection<BookmarkItem> Bookmarks { get; } = new();
    public ICollectionView View { get; }

    [ObservableProperty] string _selectedFolderId = BookmarkFolder.AllId;
    [ObservableProperty] string _searchQuery = "";
    [ObservableProperty] string _countText = "";
    [ObservableProperty] bool _isEmpty;
    [ObservableProperty] bool _canManageSelectedFolder;

    public BookmarkState()
    {
        View = CollectionViewSource.GetDefaultView(Bookmarks);
        View.Filter = o => o is BookmarkItem b && Matches(b);
    }

    bool Matches(BookmarkItem b)
    {
        if (SelectedFolderId != BookmarkFolder.AllId && !string.Equals(b.FolderId, SelectedFolderId, StringComparison.OrdinalIgnoreCase))
            return false;
        var q = SearchQuery.Trim();
        if (q.Length == 0) return true;
        return b.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || b.Url.Contains(q, StringComparison.OrdinalIgnoreCase)
            || b.FolderName.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnSelectedFolderIdChanged(string value)
    {
        CanManageSelectedFolder = value != BookmarkFolder.AllId && value != BookmarkFolder.DefaultId;
        View.Refresh();
        Recount();
    }

    partial void OnSearchQueryChanged(string value)
    {
        View.Refresh();
        Recount();
    }

    public void Recount()
    {
        int visible = 0;
        foreach (var _ in View) visible++;
        IsEmpty = visible == 0;
        CountText = visible == 1 ? "1 liên kết" : $"{visible} liên kết";
    }
}

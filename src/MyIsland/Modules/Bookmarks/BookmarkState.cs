using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;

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
    static readonly Brush[] MonogramPalette =
    [
        CreateFrozenBrush(0x3B, 0x74, 0xBD), // Slate blue
        CreateFrozenBrush(0x2A, 0x82, 0x68), // Calm sage teal
        CreateFrozenBrush(0xB0, 0x72, 0x28), // Warm ochre
        CreateFrozenBrush(0x6E, 0x56, 0xB0), // Muted indigo
        CreateFrozenBrush(0xAD, 0x4B, 0x59), // Rose terra
        CreateFrozenBrush(0x2B, 0x7E, 0x91), // Ocean slate
    ];

    static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    [ObservableProperty] string _folderId = BookmarkFolder.DefaultId;
    [ObservableProperty] string _folderName = "";
    [ObservableProperty] string _title = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Host), nameof(CleanHost), nameof(Monogram), nameof(MonogramBrush))] string _url = "";
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFavicon))] ImageSource? _favicon;
    [ObservableProperty] bool _justCopied;

    public bool HasFavicon => Favicon is not null;
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : Url;

    public string CleanHost
    {
        get
        {
            var h = Host;
            return h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h;
        }
    }

    public string Monogram
    {
        get
        {
            foreach (var ch in CleanHost)
                if (char.IsLetterOrDigit(ch))
                    return char.ToUpperInvariant(ch).ToString();
            foreach (var ch in Title)
                if (char.IsLetterOrDigit(ch))
                    return char.ToUpperInvariant(ch).ToString();
            return "B";
        }
    }

    public Brush MonogramBrush
    {
        get
        {
            var key = CleanHost;
            uint hash = 2166136261u;
            foreach (var c in key)
                hash = (hash ^ char.ToLowerInvariant(c)) * 16777619u;
            return MonogramPalette[hash % (uint)MonogramPalette.Length];
        }
    }

    public string CopyToolTip => Loc.T("bookmarks.copy_url");
    public string EditToolTip => Loc.T("bookmarks.edit_tip");
    public string DeleteToolTip => Loc.T("bookmarks.delete_tip");

    public void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(CopyToolTip));
        OnPropertyChanged(nameof(EditToolTip));
        OnPropertyChanged(nameof(DeleteToolTip));
    }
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
        CountText = visible == 1 ? Loc.T("bookmarks.count_one") : Loc.F("bookmarks.count_n", visible);
    }
}

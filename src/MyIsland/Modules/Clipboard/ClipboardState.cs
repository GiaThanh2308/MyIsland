using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;

namespace MyIsland.Modules.Clipboard;

public enum ClipKind { Text, Code, Link, Path, Image }
public enum ClipFilter { All, Text, Images, Paths }
public enum QuickPasteButton { MiddleButton, RightButton }

/// <summary>One clipboard history entry. Content is immutable; only pin, copy feedback and the subtitle change.</summary>
public sealed partial class ClipEntry : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public ClipKind Kind { get; init; }
    /// <summary>Dedupe key: the text itself, or a content hash for images.</summary>
    public string Key { get; init; } = "";
    public string Text { get; init; } = "";
    /// <summary>Short, pre-formatted text for the list (two lines at most).</summary>
    public string Preview { get; init; } = "";
    /// <summary>Single line for the Home card and Quick Paste flyout.</summary>
    public string Line { get; init; } = "";
    /// <summary>For example "Code · 14 lines". The age is appended by the module while the tab is visible.</summary>
    public string Meta { get; init; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public ImageSource? Thumb { get; init; }
    /// <summary>Relative filename inside clipboard_images\ when persisted to disk.</summary>
    public string? ImageFileName { get; set; }
    /// <summary>PNG bytes of an image entry (in-memory for recent/demo items, or loaded on demand from disk).</summary>
    public byte[]? Png { get; set; }

    public bool IsImage => Kind == ClipKind.Image;
    public bool IsCode => Kind == ClipKind.Code;
    public bool IsLink => Kind == ClipKind.Link;
    public bool IsPath => Kind == ClipKind.Path;
    public bool IsPlain => Kind is ClipKind.Text or ClipKind.Link or ClipKind.Path;
    public string Glyph => Kind switch
    {
        ClipKind.Code => "\uE943",
        ClipKind.Link => "\uE71B",
        ClipKind.Path => "\uE838",
        ClipKind.Image => "\uEB9F",
        _ => "\uE8E4",
    };

    [ObservableProperty] bool _pinned;
    [ObservableProperty] bool _justCopied;
    [ObservableProperty] string _subtitle = "";

    public string PinToolTip => Pinned ? Loc.T("clipboard.unpin") : Loc.T("clipboard.pin");
    public string CopyToolTip => Loc.T("clipboard.copy_again");
    public string PastePlainToolTip => Loc.T("clipboard.paste_plain");
    public string RemoveToolTip => Loc.T("clipboard.remove");

    partial void OnPinnedChanged(bool value) => OnPropertyChanged(nameof(PinToolTip));

    public void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(PinToolTip));
        OnPropertyChanged(nameof(CopyToolTip));
        OnPropertyChanged(nameof(PastePlainToolTip));
        OnPropertyChanged(nameof(RemoveToolTip));
    }
}

/// <summary>Clipboard history model. Only touched on the UI thread; the Clipboard module mutates it.</summary>
public sealed partial class ClipboardState : ObservableObject
{
    public ObservableCollection<ClipEntry> Entries { get; } = new();
    public ICollectionView View { get; }

    [ObservableProperty] ClipFilter _filter = ClipFilter.All;
    [ObservableProperty] string _searchQuery = "";
    [ObservableProperty] bool _plainTextMode;
    [ObservableProperty] bool _isAvailable = true;
    [ObservableProperty] bool _hasUnpinned;
    [ObservableProperty] string _countText = "";
    [ObservableProperty] bool _showList;
    [ObservableProperty] bool _showEmpty;
    [ObservableProperty] bool _showUnavailable;
    [ObservableProperty] string _emptyTitle = "";
    [ObservableProperty] string _emptyMessage = "";
    /// <summary>Incremented when an entry's copy feedback flips, so the Home card can redraw.</summary>
    [ObservableProperty] int _flash;

    public ClipboardState()
    {
        View = CollectionViewSource.GetDefaultView(Entries);
        View.Filter = o => o is ClipEntry e && Matches(e);
        Recount();
    }

    bool Matches(ClipEntry e)
    {
        var kindOk = Filter switch
        {
            ClipFilter.Text => e.Kind is ClipKind.Text or ClipKind.Code,
            ClipFilter.Images => e.IsImage,
            ClipFilter.Paths => e.Kind is ClipKind.Path or ClipKind.Link,
            _ => true,
        };
        if (!kindOk) return false;
        var q = SearchQuery.Trim();
        if (q.Length == 0) return true;
        return e.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
            || e.Preview.Contains(q, StringComparison.OrdinalIgnoreCase)
            || e.Meta.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnFilterChanged(ClipFilter value) { View.Refresh(); Recount(); }
    partial void OnSearchQueryChanged(string value) { View.Refresh(); Recount(); }
    partial void OnIsAvailableChanged(bool value) => Recount();

    /// <summary>Call after any change to Entries. Every write is set-if-changed.</summary>
    public void Recount()
    {
        int n = Entries.Count;
        HasUnpinned = Entries.Any(e => !e.Pinned);
        CountText = n == 1 ? Loc.T("clipboard.count_one") : Loc.F("clipboard.count_n", n);
        bool empty = n == 0 || View.IsEmpty;
        ShowUnavailable = !IsAvailable;
        ShowEmpty = IsAvailable && empty;
        ShowList = IsAvailable && !empty;
        if (n == 0)
        {
            EmptyTitle = Loc.T("clipboard.empty_title");
            EmptyMessage = Loc.T("clipboard.empty_all");
        }
        else
        {
            EmptyTitle = Loc.T("clipboard.empty_not_found");
            EmptyMessage = SearchQuery.Trim().Length > 0
                ? Loc.F("clipboard.empty_search", SearchQuery.Trim())
                : Filter switch
                {
                    ClipFilter.Images => Loc.T("clipboard.empty_images"),
                    ClipFilter.Paths => Loc.T("clipboard.empty_paths"),
                    _ => Loc.T("clipboard.empty_text"),
                };
        }
    }

    public void NotifyFlash() => Flash++;
}

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MyIsland.Core;

namespace MyIsland.Modules.Notes;

public enum NoteStatus { Saved, Editing, Failed }

public sealed partial class NoteImage : ObservableObject
{
    public string FileName { get; init; } = "";
    public string FullPath { get; init; } = "";
    [ObservableProperty] ImageSource? _thumbnail;
}

public sealed partial class NoteItem : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayTitle))] string _title = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayTitle), nameof(Snippet))] string _content = "";
    [ObservableProperty] bool _pinned;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UpdatedText))] DateTime _updatedAt = DateTime.Now;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasReminder), nameof(ReminderText))] DateTime? _reminderAt;
    [ObservableProperty] bool _reminderTriggered;

    public ObservableCollection<NoteImage> Images { get; } = new();

    public bool HasImages => Images.Count > 0;
    public string ImageCountText => Images.Count.ToString();
    public bool HasReminder => ReminderAt is not null;

    public string DisplayTitle
    {
        get
        {
            var t = Title.Trim();
            if (t.Length > 0) return t;
            foreach (var line in Content.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0) return trimmed.Length <= 42 ? trimmed : trimmed[..42].TrimEnd() + "…";
            }
            return "Ghi chú mới";
        }
    }

    public string Snippet
    {
        get
        {
            var collapsed = string.Join(' ', Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (collapsed.Length == 0) return HasImages ? $"{Images.Count} hình ảnh" : "Trống";
            return collapsed.Length <= 56 ? collapsed : collapsed[..56].TrimEnd() + "…";
        }
    }

    public string UpdatedText => UpdatedAt.Date == DateTime.Today
        ? UpdatedAt.ToString("HH:mm", UiCulture.Value)
        : UpdatedAt.ToString("dd/MM", UiCulture.Value);

    public string ReminderText
    {
        get
        {
            if (ReminderAt is not { } r) return "";
            return r.Date == DateTime.Today
                ? $"Hôm nay {r:HH:mm}"
                : r.Date == DateTime.Today.AddDays(1)
                    ? $"Ngày mai {r:HH:mm}"
                    : r.ToString("dd/MM HH:mm", UiCulture.Value);
        }
    }

    public void NotifyImagesChanged()
    {
        OnPropertyChanged(nameof(HasImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(Snippet));
    }
}

/// <summary>Note state. Only touched on the UI thread; NoteStore owns persistence and reminder scheduling.</summary>
public sealed partial class NoteState : ObservableObject
{
    public ObservableCollection<NoteItem> Notes { get; } = new();
    public ICollectionView NotesView { get; }

    [ObservableProperty] NoteItem? _selectedNote;
    [ObservableProperty] string _searchQuery = "";
    [ObservableProperty] NoteStatus _noteStatus = NoteStatus.Saved;
    [ObservableProperty] NoteItem? _activeReminder;
    [ObservableProperty] string _countText = "0 ghi chú";

    // Synced mirror for the compact Home card
    [ObservableProperty] string _noteText = "";
    [ObservableProperty] string _noteWordsText = "0 từ";
    [ObservableProperty] string _noteDateText = "";

    public NoteState()
    {
        NotesView = CollectionViewSource.GetDefaultView(Notes);
        NotesView.Filter = o => o is NoteItem n && Matches(n);
    }

    bool Matches(NoteItem n)
    {
        var q = SearchQuery.Trim();
        if (q.Length == 0) return true;
        return n.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || n.Content.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnSearchQueryChanged(string value) => NotesView.Refresh();

    public void Recount()
    {
        var n = Notes.Count;
        CountText = n == 1 ? "1 ghi chú" : $"{n} ghi chú";
    }
}

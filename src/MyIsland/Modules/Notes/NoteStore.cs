using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using MyIsland.Core;
using MyIsland.Shell;

namespace MyIsland.Modules.Notes;

internal sealed class StoredNotesArchive
{
    public int Version { get; set; } = 1;
    public List<StoredNoteItem> Notes { get; set; } = new();
}

internal sealed class StoredNoteItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public bool Pinned { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ReminderAt { get; set; }
    public bool ReminderTriggered { get; set; }
    public List<string> Images { get; set; } = new();
}

/// <summary>Pure reminder scheduling logic: finds due reminders, computes next one-shot delay, completes or snoozes.</summary>
public static class NoteReminderScheduler
{
    public static IReadOnlyList<NoteItem> FindDueNotes(IEnumerable<NoteItem> notes, DateTime now) =>
        notes.Where(n => n.ReminderAt is { } at && !n.ReminderTriggered && at <= now)
             .OrderBy(n => n.ReminderAt!.Value)
             .ToList();

    public static TimeSpan NextCheckDelay(IEnumerable<NoteItem> notes, DateTime now)
    {
        var next = notes.Where(n => n.ReminderAt is not null && !n.ReminderTriggered)
                        .Select(n => n.ReminderAt!.Value)
                        .DefaultIfEmpty()
                        .Min();
        if (next == default) return Timeout.InfiniteTimeSpan;
        var diff = next - now;
        if (diff <= TimeSpan.FromMilliseconds(500)) return TimeSpan.FromMilliseconds(500);
        if (diff > TimeSpan.FromSeconds(60)) return TimeSpan.FromSeconds(60);
        return diff;
    }

    public static void Complete(NoteItem note)
    {
        note.ReminderAt = null;
        note.ReminderTriggered = false;
    }

    public static void Snooze(NoteItem note, DateTime now, int minutes = 10)
    {
        note.ReminderAt = now.AddMinutes(minutes);
        note.ReminderTriggered = false;
    }
}

/// <summary>
/// Manages unlimited notes with atomic persistence at %LocalAppData%\MyIsland\notes\notes.json,
/// embedded images under notes\images\, orphan image cleanup, and one-shot background reminder checks.
/// </summary>
internal sealed class NoteStore : IDisposable
{
    const int DebounceMs = 450;
    const int ThumbWidth = 140;

    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    readonly ModuleContext? _ctx;
    readonly NoteState _s;
    readonly string _notesFile;
    readonly string _legacyNoteFile;
    readonly string _imagesDir;
    readonly Timer _saveTimer;
    readonly Timer _reminderTimer;
    readonly object _gate = new();
    readonly Sound? _reminderSound;

    string? _pendingJson;
    bool _loaded;
    bool _suppressCardSync;
    bool _disposed;

    public NoteStore(ModuleContext? ctx, NoteState state, string? dataDir = null, Sound? reminderSound = null)
    {
        _ctx = ctx;
        _s = state;
        _reminderSound = reminderSound;
        var root = string.IsNullOrWhiteSpace(dataDir) ? Paths.DataDir : Path.GetFullPath(dataDir);
        _notesFile = Path.Combine(root, "notes", "notes.json");
        _imagesDir = Path.Combine(root, "notes", "images");
        _legacyNoteFile = Path.Combine(root, "note.txt");
        _saveTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        _reminderTimer = new Timer(_ => OnReminderTick(), null, Timeout.Infinite, Timeout.Infinite);
        _s.NoteDateText = DateText(DateTime.Now);
    }

    public string NotesFile => _notesFile;
    public string ImagesDir => _imagesDir;

    public void Start()
    {
        _s.PropertyChanged += OnStateChanged;
        if (Application.Current is not null) Application.Current.Exit += (_, _) => SaveNow();

        if (_ctx?.Settings.ReadOnly == true)
        {
            Seed();
            return;
        }

        Task.Run(() =>
        {
            var items = LoadFromDisk();
            PostToUi(() =>
            {
                if (_disposed) return;
                _s.Notes.Clear();
                foreach (var n in SortItems(items))
                {
                    HookItem(n);
                    _s.Notes.Add(n);
                }
                if (_s.Notes.Count == 0)
                {
                    var first = new NoteItem { Title = "Ghi chú nhanh" };
                    HookItem(first);
                    _s.Notes.Add(first);
                }
                _loaded = true;
                _s.SelectedNote = _s.Notes[0];
                SyncCardMirrorFromSelected();
                _s.Recount();
                CleanupOrphanImages();
                ArmReminderTimer();
                CheckDueReminders();
            });
        });
    }

    List<NoteItem> LoadFromDisk()
    {
        var list = new List<NoteItem>();
        try
        {
            if (File.Exists(_notesFile))
            {
                var json = File.ReadAllText(_notesFile);
                var archive = JsonSerializer.Deserialize<StoredNotesArchive>(json, JsonOpts);
                if (archive?.Notes is not null)
                {
                    foreach (var s in archive.Notes)
                    {
                        var item = new NoteItem
                        {
                            Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N")[..12] : s.Id,
                            Title = s.Title ?? "",
                            Content = s.Content ?? "",
                            Pinned = s.Pinned,
                            UpdatedAt = s.UpdatedAt == default ? DateTime.Now : s.UpdatedAt,
                            ReminderAt = s.ReminderAt,
                            ReminderTriggered = s.ReminderTriggered,
                        };
                        foreach (var imgName in s.Images ?? [])
                        {
                            var safe = Path.GetFileName(imgName);
                            var full = Path.Combine(_imagesDir, safe);
                            if (!File.Exists(full)) continue;
                            item.Images.Add(new NoteImage
                            {
                                FileName = safe,
                                FullPath = full,
                                Thumbnail = LoadThumbnailFromFile(full),
                            });
                        }
                        list.Add(item);
                    }
                }
            }
            else if (File.Exists(_legacyNoteFile))
            {
                var text = File.ReadAllText(_legacyNoteFile);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    list.Add(new NoteItem
                    {
                        Title = "Ghi chú nhanh",
                        Content = text,
                        UpdatedAt = File.GetLastWriteTime(_legacyNoteFile),
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Loading notes.json failed", ex);
        }
        return list;
    }

    // ---------- CRUD & editing ----------

    public NoteItem CreateNote(string title = "", string content = "")
    {
        var note = new NoteItem { Title = title, Content = content, UpdatedAt = DateTime.Now };
        HookItem(note);
        InsertSorted(note);
        _s.SelectedNote = note;
        _s.Recount();
        SyncCardMirrorFromSelected();
        ScheduleSave(immediate: true);
        return note;
    }

    public void DeleteNote(NoteItem note)
    {
        if (!_s.Notes.Remove(note)) return;
        if (_s.ActiveReminder == note) _s.ActiveReminder = null;
        foreach (var img in note.Images) DeleteImageFile(img.FileName);
        if (_s.SelectedNote == note) _s.SelectedNote = _s.Notes.FirstOrDefault();
        if (_s.Notes.Count == 0)
        {
            var fresh = new NoteItem { Title = "Ghi chú nhanh" };
            HookItem(fresh);
            _s.Notes.Add(fresh);
            _s.SelectedNote = fresh;
        }
        _s.Recount();
        SyncCardMirrorFromSelected();
        CleanupOrphanImages();
        ArmReminderTimer();
        ScheduleSave(immediate: true);
    }

    public void TogglePin(NoteItem note)
    {
        note.Pinned = !note.Pinned;
        note.UpdatedAt = DateTime.Now;
        ReorderNotes();
        ScheduleSave(immediate: true);
    }

    public void SetReminder(NoteItem note, DateTime? reminderAt)
    {
        note.ReminderAt = reminderAt;
        note.ReminderTriggered = false;
        if (_s.ActiveReminder == note && reminderAt is null) _s.ActiveReminder = null;
        ArmReminderTimer();
        ScheduleSave(immediate: true);
        if (reminderAt is { } dt && dt <= DateTime.Now) CheckDueReminders();
    }

    public void CompleteReminder(NoteItem note)
    {
        NoteReminderScheduler.Complete(note);
        if (_s.ActiveReminder == note) _s.ActiveReminder = null;
        ScheduleSave(immediate: true);
        ArmReminderTimer();
        CheckDueReminders();
    }

    public void SnoozeReminder(NoteItem note, int minutes = 10)
    {
        NoteReminderScheduler.Snooze(note, DateTime.Now, minutes);
        if (_s.ActiveReminder == note) _s.ActiveReminder = null;
        ScheduleSave(immediate: true);
        ArmReminderTimer();
    }

    public void DismissActiveReminder()
    {
        _s.ActiveReminder = null;
        CheckDueReminders();
    }

    // ---------- embedded images ----------

    public NoteImage? AttachImageFromPngBytes(NoteItem note, byte[] pngBytes)
    {
        if (pngBytes.Length == 0) return null;
        var fileName = $"{note.Id}_{Guid.NewGuid().ToString("N")[..8]}.png";
        var fullPath = Path.Combine(_imagesDir, fileName);
        if (_ctx?.Settings.ReadOnly != true)
            AtomicFile.WriteBytes(fullPath, pngBytes);
        var thumb = LoadThumbnailFromBytes(pngBytes);
        if (thumb is null) return null;
        var img = new NoteImage { FileName = fileName, FullPath = fullPath, Thumbnail = thumb };
        note.Images.Add(img);
        note.UpdatedAt = DateTime.Now;
        note.NotifyImagesChanged();
        ScheduleSave(immediate: true);
        return img;
    }

    public NoteImage? AttachImageFromFile(NoteItem note, string sourceFilePath)
    {
        if (!File.Exists(sourceFilePath)) return null;
        try
        {
            var decoder = BitmapDecoder.Create(new Uri(sourceFilePath), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(frame));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return AttachImageFromPngBytes(note, ms.ToArray());
        }
        catch (Exception ex)
        {
            Log.Warn("Attaching image file to note failed", ex);
            return null;
        }
    }

    public NoteImage? AttachBitmapSource(NoteItem note, BitmapSource source)
    {
        try
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return AttachImageFromPngBytes(note, ms.ToArray());
        }
        catch (Exception ex)
        {
            Log.Warn("Attaching pasted image to note failed", ex);
            return null;
        }
    }

    public void RemoveImage(NoteItem note, NoteImage img)
    {
        if (!note.Images.Remove(img)) return;
        note.UpdatedAt = DateTime.Now;
        note.NotifyImagesChanged();
        DeleteImageFile(img.FileName);
        ScheduleSave(immediate: true);
    }

    void DeleteImageFile(string fileName)
    {
        if (_ctx?.Settings.ReadOnly == true || string.IsNullOrWhiteSpace(fileName)) return;
        try
        {
            var path = Path.Combine(_imagesDir, Path.GetFileName(fileName));
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) { Log.Warn($"Deleting note image '{fileName}' failed", ex); }
    }

    void CleanupOrphanImages()
    {
        if (_ctx?.Settings.ReadOnly == true || !Directory.Exists(_imagesDir)) return;
        var active = _s.Notes.SelectMany(n => n.Images).Select(i => Path.GetFileName(i.FileName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_imagesDir))
            {
                var name = Path.GetFileName(file);
                if (!active.Contains(name))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch (Exception ex) { Log.Warn("Cleaning notes/images failed", ex); }
    }

    // ---------- reminder background timer ----------

    void ArmReminderTimer()
    {
        if (_disposed || _ctx?.Settings.ReadOnly == true) return;
        var delay = NoteReminderScheduler.NextCheckDelay(_s.Notes, DateTime.Now);
        try { _reminderTimer.Change(delay, Timeout.InfiniteTimeSpan); } catch { }
    }

    void OnReminderTick()
    {
        if (_disposed) return;
        PostToUi(() =>
        {
            if (_disposed) return;
            CheckDueReminders();
            ArmReminderTimer();
        });
    }

    void CheckDueReminders()
    {
        if (_s.ActiveReminder is not null) return;
        var due = NoteReminderScheduler.FindDueNotes(_s.Notes, DateTime.Now);
        if (due.Count == 0) return;
        var next = due[0];
        next.ReminderTriggered = true;
        _s.ActiveReminder = next;
        if (_reminderSound is not null && _ctx?.Shell.IsGameMode != true) _ctx?.Sounds.Play(_reminderSound);
        ScheduleSave(immediate: true);
    }

    // ---------- sorting, mirror sync & save ----------

    void HookItem(NoteItem n)
    {
        n.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NoteItem.Title) or nameof(NoteItem.Content))
            {
                n.UpdatedAt = DateTime.Now;
                if (n == _s.SelectedNote) SyncCardMirrorFromSelected();
                ScheduleSave(immediate: false);
            }
        };
    }

    void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NoteState.SelectedNote))
        {
            SyncCardMirrorFromSelected();
        }
        else if (e.PropertyName == nameof(NoteState.NoteText) && !_suppressCardSync)
        {
            if (_s.SelectedNote is null) CreateNote("Ghi chú nhanh", _s.NoteText);
            else if (_s.SelectedNote.Content != _s.NoteText) _s.SelectedNote.Content = _s.NoteText;
            UpdateCardStats(_s.NoteText, DateTime.Now);
        }
    }

    void SyncCardMirrorFromSelected()
    {
        var n = _s.SelectedNote;
        _suppressCardSync = true;
        try
        {
            var text = n?.Content ?? "";
            _s.NoteText = text;
            UpdateCardStats(text, n?.UpdatedAt ?? DateTime.Now);
        }
        finally { _suppressCardSync = false; }
    }

    void UpdateCardStats(string text, DateTime stamp)
    {
        _s.NoteWordsText = WordsText(text);
        _s.NoteDateText = DateText(stamp);
    }

    void InsertSorted(NoteItem note)
    {
        _s.Notes.Add(note);
        ReorderNotes();
    }

    void ReorderNotes()
    {
        var selected = _s.SelectedNote;
        var sorted = SortItems(_s.Notes);
        for (int i = 0; i < sorted.Count; i++)
        {
            int cur = _s.Notes.IndexOf(sorted[i]);
            if (cur >= 0 && cur != i) _s.Notes.Move(cur, i);
        }
        if (selected is not null && _s.SelectedNote != selected) _s.SelectedNote = selected;
    }

    static List<NoteItem> SortItems(IEnumerable<NoteItem> items) =>
        items.OrderByDescending(n => n.Pinned).ThenByDescending(n => n.UpdatedAt).ToList();

    void ScheduleSave(bool immediate)
    {
        if (!_loaded || _ctx?.Settings.ReadOnly == true || _disposed) return;
        var archive = new StoredNotesArchive
        {
            Notes = _s.Notes.Select(n => new StoredNoteItem
            {
                Id = n.Id,
                Title = n.Title,
                Content = n.Content,
                Pinned = n.Pinned,
                UpdatedAt = n.UpdatedAt,
                ReminderAt = n.ReminderAt,
                ReminderTriggered = n.ReminderTriggered,
                Images = n.Images.Select(i => i.FileName).ToList(),
            }).ToList(),
        };
        var json = JsonSerializer.Serialize(archive, JsonOpts);
        lock (_gate) _pendingJson = json;
        _s.NoteStatus = NoteStatus.Editing;
        if (immediate) { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); Task.Run(SaveNow); }
        else _saveTimer.Change(DebounceMs, Timeout.Infinite);
    }

    public void SaveNow()
    {
        string? json;
        lock (_gate)
        {
            json = _pendingJson;
            if (json is null || _ctx?.Settings.ReadOnly == true) return;
            _pendingJson = null;
        }

        var ok = true;
        try { AtomicFile.WriteText(_notesFile, json); }
        catch (Exception ex) { ok = false; Log.Warn("Saving notes.json failed", ex); }

        if (_disposed) return;
        PostToUi(() =>
        {
            if (_disposed) return;
            if (!ok) _s.NoteStatus = NoteStatus.Failed;
            else if (_pendingJson is null)
            {
                _s.NoteStatus = NoteStatus.Saved;
                if (_s.SelectedNote is { } n) _s.NoteDateText = DateText(n.UpdatedAt);
            }
        });
    }

    void PostToUi(Action action)
    {
        if (_ctx is not null) _ctx.Bus.Run(action);
        else if (Application.Current?.Dispatcher is { HasShutdownStarted: false } d) d.BeginInvoke(action);
        else action();
    }

    // ---------- helpers ----------

    static BitmapImage? LoadThumbnailFromFile(string path)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.UriSource = new Uri(path);
            bi.DecodePixelWidth = ThumbWidth;
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    static BitmapImage? LoadThumbnailFromBytes(byte[] png)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.StreamSource = new MemoryStream(png);
            bi.DecodePixelWidth = ThumbWidth;
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    static string DateText(DateTime d) => d.ToString("ddd, MMM d", UiCulture.Value);

    static string WordsText(string text)
    {
        int n = 0; bool inWord = false;
        foreach (var c in text)
        {
            var space = char.IsWhiteSpace(c);
            if (!space && !inWord) n++;
            inWord = !space;
        }
        return n == 1 ? "1 từ" : $"{n} từ";
    }

    // ---------- snapshot demo data ----------

    void Seed()
    {
        var n1 = new NoteItem
        {
            Id = "demo-note-1",
            Title = "Kế hoạch phát hành MyIsland",
            Content = "1. Hoàn thiện Smart Clipboard (DPAPI + Quick Paste)\n2. Kiểm tra nhắc nhở Ghi chú & đính kèm ảnh\n3. Rà soát snapshot Dark & Light",
            Pinned = true,
            UpdatedAt = DateTime.Now.AddMinutes(-8),
            ReminderAt = DateTime.Now.AddMinutes(25),
        };
        var demoPng = CreateDemoThumbnailPng();
        if (LoadThumbnailFromBytes(demoPng) is { } demoThumb)
            n1.Images.Add(new NoteImage { FileName = "demo-note.png", FullPath = "", Thumbnail = demoThumb });
        var n2 = new NoteItem
        {
            Id = "demo-note-2",
            Title = "Ý tưởng thiết kế UI",
            Content = "Giữ Dynamic Island gọn nhẹ, ưu tiên thông báo khẩn và pop-up tin nhắn/nhắc nhở mượt mà.",
            UpdatedAt = DateTime.Now.AddHours(-2),
        };
        var n3 = new NoteItem
        {
            Id = "demo-note-3",
            Title = "Lệnh build & test",
            Content = "dotnet build MyIsland.sln -c Release -warnaserror",
            UpdatedAt = DateTime.Now.AddDays(-1),
        };
        foreach (var n in new[] { n1, n2, n3 }) { HookItem(n); _s.Notes.Add(n); }
        _loaded = true;
        _s.SelectedNote = n1;
        SyncCardMirrorFromSelected();
        _s.Recount();
    }

    static byte[] CreateDemoThumbnailPng()
    {
        const int w = 120, h = 72;
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                px[i] = (byte)(220 - y * 2);
                px[i + 1] = (byte)(100 + x);
                px[i + 2] = (byte)(80 + y * 2);
                px[i + 3] = 255;
            }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saveTimer.Dispose();
        _reminderTimer.Dispose();
        SaveNow();
    }
}

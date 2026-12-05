using MyIsland.Theme;

namespace MyIsland.Modules.Notes;

/// <summary>
/// Notes module: unlimited notes with atomic persistence at %LocalAppData%\MyIsland\notes\notes.json,
/// embedded images (Ctrl+V paste &amp; file picker), and reminder Glance pop-up under the Dynamic Island.
/// </summary>
public sealed class NoteModule : INotchModule, IDisposable
{
    internal const string TabId = "notes";
    NoteStore? _store;

    public void Initialize(ModuleContext ctx)
    {
        var s = new NoteState();
        var sound = ctx.Sounds.Add("notes.reminder", "Nhắc nhở ghi chú", "Âm thanh khi nhắc nhở ghi chú đến hạn.", "Notification.Reminder", 40);
        var store = _store = new NoteStore(ctx, s, reminderSound: sound);

        ctx.Tabs.Register(new TabDescriptor(TabId, "Notes", Glyphs.Note, 22, () => new NotesTab(ctx, s, store)));
        ctx.Cards.Register(new CardDescriptor("note", "Notes", 45, () => new NoteCard(s, ctx.Shell), DefaultVisible: false));
        ctx.Segments.Register(new SegmentDescriptor("notes.reminder", SegmentSlot.Glance, 15, () =>
            NoteReminderGlance.Create(
                s,
                onComplete: n => store.CompleteReminder(n),
                onSnooze: n => store.SnoozeReminder(n, 10),
                onOpen: n =>
                {
                    s.SelectedNote = n;
                    store.DismissActiveReminder();
                    ctx.Shell.OpenPanelWithKeyboard(TabId);
                })));

        ctx.Search.Register(new SearchSource("note", "Notes", Glyphs.Note, 30, q => s.Notes
            .Where(n => n.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || n.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(n => new SearchHit(n.DisplayTitle, n.Snippet, () => { s.SelectedNote = n; ctx.Shell.SelectTab(TabId); }))));

        ctx.Bus.Subscribe<CaptureSendToNotesRequest>(req =>
        {
            if (req.PngBytes.Length == 0) return;
            var title = string.IsNullOrWhiteSpace(req.SuggestedTitle) ? $"Ảnh chụp {DateTime.Now:HH:mm dd/MM}" : req.SuggestedTitle;
            var note = store.CreateNote(title, "");
            store.AttachImageFromPngBytes(note, req.PngBytes);
            s.SelectedNote = note;
            if (req.OpenNotesTab) ctx.Shell.OpenPanelWithKeyboard(TabId);
        });

        store.Start();
    }

    public void Dispose() => _store?.Dispose();
}

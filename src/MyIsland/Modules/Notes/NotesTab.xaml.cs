using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MyIsland.Core;
using MyIsland.Theme;

namespace MyIsland.Modules.Notes;

public partial class NotesTab : UserControl
{
    readonly ModuleContext _ctx;
    readonly NoteState _st;
    readonly NoteStore _store;
    NoteImage? _previewing;
    NoteItem? _observedNote;

    public string ThumbToolTip => Loc.T("notes.thumb_tip");
    public string DeleteThumbToolTip => Loc.T("notes.del_img");

    internal NotesTab(ModuleContext ctx, NoteState state, NoteStore store)
    {
        _ctx = ctx;
        _st = state;
        _store = store;
        InitializeComponent();
        DataContext = state;
        _st.PropertyChanged += OnStateChanged;
        HookSelectedNote(_st.SelectedNote);
        UiKit.Localize(this, ApplyLocalization);
    }

    void ApplyLocalization()
    {
        NewNoteBtn.ToolTip = Loc.T("notes.new_tip");
        AutomationProperties.SetName(NewNoteBtn, Loc.T("notes.new_tip"));
        SearchHint.Text = Loc.T("notes.search_hint");
        AutomationProperties.SetName(SearchBox, Loc.T("notes.search_name"));

        PinNoteBtn.ToolTip = Loc.T("notes.pin_tip");
        AutomationProperties.SetName(PinNoteBtn, Loc.T("notes.pin_tip"));
        AttachBtn.ToolTip = Loc.T("notes.attach_tip");
        AutomationProperties.SetName(AttachBtn, Loc.T("notes.attach_tip"));
        RemindBtn.ToolTip = Loc.T("notes.reminder_tip");
        AutomationProperties.SetName(RemindBtn, Loc.T("notes.reminder_tip"));
        DeleteNoteBtn.ToolTip = Loc.T("notes.delete_tip");
        AutomationProperties.SetName(DeleteNoteBtn, Loc.T("notes.delete_tip"));

        TitleHint.Text = Loc.T("notes.title_hint");
        AutomationProperties.SetName(TitleBox, Loc.T("notes.title_name"));
        BodyHint.Text = Loc.T("notes.body_hint");
        AutomationProperties.SetName(BodyBox, Loc.T("notes.body_name"));

        ClearReminderBtn.Content = Loc.T("notes.clear_btn");
        ClearReminderBtn.ToolTip = Loc.T("notes.clear_btn");
        SaveReminderBtn.Content = Loc.T("notes.save_btn");
        SaveReminderBtn.ToolTip = Loc.T("notes.save_btn");
        Quick10mBtn.Content = Loc.T("notes.quick_10m");
        Quick1hBtn.Content = Loc.T("notes.quick_1h");
        QuickTomBtn.Content = Loc.T("notes.quick_tomorrow");
        ReminderDateBox.ToolTip = "yyyy-MM-dd";
        AutomationProperties.SetName(ReminderDateBox, "yyyy-MM-dd");
        ReminderTimeBox.ToolTip = "HH:mm";
        AutomationProperties.SetName(ReminderTimeBox, "HH:mm");

        PreviewTitleText.Text = Loc.T("notes.preview_title");
        PreviewCopyBtn.Content = Loc.T("notes.copy_img");
        PreviewDelBtn.Content = Loc.T("notes.del_img");
        PreviewCloseBtn.Content = Loc.T("notes.close");

        foreach (var note in _st.Notes)
            note.RefreshLocalizedProperties();
        _st.Recount();
        UpdateFooterStatus();
    }

    void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NoteState.SelectedNote))
        {
            HookSelectedNote(_st.SelectedNote);
            UpdateFooterStatus();
        }
        else if (e.PropertyName == nameof(NoteState.NoteStatus))
        {
            UpdateFooterStatus();
        }
    }

    void HookSelectedNote(NoteItem? note)
    {
        if (_observedNote is not null)
            _observedNote.PropertyChanged -= OnSelectedNoteChanged;
        _observedNote = note;
        if (_observedNote is not null)
            _observedNote.PropertyChanged += OnSelectedNoteChanged;
    }

    void OnSelectedNoteChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NoteItem.UpdatedText) or nameof(NoteItem.ReminderText) or nameof(NoteItem.HasReminder))
            UpdateFooterStatus();
    }

    void UpdateFooterStatus()
    {
        var updated = _st.SelectedNote?.UpdatedText ?? "--";
        UpdatedFooterText.Text = Loc.F("notes.updated", updated);

        if (_st.SelectedNote is { HasReminder: true } note)
        {
            RemindFooterText.Text = Loc.F("notes.remind_prefix", note.ReminderText);
            RemindFooterText.Visibility = Visibility.Visible;
        }
        else
        {
            RemindFooterText.Visibility = Visibility.Collapsed;
        }

        switch (_st.NoteStatus)
        {
            case NoteStatus.Editing:
                SaveStatusText.Text = Loc.T("notes.saving");
                SaveStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
            case NoteStatus.Failed:
                SaveStatusText.Text = Loc.T("notes.failed");
                SaveStatusText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                break;
            default:
                SaveStatusText.Text = Loc.T("notes.saved");
                SaveStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                break;
        }
    }

    void OnNewNote(object sender, RoutedEventArgs e)
    {
        _store.CreateNote();
        TitleBox.Focus();
    }

    void OnPinNote(object sender, RoutedEventArgs e)
    {
        if (_st.SelectedNote is { } n) _store.TogglePin(n);
    }

    void OnDeleteNote(object sender, RoutedEventArgs e)
    {
        if (_st.SelectedNote is { } n) _store.DeleteNote(n);
    }

    void OnAttachImage(object sender, RoutedEventArgs e)
    {
        if (_st.SelectedNote is not { } note) return;
        using (_ctx.Shell.HoldOpen())
        {
            var dlg = new OpenFileDialog
            {
                Title = Loc.T("notes.pick_image"),
                Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif",
            };
            if (dlg.ShowDialog() == true)
                _store.AttachImageFromFile(note, dlg.FileName);
        }
    }

    void OnBodyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (_st.SelectedNote is { } note && TryPasteClipboardImage(note))
                e.Handled = true;
        }
    }

    bool TryPasteClipboardImage(NoteItem note)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsImage() && System.Windows.Clipboard.GetImage() is { } img)
                return _store.AttachBitmapSource(note, img) is not null;
        }
        catch (Exception ex)
        {
            Log.Warn("Clipboard image paste into note failed", ex);
        }
        return false;
    }

    // ---------- Reminder editor ----------

    void OnToggleReminderEditor(object sender, RoutedEventArgs e)
    {
        if (ReminderBar.Visibility == Visibility.Visible)
        {
            ReminderBar.Visibility = Visibility.Collapsed;
            return;
        }
        var baseTime = _st.SelectedNote?.ReminderAt ?? DateTime.Now.AddMinutes(30);
        ReminderDateBox.Text = baseTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        ReminderTimeBox.Text = baseTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        ReminderBar.Visibility = Visibility.Visible;
    }

    void OnQuick10Min(object sender, RoutedEventArgs e) => ApplyQuickReminder(DateTime.Now.AddMinutes(10));
    void OnQuick1Hour(object sender, RoutedEventArgs e) => ApplyQuickReminder(DateTime.Now.AddHours(1));
    void OnQuickTomorrow(object sender, RoutedEventArgs e) => ApplyQuickReminder(DateTime.Today.AddDays(1).AddHours(9));

    void ApplyQuickReminder(DateTime target)
    {
        ReminderDateBox.Text = target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        ReminderTimeBox.Text = target.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (_st.SelectedNote is { } n) _store.SetReminder(n, target);
        ReminderBar.Visibility = Visibility.Collapsed;
    }

    void OnSaveReminder(object sender, RoutedEventArgs e)
    {
        if (_st.SelectedNote is not { } n) return;
        if (DateTime.TryParseExact($"{ReminderDateBox.Text.Trim()} {ReminderTimeBox.Text.Trim()}",
            ["yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "dd/MM/yyyy HH:mm", "dd/MM/yyyy H:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
        {
            _store.SetReminder(n, dt);
            ReminderBar.Visibility = Visibility.Collapsed;
        }
    }

    void OnClearReminder(object sender, RoutedEventArgs e)
    {
        if (_st.SelectedNote is { } n) _store.SetReminder(n, null);
        ReminderBar.Visibility = Visibility.Collapsed;
    }

    // ---------- Image thumbnails & preview overlay ----------

    void OnThumbClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NoteImage img) return;
        _previewing = img;
        try
        {
            if (File.Exists(img.FullPath))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(img.FullPath);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                PreviewImage.Source = bi;
            }
            else
            {
                PreviewImage.Source = img.Thumbnail;
            }
            PreviewOverlay.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { Log.Warn("Opening note image preview failed", ex); }
    }

    void OnDeleteThumb(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is NoteImage img && _st.SelectedNote is { } n)
            _store.RemoveImage(n, img);
    }

    void OnCopyPreviewImage(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source is BitmapSource bs)
        {
            try { System.Windows.Clipboard.SetImage(bs); }
            catch (Exception ex) { Log.Warn("Copying note image failed", ex); }
        }
    }

    void OnDeletePreviewImage(object sender, RoutedEventArgs e)
    {
        if (_previewing is not null && _st.SelectedNote is { } n)
            _store.RemoveImage(n, _previewing);
        OnClosePreview(sender, e);
    }

    void OnClosePreview(object sender, RoutedEventArgs e)
    {
        _previewing = null;
        PreviewImage.Source = null;
        PreviewOverlay.Visibility = Visibility.Collapsed;
    }
}

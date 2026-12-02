using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MyIsland.Core;

namespace MyIsland.Modules.Notes;

public partial class NotesTab : UserControl
{
    readonly ModuleContext _ctx;
    readonly NoteState _st;
    readonly NoteStore _store;
    NoteImage? _previewing;

    internal NotesTab(ModuleContext ctx, NoteState state, NoteStore store)
    {
        _ctx = ctx;
        _st = state;
        _store = store;
        InitializeComponent();
        DataContext = state;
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
                Title = "Chọn hình ảnh đính kèm",
                Filter = "Tệp ảnh (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif",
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

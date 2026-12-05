using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace MyIsland.Modules.Notifications;

public partial class NotificationsTab : UserControl
{
    enum NotifyFilter { All, Messenger, Zalo, Other }

    readonly NotificationsModule _module;
    readonly NotificationsState _state;
    readonly CollectionViewSource _viewSource;
    NotifyFilter _filter = NotifyFilter.All;

    internal NotificationsTab(NotificationsModule module, NotificationsState state)
    {
        _module = module;
        _state = state;
        InitializeComponent();
        DataContext = state;

        _viewSource = new CollectionViewSource { Source = state.Items };
        _viewSource.Filter += OnFilterItem;
        List.ItemsSource = _viewSource.View;

        state.Items.CollectionChanged += OnItemsChanged;
        SyncFilters();
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncFilters();

    void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded && _viewSource is null) return;
        _filter = sender == FilterMessenger ? NotifyFilter.Messenger
            : sender == FilterZalo ? NotifyFilter.Zalo
            : sender == FilterOther ? NotifyFilter.Other
            : NotifyFilter.All;
        _viewSource.View?.Refresh();
        UpdateCountLabel();
    }

    void OnFilterItem(object sender, FilterEventArgs e)
    {
        if (e.Item is not Note n) { e.Accepted = false; return; }
        e.Accepted = _filter switch
        {
            NotifyFilter.Messenger => n.Brand == NotificationBrand.Messenger,
            NotifyFilter.Zalo => n.Brand == NotificationBrand.Zalo,
            NotifyFilter.Other => n.Brand is not NotificationBrand.Messenger and not NotificationBrand.Zalo,
            _ => true,
        };
    }

    void SyncFilters()
    {
        int msg = 0, zalo = 0, other = 0;
        foreach (var item in _state.Items)
        {
            switch (item.Brand)
            {
                case NotificationBrand.Messenger: msg++; break;
                case NotificationBrand.Zalo: zalo++; break;
                default: other++; break;
            }
        }

        if ((_filter == NotifyFilter.Messenger && msg == 0)
            || (_filter == NotifyFilter.Zalo && zalo == 0)
            || (_filter == NotifyFilter.Other && other == 0))
        {
            _filter = NotifyFilter.All;
            if (FilterAll.IsChecked != true) FilterAll.IsChecked = true;
        }

        FilterMessenger.Visibility = msg > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterZalo.Visibility = zalo > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterOther.Visibility = other > 0 ? Visibility.Visible : Visibility.Collapsed;

        _viewSource.View?.Refresh();
        UpdateCountLabel(msg, zalo, other);
    }

    void UpdateCountLabel()
    {
        int msg = 0, zalo = 0, other = 0;
        foreach (var item in _state.Items)
        {
            switch (item.Brand)
            {
                case NotificationBrand.Messenger: msg++; break;
                case NotificationBrand.Zalo: zalo++; break;
                default: other++; break;
            }
        }
        UpdateCountLabel(msg, zalo, other);
    }

    void UpdateCountLabel(int msg, int zalo, int other)
    {
        var total = _state.Items.Count;
        var shown = _filter switch
        {
            NotifyFilter.Messenger => msg,
            NotifyFilter.Zalo => zalo,
            NotifyFilter.Other => other,
            _ => total,
        };
        CountLabel.Text = _filter == NotifyFilter.All || shown == total
            ? $"{total} thông báo"
            : $"{shown}/{total} thông báo";
    }

    void OnAction(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is NoteAction a) _module.Invoke(a); }
    void OnDismiss(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is Note n) _module.Dismiss(n); }
    void OnClear(object sender, RoutedEventArgs e) => _module.Clear();
    void OnSeen(object sender, MouseEventArgs e) => _module.Seen();
}

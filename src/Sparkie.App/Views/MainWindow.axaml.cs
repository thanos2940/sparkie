using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _boundMain;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_boundMain is not null)
        {
            _boundMain.PropertyChanged -= OnMainPropertyChanged;
            _boundMain.NoticeNavigationRequested -= HideQueuedNoticesFlyouts;
            _boundMain = null;
        }

        if (DataContext is MainViewModel main)
        {
            _boundMain = main;
            _boundMain.PropertyChanged += OnMainPropertyChanged;
            _boundMain.NoticeNavigationRequested += HideQueuedNoticesFlyouts;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_boundMain is not null)
        {
            _boundMain.PropertyChanged -= OnMainPropertyChanged;
            _boundMain.NoticeNavigationRequested -= HideQueuedNoticesFlyouts;
            _boundMain = null;
        }

        base.OnClosed(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (DataContext is MainViewModel main && (change.Property == IsVisibleProperty || change.Property == WindowStateProperty))
        {
            main.IsWindowVisible = IsVisible && WindowState != WindowState.Minimized;
        }
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainViewModel main)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.HasQueuedBanners) && !main.HasQueuedBanners)
        {
            HideQueuedNoticesFlyouts();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsUpdateBannerActive) && !main.IsUpdateBannerActive)
        {
            UpdateQueuedBadge?.Flyout?.Hide();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsNoticeBannerActive) && !main.IsNoticeBannerActive)
        {
            NoticeQueuedBadge?.Flyout?.Hide();
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            HideQueuedNoticesFlyouts();
        }
    }

    private void HideQueuedNoticesFlyouts()
    {
        UpdateQueuedBadge?.Flyout?.Hide();
        NoticeQueuedBadge?.Flyout?.Hide();
    }
}

using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _boundMain;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Z || e.KeyModifiers != KeyModifiers.Control)
        {
            return;
        }

        if (_boundMain is not { IsOverrideUndoVisible: true, IsBusy: false })
        {
            return;
        }

        // Never hijack Ctrl+Z while typing inside a text input (or NumericUpDown/AutoCompleteBox text box).
        if (e.Source is Visual visual && visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
        {
            return;
        }

        _ = _boundMain.UndoClearedOverridesAsync();
        e.Handled = true;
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

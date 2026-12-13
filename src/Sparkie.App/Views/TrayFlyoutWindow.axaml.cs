using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

/// <summary>The borderless quick-controls window that opens from the tray icon. It hides (never closes) when it loses
/// focus, on Escape, or when one of its buttons hands off to the app; only the app's quit lets it really close.</summary>
public partial class TrayFlyoutWindow : Window
{
    private TrayFlyoutViewModel? _viewModel;

    public TrayFlyoutWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) => HideFlyout();
        Opened += (_, _) => TrayFlyoutNative.UseRoundedCorners(this);
    }

    /// <summary>Set by the app when quitting so <see cref="Window.Close()"/> really closes instead of hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>When the flyout last hid (Environment.TickCount64), so a tray click that caused the hide doesn't reopen it.</summary>
    public long HiddenAtTicks { get; private set; } = long.MinValue / 2;

    public void HideFlyout()
    {
        if (IsVisible)
        {
            Hide();
        }

        HiddenAtTicks = Environment.TickCount64;
        if (_viewModel is not null)
        {
            _viewModel.Main.IsTrayFlyoutVisible = false;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= HideFlyout;
        }

        _viewModel = DataContext as TrayFlyoutViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += HideFlyout;
            _viewModel.Main.IsTrayFlyoutVisible = IsVisible;
        }

        base.OnDataContextChanged(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && _viewModel is not null)
        {
            _viewModel.Main.IsTrayFlyoutVisible = change.GetNewValue<bool>();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideFlyout();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            HideFlyout();
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= HideFlyout;
            _viewModel.Main.IsTrayFlyoutVisible = false;
        }

        base.OnClosed(e);
    }
}

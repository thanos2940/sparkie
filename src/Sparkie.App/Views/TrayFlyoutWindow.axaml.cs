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
    private TrayFlyoutAnchor? _anchor;
    private int _openChildFlyoutCount;

    public TrayFlyoutWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            if (_openChildFlyoutCount == 0)
            {
                HideFlyout();
            }
        };
        Opened += (_, _) => TrayFlyoutNative.UseRoundedCorners(this);
        SizeChanged += OnSizeChanged;
    }

    /// <summary>Tracks an open child popup (such as a row override MenuFlyout) so focus moving to it does not hide the tray flyout.</summary>
    internal void NotifyChildFlyoutOpened() => _openChildFlyoutCount++;

    /// <summary>Releases a tracked child popup once it closes.</summary>
    internal void NotifyChildFlyoutClosed()
    {
        if (_openChildFlyoutCount > 0)
        {
            _openChildFlyoutCount--;
        }
    }

    /// <summary>Set by the app when quitting so <see cref="Window.Close()"/> really closes instead of hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>When the flyout last hid (Environment.TickCount64), so a tray click that caused the hide doesn't reopen it.</summary>
    public long HiddenAtTicks { get; private set; } = long.MinValue / 2;

    /// <summary>Records the active screen, click cursor, and scaled margin used to anchor this flyout while visible.</summary>
    public void SetAnchor(TrayFlyoutAnchor? anchor) => _anchor = anchor;

    /// <summary>Computes and applies <see cref="Window.Position"/> from the recorded anchor. Returns false when no anchor
    /// is set, the size is not yet known, or the target position matches the current position.</summary>
    public bool Place(Size? size = null)
    {
        if (_anchor is not { } anchor)
        {
            return false;
        }

        var effectiveSize = size ?? (FrameSize is { Width: > 0, Height: > 0 } frame ? frame : Bounds.Size);
        if (effectiveSize.Width <= 0 || effectiveSize.Height <= 0)
        {
            return false;
        }

        var flyoutPx = TrayFlyoutPlacement.ToPixels(effectiveSize, anchor.Scaling);
        var next = TrayFlyoutPlacement.Compute(anchor.Bounds, anchor.WorkingArea, flyoutPx, anchor.Cursor, anchor.MarginPx);
        if (Position == next)
        {
            return false;
        }

        Position = next;
        return true;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!IsVisible || _anchor is null || (!e.WidthChanged && !e.HeightChanged))
        {
            return;
        }

        var effectiveSize = FrameSize is { Width: > 0, Height: > 0 } frame
            && Math.Abs(frame.Width - e.NewSize.Width) <= 16
            && Math.Abs(frame.Height - e.NewSize.Height) <= 16
            ? frame
            : e.NewSize;
        Place(effectiveSize);
    }

    public void HideFlyout()
    {
        _openChildFlyoutCount = 0;
        if (IsVisible)
        {
            Hide();
        }

        HiddenAtTicks = Environment.TickCount64;
        if (_viewModel is not null)
        {
            _viewModel.Main.IsTrayFlyoutVisible = false;
            _viewModel.SetActive(false);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= HideFlyout;
            _viewModel.SetActive(false);
        }

        _viewModel = DataContext as TrayFlyoutViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += HideFlyout;
            _viewModel.Main.IsTrayFlyoutVisible = IsVisible;
            _viewModel.SetActive(IsVisible);
        }

        base.OnDataContextChanged(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && _viewModel is not null)
        {
            var visible = change.GetNewValue<bool>();
            _viewModel.Main.IsTrayFlyoutVisible = visible;
            _viewModel.SetActive(visible);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _openChildFlyoutCount == 0)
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
            _viewModel.SetActive(false);
        }

        base.OnClosed(e);
    }
}

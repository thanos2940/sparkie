using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Controls;

/// <summary>
/// Shared non-blocking Undo bar bound to <see cref="MainViewModel"/>'s pending override-clear undo snapshot.
/// Auto-dismisses after 15 seconds while unhovered and unfocused, and pauses while hovered or focused.
/// </summary>
public partial class UndoBar : UserControl
{
    internal static readonly TimeSpan AutoDismissDelay = TimeSpan.FromSeconds(15);

    private readonly DispatcherTimer _autoDismissTimer;
    private MainViewModel? _main;
    private bool _isPointerInside;
    private bool _isFocusInside;

    public UndoBar()
    {
        InitializeComponent();
        _autoDismissTimer = new DispatcherTimer { Interval = AutoDismissDelay };
        _autoDismissTimer.Tick += OnAutoDismissTick;

        PointerEntered += OnBarPointerEntered;
        PointerExited += OnBarPointerExited;
        GotFocus += OnBarGotFocus;
        LostFocus += OnBarLostFocus;
    }

    /// <summary>When false (e.g. for secondary mirror instances), this control does not drive the shared auto-dismiss timer.</summary>
    public static readonly StyledProperty<bool> AutoDismissProperty =
        AvaloniaProperty.Register<UndoBar, bool>(nameof(AutoDismiss), defaultValue: true);

    public bool AutoDismiss
    {
        get => GetValue(AutoDismissProperty);
        set => SetValue(AutoDismissProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        HookMain(DataContext as MainViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookMain(DataContext as MainViewModel);
        SyncTimer(restart: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _autoDismissTimer.Stop();
        _isPointerInside = false;
        _isFocusInside = false;
        HookMain(null);
    }

    private void HookMain(MainViewModel? main)
    {
        if (ReferenceEquals(_main, main))
        {
            return;
        }

        if (_main is not null)
        {
            _main.PropertyChanged -= OnMainPropertyChanged;
        }

        _main = main;
        if (_main is not null)
        {
            _main.PropertyChanged += OnMainPropertyChanged;
        }

        SyncTimer(restart: true);
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsOverrideUndoVisible)
            or nameof(MainViewModel.OverrideUndoText)
            or nameof(MainViewModel.OverrideUndoVersion))
        {
            SyncTimer(restart: true);
        }
    }

    private void OnBarPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInside = true;
        _autoDismissTimer.Stop();
    }

    private void OnBarPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerInside = false;
        SyncTimer(restart: false);
    }

    private void OnBarGotFocus(object? sender, FocusChangedEventArgs e)
    {
        _isFocusInside = true;
        _autoDismissTimer.Stop();
    }

    private void OnBarLostFocus(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _isFocusInside = IsKeyboardFocusWithin;
            if (!_isFocusInside)
            {
                SyncTimer(restart: false);
            }
        }, DispatcherPriority.Input);
    }

    private void SyncTimer(bool restart)
    {
        if (!AutoDismiss || !this.IsAttachedToVisualTree() || _main is not { IsOverrideUndoVisible: true })
        {
            _autoDismissTimer.Stop();
            return;
        }

        if (_isPointerInside || _isFocusInside)
        {
            _autoDismissTimer.Stop();
            return;
        }

        if (restart || !_autoDismissTimer.IsEnabled)
        {
            _autoDismissTimer.Stop();
            _autoDismissTimer.Start();
        }
    }

    private void OnAutoDismissTick(object? sender, EventArgs e)
    {
        _autoDismissTimer.Stop();
        if (_isPointerInside || _isFocusInside || !AutoDismiss)
        {
            return;
        }

        _main?.ClearOverrideUndoSnapshot();
    }
}

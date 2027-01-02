using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class DevicesPage : UserControl
{
    private DevicesPageViewModel? _viewModel;
    private TopLevel? _topLevel;
    private bool _syncingFlyout;
    private bool _revertingRoomDraft;

    public DevicesPage()
    {
        InitializeComponent();
        SizeChanged += OnPageSizeChanged;
        if (GoveeNamesFlyout is { } flyout)
        {
            flyout.Opened += OnGoveeNamesFlyoutOpened;
            flyout.Closed += OnGoveeNamesFlyoutClosed;
        }
    }

    private void OnPageSizeChanged(object? sender, SizeChangedEventArgs e) =>
        Classes.Set(
            "compactCalibration",
            (e.NewSize.Height > 0 && e.NewSize.Height < 700)
            || (e.NewSize.Width > 0 && e.NewSize.Width < 1080));

    public DevicesPageViewModel? ViewModel => DataContext as DevicesPageViewModel;

    private FlyoutBase? GoveeNamesFlyout => GoveeNamesButton.Flyout;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        HookViewModel(DataContext as DevicesPageViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookViewModel(DataContext as DevicesPageViewModel);
        HookTopLevel(TopLevel.GetTopLevel(this));
        if (_viewModel?.ShowNameImport == true)
        {
            Dispatcher.UIThread.Post(SyncFlyoutFromViewModel, DispatcherPriority.Loaded);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _viewModel?.CommitPendingRoomDraft();
        HookTopLevel(null);
        HideFlyoutSafely();
        HookViewModel(null);
    }

    private void HookTopLevel(TopLevel? topLevel)
    {
        if (ReferenceEquals(_topLevel, topLevel))
        {
            return;
        }

        _topLevel?.RemoveHandler(KeyDownEvent, OnTopLevelKeyDown);
        _topLevel = topLevel;
        _topLevel?.AddHandler(KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control)
        {
            return;
        }

        if (!IsEffectivelyVisible || !LightsSearchBox.IsEffectivelyVisible)
        {
            return;
        }

        LightsSearchBox.Focus();
        LightsSearchBox.SelectAll();
        e.Handled = true;
    }

    private void HookViewModel(DevicesPageViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.RoomCommitted -= OnRoomCommitted;
        }

        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.RoomCommitted += OnRoomCommitted;
            SyncFlyoutFromViewModel();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DevicesPageViewModel.ShowNameImport) or nameof(DevicesPageViewModel.ShowGoveeNamesButton))
        {
            SyncFlyoutFromViewModel();
        }
    }

    private void OnGoveeNamesFlyoutOpened(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (GoveeNamesFlyout?.IsOpen == true)
            {
                GoveeApiKeyBox.Focus();
            }
        }, DispatcherPriority.Input);

        if (_syncingFlyout || _viewModel is null)
        {
            return;
        }

        _syncingFlyout = true;
        try
        {
            _viewModel.ShowNameImport = true;
        }
        finally
        {
            _syncingFlyout = false;
        }
    }

    private void OnGoveeNamesFlyoutClosed(object? sender, EventArgs e)
    {
        if (_syncingFlyout || _viewModel is null)
        {
            return;
        }

        _syncingFlyout = true;
        try
        {
            _viewModel.ShowNameImport = false;
        }
        finally
        {
            _syncingFlyout = false;
        }
    }

    private void SyncFlyoutFromViewModel()
    {
        if (_syncingFlyout || _viewModel is null || GoveeNamesFlyout is not { } flyout)
        {
            return;
        }

        _syncingFlyout = true;
        try
        {
            if (_viewModel.ShowNameImport && _viewModel.ShowGoveeNamesButton && this.IsAttachedToVisualTree())
            {
                if (!flyout.IsOpen)
                {
                    flyout.ShowAt(GoveeNamesButton);
                }
            }
            else
            {
                if (flyout.IsOpen)
                {
                    flyout.Hide();
                }

                if (!_viewModel.ShowGoveeNamesButton && _viewModel.ShowNameImport)
                {
                    _viewModel.ShowNameImport = false;
                }
            }
        }
        finally
        {
            _syncingFlyout = false;
        }
    }

    private void OnRoomGroupsKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { ShowRoomGroups: true } || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        var step = e.Key switch
        {
            Key.Up => DevicesPageViewModel.GroupedNavigationStep.Previous,
            Key.Down => DevicesPageViewModel.GroupedNavigationStep.Next,
            Key.Home => DevicesPageViewModel.GroupedNavigationStep.First,
            Key.End => DevicesPageViewModel.GroupedNavigationStep.Last,
            _ => (DevicesPageViewModel.GroupedNavigationStep?)null,
        };
        if (step is null)
        {
            return;
        }

        var source = e.Source as Visual;
        if (source?.FindAncestorOfType<ToggleSwitch>(includeSelf: true) is not null)
        {
            return;
        }

        var currentButton = source?.FindAncestorOfType<Button>(includeSelf: true);
        if (currentButton is null || !currentButton.Classes.Contains("lightRow"))
        {
            return;
        }

        var target = _viewModel.MoveGroupedSelection(step.Value, currentButton.DataContext as DeviceViewModel);
        if (target is null)
        {
            return;
        }

        var targetButton = RoomGroupsScroller
            .GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("lightRow") && ReferenceEquals(b.DataContext, target));
        if (targetButton is not null)
        {
            targetButton.Focus(NavigationMethod.Directional);
            targetButton.BringIntoView();
        }

        e.Handled = true;
    }

    private void OnRoomAutoCompleteAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // The box marks Enter and Esc as handled while its list is open, but they must still save or cancel the draft.
        (sender as AutoCompleteBox)?.AddHandler(KeyDownEvent, OnRoomAutoCompleteKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnRoomAutoCompleteDetached(object? sender, VisualTreeAttachmentEventArgs e) =>
        (sender as AutoCompleteBox)?.RemoveHandler(KeyDownEvent, OnRoomAutoCompleteKeyDown);

    private void OnRoomAutoCompleteKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not AutoCompleteBox box || box.DataContext is not DeviceEditorViewModel editor)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            box.IsDropDownOpen = false;
            editor.CommitRoomDraft();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _revertingRoomDraft = true;
            try
            {
                box.IsDropDownOpen = false;
                editor.RevertRoomDraft();
            }
            finally
            {
                _revertingRoomDraft = false;
            }

            e.Handled = true;
        }
    }

    private void OnRoomAutoCompleteDropDownClosed(object? sender, EventArgs e)
    {
        if (_revertingRoomDraft || sender is not AutoCompleteBox box || box.DataContext is not DeviceEditorViewModel editor)
        {
            return;
        }

        // Only auto-commit on dropdown close when a suggestion was picked (matching an existing room).
        var text = (box.Text ?? string.Empty).Trim();
        if (box.SelectedItem is not null || (text.Length > 0 && editor.Page.RoomSuggestions.Any(s => string.Equals(s, text, StringComparison.OrdinalIgnoreCase))))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_revertingRoomDraft && ReferenceEquals(box.DataContext, editor))
                {
                    editor.CommitRoomDraft();
                }
            }, DispatcherPriority.Input);
        }
    }

    private void OnRoomAutoCompleteLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_revertingRoomDraft || sender is not AutoCompleteBox box || box.DataContext is not DeviceEditorViewModel editor)
        {
            return;
        }

        // LostFocus bubbles from the inner TextBox; defer and verify focus actually left the AutoCompleteBox.
        Dispatcher.UIThread.Post(() =>
        {
            if (!_revertingRoomDraft
                && ReferenceEquals(box.DataContext, editor)
                && !box.IsKeyboardFocusWithin
                && !box.IsDropDownOpen)
            {
                editor.CommitRoomDraft();
            }
        }, DispatcherPriority.Input);
    }

    private void OnRoomCommitted(string deviceId)
    {
        if (_viewModel is null || !this.IsAttachedToVisualTree())
        {
            return;
        }

        // If room regrouping moved the selected row into a newly created/reordered group, ensure it stays visible.
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel is { ShowRoomGroups: true } && RoomGroupsScroller is not null)
            {
                var row = RoomGroupsScroller
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains("lightRow")
                        && b.DataContext is DeviceViewModel d
                        && string.Equals(d.Id, deviceId, StringComparison.Ordinal));
                row?.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    private void HideFlyoutSafely()
    {
        if (GoveeNamesFlyout is not { IsOpen: true } flyout)
        {
            return;
        }

        _syncingFlyout = true;
        try
        {
            flyout.Hide();
        }
        finally
        {
            _syncingFlyout = false;
        }
    }
}

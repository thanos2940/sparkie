using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class DevicesPage : UserControl
{
    private DevicesPageViewModel? _viewModel;
    private bool _syncingFlyout;

    public DevicesPage()
    {
        InitializeComponent();
        if (GoveeNamesFlyout is { } flyout)
        {
            flyout.Opened += OnGoveeNamesFlyoutOpened;
            flyout.Closed += OnGoveeNamesFlyoutClosed;
        }
    }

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
        if (_viewModel?.ShowNameImport == true)
        {
            Dispatcher.UIThread.Post(SyncFlyoutFromViewModel, DispatcherPriority.Loaded);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        HideFlyoutSafely();
        HookViewModel(null);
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
        }

        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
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

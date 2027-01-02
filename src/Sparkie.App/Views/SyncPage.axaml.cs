using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class SyncPage : UserControl
{
    private SyncPageViewModel? _viewModel;

    public SyncPage()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as SyncPageViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AttachViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
        {
            AttachViewModel(DataContext as SyncPageViewModel);
        }
    }

    private void AttachViewModel(SyncPageViewModel? vm)
    {
        if (ReferenceEquals(_viewModel, vm))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.FocusCaptureSourceRequested -= OnFocusCaptureSourceRequested;
        }

        _viewModel = vm;

        if (_viewModel is not null)
        {
            _viewModel.FocusCaptureSourceRequested += OnFocusCaptureSourceRequested;
        }
    }

    private void OnFocusCaptureSourceRequested()
    {
        SyncScrollViewer.ScrollToHome();

        Control? target = null;
        if (SyncDisplayComboBox.IsVisible && SyncDisplayComboBox.IsEffectivelyEnabled)
        {
            target = SyncDisplayComboBox;
        }
        else if (SyncWindowComboBox.IsVisible && SyncWindowComboBox.IsEffectivelyEnabled)
        {
            target = SyncWindowComboBox;
        }
        else if (SyncCaptureRefreshButton.IsVisible && SyncCaptureRefreshButton.IsEffectivelyEnabled)
        {
            target = SyncCaptureRefreshButton;
        }
        else if (SyncDisplaySourceRadio.IsVisible && SyncDisplaySourceRadio.IsEffectivelyEnabled)
        {
            target = SyncDisplaySourceRadio;
        }
        else if (SyncCaptureSettingsButton.IsVisible && SyncCaptureSettingsButton.IsEffectivelyEnabled)
        {
            target = SyncCaptureSettingsButton;
        }

        target?.Focus();
    }
}

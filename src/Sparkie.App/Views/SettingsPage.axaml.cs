using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class SettingsPage : UserControl
{
    private static readonly FilePickerFileType JsonFileType = new("JSON settings")
    {
        Patterns = ["*.json"],
        MimeTypes = ["application/json"],
    };

    private readonly Func<Task<string?>> _pickExportPathAsync;
    private readonly Func<Task<string?>> _pickImportPathAsync;
    private SettingsPageViewModel? _viewModel;

    public SettingsPage()
    {
        InitializeComponent();
        _pickExportPathAsync = PickExportPathAsync;
        _pickImportPathAsync = PickImportPathAsync;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel(DataContext as SettingsPageViewModel);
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
            AttachViewModel(DataContext as SettingsPageViewModel);
        }
    }

    private void AttachViewModel(SettingsPageViewModel? vm)
    {
        if (ReferenceEquals(_viewModel, vm))
        {
            return;
        }

        if (_viewModel is not null)
        {
            _viewModel.ScrollToCaptureRequested -= OnScrollToCaptureRequested;

            if (ReferenceEquals(_viewModel.PickExportPathAsync, _pickExportPathAsync))
            {
                _viewModel.PickExportPathAsync = null;
            }

            if (ReferenceEquals(_viewModel.PickImportPathAsync, _pickImportPathAsync))
            {
                _viewModel.PickImportPathAsync = null;
            }
        }

        _viewModel = vm;

        if (_viewModel is not null)
        {
            if (_viewModel.PickExportPathAsync is null || _viewModel.PickExportPathAsync.Target is SettingsPage)
            {
                _viewModel.PickExportPathAsync = _pickExportPathAsync;
            }

            if (_viewModel.PickImportPathAsync is null || _viewModel.PickImportPathAsync.Target is SettingsPage)
            {
                _viewModel.PickImportPathAsync = _pickImportPathAsync;
            }

            _viewModel.ScrollToCaptureRequested += OnScrollToCaptureRequested;
        }
    }

    private void OnScrollToCaptureRequested() => SettingsScrollViewer.ScrollToHome();

    private async Task<string?> PickExportPathAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanSave)
        {
            throw new InvalidOperationException("File save picker is unavailable.");
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Sparkie settings",
            SuggestedFileName = "sparkie-settings.json",
            DefaultExtension = "json",
            FileTypeChoices = [JsonFileType],
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    private async Task<string?> PickImportPathAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanOpen)
        {
            throw new InvalidOperationException("File open picker is unavailable.");
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Sparkie settings",
            AllowMultiple = false,
            FileTypeFilter = [JsonFileType],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }
}

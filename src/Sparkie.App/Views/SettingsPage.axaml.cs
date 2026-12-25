using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class SettingsPage : UserControl
{
    private static readonly FilePickerFileType JsonFileType = new("JSON settings")
    {
        Patterns = ["*.json"],
        MimeTypes = ["application/json"],
    };

    private SettingsPageViewModel? _subscribedVm;

    public SettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_subscribedVm is not null)
        {
            _subscribedVm.ScrollToCaptureRequested -= OnScrollToCaptureRequested;
            _subscribedVm = null;
        }

        if (DataContext is SettingsPageViewModel vm)
        {
            vm.PickExportPathAsync ??= PickExportPathAsync;
            vm.PickImportPathAsync ??= PickImportPathAsync;
            vm.ScrollToCaptureRequested += OnScrollToCaptureRequested;
            _subscribedVm = vm;
        }
    }

    private void OnScrollToCaptureRequested() => SettingsScrollViewer.ScrollToHome();

    private async Task<string?> PickExportPathAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanSave)
        {
            return null;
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
            return null;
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

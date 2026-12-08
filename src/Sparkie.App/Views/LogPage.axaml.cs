using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class LogPage : UserControl
{
    public LogPage()
    {
        InitializeComponent();
    }

    private int _copyVersion;

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogPageViewModel log || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(log.AllText());
            var version = ++_copyVersion;
            CopyButton.Content = "Copied";
            await Task.Delay(1500);
            if (_copyVersion == version)
            {
                CopyButton.Content = "Copy";
            }
        }
        catch (Exception)
        {
            // Clipboard can be temporarily locked by another Windows process (CLIPBRD_E_CANT_OPEN).
            var version = ++_copyVersion;
            CopyButton.Content = "Copy failed";
            await Task.Delay(1500);
            if (_copyVersion == version)
            {
                CopyButton.Content = "Copy";
            }
        }
    }
}

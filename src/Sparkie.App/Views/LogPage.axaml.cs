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

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LogPageViewModel log && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(log.AllText());
        }
    }
}

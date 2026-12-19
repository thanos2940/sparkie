using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class AmbientPage : UserControl
{
    public AmbientPage()
    {
        InitializeComponent();
    }

    private void OnHexColorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AmbientPageViewModel vm)
        {
            vm.CommitOrRevertHexColor();
        }
    }

    private void OnHexColorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is AmbientPageViewModel vm)
        {
            vm.CommitOrRevertHexColor();
        }
    }
}

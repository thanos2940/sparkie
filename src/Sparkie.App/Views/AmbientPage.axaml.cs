using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Sparkie.App.Controls;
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

    private void OnGradientStopSelected(object? sender, int index)
    {
        if (DataContext is AmbientPageViewModel vm)
        {
            vm.SelectGradientStop(index);
        }
    }

    private void OnGradientStopInserted(object? sender, double position)
    {
        if (DataContext is AmbientPageViewModel vm)
        {
            vm.InsertGradientStopAt(position);
        }
    }

    private void OnGradientStopMoved(object? sender, GradientStopMovedEventArgs e)
    {
        if (DataContext is AmbientPageViewModel vm)
        {
            e.ResultIndex = vm.MoveGradientStop(e.Index, e.Position);
        }
    }

    private void OnGradientStopRemoveRequested(object? sender, EventArgs e)
    {
        if (DataContext is AmbientPageViewModel vm && vm.RemoveSelectedGradientStopCommand.CanExecute(null))
        {
            vm.RemoveSelectedGradientStopCommand.Execute(null);
        }
    }
}

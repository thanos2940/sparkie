using Avalonia;
using Avalonia.Controls;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (DataContext is MainViewModel main && (change.Property == IsVisibleProperty || change.Property == WindowStateProperty))
        {
            main.IsWindowVisible = IsVisible && WindowState != WindowState.Minimized;
        }
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Sparkie.App.ViewModels;

/// <summary>The quick controls that open from the tray icon: sync on/off, Part/All, brightness, each light's switch and a
/// downloaded update. Opening the main window and quitting are handed back to the app, which owns the window and the
/// full clean-up.</summary>
public sealed partial class TrayFlyoutViewModel(MainViewModel main, Action openWindow, Action quit) : ObservableObject
{
    public MainViewModel Main { get; } = main;

    /// <summary>Raised before the flyout hands off to the app, so the window can hide itself first.</summary>
    public event Action? CloseRequested;

    [RelayCommand]
    private void OpenSparkie()
    {
        CloseRequested?.Invoke();
        openWindow();
    }

    /// <summary>Installs the downloaded update: Sparkie closes and opens again as the new version.</summary>
    [RelayCommand]
    private void RestartAndUpdate()
    {
        CloseRequested?.Invoke();
        Main.InstallUpdateCommand.Execute(null);
    }

    [RelayCommand]
    private void Quit()
    {
        CloseRequested?.Invoke();
        quit();
    }
}

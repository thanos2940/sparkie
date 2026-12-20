using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Sparkie.App.ViewModels;

/// <summary>Live sync: the power button, the everyday sync settings, the live preview and a card per light.</summary>
public sealed partial class SyncPageViewModel(MainViewModel main) : ObservableObject
{
    public MainViewModel Main { get; } = main;

    /// <summary>Whether the technical Details (capture facts, rates, per-light lines) are shown. Page-local, not saved.</summary>
    [ObservableProperty]
    public partial bool ShowDetails { get; set; }

    [RelayCommand]
    private void ToggleDetails() => ShowDetails = !ShowDetails;
}

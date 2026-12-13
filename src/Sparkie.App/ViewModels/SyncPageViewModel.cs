using CommunityToolkit.Mvvm.ComponentModel;

namespace Sparkie.App.ViewModels;

/// <summary>Live sync: the power button, the everyday sync settings, the live preview and a card per light.</summary>
public sealed class SyncPageViewModel(MainViewModel main) : ObservableObject
{
    private bool _showDetails;

    public MainViewModel Main { get; } = main;

    /// <summary>Whether the technical Details (capture facts, rates, per-light lines) are shown. Page-local, not saved.</summary>
    public bool ShowDetails
    {
        get => _showDetails;
        set => SetProperty(ref _showDetails, value);
    }
}

namespace Sparkie.App.ViewModels;

/// <summary>The dashboard: live preview, sync button and the state of every light.</summary>
public sealed class SyncPageViewModel(MainViewModel main)
{
    public MainViewModel Main { get; } = main;
}

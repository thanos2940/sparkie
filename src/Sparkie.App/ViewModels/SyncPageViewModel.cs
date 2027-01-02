using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Lighting;

namespace Sparkie.App.ViewModels;

/// <summary>Live sync: the power button, the everyday sync settings, the live preview and a card per light.</summary>
public sealed partial class SyncPageViewModel(MainViewModel main) : ObservableObject
{
    public MainViewModel Main { get; } = main;

    /// <summary>Raised when choosing a capture target while already on Sync to scroll to and focus the inline Capture source bar.</summary>
    public event Action? FocusCaptureSourceRequested;

    /// <summary>Requests the Sync view to scroll to the top and focus the active source control in the inline Capture source bar.</summary>
    public void RequestFocusCaptureSource() => FocusCaptureSourceRequested?.Invoke();

    /// <summary>Whether the technical Details (capture facts, rates, per-light lines) are shown. Page-local, not saved.</summary>
    [ObservableProperty]
    public partial bool ShowDetails { get; set; }

    public bool ShowSyncAllButton => Main.IsMixedActive;

    [RelayCommand]
    private void ToggleDetails()
    {
        if (Main.CurrentPage != AppPage.Sync)
        {
            return;
        }

        ShowDetails = !ShowDetails;
    }

    [RelayCommand]
    private async Task RequestSyncAllAsync()
    {
        var previousMode = Main.Host.Config.Lighting.Mode;
        var snapshot = Main.HasAnyLightingOverrides
            ? Main.CaptureOverridesSnapshot(
                previousSharedMode: previousMode != LightingMode.ScreenSync ? previousMode : null,
                actionSummary: "All lights switched to Live sync.")
            : null;
        await Main.SetLightingModeAsync(LightingMode.ScreenSync, startIfStopped: true, clearOverrides: true);
        if (snapshot is not null && !Main.HasAnyLightingOverrides)
        {
            Main.SetOverrideUndoSnapshot(snapshot);
        }
    }

    public void NotifyState()
    {
        OnPropertyChanged(nameof(ShowSyncAllButton));
    }
}

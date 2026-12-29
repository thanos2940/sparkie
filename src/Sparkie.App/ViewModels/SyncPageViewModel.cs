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

    [ObservableProperty]
    public partial bool IsSyncAllConfirmationOpen { get; private set; }

    public string SyncAllConfirmationText => Main.FormatOverrideClearMessage("Switching all lights to live sync");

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
    private Task RequestSyncAllAsync()
    {
        if (Main.HasAnyLightingOverrides)
        {
            OnPropertyChanged(nameof(SyncAllConfirmationText));
            IsSyncAllConfirmationOpen = true;
            return Task.CompletedTask;
        }

        IsSyncAllConfirmationOpen = false;
        return Main.SetLightingModeAsync(LightingMode.ScreenSync, startIfStopped: true, clearOverrides: true);
    }

    [RelayCommand]
    private Task ConfirmSyncAllAsync()
    {
        IsSyncAllConfirmationOpen = false;
        return Main.SetLightingModeAsync(LightingMode.ScreenSync, startIfStopped: true, clearOverrides: true);
    }

    [RelayCommand]
    private void CancelSyncAll() => IsSyncAllConfirmationOpen = false;

    public void NotifyState()
    {
        if (IsSyncAllConfirmationOpen && (!Main.IsMixedActive || !Main.HasAnyLightingOverrides))
        {
            IsSyncAllConfirmationOpen = false;
        }

        OnPropertyChanged(nameof(ShowSyncAllButton));
        OnPropertyChanged(nameof(SyncAllConfirmationText));
    }
}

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

    public bool IsOverrideUndoVisible => Main.IsOverrideUndoVisible;

    public string OverrideUndoText => Main.OverrideUndoText;

    internal void NotifyOverrideUndoChanged()
    {
        OnPropertyChanged(nameof(IsOverrideUndoVisible));
        OnPropertyChanged(nameof(OverrideUndoText));
    }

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
    private Task RequestSyncAllAsync() =>
        Main.ApplySharedLightingClearingOverridesAsync(
            LightingMode.ScreenSync,
            startIfStopped: true,
            actionSummary: "All lights switched to Live sync.");

    [RelayCommand]
    private Task UndoClearedOverridesAsync() => Main.UndoClearedOverridesAsync();

    [RelayCommand]
    private void DismissOverrideUndo() => Main.ClearOverrideUndoSnapshot();

    public void NotifyState()
    {
        OnPropertyChanged(nameof(ShowSyncAllButton));
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Lighting;

namespace Sparkie.App.ViewModels;

/// <summary>Live sync: the power button, the everyday sync settings, the live preview and a card per light.</summary>
public sealed partial class SyncPageViewModel(MainViewModel main) : ObservableObject
{
    public MainViewModel Main { get; } = main;

    /// <summary>Whether the technical Details (capture facts, rates, per-light lines) are shown. Page-local, not saved.</summary>
    [ObservableProperty]
    public partial bool ShowDetails { get; set; }

    public bool ShowSyncAllButton => Main.IsMixedActive;

    [ObservableProperty]
    public partial bool IsSyncAllConfirmationOpen { get; private set; }

    public string SyncAllConfirmationText => Main.FormatOverrideClearMessage("Switching all lights to live sync");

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
    private Task RequestSyncAllAsync()
    {
        if (Main.HasAnyLightingOverrides)
        {
            OnPropertyChanged(nameof(SyncAllConfirmationText));
            IsSyncAllConfirmationOpen = true;
            return Task.CompletedTask;
        }

        IsSyncAllConfirmationOpen = false;
        return Main.ApplySharedLightingClearingOverridesAsync(LightingMode.ScreenSync, startIfStopped: true);
    }

    [RelayCommand]
    private Task ConfirmSyncAllAsync()
    {
        IsSyncAllConfirmationOpen = false;
        return Main.ApplySharedLightingClearingOverridesAsync(LightingMode.ScreenSync, startIfStopped: true);
    }

    [RelayCommand]
    private void CancelSyncAll() => IsSyncAllConfirmationOpen = false;

    [RelayCommand]
    private Task<bool> UndoClearedOverridesAsync() => Main.UndoClearedOverridesAsync();

    [RelayCommand]
    private void DismissOverrideUndo() => Main.ClearOverrideUndoSnapshot();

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

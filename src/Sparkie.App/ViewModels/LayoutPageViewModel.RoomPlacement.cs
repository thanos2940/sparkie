using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Controls;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>
/// Unified 2D room placement on the Layout stage: drag, scale, and rotate all connected lights around the monitor,
/// and explicitly project placed segment positions onto screen-sampling <see cref="SegmentRegionMapping"/> zones.
/// </summary>
public sealed partial class LayoutPageViewModel
{
    private bool _isRoomPlacementMode;
    private RoomTransformEdit? _liveRoomTransform;
    private bool _confirmSyncZones;

    /// <summary>True when syncing zones from room position would overwrite existing custom screen areas and awaits confirmation.</summary>
    [ObservableProperty]
    public partial bool NeedsSyncZonesConfirm { get; private set; }

    /// <summary>When true, the stage switches to unified 2D Room Placement mode for all visible lights.</summary>
    public bool IsRoomPlacementMode
    {
        get => _isRoomPlacementMode;
        set
        {
            if (SetProperty(ref _isRoomPlacementMode, value))
            {
                if (value)
                {
                    if (IsWalkPlaying)
                    {
                        _ = StopWalkAsync();
                    }

                    if (SegmentCalibration is not null)
                    {
                        _ = CancelSegmentCalibrationAsync();
                    }
                }
                else
                {
                    _liveRoomTransform = null;
                    ClearSyncZonesConfirm();
                }

                OnPropertyChanged(nameof(AllowStageRegionSelection));
                OnPropertyChanged(nameof(StepCaption));
                NotifyRoomPlacement();
                RequestSelectionLight();
            }
        }
    }

    /// <summary>Exits Room Placement mode and clears any pending zone-sync confirmation banner.</summary>
    private void ExitRoomPlacementMode()
    {
        ClearSyncZonesConfirm();
        if (IsRoomPlacementMode)
        {
            IsRoomPlacementMode = false;
        }
    }

    [RelayCommand]
    private void ExitRoomPlacement() => ExitRoomPlacementMode();

    /// <summary>True when the stage allows drawing/resizing screen sampling regions (Step 3 outside Room Placement mode).</summary>
    public bool AllowStageRegionSelection => IsScreenAreasStep && !IsRoomPlacementMode;

    /// <summary>True when the selected light has a saved 2D room-space transform.</summary>
    public bool HasRoomTransform => SelectedDevice?.Model.HasRoomTransform == true;

    /// <summary>True when the selected light's placed room position can be projected onto screen sampling zones.</summary>
    public bool CanSyncZonesFromPosition => SelectedDevice is not null;

    /// <summary>Compact readout of the selected light's current room-space placement.</summary>
    public string RoomTransformSummary
    {
        get
        {
            if (SelectedDevice is not { } device)
            {
                return string.Empty;
            }

            var transform = _liveRoomTransform is { } live && live.LayerId == device.Id
                ? live.Transform
                : RoomTransform.FromDevice(device.Model);

            if (transform is not { } t)
            {
                return "Auto-placed";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Position ({Math.Round(t.X * 100):0}%, {Math.Round(t.Y * 100):0}%) · Scale {Math.Round(t.Scale * 100):0}% · {Math.Round(t.RotationDeg):0}°");
        }
    }

    /// <summary>Updates the live readout during an active drag, scale, or rotation without recording undo history.</summary>
    [RelayCommand]
    private void PreviewRoomTransform(RoomTransformEdit? edit)
    {
        _liveRoomTransform = edit;
        OnPropertyChanged(nameof(RoomTransformSummary));
    }

    /// <summary>Commits a move, scale, or rotation made on <see cref="ScreenPreview"/> in Room Placement mode.</summary>
    [RelayCommand]
    private void CommitRoomTransform(RoomTransformEdit? edit)
    {
        _liveRoomTransform = null;
        if (edit is null || Devices.FirstOrDefault(d => d.Id == edit.LayerId) is not { } device)
        {
            OnPropertyChanged(nameof(RoomTransformSummary));
            return;
        }

        // Ensure undo history has the pre-edit baseline before mutating the model.
        HistoryOf(device);
        edit.Transform.ApplyTo(device.Model);
        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    /// <summary>
    /// Explicitly projects the selected light's placed room-space segment centers onto normalized [0..1]
    /// <see cref="SegmentRegionMapping"/> entries without silently overwriting manual edits during drags.
    /// </summary>
    [RelayCommand]
    private void SyncZonesFromPosition()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (HasCustomRegions && !_confirmSyncZones)
        {
            NeedsSyncZonesConfirm = true;
            return;
        }

        var index = Devices.IndexOf(device);
        var projected = RoomPlacement.ProjectSegmentRegions(
            device.Model,
            _main.Preview.AspectRatio,
            Math.Max(0, index));

        ClearSyncZonesConfirm();
        if (projected.Count == 0)
        {
            return;
        }

        HistoryOf(device);
        device.Model.SegmentRegions = projected;
        _lastEdgePreset = null;
        OnPropertyChanged(nameof(HasCustomRegions));
        UpdateSummary();
        SyncRegionSlidersFromSelection();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void ConfirmSyncZones()
    {
        _confirmSyncZones = true;
        try
        {
            SyncZonesFromPosition();
        }
        finally
        {
            _confirmSyncZones = false;
        }
    }

    [RelayCommand]
    private void CancelSyncZones() => ClearSyncZonesConfirm();

    private void ClearSyncZonesConfirm()
    {
        _confirmSyncZones = false;
        NeedsSyncZonesConfirm = false;
    }

    /// <summary>Clears the selected light's room-space transform so it returns to legacy auto-slotting.</summary>
    [RelayCommand]
    private void ResetRoomTransform()
    {
        if (SelectedDevice is not { } device || !device.Model.HasRoomTransform)
        {
            return;
        }

        HistoryOf(device);
        RoomTransform.Clear(device.Model);
        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    private void NotifyRoomPlacement()
    {
        OnPropertyChanged(nameof(HasRoomTransform));
        OnPropertyChanged(nameof(CanSyncZonesFromPosition));
        OnPropertyChanged(nameof(RoomTransformSummary));
    }
}

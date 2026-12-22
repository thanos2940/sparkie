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
                    ClearRoomPlacementFeedback();
                }

                OnPropertyChanged(nameof(AllowStageRegionSelection));
                OnPropertyChanged(nameof(StepCaption));
                OnPropertyChanged(nameof(ScreenDrawHint));
                NotifyRoomPlacement();
                RequestSelectionLight();
            }
        }
    }

    /// <summary>Live 2D room-space transform streamed from <see cref="ScreenPreview"/> during an active pointer drag.</summary>
    public RoomTransformEdit? LiveRoomTransform
    {
        get => _liveRoomTransform;
        set
        {
            if (SetProperty(ref _liveRoomTransform, value))
            {
                OnPropertyChanged(nameof(RoomTransformSummary));
            }
        }
    }

    /// <summary>True when the stage allows drawing/resizing screen sampling regions (Step 3 outside Room Placement mode).</summary>
    public bool AllowStageRegionSelection => IsScreenAreasStep && !IsRoomPlacementMode;

    /// <summary>True when the selected light has a saved 2D room-space transform.</summary>
    public bool HasRoomTransform => SelectedDevice?.Model.HasRoomTransform == true;

    /// <summary>True when the selected light's placed room position can be projected onto screen sampling zones.</summary>
    public bool CanSyncZonesFromPosition => SelectedDevice is not null && !NeedsSyncZonesConfirm;

    /// <summary>True while waiting for the user to confirm replacing custom screen areas with projected room zones.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncZonesFromPosition), nameof(SyncZonesConfirmText))]
    public partial bool NeedsSyncZonesConfirm { get; private set; }

    /// <summary>Inline prompt shown when syncing zones from room position would replace existing custom regions.</summary>
    public string SyncZonesConfirmText
    {
        get
        {
            var count = SelectedDevice?.Model.SegmentRegions.Count ?? 0;
            return count == 1
                ? "Replace 1 custom screen area with projected zones?"
                : $"Replace {count} custom screen areas with projected zones?";
        }
    }

    /// <summary>Concise status message shown in the stage toolbar after projecting zones from room position.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncZonesStatus))]
    public partial string SyncZonesStatus { get; private set; }

    /// <summary>True when a post-sync zone projection status message is displayed in the stage toolbar.</summary>
    public bool HasSyncZonesStatus => SyncZonesStatus.Length > 0;

    /// <summary>Compact readout of the selected light's current room-space placement.</summary>
    public string RoomTransformSummary
    {
        get
        {
            if (SelectedDevice is not { } device)
            {
                return string.Empty;
            }

            RoomTransform? active = _liveRoomTransform is { } live && live.LayerId == device.Id
                ? live.Transform.Clamped()
                : RoomTransform.FromDevice(device.Model);

            if (active is not { } t)
            {
                return "Auto-placed";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Position ({Math.Round(t.X * 100):0}%, {Math.Round(t.Y * 100):0}%) · Scale {Math.Round(t.Scale * 100):0}% · {Math.Round(t.RotationDeg):0}°");
        }
    }

    /// <summary>Exits unified 2D Room Placement mode so step-specific stage interactions resume immediately.</summary>
    [RelayCommand]
    private void ExitRoomPlacement() => IsRoomPlacementMode = false;

    /// <summary>Commits a move, scale, or rotation made on <see cref="ScreenPreview"/> in Room Placement mode.</summary>
    [RelayCommand]
    private void CommitRoomTransform(RoomTransformEdit? edit)
    {
        if (edit is null || Devices.FirstOrDefault(d => d.Id == edit.LayerId) is not { } device)
        {
            return;
        }

        LiveRoomTransform = null;
        SyncZonesStatus = string.Empty;

        // Ensure undo history has the pre-edit baseline before mutating the model.
        HistoryOf(device);
        edit.Transform.ApplyTo(device.Model);
        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    /// <summary>
    /// Explicitly projects the selected light's placed room-space segment centers onto normalized [0..1]
    /// <see cref="SegmentRegionMapping"/> entries, prompting inline first when custom regions already exist.
    /// </summary>
    [RelayCommand]
    private void SyncZonesFromPosition()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (HasCustomRegions)
        {
            SyncZonesStatus = string.Empty;
            NeedsSyncZonesConfirm = true;
            return;
        }

        ApplySyncZonesFromPosition(device);
    }

    /// <summary>Confirms replacing existing custom screen areas with projected room-space zones.</summary>
    [RelayCommand]
    private void ConfirmSyncZones()
    {
        NeedsSyncZonesConfirm = false;
        if (SelectedDevice is { } device)
        {
            ApplySyncZonesFromPosition(device);
        }
    }

    /// <summary>Dismisses the inline zone replacement confirmation without changing custom screen areas.</summary>
    [RelayCommand]
    private void CancelSyncZones() => NeedsSyncZonesConfirm = false;

    private void ApplySyncZonesFromPosition(DeviceViewModel device)
    {
        var index = Devices.IndexOf(device);
        var projected = RoomPlacement.ProjectSegmentRegions(
            device.Model,
            StageAspectRatio,
            Math.Max(0, index));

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
        SyncZonesStatus = projected.Count == 1
            ? "Updated 1 segment zone from room position."
            : $"Updated {projected.Count} segment zones from room position.";
    }

    /// <summary>Clears the selected light's room-space transform so it returns to legacy auto-slotting.</summary>
    [RelayCommand]
    private void ResetRoomTransform()
    {
        if (SelectedDevice is not { } device || !device.Model.HasRoomTransform)
        {
            return;
        }

        SyncZonesStatus = string.Empty;
        HistoryOf(device);
        RoomTransform.Clear(device.Model);
        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    private void ClearRoomPlacementFeedback()
    {
        LiveRoomTransform = null;
        NeedsSyncZonesConfirm = false;
        SyncZonesStatus = string.Empty;
    }

    private void NotifyRoomPlacement()
    {
        OnPropertyChanged(nameof(HasRoomTransform));
        OnPropertyChanged(nameof(CanSyncZonesFromPosition));
        OnPropertyChanged(nameof(RoomTransformSummary));
        OnPropertyChanged(nameof(SyncZonesConfirmText));
    }
}

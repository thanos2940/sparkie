using System.Globalization;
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

                OnPropertyChanged(nameof(AllowStageRegionSelection));
                OnPropertyChanged(nameof(StepCaption));
                NotifyRoomPlacement();
                RequestSelectionLight();
            }
        }
    }

    /// <summary>True when the stage allows drawing/resizing screen sampling regions (Step 3 outside Room Placement mode).</summary>
    public bool AllowStageRegionSelection => IsScreenAreasStep && !IsRoomPlacementMode;

    /// <summary>True when the selected light has a saved 2D room-space transform.</summary>
    public bool HasRoomTransform => SelectedDevice?.Model.HasRoomTransform == true;

    /// <summary>True when the selected light's placed room position can be projected onto screen sampling zones.</summary>
    public bool CanSyncZonesFromPosition => SelectedDevice is not null;

    private const double RoomScaleStep = 0.05;
    private const double RoomRotationStepDeg = 5.0;
    private const double RoomRotationCoarseStepDeg = 15.0;

    /// <summary>Selected light's scale percentage (20–200) for numeric controls in Room Placement mode.</summary>
    public decimal? RoomScalePercent
    {
        get => SelectedDevice is { } device
            ? (decimal)Math.Round(ResolveRoomTransform(device).Scale * 100.0)
            : null;
        set
        {
            if (value is not { } raw || SelectedDevice is not { } device)
            {
                return;
            }

            var clampedPercent = Math.Clamp((double)raw, RoomTransform.MinScale * 100.0, RoomTransform.MaxScale * 100.0);
            var current = ResolveRoomTransform(device);
            var currentPercent = Math.Round(current.Scale * 100.0);
            if (Math.Abs(clampedPercent - currentPercent) < 1e-4)
            {
                return;
            }

            ApplyRoomTransform(device, new RoomTransform(current.X, current.Y, clampedPercent / 100.0, current.RotationDeg));
        }
    }

    /// <summary>Selected light's rotation in degrees (-180 to 180) for numeric controls in Room Placement mode.</summary>
    public decimal? RoomRotationDegrees
    {
        get => SelectedDevice is { } device
            ? (decimal)RoomTransform.NormalizeAngle(Math.Round(ResolveRoomTransform(device).RotationDeg))
            : null;
        set
        {
            if (value is not { } raw || SelectedDevice is not { } device)
            {
                return;
            }

            var clamped = Math.Clamp((double)raw, -180.0, 180.0);
            var normalized = RoomTransform.NormalizeAngle(clamped);
            var current = ResolveRoomTransform(device);
            var currentRounded = RoomTransform.NormalizeAngle(Math.Round(current.RotationDeg));
            if (Math.Abs(normalized - currentRounded) < 1e-4)
            {
                return;
            }

            ApplyRoomTransform(device, new RoomTransform(current.X, current.Y, current.Scale, normalized));
        }
    }

    /// <summary>Compact readout of the selected light's current room-space placement.</summary>
    public string RoomTransformSummary
    {
        get
        {
            if (SelectedDevice is not { } device)
            {
                return string.Empty;
            }

            if (RoomTransform.FromDevice(device.Model) is not { } t)
            {
                return "Auto-placed";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Position ({Math.Round(t.X * 100):0}%, {Math.Round(t.Y * 100):0}%) · Scale {Math.Round(t.Scale * 100):0}% · {Math.Round(t.RotationDeg):0}°");
        }
    }

    /// <summary>Commits a move, scale, or rotation made on <see cref="ScreenPreview"/> in Room Placement mode.</summary>
    [RelayCommand]
    private void CommitRoomTransform(RoomTransformEdit? edit)
    {
        if (edit is null || Devices.FirstOrDefault(d => d.Id == edit.LayerId) is not { } device)
        {
            return;
        }

        ApplyRoomTransform(device, edit.Transform);
    }

    /// <summary>Increases the selected light's room placement scale by 5%.</summary>
    [RelayCommand]
    private void IncreaseRoomScale() => StepRoomScale(RoomScaleStep);

    /// <summary>Decreases the selected light's room placement scale by 5%.</summary>
    [RelayCommand]
    private void DecreaseRoomScale() => StepRoomScale(-RoomScaleStep);

    /// <summary>Rotates the selected light clockwise by 5° in Room Placement mode.</summary>
    [RelayCommand]
    private void RotateRoomClockwise() => StepRoomRotation(RoomRotationStepDeg);

    /// <summary>Rotates the selected light counter-clockwise by 5° in Room Placement mode.</summary>
    [RelayCommand]
    private void RotateRoomCounterClockwise() => StepRoomRotation(-RoomRotationStepDeg);

    /// <summary>Rotates the selected light clockwise by 15° in Room Placement mode.</summary>
    [RelayCommand]
    private void RotateRoomClockwiseCoarse() => StepRoomRotation(RoomRotationCoarseStepDeg);

    /// <summary>Rotates the selected light counter-clockwise by 15° in Room Placement mode.</summary>
    [RelayCommand]
    private void RotateRoomCounterClockwiseCoarse() => StepRoomRotation(-RoomRotationCoarseStepDeg);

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

        var index = Devices.IndexOf(device);
        var projected = RoomPlacement.ProjectSegmentRegions(
            device.Model,
            _main.Preview.AspectRatio,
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

    private RoomTransform ResolveRoomTransform(DeviceViewModel device)
    {
        if (RoomTransform.FromDevice(device.Model) is { } saved)
        {
            return saved;
        }

        var layout = DeviceGeometryBuilder.Build(device.Model);
        var zones = LayoutBuilder.ResolveVisualZones(device.Model);
        var index = Math.Max(0, Devices.IndexOf(device));
        return RoomPlacement.DefaultTransform(layout, zones, index, _main.Preview.AspectRatio);
    }

    private void StepRoomScale(double deltaScale)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var current = ResolveRoomTransform(device);
        var next = new RoomTransform(current.X, current.Y, current.Scale + deltaScale, current.RotationDeg).Clamped();
        if (Math.Abs(next.Scale - current.Scale) < 1e-5)
        {
            return;
        }

        ApplyRoomTransform(device, next);
    }

    private void StepRoomRotation(double deltaDeg)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var current = ResolveRoomTransform(device);
        var next = new RoomTransform(current.X, current.Y, current.Scale, current.RotationDeg + deltaDeg).Clamped();
        if (Math.Abs(next.RotationDeg - current.RotationDeg) < 1e-4)
        {
            return;
        }

        ApplyRoomTransform(device, next);
    }

    private void ApplyRoomTransform(DeviceViewModel device, RoomTransform transform)
    {
        // Ensure undo history has the pre-edit baseline before mutating the model.
        HistoryOf(device);
        transform.ApplyTo(device.Model);
        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    private void NotifyRoomPlacement()
    {
        OnPropertyChanged(nameof(HasRoomTransform));
        OnPropertyChanged(nameof(CanSyncZonesFromPosition));
        OnPropertyChanged(nameof(RoomTransformSummary));
        OnPropertyChanged(nameof(RoomScalePercent));
        OnPropertyChanged(nameof(RoomRotationDegrees));
    }
}

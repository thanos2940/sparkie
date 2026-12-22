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
    private bool _isLiveLinkZones;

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

    /// <summary>
    /// When true, committing a room-space move, scale, rotation, or flip also projects that light's
    /// <see cref="SegmentRegionMapping"/> screen-sampling zones automatically. Opt-in so manual zones are never overwritten silently.
    /// </summary>
    public bool IsLiveLinkZones
    {
        get => _isLiveLinkZones;
        set => SetProperty(ref _isLiveLinkZones, value);
    }

    /// <summary>True when the stage allows drawing/resizing screen sampling regions (Step 3 outside Room Placement mode).</summary>
    public bool AllowStageRegionSelection => IsScreenAreasStep && !IsRoomPlacementMode;

    /// <summary>True when the selected light has a saved 2D room-space transform.</summary>
    public bool HasRoomTransform => SelectedDevice?.Model.HasRoomTransform == true;

    /// <summary>True when the selected light is horizontally mirrored in room space.</summary>
    public bool IsRoomFlippedX => SelectedDevice?.Model.CanvasFlipX == true;

    /// <summary>True when the selected light is vertically mirrored in room space.</summary>
    public bool IsRoomFlippedY => SelectedDevice?.Model.CanvasFlipY == true;

    /// <summary>True when the selected light can be flipped horizontally or vertically on the room stage.</summary>
    public bool CanFlipRoomTransform => SelectedDevice is not null;

    /// <summary>True when the selected light's placed room position can be projected onto screen sampling zones.</summary>
    public bool CanSyncZonesFromPosition => SelectedDevice is not null;

    /// <summary>True when at least one light has a saved room transform that can be bulk-projected to screen zones.</summary>
    public bool CanSyncAllLights => Devices.Any(d => d.Model.HasRoomTransform);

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
                return "Auto-placed · Spatial live";
            }

            var flipSuffix = (t.FlipX, t.FlipY) switch
            {
                (true, true) => " · Flip H+V",
                (true, false) => " · Flip H",
                (false, true) => " · Flip V",
                _ => string.Empty,
            };

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Position ({Math.Round(t.X * 100):0}%, {Math.Round(t.Y * 100):0}%) · Scale {Math.Round(t.Scale * 100):0}% · {Math.Round(t.RotationDeg):0}°{flipSuffix} · Spatial live");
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

        // Ensure undo history has the pre-edit baseline before mutating the model.
        HistoryOf(device);
        edit.Transform.ApplyTo(device.Model);
        if (IsLiveLinkZones)
        {
            ApplyProjectedRegions(device);
        }

        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    /// <summary>Mirrors the selected light horizontally in room space (and projects zones when Live-link is enabled).</summary>
    [RelayCommand]
    private void FlipRoomHorizontal() => ToggleRoomFlip(horizontal: true);

    /// <summary>Mirrors the selected light vertically in room space (and projects zones when Live-link is enabled).</summary>
    [RelayCommand]
    private void FlipRoomVertical() => ToggleRoomFlip(horizontal: false);

    private void ToggleRoomFlip(bool horizontal)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var current = ResolveEffectiveRoomTransform(device);
        var next = horizontal
            ? current with { FlipX = !current.FlipX }
            : current with { FlipY = !current.FlipY };

        HistoryOf(device);
        next.ApplyTo(device.Model);
        if (IsLiveLinkZones)
        {
            ApplyProjectedRegions(device);
        }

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

        HistoryOf(device);
        if (!ApplyProjectedRegions(device))
        {
            return;
        }

        _lastEdgePreset = null;
        OnPropertyChanged(nameof(HasCustomRegions));
        UpdateSummary();
        SyncRegionSlidersFromSelection();
        _main.NotifyDeviceChanged(device);
    }

    /// <summary>
    /// Projects room-space segment positions onto <see cref="SegmentRegionMapping"/> zones for every room-placed light
    /// in a single grouped undo step.
    /// </summary>
    [RelayCommand]
    private void SyncAllLights()
    {
        var targets = Devices.Where(d => d.Model.HasRoomTransform).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        AsGroupedStep(() =>
        {
            foreach (var device in targets)
            {
                HistoryOf(device);
                if (!ApplyProjectedRegions(device))
                {
                    continue;
                }

                if (device == SelectedDevice)
                {
                    _lastEdgePreset = null;
                }

                _main.NotifyDeviceChanged(device);
            }
        });

        OnPropertyChanged(nameof(HasCustomRegions));
        UpdateSummary();
        SyncRegionSlidersFromSelection();
        NotifyRoomPlacement();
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

    private RoomTransform ResolveEffectiveRoomTransform(DeviceViewModel device)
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

    private bool ApplyProjectedRegions(DeviceViewModel device)
    {
        var index = Devices.IndexOf(device);
        var projected = RoomPlacement.ProjectSegmentRegions(
            device.Model,
            _main.Preview.AspectRatio,
            Math.Max(0, index));

        if (projected.Count == 0)
        {
            return false;
        }

        device.Model.SegmentRegions = projected;
        return true;
    }

    private void NotifyRoomPlacement()
    {
        OnPropertyChanged(nameof(HasRoomTransform));
        OnPropertyChanged(nameof(IsRoomFlippedX));
        OnPropertyChanged(nameof(IsRoomFlippedY));
        OnPropertyChanged(nameof(CanFlipRoomTransform));
        OnPropertyChanged(nameof(CanSyncZonesFromPosition));
        OnPropertyChanged(nameof(CanSyncAllLights));
        OnPropertyChanged(nameof(RoomTransformSummary));
    }
}

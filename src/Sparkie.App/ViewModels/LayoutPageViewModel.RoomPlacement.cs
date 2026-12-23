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
    private bool _isLiveLinkZones;
    private bool _pendingSyncZonesBulk;
    private RoomTransformEdit? _liveRoomTransform;

    /// <summary>When true, the stage switches to unified 2D Room Placement mode for all visible lights.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllowStageRegionSelection))]
    [NotifyPropertyChangedFor(nameof(StagePreviewMaxHeight))]
    [NotifyPropertyChangedFor(nameof(StepCaption))]
    [NotifyPropertyChangedFor(nameof(ScreenDrawHint))]
    public partial bool IsRoomPlacementMode { get; set; }

    partial void OnIsRoomPlacementModeChanged(bool value)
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

        NotifyRoomPlacement();
        RequestSelectionLight();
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

    private bool HasRoomPlacementBanner => NeedsSyncZonesConfirm || HasSyncZonesStatus;

    /// <summary>Maximum height of the stage <see cref="ScreenPreview"/>: expands in Room Placement mode so the 16:9 monitor keeps its 300px height alongside the wider room margin, and contracts while an inline banner is open so bottom light tags stay unclipped.</summary>
    public double StagePreviewMaxHeight => !IsRoomPlacementMode
        ? 380
        : HasRoomPlacementBanner ? 380 : 460;

    /// <summary>True when the selected light has a saved 2D room-space transform.</summary>
    public bool HasRoomTransform => SelectedDevice?.Model.HasRoomTransform == true;

    /// <summary>True when the selected light is horizontally mirrored in room space.</summary>
    public bool IsRoomFlippedX => SelectedDevice?.Model.CanvasFlipX == true;

    /// <summary>True when the selected light is vertically mirrored in room space.</summary>
    public bool IsRoomFlippedY => SelectedDevice?.Model.CanvasFlipY == true;

    /// <summary>True when the selected light can be flipped horizontally or vertically on the room stage.</summary>
    public bool CanFlipRoomTransform => SelectedDevice is not null;

    /// <summary>True when the selected light's placed room position can be projected onto screen sampling zones.</summary>
    public bool CanSyncZonesFromPosition => SelectedDevice is not null && !NeedsSyncZonesConfirm;

    /// <summary>True while waiting for the user to confirm replacing custom screen areas with projected room zones.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncZonesFromPosition), nameof(CanSyncAllLights), nameof(SyncZonesConfirmText), nameof(StagePreviewMaxHeight))]
    public partial bool NeedsSyncZonesConfirm { get; private set; }

    partial void OnNeedsSyncZonesConfirmChanged(bool value)
    {
        if (!value)
        {
            _pendingSyncZonesBulk = false;
        }
    }

    /// <summary>Inline prompt shown when matching zones from room position would replace existing custom regions.</summary>
    public string SyncZonesConfirmText
    {
        get
        {
            if (_pendingSyncZonesBulk)
            {
                var affectedLights = 0;
                var totalAreas = 0;
                foreach (var device in Devices)
                {
                    if (!device.Model.HasRoomTransform || device.Model.SegmentRegions.Count == 0)
                    {
                        continue;
                    }

                    affectedLights++;
                    totalAreas += device.Model.SegmentRegions.Count;
                }

                var areaLabel = totalAreas == 1
                    ? "1 custom screen area"
                    : $"{totalAreas} custom screen areas";
                return affectedLights == 1
                    ? $"Replace {areaLabel} on 1 light with projected zones?"
                    : $"Replace {areaLabel} across {affectedLights} lights with projected zones?";
            }

            var count = SelectedDevice?.Model.SegmentRegions.Count ?? 0;
            return count == 1
                ? "Replace 1 custom screen area with projected zones?"
                : $"Replace {count} custom screen areas with projected zones?";
        }
    }

    /// <summary>Concise status message shown in the stage toolbar after projecting zones from room position.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncZonesStatus), nameof(StagePreviewMaxHeight))]
    public partial string SyncZonesStatus { get; private set; }

    /// <summary>True when a post-sync zone projection status message is displayed in the stage toolbar.</summary>
    public bool HasSyncZonesStatus => SyncZonesStatus.Length > 0;

    /// <summary>True when at least one light has a saved room transform that can be bulk-projected to screen zones.</summary>
    public bool CanSyncAllLights => Devices.Any(d => d.Model.HasRoomTransform) && !NeedsSyncZonesConfirm;

    private const double RoomScaleStep = 0.05;
    private const double RoomRotationStepDeg = 5.0;
    private const double RoomRotationCoarseStepDeg = 15.0;

    /// <summary>Selected light's scale percentage (20–200) for numeric controls in Room Placement mode.</summary>
    public decimal? RoomScalePercent
    {
        get => SelectedDevice is { } device
            ? (decimal)Math.Round(ResolveEffectiveRoomTransform(device).Scale * 100.0)
            : null;
        set
        {
            if (value is not { } raw || SelectedDevice is not { } device)
            {
                return;
            }

            var clampedPercent = Math.Clamp((double)raw, RoomTransform.MinScale * 100.0, RoomTransform.MaxScale * 100.0);
            var current = ResolveEffectiveRoomTransform(device);
            var currentPercent = Math.Round(current.Scale * 100.0);
            if (Math.Abs(clampedPercent - currentPercent) < 1e-4)
            {
                return;
            }

            ApplyRoomTransform(device, current with { Scale = clampedPercent / 100.0 });
        }
    }

    /// <summary>Selected light's rotation in degrees (-180 to 180) for numeric controls in Room Placement mode.</summary>
    public decimal? RoomRotationDegrees
    {
        get => SelectedDevice is { } device
            ? (decimal)RoomTransform.NormalizeAngle(Math.Round(ResolveEffectiveRoomTransform(device).RotationDeg))
            : null;
        set
        {
            if (value is not { } raw || SelectedDevice is not { } device)
            {
                return;
            }

            var clamped = Math.Clamp((double)raw, -180.0, 180.0);
            var normalized = RoomTransform.NormalizeAngle(clamped);
            var current = ResolveEffectiveRoomTransform(device);
            var currentRounded = RoomTransform.NormalizeAngle(Math.Round(current.RotationDeg));
            if (Math.Abs(normalized - currentRounded) < 1e-4)
            {
                return;
            }

            ApplyRoomTransform(device, current with { RotationDeg = normalized });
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

            RoomTransform? active = _liveRoomTransform is { } live && live.LayerId == device.Id
                ? live.Transform.Clamped()
                : RoomTransform.FromDevice(device.Model);

            if (active is not { } t)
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
        ApplyRoomTransform(device, edit.Transform);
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

        ApplyRoomTransform(device, next);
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
            _pendingSyncZonesBulk = false;
            NeedsSyncZonesConfirm = true;
            OnPropertyChanged(nameof(SyncZonesConfirmText));
            return;
        }

        ApplySyncZonesFromPosition(device);
    }

    /// <summary>Confirms replacing existing custom screen areas with projected room-space zones.</summary>
    [RelayCommand]
    private void ConfirmSyncZones()
    {
        var isBulk = _pendingSyncZonesBulk;
        _pendingSyncZonesBulk = false;
        NeedsSyncZonesConfirm = false;
        if (isBulk)
        {
            var targets = Devices.Where(d => d.Model.HasRoomTransform).ToList();
            if (targets.Count > 0)
            {
                ApplySyncAllLights(targets);
            }

            return;
        }

        if (SelectedDevice is { } device)
        {
            ApplySyncZonesFromPosition(device);
        }
    }

    /// <summary>Dismisses the inline zone replacement confirmation without changing custom screen areas.</summary>
    [RelayCommand]
    private void CancelSyncZones()
    {
        _pendingSyncZonesBulk = false;
        NeedsSyncZonesConfirm = false;
    }

    private void ApplySyncZonesFromPosition(DeviceViewModel device)
    {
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
        var count = device.Model.SegmentRegions.Count;
        SyncZonesStatus = count == 1
            ? "Updated 1 segment zone from room position."
            : $"Updated {count} segment zones from room position.";
    }

    /// <summary>
    /// Projects room-space segment positions onto <see cref="SegmentRegionMapping"/> zones for every room-placed light
    /// in a single grouped undo step, prompting inline first when any placed light has custom regions.
    /// </summary>
    [RelayCommand]
    private void SyncAllLights()
    {
        var targets = Devices.Where(d => d.Model.HasRoomTransform).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        if (targets.Any(d => d.Model.SegmentRegions.Count > 0))
        {
            SyncZonesStatus = string.Empty;
            _pendingSyncZonesBulk = true;
            NeedsSyncZonesConfirm = true;
            OnPropertyChanged(nameof(SyncZonesConfirmText));
            return;
        }

        ApplySyncAllLights(targets);
    }

    private void ApplySyncAllLights(List<DeviceViewModel> targets)
    {
        _pendingSyncZonesBulk = false;
        NeedsSyncZonesConfirm = false;
        var updated = 0;
        AsGroupedStep(() =>
        {
            foreach (var device in targets)
            {
                HistoryOf(device);
                if (!ApplyProjectedRegions(device))
                {
                    continue;
                }

                updated++;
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
        SyncZonesStatus = updated == 0 ? string.Empty
            : updated == 1 ? "Updated the zones of 1 light from its room position."
            : $"Updated the zones of {updated} lights from their room positions.";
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

    private RoomTransform ResolveEffectiveRoomTransform(DeviceViewModel device)
    {
        if (RoomTransform.FromDevice(device.Model) is { } saved)
        {
            return saved;
        }

        var layout = DeviceGeometryBuilder.Build(device.Model);
        var zones = LayoutBuilder.ResolveVisualZones(device.Model);
        var index = Math.Max(0, Devices.IndexOf(device));
        return RoomPlacement.DefaultTransform(layout, zones, index, StageAspectRatio);
    }

    private void StepRoomScale(double deltaScale)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var current = ResolveEffectiveRoomTransform(device);
        var next = (current with { Scale = current.Scale + deltaScale }).Clamped();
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

        var current = ResolveEffectiveRoomTransform(device);
        var next = (current with { RotationDeg = current.RotationDeg + deltaDeg }).Clamped();
        if (Math.Abs(next.RotationDeg - current.RotationDeg) < 1e-4)
        {
            return;
        }

        ApplyRoomTransform(device, next);
    }

    /// <summary>Saves a room transform as one undo step, projecting zones too when Live-link is enabled.</summary>
    private void ApplyRoomTransform(DeviceViewModel device, RoomTransform transform)
    {
        SyncZonesStatus = string.Empty;

        // Ensure undo history has the pre-edit baseline before mutating the model.
        HistoryOf(device);
        transform.ApplyTo(device.Model);
        if (IsLiveLinkZones)
        {
            ApplyProjectedRegions(device);
        }

        _main.NotifyDeviceChanged(device);
        NotifyRoomPlacement();
    }

    private bool ApplyProjectedRegions(DeviceViewModel device)
    {
        var index = Devices.IndexOf(device);
        var projected = RoomPlacement.ProjectSegmentRegions(
            device.Model,
            StageAspectRatio,
            Math.Max(0, index));

        if (projected.Count == 0)
        {
            return false;
        }

        device.Model.SegmentRegions = projected;
        return true;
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
        OnPropertyChanged(nameof(IsRoomFlippedX));
        OnPropertyChanged(nameof(IsRoomFlippedY));
        OnPropertyChanged(nameof(CanFlipRoomTransform));
        OnPropertyChanged(nameof(CanSyncZonesFromPosition));
        OnPropertyChanged(nameof(CanSyncAllLights));
        OnPropertyChanged(nameof(RoomTransformSummary));
        OnPropertyChanged(nameof(SyncZonesConfirmText));
        OnPropertyChanged(nameof(RoomScalePercent));
        OnPropertyChanged(nameof(RoomRotationDegrees));
    }
}

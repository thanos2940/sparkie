using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Controls;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

/// <summary>
/// The Layout page's hands-on tools: arranging a light's segments freely on a canvas, merging segments, lighting the
/// selected segments on the real light, and editing screen areas directly on the stage.
/// </summary>
public sealed partial class LayoutPageViewModel
{
    private const string Source = "Layout";

    private bool _isArrangeMode;
    private LayoutStep? _arrangeOriginStep;
    private DevicePhysicalLayout? _arrangeLayout;
    private bool _showSelectionOnLight = true;
    private bool _showAreaDetails;
    private string _partName = string.Empty;

    // Selection light: what is lit right now, and the pump that brings it in line with what should be lit.
    private readonly CancellationTokenSource _lightCts = new();
    private bool _lightDirty;
    private bool _lightCancelled;
    private Task? _lightPump;
    private DeviceViewModel? _litDevice;
    private bool _litViaEngine;
    private Rgb[]? _litFrame;
    private DeviceViewModel? _selectionLightOwner;

    // ---- Selection light ----------------------------------------------------------------------------------------

    /// <summary>
    /// While picking segments on step 3 or arranging them, the selected segments light up white on the real light and
    /// the rest of that light goes dark, so you can see which ones you are placing. Through the running sync when the
    /// light is syncing (the other lights keep following the screen), otherwise as a test.
    /// </summary>
    public bool ShowSelectionOnLight
    {
        get => _showSelectionOnLight;
        set
        {
            if (SetProperty(ref _showSelectionOnLight, value))
            {
                RequestSelectionLight();
            }
        }
    }

    /// <summary>The selected segments are lit on the real light right now.</summary>
    public bool IsSelectionLit => _litDevice is not null;

    /// <summary>Re-checks what the real light should show for the current selection, and updates it.</summary>
    public void RequestSelectionLight()
    {
        if (_lightCancelled)
        {
            return;
        }

        _lightDirty = true;
        if (_lightPump is null || _lightPump.IsCompleted)
        {
            _lightPump = PumpSelectionLightAsync();
        }
    }

    /// <summary>Gives the light back (to sync or off) once nothing calls for the selection to be shown, and waits for it.</summary>
    public async Task StopSelectionLightAsync()
    {
        RequestSelectionLight();
        while (_lightPump is { IsCompleted: false } pump)
        {
            await pump;
        }
    }

    /// <summary>Stops lighting the selection without waiting (the app is shutting down).</summary>
    internal void CancelSelectionLight()
    {
        _lightCancelled = true;
        if (!_disposed)
        {
            _lightCts.Cancel();
        }
    }

    private async Task PumpSelectionLightAsync()
    {
        while (_lightDirty && !_lightCancelled)
        {
            _lightDirty = false;
            try
            {
                await ApplySelectionLightAsync(DesiredSelectionLight());
            }
            catch (Exception ex)
            {
                _main.Host.Log.Warn(Source, "Couldn't show the selected segments on the light", ex);
            }
        }
    }

    /// <summary>The light and hardware frame that should show the selection now, or null when nothing should.</summary>
    private (DeviceViewModel Device, Rgb[] Frame)? DesiredSelectionLight()
    {
        if (_lightCancelled || !ShowSelectionOnLight || _main.CurrentPage != AppPage.Layout || !_main.IsWindowVisible ||
            _main.IsBusy || SelectedDevice is not { } device || IsWalkPlaying || IsSegmentCalibrationActive ||
            string.IsNullOrWhiteSpace(device.Address) || (_main.IsSyncing && !_main.CanOverrideWhileSyncing(device)))
        {
            return null;
        }

        if (IsRoomPlacementMode)
        {
            var allChannels = Math.Max(1, device.Model.EffectiveSegmentCount);
            var fullFrame = new Rgb[allChannels];
            Array.Fill(fullFrame, Rgb.White);
            return (device, fullFrame);
        }

        if (!(IsScreenAreasStep || IsArrangeMode) || SelectedSegments.Count == 0)
        {
            return null;
        }

        var channels = Math.Max(1, device.Model.EffectiveSegmentCount);
        var v2h = VisualToHardware.Length == channels ? VisualToHardware : [];
        var frame = new Rgb[channels];
        foreach (var v in SelectedSegments)
        {
            var h = v < v2h.Length ? v2h[v] : v;
            if ((uint)h < (uint)channels)
            {
                frame[h] = Rgb.White;
            }
        }

        return (device, frame);
    }

    private async Task ApplySelectionLightAsync((DeviceViewModel Device, Rgb[] Frame)? desired)
    {
        var viaEngine = desired is { } want && _main.CanOverrideWhileSyncing(want.Device);

        // Give back what is lit when it is no longer wanted, or is to be shown another way.
        if (_litDevice is { } lit && (desired is null || desired.Value.Device != lit || _litViaEngine != viaEngine))
        {
            var wasViaEngine = _litViaEngine;
            SetLit(null, false, null);
            if (wasViaEngine)
            {
                _main.ClearSyncStaticFrame(lit);
            }
            else
            {
                _selectionLightOwner = null;

                // The walk or the identify wizard may have taken the light over already: leave it to them.
                if (!_main.IsStaticFrameOwned(lit))
                {
                    await _main.StopTestIfDeviceAsync(lit);
                }
            }
        }

        if (desired is not { } next)
        {
            return;
        }

        if (_litDevice == next.Device && _litFrame is { } previous && previous.AsSpan().SequenceEqual(next.Frame))
        {
            return;
        }

        if (viaEngine)
        {
            _main.SetSyncStaticFrame(next.Device, next.Frame);
            SetLit(next.Device, true, next.Frame);
            return;
        }

        if (_lightCancelled || _disposed)
        {
            return;
        }

        var lightToken = _lightCts.Token;
        _selectionLightOwner = next.Device;
        await _main.RunStaticFrameAsync(next.Device, next.Frame, description: "Showing the selected segments in white.", ct: lightToken);
        if (_lightCancelled || _disposed)
        {
            return;
        }

        if (_main.TestingDevice == next.Device && _selectionLightOwner == next.Device)
        {
            SetLit(next.Device, false, next.Frame);
        }
        else if (_selectionLightOwner == next.Device)
        {
            // The light couldn't be reached (or something else took it): try again on the next change.
            _selectionLightOwner = null;
            SetLit(null, false, null);
        }
    }

    private void SetLit(DeviceViewModel? device, bool viaEngine, Rgb[]? frame)
    {
        var changed = _litDevice != device;
        _litDevice = device;
        _litViaEngine = viaEngine;
        _litFrame = frame;
        if (changed)
        {
            OnPropertyChanged(nameof(IsSelectionLit));
        }
    }

    // ---- Arranging segments freely ------------------------------------------------------------------------------

    /// <summary>
    /// The stage shows the light's segments as tiles to drag to where they really are (step 2). Selecting a tile
    /// lights that segment on the real light, so you can see where it is.
    /// </summary>
    public bool IsArrangeMode
    {
        get => _isArrangeMode;
        private set
        {
            if (SetProperty(ref _isArrangeMode, value))
            {
                if (value)
                {
                    IsRoomPlacementMode = false;
                }
                else
                {
                    _arrangeOriginStep = null;
                    StopPlacing();
                    StopDrawingPath(restoreSelection: false);
                }

                ZoomToFit();
                RefreshArrangeLayout();
                NotifyArrangeGrid();

                OnPropertyChanged(nameof(IsStageScreen));
                OnPropertyChanged(nameof(ShowRefreshSnapshotButton));
                OnPropertyChanged(nameof(ShowStepWorkspace));
                OnPropertyChanged(nameof(ArrangeHost));
                OnPropertyChanged(nameof(ArrangeOriginText));
                OnPropertyChanged(nameof(ArrangeFooterText));
                OnPropertyChanged(nameof(IsWalkPanelVisible));
                OnPropertyChanged(nameof(StepCaption));
                RequestSelectionLight();
                if (value)
                {
                    ClearIdleSnapshot();
                }
                else
                {
                    RequestIdleSnapshot();
                }
            }
        }
    }

    /// <summary>This page while arranging (the stage's arrange canvas is built from it), otherwise null.</summary>
    public LayoutPageViewModel? ArrangeHost => IsArrangeMode ? this : null;

    /// <summary>The stage shows the screen (everything except arrange mode).</summary>
    public bool IsStageScreen => !IsArrangeMode;

    /// <summary>The 3-step stepper and step cards are shown when a light is selected and not in Arrange mode.</summary>
    public bool ShowStepWorkspace => HasSelection && !IsArrangeMode;

    /// <summary>Which step Arrange mode was opened from (shown in the workspace header).</summary>
    public string ArrangeOriginText => (_arrangeOriginStep ?? CurrentStep) switch
    {
        LayoutStep.Shape => "Opened from Step 1 · Shape",
        LayoutStep.Orientation => "Opened from Step 2 · Orientation",
        _ => "Opened from Step 3 · Screen areas",
    };

    /// <summary>The layout rendered in the Arrange canvas: uses a non-mutating custom-canvas projection until the first edit.</summary>
    public DevicePhysicalLayout? ArrangeLayout => _arrangeLayout;

    /// <summary>Status or hint shown on the left side of the pinned Arrange footer.</summary>
    public string ArrangeFooterText
    {
        get
        {
            if (HasArrangeStatus && HasGroupStatus)
            {
                return $"{ArrangeStatus} {GroupStatus}";
            }

            if (HasArrangeStatus)
            {
                return ArrangeStatus;
            }

            if (HasGroupStatus)
            {
                return GroupStatus;
            }

            return "Drag tiles to move or swap · Ctrl+wheel to zoom";
        }
    }

    /// <summary>The walk and its fixes show on step 2 unless the segments are being arranged.</summary>
    public bool IsWalkPanelVisible => !IsArrangeMode;

    /// <summary>The light's segments were placed by hand rather than following its model's shape.</summary>
    public bool HasCustomArrangement => SelectedDevice?.Model.CustomLayout is not null;

    private void RefreshArrangeLayout()
    {
        DevicePhysicalLayout? next = null;
        if (IsArrangeMode && SelectedDevice is { } device && DeviceLayout is { } layout)
        {
            next = device.Model.CustomLayout is not null
                ? layout
                : CustomSegmentLayout.FromLayout(layout).ToLayout(Math.Max(1, device.Model.EffectiveSegmentCount));
        }

        if (!ReferenceEquals(_arrangeLayout, next))
        {
            _arrangeLayout = next;
            OnPropertyChanged(nameof(ArrangeLayout));
        }
    }

    /// <summary>Name given to the selected segments' part (e.g. "Back") by <see cref="NamePartCommand"/>.</summary>
    public string PartName
    {
        get => _partName;
        set => SetProperty(ref _partName, value ?? string.Empty);
    }

    [RelayCommand]
    private async Task StartArrangeAsync()
    {
        if (SelectedDevice is not { } device || DeviceLayout is not { } layout)
        {
            return;
        }

        // The walk and the identify wizard drive the light themselves; arranging lights the selection instead.
        await StopWalkAsync();
        if (SegmentCalibration is not null)
        {
            await CancelSegmentCalibrationAsync();
        }

        if (SelectedDevice != device)
        {
            return;
        }

        _arrangeOriginStep = CurrentStep;
        IsArrangeMode = true;
        OnPropertyChanged(nameof(ArrangeOriginText));
    }

    [RelayCommand]
    private void FinishArrange()
    {
        var origin = _arrangeOriginStep;
        IsArrangeMode = false;
        if (origin is { } step)
        {
            CurrentStep = step;
        }
    }

    /// <summary>Drops the hand-made arrangement: the light is drawn in its model's shape again.</summary>
    [RelayCommand]
    private void ResetArrangement()
    {
        if (SelectedDevice is not { } device || device.Model.CustomLayout is null)
        {
            return;
        }

        HistoryOf(device);
        device.Model.CustomLayout = null;
        if (device.Model.Calibration.VisualToHardware is { } explicitMap)
        {
            var presetLayout = DeviceGeometryBuilder.Build(device.Model);
            var presetCalibration = device.Model.Calibration.Clone();
            presetCalibration.VisualToHardware = null;
            if (explicitMap.SequenceEqual(presetCalibration.ResolveVisualToHardware(presetLayout)))
            {
                device.Model.Calibration.VisualToHardware = null;
            }
        }

        ArrangeStatus = "Back to the model's shape.";
        CommitCalibrationChange(device);
        OnPropertyChanged(nameof(HasCustomArrangement));
    }

    /// <summary>
    /// Moves tiles dragged (or nudged with the arrow keys) on the arrange canvas. One tile dropped on another swaps
    /// places with it; with <see cref="SnapToGrid"/> on, dragged tiles land on whole grid cells. Arrow keys move exactly
    /// one cell (Shift: a quarter of one), and a run of them is one undo step.
    /// </summary>
    [RelayCommand]
    private void MoveNodes(NodeMove? move)
    {
        if (move is null || move.Nodes.Count == 0 || EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        if (move.Nudge)
        {
            custom.Move(move.Nodes, move.Dx, move.Dy);
            AsOneStep(NudgeStep, () => CommitCalibrationChange(device));
            return;
        }

        var visible = Math.Max(1, device.Model.EffectiveSegmentCount);
        if (move.Nodes.Count == 1)
        {
            var node = move.Nodes[0];
            var swapped = custom.Drop(node, move.Dx, move.Dy, SnapToGrid, visible);
            ArrangeStatus = swapped >= 0 ? $"Segments {node + 1} and {swapped + 1} swapped places." : string.Empty;
        }
        else if (SnapToGrid)
        {
            custom.MoveSnapped(move.Nodes, move.Dx, move.Dy, move.Anchor);
            ArrangeStatus = string.Empty;
        }
        else
        {
            custom.Move(move.Nodes, move.Dx, move.Dy);
            ArrangeStatus = string.Empty;
        }

        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void LineUpRow() => LineUp(row: true);

    [RelayCommand]
    private void LineUpColumn() => LineUp(row: false);

    /// <summary>Names the selected segments' part, so they can be picked together with one button on step 3.</summary>
    [RelayCommand]
    private void NamePart()
    {
        if (SelectedDevice is not { } device || SelectedSegments.Count == 0 || EditableArrangement() is not { } custom)
        {
            return;
        }

        custom.SetPart(SelectedSegments, PartName);
        PartName = string.Empty;
        CommitCalibrationChange(device);
    }

    private void LineUp(bool row)
    {
        if (SelectedSegments.Count < 2 || EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        custom.LineUp(SelectedSegments, row);
        CommitCalibrationChange(device);
    }

    /// <summary>The selected light's hand-made arrangement with a node for every segment, created lazily on first edit.</summary>
    private CustomSegmentLayout? EditableArrangement()
    {
        if (SelectedDevice is not { } device)
        {
            return null;
        }

        if (device.Model.CustomLayout is not { } custom)
        {
            if (DeviceLayout is not { } layout)
            {
                return null;
            }

            // Capture the pre-edit baseline (CustomLayout == null) in history before mutating the model.
            HistoryOf(device);

            // Flip and Rotate work out which segments swap from where the shape draws them. Moving the drawing must not
            // rewire the light, so the order they give is written down before the drawing becomes the user's.
            if (!IsIdentity(VisualToHardware))
            {
                device.Model.Calibration.VisualToHardware = [.. VisualToHardware];
            }

            custom = CustomSegmentLayout.FromLayout(layout);
            device.Model.CustomLayout = custom;
            OnPropertyChanged(nameof(HasCustomArrangement));
        }

        custom.EnsureCount(Math.Max(1, device.Model.EffectiveSegmentCount));
        return custom;
    }

    private static bool IsIdentity(int[] map)
    {
        for (var i = 0; i < map.Length; i++)
        {
            if (map[i] != i)
            {
                return false;
            }
        }

        return true;
    }

    // ---- Merging ------------------------------------------------------------------------------------------------

    /// <summary>Two or more segments are selected, so they can be merged to act as one.</summary>
    public bool CanMergeSelection => SelectedSegments.Count >= 2;

    /// <summary>A selected segment belongs to a merged group.</summary>
    public bool CanSplitSelection =>
        SelectedDevice is { } device && SelectedSegments.Count > 0 &&
        device.Model.Groups.Any(g => SelectedSegments.Any(g.Contains));

    /// <summary>The selected segments act as one: one colour, from all of their screen areas together.</summary>
    [RelayCommand]
    private void MergeSelection()
    {
        if (SelectedDevice is not { } device || SelectedSegments.Count < 2)
        {
            return;
        }

        var replaced = SegmentGroups.Merge(device.Model.Groups, SelectedSegments);
        var described = SegmentGroups.Ranges(SelectedSegments);
        GroupStatus = replaced.Count == 0
            ? $"Segments {described} now act as one."
            : $"Segments {described} now act as one (replacing {string.Join(", ", replaced.Select(g => SegmentGroups.Describe(g).Replace("Segments ", string.Empty, StringComparison.Ordinal)))}).";
        OnGroupsChanged(device);
        NotifySelectionTools();
    }

    /// <summary>The groups the selected segments are in are split back into separate segments.</summary>
    [RelayCommand]
    private void SplitSelection()
    {
        if (SelectedDevice is not { } device || SelectedSegments.Count == 0)
        {
            return;
        }

        var removed = SegmentGroups.Split(device.Model.Groups, SelectedSegments);
        if (removed.Count == 0)
        {
            return;
        }

        GroupStatus = $"{string.Join(", ", removed.Select(SegmentGroups.Describe))} show their own colours again.";
        OnGroupsChanged(device);
        NotifySelectionTools();
    }

    // ---- Editing screen areas on the stage ----------------------------------------------------------------------

    /// <summary>Shows the exact position and size of the selected segments' area (opened by double-clicking one).</summary>
    public bool ShowAreaDetails
    {
        get => _showAreaDetails;
        set => SetProperty(ref _showAreaDetails, value);
    }

    /// <summary>Moves or resizes the selected segments' areas, as dragged on the stage.</summary>
    [RelayCommand]
    private void EditZones(ZoneEdit? edit)
    {
        if (edit is null || SelectedDevice is not { } device || edit.Segments.Count == 0)
        {
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var zones = LayoutBuilder.ResolveVisualZones(device.Model);
        var changed = false;
        foreach (var segment in edit.Segments.Distinct())
        {
            if ((uint)segment >= (uint)count || (uint)segment >= (uint)zones.Length || zones[segment] is not RectN zone)
            {
                continue;
            }

            var moved = FitInside(edit.Map(zone));
            device.Model.SegmentRegions.RemoveAll(m => m is null || m.SegmentIndex == segment);
            device.Model.SegmentRegions.Add(new SegmentRegionMapping { SegmentIndex = segment, Area = moved });
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        _lastEdgePreset = null;
        device.Model.SegmentRegions.Sort((a, b) => a.SegmentIndex.CompareTo(b.SegmentIndex));
        NotifyCustomRegionsChanged(device);
    }

    /// <summary>Switches to the light whose segment was clicked on the stage, with that segment selected.</summary>
    [RelayCommand]
    private void PickLight(PreviewPick? pick)
    {
        if (pick is null || Devices.FirstOrDefault(d => d.Id == pick.LayerId) is not { } device)
        {
            return;
        }

        var step = CurrentStep;
        SelectedDevice = device;
        if (IsRoomPlacementMode)
        {
            RequestSelectionLight();
            return;
        }

        if (step == LayoutStep.ScreenAreas && IsShapeStepDone)
        {
            CurrentStep = LayoutStep.ScreenAreas;
        }

        SelectedSegments = ExpandGroup(device, pick.Segment);
    }

    private static List<int> ExpandGroup(DeviceViewModel device, int segment)
    {
        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var leaders = SegmentGroups.Leaders(count, device.Model.Groups);
        if (leaders is null || (uint)segment >= (uint)leaders.Length)
        {
            return [segment];
        }

        var leader = leaders[segment];
        var members = new List<int>();
        for (var i = 0; i < leaders.Length; i++)
        {
            if (leaders[i] == leader)
            {
                members.Add(i);
            }
        }

        return members.Count > 0 ? members : [segment];
    }

    /// <summary>Opens the area details for a segment double-clicked on the stage (selecting it first).</summary>
    [RelayCommand]
    private void OpenSegmentSettings(int segment)
    {
        if (SelectedDevice is null)
        {
            return;
        }

        if (!SelectedSegments.Contains(segment))
        {
            SelectedSegments = [segment];
        }

        CurrentStep = LayoutStep.ScreenAreas;
        ShowAreaDetails = true;
    }

    /// <summary>The selected segments follow their run's area again instead of a custom one.</summary>
    [RelayCommand]
    private void ResetSelectedAreas()
    {
        if (SelectedDevice is not { } device || SelectedSegments.Count == 0)
        {
            return;
        }

        var selected = SelectedSegments.ToHashSet();
        if (device.Model.SegmentRegions.RemoveAll(m => m is null || selected.Contains(m.SegmentIndex)) == 0)
        {
            return;
        }

        _lastEdgePreset = null;
        NotifyCustomRegionsChanged(device);
    }

    private static RectN FitInside(RectN area)
    {
        var w = Math.Clamp(double.IsFinite(area.W) ? area.W : 0.01, 0.01, 1.0);
        var h = Math.Clamp(double.IsFinite(area.H) ? area.H : 0.01, 0.01, 1.0);
        var x = Math.Clamp(double.IsFinite(area.X) ? area.X : 0, 0, 1.0 - w);
        var y = Math.Clamp(double.IsFinite(area.Y) ? area.Y : 0, 0, 1.0 - h);
        return new RectN(x, y, w, h);
    }

    /// <summary>Everything that depends on the selection: the merge buttons, stage guidance, and what the real light shows.</summary>
    private void NotifySelectionTools()
    {
        OnPropertyChanged(nameof(CanMergeSelection));
        OnPropertyChanged(nameof(CanSplitSelection));
        OnPropertyChanged(nameof(HasSeveralSelected));
        OnPropertyChanged(nameof(StepCaption));
        OnPropertyChanged(nameof(ScreenDrawHint));
        ApplyDrawnRegionCommand.NotifyCanExecuteChanged();
        RequestSelectionLight();
    }
}

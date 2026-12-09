using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>The Layout page: natural-shape segment visualization, interactive calibration, and screen-region mapping.</summary>
public sealed partial class LayoutPageViewModel : ObservableObject, IRunGrouping
{
    private readonly MainViewModel _main;
    private DeviceViewModel? _selectedDevice;
    private decimal? _combineFirst = 1;
    private decimal? _combineLast = 2;
    private string _groupStatus = string.Empty;
    private decimal? _perimeterLeft = 10;
    private decimal? _perimeterTop = 18;
    private decimal? _perimeterRight = 10;
    private decimal? _perimeterBottom = 18;
    private Choice<StartCorner> _perimeterStart = Choices.Corners[0];
    private bool _perimeterClockwise = true;
    private string _mappingSummary = string.Empty;
    private bool _hasMappingWarning;

    private DevicePhysicalLayout? _deviceLayout;
    private int[] _visualToHardware = [];
    private IReadOnlyList<int> _selectedSegments = [];
    private RegionSpreadAxis _spreadMode = RegionSpreadAxis.Auto;
    private double _regionXPercent;
    private double _regionYPercent;
    private double _regionWPercent = 100;
    private double _regionHPercent = 100;
    private bool _updatingRegionSliders;
    private SegmentCalibrationViewModel? _segmentCalibration;
    private Task? _pendingCancelTask;

    public LayoutPageViewModel(MainViewModel main)
    {
        _main = main;
        main.Devices.CollectionChanged += (_, _) =>
        {
            if (SelectedDevice is null || !main.Devices.Contains(SelectedDevice))
            {
                SelectedDevice = main.Devices.FirstOrDefault();
            }

            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
        };
        main.VisualColorsChanged += OnVisualColorsChanged;
        SelectedDevice = main.Devices.FirstOrDefault();
    }

    public MainViewModel Main => _main;

    public ObservableCollection<DeviceViewModel> Devices => _main.Devices;

    public ObservableCollection<RunViewModel> Runs { get; } = [];

    /// <summary>The selected light's segments that act as one.</summary>
    public ObservableCollection<GroupViewModel> Groups { get; } = [];

    public bool HasGroups => Groups.Count > 0;

    /// <summary>First segment (1-based) of the range to combine.</summary>
    public decimal? CombineFirst
    {
        get => _combineFirst;
        set => SetProperty(ref _combineFirst, Math.Clamp(value ?? 1, 1, 255));
    }

    /// <summary>Last segment (1-based) of the range to combine.</summary>
    public decimal? CombineLast
    {
        get => _combineLast;
        set => SetProperty(ref _combineLast, Math.Clamp(value ?? 1, 1, 255));
    }

    public string GroupStatus
    {
        get => _groupStatus;
        private set
        {
            if (SetProperty(ref _groupStatus, value))
            {
                OnPropertyChanged(nameof(HasGroupStatus));
            }
        }
    }

    public bool HasGroupStatus => GroupStatus.Length > 0;

    public IReadOnlyList<Choice<StartCorner>> CornerChoices => Choices.Corners;

    public bool HasDevices => Devices.Count > 0;

    public bool HasNoDevices => Devices.Count == 0;

    public DeviceViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                if (SegmentCalibration is not null && SegmentCalibration.Device != value)
                {
                    _ = CancelSegmentCalibrationAsync();
                }

                _selectedSegments = [];
                OnPropertyChanged(nameof(SelectedSegments));
                OnPropertyChanged(nameof(HasSelectedSegments));
                OnPropertyChanged(nameof(SelectionSummary));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedDeviceId));
                OnPropertyChanged(nameof(SelectedDeviceVisualColors));
                if (value is not null)
                {
                    SeedPerimeter(value.Model.SegmentCount);
                }

                RebuildRuns();
                RebuildDeviceGeometry();
                SyncRegionSlidersFromSelection();
            }
        }
    }

    public bool HasSelection => SelectedDevice is not null;

    public string? SelectedDeviceId => SelectedDevice?.Id;

    public DevicePhysicalLayout? DeviceLayout
    {
        get => _deviceLayout;
        private set
        {
            if (SetProperty(ref _deviceLayout, value))
            {
                OnPropertyChanged(nameof(PartHeaders));
                OnPropertyChanged(nameof(HasMultiplePartHeaders));
                OnPropertyChanged(nameof(SupportsOrientationToggle));
                OnPropertyChanged(nameof(IsOrientationVertical));
                OnPropertyChanged(nameof(IsOrientationHorizontal));
            }
        }
    }

    public int[] VisualToHardware
    {
        get => _visualToHardware;
        private set => SetProperty(ref _visualToHardware, value);
    }

    public IReadOnlyList<Rgb>? SelectedDeviceVisualColors => _main.GetVisualColors(SelectedDevice?.Id);

    public IReadOnlyList<string> PartHeaders => DeviceLayout?.PartHeaders ?? [];

    public bool HasMultiplePartHeaders => PartHeaders.Count > 1;

    public IReadOnlyList<int> SelectedSegments
    {
        get => _selectedSegments;
        set
        {
            var normalized = NormalizeSelection(value);
            if (!normalized.SequenceEqual(_selectedSegments))
            {
                _selectedSegments = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelectedSegments));
                OnPropertyChanged(nameof(SelectionSummary));
                SyncRegionSlidersFromSelection();
            }
        }
    }

    public bool HasSelectedSegments => SelectedSegments.Count > 0;

    public string SelectionSummary
    {
        get
        {
            if (SelectedDevice is null)
            {
                return string.Empty;
            }

            var total = DeviceLayout?.Nodes.Count ?? SelectedDevice.Model.EffectiveSegmentCount;
            if (SelectedSegments.Count == 0)
            {
                return $"No segments selected (click or drag on the shape above to pick from 1–{total}).";
            }

            return $"Selected: {Ranges(SelectedSegments)} ({SelectedSegments.Count} of {total})";
        }
    }

    public SegmentCalibrationViewModel? SegmentCalibration
    {
        get => _segmentCalibration;
        private set
        {
            if (SetProperty(ref _segmentCalibration, value))
            {
                OnPropertyChanged(nameof(IsSegmentCalibrationActive));
                OnPropertyChanged(nameof(CanUseQuickCalibration));
            }
        }
    }

    public bool IsSegmentCalibrationActive => SegmentCalibration is not null;

    public bool CanUseQuickCalibration => HasSelection && !IsSegmentCalibrationActive;

    public bool SupportsOrientationToggle => DeviceLayout?.Shape is
        DeviceShapeKind.DualLightBars or DeviceShapeKind.LedStrip or DeviceShapeKind.CurtainGrid or DeviceShapeKind.PanelCluster or DeviceShapeKind.SingleZoneBar;

    public bool IsOrientationVertical
    {
        get
        {
            if (SelectedDevice is null || DeviceLayout is null)
            {
                return false;
            }

            var o = SelectedDevice.Model.Calibration.Orientation;
            return DeviceLayout.Shape is DeviceShapeKind.LedStrip or DeviceShapeKind.SingleZoneBar
                ? o is DeviceOrientation.Vertical or DeviceOrientation.Rotated90 or DeviceOrientation.Rotated270
                : o is DeviceOrientation.Default or DeviceOrientation.Vertical or DeviceOrientation.Rotated180;
        }
    }

    public bool IsOrientationHorizontal => SupportsOrientationToggle && !IsOrientationVertical;

    public string CalibrationSummary
    {
        get
        {
            if (SelectedDevice is null)
            {
                return string.Empty;
            }

            var cal = SelectedDevice.Model.Calibration;
            var parts = new List<string>();
            if (cal.Orientation != DeviceOrientation.Default)
            {
                parts.Add(cal.Orientation switch
                {
                    DeviceOrientation.Vertical => "Vertical",
                    DeviceOrientation.Horizontal => "Horizontal",
                    DeviceOrientation.Rotated90 => "Rotated 90°",
                    DeviceOrientation.Rotated180 => "Rotated 180°",
                    DeviceOrientation.Rotated270 => "Rotated 270°",
                    _ => cal.Orientation.ToString(),
                });
            }

            if (cal.VisualToHardware is not null)
            {
                parts.Add("Custom segment order");
            }
            else
            {
                if (cal.FlipHorizontal) parts.Add("Flipped L↔R");
                if (cal.FlipVertical) parts.Add("Flipped T↕B");
                if (cal.Reversed) parts.Add("Reversed");
            }

            return parts.Count == 0 ? "Default orientation & order" : string.Join(" · ", parts);
        }
    }

    public RegionSpreadAxis SpreadMode
    {
        get => _spreadMode;
        set
        {
            if (SetProperty(ref _spreadMode, value))
            {
                OnPropertyChanged(nameof(IsSpreadAuto));
                OnPropertyChanged(nameof(IsSpreadHorizontal));
                OnPropertyChanged(nameof(IsSpreadVertical));
                OnPropertyChanged(nameof(IsSpreadShared));
                OnPropertyChanged(nameof(IsSameAreaMode));
            }
        }
    }

    public bool IsSpreadAuto => SpreadMode == RegionSpreadAxis.Auto;
    public bool IsSpreadHorizontal => SpreadMode == RegionSpreadAxis.Horizontal;
    public bool IsSpreadVertical => SpreadMode == RegionSpreadAxis.Vertical;
    public bool IsSpreadShared => SpreadMode == RegionSpreadAxis.Shared;

    public bool IsSameAreaMode
    {
        get => SpreadMode == RegionSpreadAxis.Shared;
        set => SpreadMode = value ? RegionSpreadAxis.Shared : RegionSpreadAxis.Auto;
    }

    public bool HasCustomRegions => SelectedDevice?.Model.SegmentRegions.Count > 0;

    public double RegionXPercent
    {
        get => _regionXPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 99);
            if (SetProperty(ref _regionXPercent, clamped) && !_updatingRegionSliders)
            {
                ApplyRegionFromSliders();
            }
        }
    }

    public double RegionYPercent
    {
        get => _regionYPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 99);
            if (SetProperty(ref _regionYPercent, clamped) && !_updatingRegionSliders)
            {
                ApplyRegionFromSliders();
            }
        }
    }

    public double RegionWPercent
    {
        get => _regionWPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 1, 100);
            if (SetProperty(ref _regionWPercent, clamped) && !_updatingRegionSliders)
            {
                ApplyRegionFromSliders();
            }
        }
    }

    public double RegionHPercent
    {
        get => _regionHPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 1, 100);
            if (SetProperty(ref _regionHPercent, clamped) && !_updatingRegionSliders)
            {
                ApplyRegionFromSliders();
            }
        }
    }

    public string MappingSummary
    {
        get => _mappingSummary;
        private set => SetProperty(ref _mappingSummary, value);
    }

    public bool HasMappingWarning
    {
        get => _hasMappingWarning;
        private set => SetProperty(ref _hasMappingWarning, value);
    }

    public decimal? PerimeterLeft
    {
        get => _perimeterLeft;
        set => SetPerimeter(ref _perimeterLeft, value);
    }

    public decimal? PerimeterTop
    {
        get => _perimeterTop;
        set => SetPerimeter(ref _perimeterTop, value);
    }

    public decimal? PerimeterRight
    {
        get => _perimeterRight;
        set => SetPerimeter(ref _perimeterRight, value);
    }

    public decimal? PerimeterBottom
    {
        get => _perimeterBottom;
        set => SetPerimeter(ref _perimeterBottom, value);
    }

    public Choice<StartCorner> PerimeterStart
    {
        get => _perimeterStart;
        set => SetProperty(ref _perimeterStart, value ?? Choices.Corners[0]);
    }

    public bool PerimeterClockwise
    {
        get => _perimeterClockwise;
        set => SetProperty(ref _perimeterClockwise, value);
    }

    public int PerimeterTotal => (int)((PerimeterLeft ?? 0) + (PerimeterTop ?? 0) + (PerimeterRight ?? 0) + (PerimeterBottom ?? 0));

    public string PerimeterTotalText
    {
        get
        {
            var segments = SelectedDevice?.Model.SegmentCount ?? 0;
            return PerimeterTotal == segments
                ? $"Uses all {segments} segments."
                : $"Uses {PerimeterTotal} segments; this light has {segments}.";
        }
    }

    [RelayCommand]
    private void SelectAllSegments()
    {
        var count = DeviceLayout?.Nodes.Count ?? 0;
        if (count > 0)
        {
            SelectedSegments = Enumerable.Range(0, count).ToArray();
        }
    }

    [RelayCommand]
    private void ClearSegmentSelection() => SelectedSegments = [];

    [RelayCommand]
    private void InvertSegmentSelection()
    {
        var count = DeviceLayout?.Nodes.Count ?? 0;
        if (count == 0)
        {
            return;
        }

        var current = new HashSet<int>(SelectedSegments);
        SelectedSegments = Enumerable.Range(0, count).Where(i => !current.Contains(i)).ToArray();
    }

    [RelayCommand]
    private void SelectPart(string? partHeader)
    {
        if (DeviceLayout is null || string.IsNullOrWhiteSpace(partHeader))
        {
            return;
        }

        SelectedSegments = DeviceLayout.Nodes
            .Where(n => string.Equals(n.PartLabel, partHeader, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.VisualIndex)
            .OrderBy(i => i)
            .ToArray();
    }

    [RelayCommand]
    private void SetVertical()
    {
        if (SelectedDevice is not { } device || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.Orientation = DeviceOrientation.Vertical;
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void SetHorizontal()
    {
        if (SelectedDevice is not { } device || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.Orientation = DeviceOrientation.Horizontal;
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void Rotate90()
    {
        if (SelectedDevice is not { } device || DeviceLayout is null || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.ApplyRotate90(DeviceLayout);
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void FlipHorizontal()
    {
        if (SelectedDevice is not { } device || DeviceLayout is null || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.ApplyFlipHorizontal(DeviceLayout);
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void FlipVertical()
    {
        if (SelectedDevice is not { } device || DeviceLayout is null || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.ApplyFlipVertical(DeviceLayout);
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void ReverseOrder()
    {
        if (SelectedDevice is not { } device || DeviceLayout is null || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.ApplyReverse(DeviceLayout);
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private void ResetCalibration()
    {
        if (SelectedDevice is not { } device || IsSegmentCalibrationActive)
        {
            return;
        }

        device.Model.Calibration.Reset();
        CommitCalibrationChange(device);
    }

    [RelayCommand]
    private async Task StartSegmentCalibrationAsync()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (SegmentCalibration is not null && SegmentCalibration.Device == device)
        {
            return;
        }

        if (_pendingCancelTask is { IsCompleted: false } pending)
        {
            await pending;
        }

        if (SegmentCalibration is not null)
        {
            await CancelSegmentCalibrationAsync();
        }

        if (SelectedDevice != device)
        {
            return;
        }

        var session = new SegmentCalibrationViewModel(_main, device, OnSegmentCalibrationClosedAsync);
        SegmentCalibration = session;
        await session.StartAsync();
    }

    public async Task CancelSegmentCalibrationAsync()
    {
        if (SegmentCalibration is not { } session)
        {
            if (_pendingCancelTask is { IsCompleted: false } pending)
            {
                await pending;
            }

            return;
        }

        SegmentCalibration = null;
        session.AbortAndRestoreSnapshot();
        var stopTask = _main.StopTestAsync();
        _pendingCancelTask = stopTask;
        try
        {
            await stopTask;
        }
        finally
        {
            if (ReferenceEquals(_pendingCancelTask, stopTask))
            {
                _pendingCancelTask = null;
            }
        }
    }

    private async Task OnSegmentCalibrationClosedAsync(bool saved)
    {
        SegmentCalibration = null;
        RebuildDeviceGeometry();
        await _main.StopTestAsync();
    }

    [RelayCommand]
    private void SetSpreadMode(string? mode)
    {
        if (Enum.TryParse<RegionSpreadAxis>(mode, out var parsed))
        {
            SpreadMode = parsed;
        }
    }

    [RelayCommand]
    private void ApplyDrawnRegion(RectN region) => AssignRegionToSelection(region);

    [RelayCommand]
    private void ApplyRegionPreset(string? preset)
    {
        var rect = preset switch
        {
            "LeftEdge" => new RectN(0, 0, 0.2, 1.0),
            "RightEdge" => new RectN(0.8, 0, 0.2, 1.0),
            "TopEdge" => new RectN(0, 0, 1.0, 0.2),
            "BottomEdge" => new RectN(0, 0.8, 1.0, 0.2),
            "FullScreen" => RectN.Full,
            "Center" => new RectN(0.25, 0.25, 0.5, 0.5),
            "TopLeft" => new RectN(0, 0, 0.5, 0.5),
            "TopRight" => new RectN(0.5, 0, 0.5, 0.5),
            "BottomLeft" => new RectN(0, 0.5, 0.5, 0.5),
            "BottomRight" => new RectN(0.5, 0.5, 0.5, 0.5),
            _ => (RectN?)null,
        };

        if (rect is RectN target)
        {
            AssignRegionToSelection(target);
        }
    }

    [RelayCommand]
    private void ClearCustomRegions()
    {
        if (SelectedDevice is not { } device || device.Model.SegmentRegions.Count == 0)
        {
            return;
        }

        device.Model.SegmentRegions.Clear();
        OnPropertyChanged(nameof(HasCustomRegions));
        UpdateSummary();
        SyncRegionSlidersFromSelection();
        _main.NotifyDeviceChanged(device);
    }

    /// <summary>
    /// Binds <paramref name="region"/> to all currently selected visual segments in sorted visual order,
    /// using <see cref="SpreadMode"/> (either <see cref="RegionSpreadAxis.Shared"/> or even splitting along
    /// <see cref="RegionSpreadAxis.Auto"/> / <see cref="RegionSpreadAxis.Horizontal"/> / <see cref="RegionSpreadAxis.Vertical"/>).
    /// </summary>
    public void AssignRegionToSelection(RectN region)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var maxSegments = Math.Max(1, device.Model.EffectiveSegmentCount);
        var sorted = SelectedSegments
            .Where(i => i >= 0 && i < maxSegments)
            .Distinct()
            .OrderBy(i => i)
            .ToList();
        if (sorted.Count == 0)
        {
            return;
        }

        var clamped = region.Clamped();
        var w = Math.Max(0.01, clamped.W);
        var h = Math.Max(0.01, clamped.H);
        clamped = new RectN(Math.Min(clamped.X, 1.0 - w), Math.Min(clamped.Y, 1.0 - h), w, h).Clamped();

        var selectedSet = new HashSet<int>(sorted);
        device.Model.SegmentRegions.RemoveAll(m => m is null || selectedSet.Contains(m.SegmentIndex));

        if (sorted.Count == 1 || SpreadMode == RegionSpreadAxis.Shared)
        {
            foreach (var seg in sorted)
            {
                device.Model.SegmentRegions.Add(new SegmentRegionMapping { SegmentIndex = seg, Area = clamped });
            }
        }
        else
        {
            var horizontal = SpreadMode == RegionSpreadAxis.Horizontal ||
                             (SpreadMode == RegionSpreadAxis.Auto && clamped.W >= clamped.H);
            var count = sorted.Count;
            for (var i = 0; i < count; i++)
            {
                var slice = horizontal
                    ? new RectN(clamped.X + (i * (clamped.W / count)), clamped.Y, clamped.W / count, clamped.H)
                    : new RectN(clamped.X, clamped.Y + (i * (clamped.H / count)), clamped.W, clamped.H / count);
                device.Model.SegmentRegions.Add(new SegmentRegionMapping
                {
                    SegmentIndex = sorted[i],
                    Area = slice.Clamped(),
                });
            }
        }

        device.Model.SegmentRegions.Sort((a, b) => a.SegmentIndex.CompareTo(b.SegmentIndex));
        OnPropertyChanged(nameof(HasCustomRegions));
        UpdateSummary();
        SyncRegionSlidersFromSelection();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void ApplyEdge(string? edge)
    {
        if (SelectedDevice is not { } device || !Enum.TryParse<EdgePreset>(edge, out var preset))
        {
            return;
        }

        // Vertical edges count bottom to top by default: most strips and bars start at the bottom.
        var reverse = preset is EdgePreset.Left or EdgePreset.Right;
        SetRuns(device, [LayoutBuilder.EdgeRun(preset, device.Model.SegmentCount, reverse)]);
    }

    [RelayCommand]
    private void ApplySideBars()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var total = Math.Max(2, device.Model.SegmentCount);
        var first = total / 2;
        SetRuns(device,
        [
            new SegmentRun { Start = 0, Count = first, Edge = EdgePreset.Left, Reverse = true, Depth = 0.2 },
            new SegmentRun { Start = first, Count = total - first, Edge = EdgePreset.Right, Reverse = true, Depth = 0.2 },
        ]);
    }

    [RelayCommand]
    private void ApplyPerimeter()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var runs = LayoutBuilder.Perimeter(
            (int)(PerimeterLeft ?? 0), (int)(PerimeterTop ?? 0), (int)(PerimeterRight ?? 0), (int)(PerimeterBottom ?? 0),
            PerimeterStart.Value, PerimeterClockwise);
        if (runs.Count > 0)
        {
            SetRuns(device, runs);
        }
    }

    [RelayCommand]
    private void AddRun()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var next = device.Model.Runs.Count == 0 ? 0 : device.Model.Runs.Max(r => r.Start + r.Count);
        var start = Math.Min(next, Math.Max(0, device.Model.SegmentCount - 1));
        var count = Math.Max(1, device.Model.SegmentCount - start);
        device.Model.Runs.Add(new SegmentRun { Start = start, Count = count, Edge = EdgePreset.Bottom });
        ClearConflictingSegmentRegions(device, start, count);
        RebuildRuns();
        RebuildDeviceGeometry();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void RemoveRun(RunViewModel? run)
    {
        if (SelectedDevice is not { } device || run is null)
        {
            return;
        }

        device.Model.Runs.Remove(run.Model);
        ClearConflictingSegmentRegions(device, run.Model.Start, run.Model.Count);
        RebuildRuns();
        RebuildDeviceGeometry();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void ReverseAll()
    {
        if (SelectedDevice is not { } device || device.Model.Runs.Count == 0)
        {
            return;
        }

        // Mirror the whole strip: every run flips direction, the run order reverses, and combined groups remap.
        var total = device.Model.Runs.Max(r => r.Start + r.Count);
        foreach (var run in device.Model.Runs)
        {
            run.Reverse = !run.Reverse;
            run.Start = total - run.Start - run.Count;
        }

        device.Model.Runs.Sort((a, b) => a.Start.CompareTo(b.Start));
        foreach (var group in device.Model.Groups)
        {
            group.Start = total - group.Start - group.Count;
        }

        device.Model.Groups.RemoveAll(g => g.Start < 0 || g.Start + g.Count > total);
        device.Model.Groups.Sort((a, b) => a.Start.CompareTo(b.Start));
        device.Model.SegmentRegions.Clear();
        RebuildRuns();
        RebuildDeviceGeometry();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void Combine()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var segments = device.Model.SegmentCount;
        var first = (int)(CombineFirst ?? 1);
        var last = (int)(CombineLast ?? 1);
        if (last < first)
        {
            (first, last) = (last, first);
        }

        last = Math.Min(last, segments);
        if (first >= last)
        {
            GroupStatus = segments < 2
                ? "This light has only one segment."
                : $"Pick two or more segments, from 1 to {segments}.";
            return;
        }

        var replaced = SegmentGroups.Combine(device.Model.Groups, first - 1, last - first + 1);
        GroupStatus = replaced.Count == 0
            ? $"Segments {first}–{last} now act as one."
            : $"Segments {first}–{last} now act as one (replacing {string.Join(", ", replaced.Select(g => $"{g.Start + 1}–{g.End}"))}).";
        OnGroupsChanged(device);
    }

    /// <summary>Re-reads the selected light's runs and physical geometry (after they were changed elsewhere).</summary>
    public void Refresh()
    {
        RebuildRuns();
        RebuildDeviceGeometry();
        SyncRegionSlidersFromSelection();
    }

    internal void OnDeviceModelChanged(DeviceViewModel device)
    {
        if (device == SelectedDevice)
        {
            RebuildDeviceGeometry();
            UpdateSummary();
            SyncRegionSlidersFromSelection();
            OnPropertyChanged(nameof(HasCustomRegions));
        }
    }

    bool IRunGrouping.IsGrouped(int start, int count) =>
        SelectedDevice?.Model.Groups.Any(g => g.Start == start && g.Count == count) ?? false;

    void IRunGrouping.SetGrouped(int start, int count, bool grouped)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (grouped)
        {
            SegmentGroups.Combine(device.Model.Groups, start, count);
        }
        else
        {
            device.Model.Groups.RemoveAll(g => g.Start == start && g.Count == count);
        }

        GroupStatus = string.Empty;
        OnGroupsChanged(device);
    }

    private void OnVisualColorsChanged() => OnPropertyChanged(nameof(SelectedDeviceVisualColors));

    private void CommitCalibrationChange(DeviceViewModel device)
    {
        RebuildDeviceGeometry();
        _main.NotifyDeviceChanged(device);
    }

    private void RebuildDeviceGeometry()
    {
        if (SelectedDevice is not { } device)
        {
            DeviceLayout = null;
            VisualToHardware = [];
            OnPropertyChanged(nameof(CalibrationSummary));
            OnPropertyChanged(nameof(SelectionSummary));
            return;
        }

        var layout = DeviceGeometryBuilder.Build(device.Model);
        DeviceLayout = layout;
        VisualToHardware = device.Model.Calibration.ResolveVisualToHardware(layout);
        _selectedSegments = NormalizeSelection(_selectedSegments);
        OnPropertyChanged(nameof(SelectedSegments));
        OnPropertyChanged(nameof(HasSelectedSegments));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(CalibrationSummary));
        OnPropertyChanged(nameof(SupportsOrientationToggle));
        OnPropertyChanged(nameof(IsOrientationVertical));
        OnPropertyChanged(nameof(IsOrientationHorizontal));
        OnPropertyChanged(nameof(HasCustomRegions));
    }

    private IReadOnlyList<int> NormalizeSelection(IReadOnlyList<int>? raw)
    {
        if (raw is null || raw.Count == 0 || SelectedDevice is null)
        {
            return [];
        }

        var count = DeviceLayout?.Nodes.Count ?? SelectedDevice.Model.EffectiveSegmentCount;
        return raw.Where(i => i >= 0 && i < count).Distinct().OrderBy(i => i).ToArray();
    }

    private void SyncRegionSlidersFromSelection()
    {
        _updatingRegionSliders = true;
        try
        {
            if (SelectedDevice is null || SelectedSegments.Count == 0)
            {
                _regionXPercent = 0;
                _regionYPercent = 0;
                _regionWPercent = 100;
                _regionHPercent = 100;
            }
            else
            {
                var zones = LayoutBuilder.ResolveVisualZones(SelectedDevice.Model);
                RectN? union = null;
                foreach (var seg in SelectedSegments)
                {
                    if ((uint)seg < (uint)zones.Length && zones[seg] is RectN r)
                    {
                        union = union is null
                            ? r
                            : new RectN(
                                Math.Min(union.Value.X, r.X),
                                Math.Min(union.Value.Y, r.Y),
                                Math.Max(union.Value.Right, r.Right) - Math.Min(union.Value.X, r.X),
                                Math.Max(union.Value.Bottom, r.Bottom) - Math.Min(union.Value.Y, r.Y));
                    }
                }

                var target = (union ?? RectN.Full).Clamped();
                _regionXPercent = Math.Round(target.X * 100);
                _regionYPercent = Math.Round(target.Y * 100);
                _regionWPercent = Math.Max(1, Math.Round(target.W * 100));
                _regionHPercent = Math.Max(1, Math.Round(target.H * 100));
            }

            OnPropertyChanged(nameof(RegionXPercent));
            OnPropertyChanged(nameof(RegionYPercent));
            OnPropertyChanged(nameof(RegionWPercent));
            OnPropertyChanged(nameof(RegionHPercent));
        }
        finally
        {
            _updatingRegionSliders = false;
        }
    }

    private void ApplyRegionFromSliders()
    {
        if (SelectedDevice is null || SelectedSegments.Count == 0)
        {
            return;
        }

        var x = Math.Clamp(_regionXPercent / 100.0, 0, 0.99);
        var y = Math.Clamp(_regionYPercent / 100.0, 0, 0.99);
        var w = Math.Clamp(_regionWPercent / 100.0, 0.01, 1.0 - x);
        var h = Math.Clamp(_regionHPercent / 100.0, 0.01, 1.0 - y);
        AssignRegionToSelection(new RectN(x, y, w, h).Clamped());
    }

    private void Separate(GroupViewModel group)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        device.Model.Groups.Remove(group.Model);
        GroupStatus = $"{group.Description} show their own colours again.";
        OnGroupsChanged(device);
    }

    private void OnGroupsChanged(DeviceViewModel device)
    {
        RebuildGroups();
        foreach (var run in Runs)
        {
            run.RefreshGrouping();
        }

        _main.NotifyDeviceChanged(device);
    }

    private void RebuildGroups()
    {
        Groups.Clear();
        if (SelectedDevice is { } device)
        {
            foreach (var group in device.Model.Groups.OrderBy(g => g.Start))
            {
                Groups.Add(new GroupViewModel(group, Separate));
            }
        }

        OnPropertyChanged(nameof(HasGroups));
    }

    private void SetRuns(DeviceViewModel device, List<SegmentRun> runs)
    {
        device.Model.Runs = runs;
        device.Model.Groups.Clear();
        device.Model.SegmentRegions.Clear();
        RebuildRuns();
        RebuildDeviceGeometry();
        SyncRegionSlidersFromSelection();
        _main.NotifyDeviceChanged(device);
    }

    private static void ClearConflictingSegmentRegions(DeviceViewModel device, int start, int count)
    {
        if (device.Model.SegmentRegions.Count == 0 || count <= 0)
        {
            return;
        }

        var end = start + count;
        device.Model.SegmentRegions.RemoveAll(r => r is null || (r.SegmentIndex >= start && r.SegmentIndex < end));
    }

    private void SeedPerimeter(int total)
    {
        int left, top, right, bottom;
        if (total <= 0)
        {
            left = top = right = bottom = 0;
        }
        else if (total < 4)
        {
            left = total >= 2 ? 1 : 0;
            top = total >= 1 ? 1 : 0;
            right = total >= 3 ? 1 : 0;
            bottom = 0;
        }
        else
        {
            var side = Math.Max(1, (int)Math.Round(total * 9.0 / 50.0));
            var horizontal = Math.Max(2, total - (2 * side));
            left = side;
            right = side;
            top = (horizontal + 1) / 2;
            bottom = horizontal - top;
        }

        _perimeterLeft = left;
        _perimeterTop = top;
        _perimeterRight = right;
        _perimeterBottom = bottom;
        OnPropertyChanged(nameof(PerimeterLeft));
        OnPropertyChanged(nameof(PerimeterTop));
        OnPropertyChanged(nameof(PerimeterRight));
        OnPropertyChanged(nameof(PerimeterBottom));
        OnPropertyChanged(nameof(PerimeterTotal));
        OnPropertyChanged(nameof(PerimeterTotalText));
    }

    private void RebuildRuns()
    {
        Runs.Clear();
        if (SelectedDevice is { } device)
        {
            foreach (var run in device.Model.Runs)
            {
                Runs.Add(new RunViewModel(run, () => OnRunChanged(device), RemoveRun, this));
            }
        }

        RebuildGroups();
        GroupStatus = string.Empty;
        UpdateSummary();
        OnPropertyChanged(nameof(HasCustomRegions));
        OnPropertyChanged(nameof(PerimeterTotalText));
    }

    private void OnRunChanged(DeviceViewModel device)
    {
        foreach (var run in device.Model.Runs)
        {
            ClearConflictingSegmentRegions(device, run.Start, run.Count);
        }

        UpdateSummary();
        RebuildDeviceGeometry();
        SyncRegionSlidersFromSelection();
        OnPropertyChanged(nameof(HasCustomRegions));
        _main.NotifyDeviceChanged(device);
    }

    private void UpdateSummary()
    {
        if (SelectedDevice is not { } device)
        {
            MappingSummary = string.Empty;
            HasMappingWarning = false;
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var covered = new int[count];
        foreach (var run in device.Model.Runs)
        {
            for (var i = 0; i < run.Count; i++)
            {
                var segment = run.Start + i;
                if (segment >= 0 && segment < count)
                {
                    covered[segment]++;
                }
            }
        }

        var resolvedZones = LayoutBuilder.ResolveVisualZones(device.Model);
        var customSet = device.Model.SegmentRegions
            .Where(r => r is not null && r.SegmentIndex >= 0 && r.SegmentIndex < count)
            .Select(r => r.SegmentIndex)
            .ToHashSet();

        var unmapped = count == 1
            ? (resolvedZones.Any(z => z is not null) ? string.Empty : "1")
            : Ranges(Enumerable.Range(0, count).Where(i => i >= resolvedZones.Length || resolvedZones[i] is null));
        var overlapping = Ranges(Enumerable.Range(0, count).Where(i => covered[i] > 1 && !customSet.Contains(i)));
        var beyond = device.Model.Runs.Any(r => r.Start + r.Count > device.Model.SegmentCount);
        var problems = new List<string>();
        if (unmapped.Length > 0)
        {
            problems.Add($"Segments {unmapped} aren't placed and will stay dark.");
        }

        if (overlapping.Length > 0)
        {
            problems.Add($"Segments {overlapping} are in more than one run (the last run wins).");
        }

        if (beyond)
        {
            problems.Add($"Some runs go past segment {count}; raise the segment count on the Lights page if the light has more.");
        }

        HasMappingWarning = problems.Count > 0;
        MappingSummary = problems.Count > 0
            ? string.Join(" ", problems)
            : count == 1 ? "The light's colour is the average of its area." : $"All {count} segments are placed.";
    }

    private static string Ranges(IEnumerable<int> indices)
    {
        var parts = new List<string>();
        int? start = null, end = null;
        foreach (var i in indices)
        {
            if (start is null)
            {
                start = end = i;
            }
            else if (i == end + 1)
            {
                end = i;
            }
            else
            {
                parts.Add(Format(start.Value, end!.Value));
                start = end = i;
            }
        }

        if (start is not null)
        {
            parts.Add(Format(start.Value, end!.Value));
        }

        return string.Join(", ", parts);

        static string Format(int a, int b) => a == b ? $"{a + 1}" : $"{a + 1}–{b + 1}";
    }

    private void SetPerimeter(ref decimal? field, decimal? value)
    {
        if (SetProperty(ref field, Math.Clamp(value ?? 0, 0, 255)))
        {
            OnPropertyChanged(nameof(PerimeterTotal));
            OnPropertyChanged(nameof(PerimeterTotalText));
        }
    }
}

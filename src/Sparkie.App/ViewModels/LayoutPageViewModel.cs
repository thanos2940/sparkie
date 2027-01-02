using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

/// <summary>The Layout page's three steps: where the light sits, which way round it is, and what each segment samples.</summary>
public enum LayoutStep
{
    Shape = 1,
    Orientation = 2,
    ScreenAreas = 3,
}

/// <summary>The shape presets offered in step 1 of the Layout page.</summary>
public enum ShapePresetKind
{
    StripAround,
    SideBars,
    OneEdge,
    WholeScreen,
}

/// <summary>The Layout page: natural-shape segment visualization, interactive calibration, and screen-region mapping.</summary>
public sealed partial class LayoutPageViewModel : ObservableObject, IRunGrouping, ISegmentSelectionHost, IDisposable
{
    ICommand ISegmentSelectionHost.SelectAllSegmentsCommand => SelectAllSegmentsCommand;

    ICommand ISegmentSelectionHost.ClearSegmentSelectionCommand => ClearSegmentSelectionCommand;

    ICommand ISegmentSelectionHost.InvertSegmentSelectionCommand => InvertSegmentSelectionCommand;

    ICommand ISegmentSelectionHost.SelectUnplacedCommand => SelectUnplacedCommand;

    ICommand ISegmentSelectionHost.SelectExcludedCommand => SelectExcludedCommand;

    ICommand ISegmentSelectionHost.SelectPartCommand => SelectPartCommand;

    ICommand ISegmentSelectionHost.SelectRangeCommand => SelectRangeCommand;

    ICommand ISegmentSelectionHost.PickPreviousCommand => PickPreviousCommand;

    ICommand ISegmentSelectionHost.PickNextCommand => PickNextCommand;
    private readonly MainViewModel _main;
    private bool _disposed;
    private decimal? _perimeterLeft = 10;
    private decimal? _perimeterTop = 18;
    private decimal? _perimeterRight = 10;
    private decimal? _perimeterBottom = 18;
    private decimal? _perimeterBottomGap = 0;
    private Choice<StartCorner> _perimeterStart = Choices.Corners[0];

    private IReadOnlyList<int> _selectedSegments = [];
    private double _regionXPercent;
    private double _regionYPercent;
    private double _regionWPercent = 100;
    private double _regionHPercent = 100;
    private bool _updatingRegionSliders;
    private Task? _pendingCancelTask;

    private bool _orientationConfirmed;
    private Choice<EdgePreset> _oneEdge = OneEdgeChoiceList[3];
    private bool _confirmReapply;

    private CancellationTokenSource? _walkCts;
    private Task? _walkTask;
    private Task? _walkStopTask;
    private DeviceViewModel? _walkDevice;
    private bool _walkPlayed;

    private double _regionDepthPercent = DefaultRegionDepthPercent;
    private string? _lastEdgePreset;

    private ScreenFrame? _idleSnapshot;
    private CancellationTokenSource? _snapshotCts;
    private bool _isCapturingSnapshot;
    private int _snapshotRequestVersion;

    /// <summary>How deep the edge presets on step 3 reach into the screen by default, in percent.</summary>
    public const double DefaultRegionDepthPercent = 20;

    private static readonly IReadOnlyList<Choice<EdgePreset>> OneEdgeChoiceList =
    [
        new(EdgePreset.Left, "Left edge"),
        new(EdgePreset.Top, "Top edge"),
        new(EdgePreset.Right, "Right edge"),
        new(EdgePreset.Bottom, "Bottom edge"),
    ];

    public LayoutPageViewModel(MainViewModel main)
    {
        _main = main;
        GroupStatus = string.Empty;
        PerimeterClockwise = true;
        MappingSummary = string.Empty;
        VisualToHardware = [];
        SpreadMode = RegionSpreadAxis.Auto;
        CurrentStep = LayoutStep.Shape;
        ShapePreset = ShapePresetKind.StripAround;
        SaveStatus = string.Empty;
        SyncZonesStatus = string.Empty;
        SnapToGrid = true;
        ArrangeStatus = string.Empty;
        RangeError = string.Empty;
        PlacementPrompt = string.Empty;
        ShowSelectionOnLight = true;
        PathPrompt = string.Empty;
        main.Devices.CollectionChanged += (_, _) =>
        {
            if (SelectedDevice is null || !main.Devices.Contains(SelectedDevice))
            {
                SelectedDevice = main.Devices.FirstOrDefault();
            }

            ForgetRemovedHistories();
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
            OnPropertyChanged(nameof(CanSyncAllLights));
        };
        main.VisualColorsChanged += OnVisualColorsChanged;

        // Sync starting or stopping changes how the selection is shown on the light (through sync, or as a test),
        // and switches Step 3 between the live preview frame and the idle desktop snapshot.
        main.SyncStateChanged += OnSyncStateChanged;
        main.PropertyChanged += OnMainPropertyChanged;
        main.Preview.PropertyChanged += OnPreviewPropertyChanged;
        main.SaveStateChanged += OnSaveStateChanged;
        SelectedDevice = main.Devices.FirstOrDefault();
    }

    public void ReloadFromConfig()
    {
        SelectedDevice = Devices.FirstOrDefault();
        ForgetRemovedHistories();
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasNoDevices));
        OnPropertyChanged(nameof(CanSyncAllLights));
    }

    private void OnSaveStateChanged()
    {
        if (HasFooterSaveError)
        {
            // An earlier "Layout saved." is no longer true, and must not come back once saving works again.
            SaveStatus = string.Empty;
        }

        OnPropertyChanged(nameof(HasFooterSaveError));
        OnPropertyChanged(nameof(FooterSaveStatus));
    }

    public MainViewModel Main => _main;

    /// <summary>The frame drawn on the stage: the live preview during Screen Sync, otherwise the Step 3 idle snapshot.</summary>
    public ScreenFrame? StageFrame => _main.IsScreenSyncActive ? _main.Preview.Frame : _idleSnapshot;

    /// <summary>The stage screen's aspect ratio: tracks the live preview during Screen Sync, otherwise the idle snapshot.</summary>
    public double StageAspectRatio => _main.IsScreenSyncActive
        ? _main.Preview.AspectRatio
        : _idleSnapshot is { Width: > 0, Height: > 0 }
            ? _idleSnapshot.Width / (double)_idleSnapshot.Height
            : _main.Preview.AspectRatio;

    /// <summary>Whether the stage card shows the Refresh snapshot button (Step 3 while Screen Sync is inactive).</summary>
    public bool ShowRefreshSnapshotButton => IsScreenAreasStep && !_main.IsScreenSyncActive && IsStageScreen;

    public ObservableCollection<DeviceViewModel> Devices => _main.Devices;

    public ObservableCollection<RunViewModel> Runs { get; } = [];

    /// <summary>The selected light's segments that act as one.</summary>
    public ObservableCollection<GroupViewModel> Groups { get; } = [];

    public bool HasGroups => Groups.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGroupStatus), nameof(ArrangeFooterText))]
    public partial string GroupStatus { get; private set; }

    public bool HasGroupStatus => GroupStatus.Length > 0;

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public IReadOnlyList<Choice<StartCorner>> CornerChoices => Choices.Corners;

    public bool HasDevices => Devices.Count > 0;

    public bool HasNoDevices => Devices.Count == 0;

    [ObservableProperty]
    public partial DeviceViewModel? SelectedDevice { get; set; }

    partial void OnSelectedDeviceChanged(DeviceViewModel? value)
    {
        if ((SegmentCalibration is not null && SegmentCalibration.Device != value) ||
            (IsWalkPlaying && _walkDevice != value))
        {
            _ = CancelSegmentCalibrationAsync();
        }

        _lastEdgePreset = null;
        _walkPlayed = false;
        StopPlacing();
        StopDrawingPath(restoreSelection: false);
        IsArrangeMode = false;
        OnPropertyChanged(nameof(ShowStepWorkspace));
        ZoomToFit();
        ShowAreaDetails = false;
        ArrangeStatus = string.Empty;
        OnPropertyChanged(nameof(HasCustomArrangement));
        OnPropertyChanged(nameof(WalkButtonText));
        SaveStatus = string.Empty;
        _confirmReapply = false;
        NeedsReapplyConfirm = false;
        ClearRoomPlacementFeedback();

        _selectedSegments = [];
        OnPropertyChanged(nameof(SelectedSegments));
        OnPropertyChanged(nameof(HasSelectedSegments));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedDeviceId));
        OnPropertyChanged(nameof(SelectedDeviceVisualColors));
        ShowSelectionAsRanges();
        if (value is not null)
        {
            SeedPerimeter(value.Model.SegmentCount);

            // Undo starts from the layout the light has when it is first picked.
            HistoryOf(value);
        }

        NotifyHistory();

        RebuildRuns();
        RebuildDeviceGeometry();
        SyncRegionSlidersFromSelection();
        DetectShapePreset();

        // A light that is already placed opens on its screen areas; a new one starts with its shape.
        SetOrientationConfirmed(value is not null && value.Model.Runs.Count > 0);
        CurrentStep = Runs.Count > 0 ? LayoutStep.ScreenAreas : LayoutStep.Shape;
        NotifySelectionTools();
        RequestIdleSnapshot();
        NotifyRoomPlacement();
    }

    public bool HasSelection => SelectedDevice is not null;

    public string? SelectedDeviceId => SelectedDevice?.Id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(PartHeaders),
        nameof(HasMultiplePartHeaders),
        nameof(SupportsOrientationToggle),
        nameof(IsOrientationVertical),
        nameof(IsOrientationHorizontal))]
    public partial DevicePhysicalLayout? DeviceLayout { get; private set; }

    [ObservableProperty]
    public partial int[] VisualToHardware { get; private set; }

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
                _lastEdgePreset = null;

                // Picking other segments starts another edit, so sliders and nudges after it are an undo step of their
                // own. While placing or drawing a line, the page picks segments itself (to light them) and the whole
                // placing stays one step.
                if (!IsPickingPoints)
                {
                    BreakUndoStep();
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelectedSegments));
                OnPropertyChanged(nameof(SelectionSummary));
                ShowSelectionAsRanges();
                SyncRegionSlidersFromSelection();
                NotifySelectionTools();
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
                return $"No segments selected (click or drag on the shape below to pick from 1–{total}).";
            }

            return $"Selected: {SegmentGroups.Ranges(SelectedSegments)} ({SelectedSegments.Count} of {total})";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSegmentCalibrationActive), nameof(CanUseQuickCalibration))]
    public partial SegmentCalibrationViewModel? SegmentCalibration { get; private set; }

    partial void OnSegmentCalibrationChanged(SegmentCalibrationViewModel? value) => NotifyHistory();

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

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSpreadAuto),
        nameof(IsSpreadHorizontal),
        nameof(IsSpreadVertical),
        nameof(IsSpreadAlongArea),
        nameof(IsSameArea))]
    public partial RegionSpreadAxis SpreadMode { get; set; }

    public bool IsSpreadAuto => SpreadMode == RegionSpreadAxis.Auto;
    public bool IsSpreadHorizontal => SpreadMode == RegionSpreadAxis.Horizontal;
    public bool IsSpreadVertical => SpreadMode == RegionSpreadAxis.Vertical;

    public bool HasCustomRegions => SelectedDevice?.Model.SegmentRegions.Count > 0;

    public bool HasExcludedSegments => _excludedSegments.Count > 0;

    public bool IsSelectionExcluded
    {
        get
        {
            if (SelectedDevice is not { } device || SelectedSegments.Count == 0 || device.Model.ExcludedSegments.Count == 0)
            {
                return false;
            }

            var excluded = device.Model.ExcludedSegments.ToHashSet();
            return SelectedSegments.All(excluded.Contains);
        }
    }

    public string ToggleExcludeButtonText => IsSelectionExcluded ? "Turn on selected" : "Turn off selected";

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

    [ObservableProperty]
    public partial string MappingSummary { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAreasStepDone))]
    public partial bool HasMappingWarning { get; private set; }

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
        set
        {
            if (SetPerimeter(ref _perimeterBottom, value))
            {
                ClampPerimeterBottomGap();
            }
        }
    }

    public decimal PerimeterBottomGapMax => Math.Max(0, PerimeterBottom ?? 0);

    public decimal? PerimeterBottomGap
    {
        get => _perimeterBottomGap;
        set
        {
            var clamped = Math.Clamp(value ?? 0, 0, PerimeterBottomGapMax);
            if (SetProperty(ref _perimeterBottomGap, clamped))
            {
                OnPropertyChanged(nameof(PerimeterTotalText));
            }
        }
    }

    public Choice<StartCorner> PerimeterStart
    {
        get => _perimeterStart;
        set => SetProperty(ref _perimeterStart, value ?? Choices.Corners[0]);
    }

    [ObservableProperty]
    public partial bool PerimeterClockwise { get; set; }

    public int PerimeterTotal => (int)((PerimeterLeft ?? 0) + (PerimeterTop ?? 0) + (PerimeterRight ?? 0) + (PerimeterBottom ?? 0));

    public string PerimeterTotalText
    {
        get
        {
            var segments = SelectedDevice?.Model.SegmentCount ?? 0;
            var total = PerimeterTotal;
            var gap = (int)Math.Clamp(PerimeterBottomGap ?? 0, 0, PerimeterBottomGapMax);
            if (gap > 0)
            {
                var lit = Math.Max(0, total - gap);
                return total == segments
                    ? $"{lit} lit, {gap} stand gap ({total} total)"
                    : $"{lit} lit, {gap} stand gap ({total} of {segments} segments)";
            }

            return total == segments
                ? $"Uses all {segments} segments."
                : $"Uses {total} segments; this light has {segments}.";
        }
    }

    // ---- Steps -------------------------------------------------------------------------------------------------

    /// <summary>The step shown on the right: 1 Shape, 2 Orientation or 3 Screen areas.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsShapeStep),
        nameof(IsOrientationStep),
        nameof(IsScreenAreasStep),
        nameof(ShowRefreshSnapshotButton),
        nameof(AllowStageRegionSelection),
        nameof(StepCaption))]
    public partial LayoutStep CurrentStep { get; set; }

    partial void OnCurrentStepChanged(LayoutStep oldValue, LayoutStep newValue)
    {
        // The walk and the identify wizard light the real light and pause sync: they only run on step 2.
        if (oldValue == LayoutStep.Orientation && (IsWalkPlaying || IsSegmentCalibrationActive))
        {
            _ = CancelSegmentCalibrationAsync();
        }

        if (IsArrangeMode)
        {
            IsArrangeMode = false;
        }

        if (IsRoomPlacementMode)
        {
            IsRoomPlacementMode = false;
        }

        if (newValue == LayoutStep.ScreenAreas)
        {
            RequestIdleSnapshot();
        }
        else
        {
            ClearIdleSnapshot();
        }

        RequestSelectionLight();
    }

    public bool IsShapeStep => CurrentStep == LayoutStep.Shape;

    public bool IsOrientationStep => CurrentStep == LayoutStep.Orientation;

    public bool IsScreenAreasStep => CurrentStep == LayoutStep.ScreenAreas;

    /// <summary>Step 1 is done once the light has runs placing its segments.</summary>
    public bool IsShapeStepDone => Runs.Count > 0;

    /// <summary>Step 2 is done once the user confirmed the walk matches the real light (or the light was already placed).</summary>
    public bool IsOrientationStepDone => _orientationConfirmed;

    /// <summary>Step 3 is done when every segment has somewhere on the screen to sample.</summary>
    public bool IsAreasStepDone => IsShapeStepDone && !HasMappingWarning;

    /// <summary>What the stage on the left shows in the current step.</summary>
    public string StepCaption => IsArrangeMode
        ? "Drag each tile to where that segment really is. Selected tiles light up white on your light."
        : IsRoomPlacementMode
            ? "Spatial ambient scenes follow room positions live. Drag lights to place, corners to scale, or the top handle to rotate."
            : CurrentStep switch
    {
        LayoutStep.Shape => "Every light is drawn around the screen. Segment 1 has a white outline and a ‘1’.",
        LayoutStep.Orientation => "While the walk plays, the highlighted block is the segment that should be lit on your light.",
        _ => HasSelectedSegments
            ? "Selected segments are outlined in amber; the dashed box is the area they sample. Drag on the screen to draw a custom area."
            : "Select one or more segments on the screen or shape first, then drag on the screen to draw a custom area.",
    };

    /// <summary>Helper text in the Step 3 card reflecting whether dragging on the screen can draw a custom area.</summary>
    public string ScreenDrawHint => IsRoomPlacementMode
        ? "Room placement is active. Exit room placement to draw screen areas."
        : HasSelectedSegments
            ? "Drag on the screen to draw a custom area for the selected segments."
            : "Pick one or more segments first, then drag on the screen to draw a custom area.";

    [RelayCommand]
    private void GoToStep(string? step)
    {
        if (Enum.TryParse<LayoutStep>(step, out var parsed) && Enum.IsDefined(parsed))
        {
            if (IsArrangeMode)
            {
                IsArrangeMode = false;
            }

            if (IsRoomPlacementMode)
            {
                IsRoomPlacementMode = false;
            }

            CurrentStep = parsed;
        }
    }

    // ---- Step 1: shape --------------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsPresetStripAround),
        nameof(IsPresetSideBars),
        nameof(IsPresetOneEdge),
        nameof(IsPresetWholeScreen))]
    public partial ShapePresetKind ShapePreset { get; set; }

    public bool IsPresetStripAround
    {
        get => ShapePreset == ShapePresetKind.StripAround;
        set
        {
            if (value)
            {
                ShapePreset = ShapePresetKind.StripAround;
            }
        }
    }

    public bool IsPresetSideBars
    {
        get => ShapePreset == ShapePresetKind.SideBars;
        set
        {
            if (value)
            {
                ShapePreset = ShapePresetKind.SideBars;
            }
        }
    }

    public bool IsPresetOneEdge
    {
        get => ShapePreset == ShapePresetKind.OneEdge;
        set
        {
            if (value)
            {
                ShapePreset = ShapePresetKind.OneEdge;
            }
        }
    }

    public bool IsPresetWholeScreen
    {
        get => ShapePreset == ShapePresetKind.WholeScreen;
        set
        {
            if (value)
            {
                ShapePreset = ShapePresetKind.WholeScreen;
            }
        }
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public IReadOnlyList<Choice<EdgePreset>> OneEdgeChoices => OneEdgeChoiceList;

    /// <summary>The edge used by the "One edge" preset.</summary>
    public Choice<EdgePreset> OneEdge
    {
        get => _oneEdge;
        set => SetProperty(ref _oneEdge, value ?? OneEdgeChoiceList[3]);
    }

    /// <summary>The light's runs don't match any preset (they were edited under Advanced).</summary>
    [ObservableProperty]
    public partial bool IsCustomShape { get; private set; }

    /// <summary>Applying a preset would wipe combined segments or custom screen areas, so it waits for a confirmation.</summary>
    [ObservableProperty]
    public partial bool NeedsReapplyConfirm { get; private set; }

    [RelayCommand]
    private void ApplyShapeAndContinue()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (ShapePreset == ShapePresetKind.StripAround && PerimeterTotal <= 0)
        {
            // A strip with no segments on any side places nothing: stay on the shape step.
            return;
        }

        if ((HasGroups || HasCustomRegions || HasExcludedSegments) && !_confirmReapply)
        {
            NeedsReapplyConfirm = true;
            return;
        }

        switch (ShapePreset)
        {
            case ShapePresetKind.SideBars:
                ApplySideBarsCommand.Execute(null);
                break;
            case ShapePresetKind.OneEdge:
                ApplyEdgeCommand.Execute(OneEdge.Value.ToString());
                break;
            case ShapePresetKind.WholeScreen:
                ApplyEdgeCommand.Execute(nameof(EdgePreset.FullScreen));
                break;
            default:
                ApplyPerimeterCommand.Execute(null);
                break;
        }

        _confirmReapply = false;
        NeedsReapplyConfirm = false;
        if (device.Model.Runs.Count == 0)
        {
            return;
        }

        IsCustomShape = false;
        SetOrientationConfirmed(false);
        CurrentStep = LayoutStep.Orientation;
    }

    [RelayCommand]
    private void ConfirmApplyShape()
    {
        _confirmReapply = true;
        ApplyShapeAndContinue();
        _confirmReapply = false;
    }

    [RelayCommand]
    private void CancelApplyShape()
    {
        _confirmReapply = false;
        NeedsReapplyConfirm = false;
    }

    // ---- Step 2: orientation walk ---------------------------------------------------------------------------

    /// <summary>How long each segment stays lit during the orientation walk.</summary>
    public TimeSpan WalkStepDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The orientation walk is lighting the real light one segment at a time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WalkButtonText))]
    public partial bool IsWalkPlaying { get; private set; }

    /// <summary>The visual segment (0 = segment 1) lit by the walk right now, for the stage highlight.</summary>
    [ObservableProperty]
    public partial int? WalkVisualIndex { get; private set; }

    /// <summary>The hardware segment lit for <see cref="WalkVisualIndex"/> (after orientation and order calibration).</summary>
    [ObservableProperty]
    public partial int? WalkHardwareIndex { get; private set; }

    public string WalkButtonText => IsWalkPlaying || _walkPlayed ? "Replay walk" : "Play walk";

    /// <summary>True while <paramref name="device"/> is driven with raw frames by the identify wizard or the walk.</summary>
    public bool OwnsStaticFrame(DeviceViewModel device) =>
        SegmentCalibration?.Device == device || (IsWalkPlaying && _walkDevice == device) || _selectionLightOwner == device;

    [RelayCommand]
    private async Task PlayWalkAsync()
    {
        await StopWalkAsync();
        IsArrangeMode = false;
        IsRoomPlacementMode = false;
        if (_pendingCancelTask is { IsCompleted: false } pending)
        {
            await pending;
        }

        if (_disposed || SelectedDevice is not { } device || IsSegmentCalibrationActive || _walkCts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _walkCts = cts;
        _walkDevice = device;
        _walkPlayed = true;
        IsWalkPlaying = true;
        RequestSelectionLight();
        OnPropertyChanged(nameof(WalkButtonText));
        _walkTask = RunWalkAsync(device, cts.Token);
    }

    [RelayCommand]
    private Task StopWalkPlayback() => StopWalkAsync();

    /// <summary>Stops the orientation walk (if any), waits for it to finish and turns the test output off.</summary>
    public Task StopWalkAsync()
    {
        if (_walkCts is null)
        {
            return _walkStopTask is { IsCompleted: false } stopping ? stopping : Task.CompletedTask;
        }

        var stop = StopWalkCoreAsync();
        _walkStopTask = stop;
        return stop;
    }

    /// <summary>Cancels a running walk without waiting for it (the app is shutting down).</summary>
    internal void CancelWalk() => _walkCts?.Cancel();

    private async Task StopWalkCoreAsync()
    {
        var cts = _walkCts!;
        var task = _walkTask;
        var device = _walkDevice;
        _walkCts = null;
        _walkTask = null;
        await cts.CancelAsync();
        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts.Dispose();
        if (_walkCts is not null)
        {
            // A new walk started while this one was stopping: it owns the light now.
            return;
        }

        WalkVisualIndex = null;
        WalkHardwareIndex = null;
        IsWalkPlaying = false;
        _walkDevice = null;
        RequestSelectionLight();
        if (device is not null && _main.TestingDevice == device)
        {
            await _main.StopTestAsync();
        }
    }

    private async Task RunWalkAsync(DeviceViewModel device, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var count = Math.Max(1, device.Model.EffectiveSegmentCount);
                for (var v = 0; v < count; v++)
                {
                    ct.ThrowIfCancellationRequested();

                    // Re-read the mapping every step: Rotate, Flip and Reverse apply to the walk straight away.
                    var v2h = SelectedDevice == device ? VisualToHardware : [];
                    var hardware = v < v2h.Length && (uint)v2h[v] < (uint)count ? v2h[v] : v;
                    var frame = new Rgb[count];
                    frame[hardware] = v == 0 ? new Rgb(255, 0, 0) : Rgb.White;
                    await _main.RunStaticFrameAsync(device, frame, ct: ct);
                    ct.ThrowIfCancellationRequested();
                    WalkVisualIndex = v;
                    WalkHardwareIndex = hardware;
                    await Task.Delay(WalkStepDelay, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task ConfirmOrientationAsync()
    {
        await StopWalkAsync();
        SetOrientationConfirmed(true);
        CurrentStep = LayoutStep.ScreenAreas;
    }

    private void SetOrientationConfirmed(bool value)
    {
        _orientationConfirmed = value;
        OnPropertyChanged(nameof(IsOrientationStepDone));
    }

    // ---- Step 3: screen areas -------------------------------------------------------------------------------

    /// <summary>How far the edge presets (left, right, top, bottom) reach into the screen, 5–50 %.</summary>
    public double RegionDepthPercent
    {
        get => _regionDepthPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 5, 50);
            if (SetProperty(ref _regionDepthPercent, clamped) && !_updatingRegionSliders &&
                HasSelectedSegments && _lastEdgePreset is { } preset)
            {
                AsOneStep("area-depth", () => ApplyRegionPreset(preset));
            }
        }
    }

    /// <summary>Selected segments split the area between them (along its longer side unless set under Advanced).</summary>
    public bool IsSpreadAlongArea
    {
        get => SpreadMode != RegionSpreadAxis.Shared;
        set
        {
            if (value && SpreadMode == RegionSpreadAxis.Shared)
            {
                SpreadMode = RegionSpreadAxis.Auto;
            }
        }
    }

    /// <summary>Every selected segment samples the whole area.</summary>
    public bool IsSameArea
    {
        get => SpreadMode == RegionSpreadAxis.Shared;
        set
        {
            if (value)
            {
                SpreadMode = RegionSpreadAxis.Shared;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveStatus), nameof(FooterSaveStatus))]
    public partial string SaveStatus { get; private set; }

    public bool HasSaveStatus => SaveStatus.Length > 0;

    /// <summary>Live auto-save status shown in the pinned Step 3 footer.</summary>
    public string FooterSaveStatus => _main.IsSavePending
        ? "Saving changes…"
        : HasFooterSaveError
            ? "Couldn't save changes"
            : HasSaveStatus
                ? SaveStatus
                : "Saved automatically";

    /// <summary>True when the footer reports a failed save (an edit waiting to be saved takes its place until that save ends).</summary>
    public bool HasFooterSaveError => _main.HasSaveError && !_main.IsSavePending;

    /// <summary>Shows the runs editor, combined segments, custom area sliders and other advanced tools.</summary>
    [ObservableProperty]
    public partial bool ShowAdvanced { get; set; }

    [RelayCommand]
    private async Task SaveLayoutAsync()
    {
        var saved = await _main.FlushSaveAsync();
        SaveStatus = saved ? "Layout saved." : string.Empty;
        OnPropertyChanged(nameof(IsAreasStepDone));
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
            IsRoomPlacementMode = false;
            CurrentStep = LayoutStep.Orientation;
            return;
        }

        // The wizard lives on step 2, next to the walk; the two never drive the light at the same time.
        CurrentStep = LayoutStep.Orientation;
        IsArrangeMode = false;
        IsRoomPlacementMode = false;
        await StopWalkAsync();
        if (_pendingCancelTask is { IsCompleted: false } pending)
        {
            await pending;
        }

        if (SegmentCalibration is not null)
        {
            await CancelSegmentCalibrationAsync();
        }

        if (_disposed || SelectedDevice != device)
        {
            return;
        }

        var session = new SegmentCalibrationViewModel(_main, device, OnSegmentCalibrationClosedAsync);
        SegmentCalibration = session;
        await StopSelectionLightAsync();
        await session.StartAsync();
    }

    public async Task CancelSegmentCalibrationAsync()
    {
        // Every place that closes the identify wizard (leaving the page, switching light, starting sync, running a
        // test, removing the light) also stops the orientation walk and gives back a light showing the selection.
        await StopWalkAsync();
        await StopSelectionLightAsync();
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
        session.Dispose();
        var stopTask = _main.StopTestAsync();
        _pendingCancelTask = stopTask;
        try
        {
            await stopTask;
        }
        finally
        {
            session.Dispose();
            if (ReferenceEquals(_pendingCancelTask, stopTask))
            {
                _pendingCancelTask = null;
            }
        }
    }

    private async Task OnSegmentCalibrationClosedAsync(bool saved)
    {
        var session = SegmentCalibration;
        SegmentCalibration = null;
        session?.Dispose();
        RequestSelectionLight();
        if (saved)
        {
            // Every segment was matched on the real light: the orientation is checked.
            SetOrientationConfirmed(true);
        }

        RebuildDeviceGeometry();
        await _main.StopTestAsync();
        session?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lightCancelled = true;
        _main.VisualColorsChanged -= OnVisualColorsChanged;
        _main.SyncStateChanged -= OnSyncStateChanged;
        _main.PropertyChanged -= OnMainPropertyChanged;
        _main.Preview.PropertyChanged -= OnPreviewPropertyChanged;
        _main.SaveStateChanged -= OnSaveStateChanged;

        ClearIdleSnapshot();

        var walkCts = _walkCts;
        _walkCts = null;
        if (walkCts is not null)
        {
            walkCts.Cancel();
            walkCts.Dispose();
        }

        if (SegmentCalibration is { } session)
        {
            SegmentCalibration = null;
            session.AbortAndRestoreSnapshot();
            session.Dispose();
        }

        _lightCts.Cancel();
        _lightCts.Dispose();
    }

    [RelayCommand]
    private void SetSpreadMode(string? mode)
    {
        if (Enum.TryParse<RegionSpreadAxis>(mode, out var parsed))
        {
            SpreadMode = parsed;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSegments))]
    private void ApplyDrawnRegion(RectN region)
    {
        if (!HasSelectedSegments)
        {
            return;
        }

        _lastEdgePreset = null;
        AssignRegionToSelection(region);
    }

    [RelayCommand]
    private void ApplyRegionPreset(string? preset)
    {
        var depth = RegionDepthPercent / 100.0;
        var rect = preset switch
        {
            "LeftEdge" => new RectN(0, 0, depth, 1.0),
            "RightEdge" => new RectN(1.0 - depth, 0, depth, 1.0),
            "TopEdge" => new RectN(0, 0, 1.0, depth),
            "BottomEdge" => new RectN(0, 1.0 - depth, 1.0, depth),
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

            // Remember an edge preset so the Depth slider can re-apply it to the same selection.
            _lastEdgePreset = preset is "LeftEdge" or "RightEdge" or "TopEdge" or "BottomEdge" ? preset : null;
        }
    }

    [RelayCommand]
    private void ToggleExcludeSelection()
    {
        if (SelectedDevice is not { } device || SelectedSegments.Count == 0)
        {
            return;
        }

        var maxSegments = Math.Max(1, device.Model.EffectiveSegmentCount);
        var selected = SelectedSegments.Where(i => i >= 0 && i < maxSegments).Distinct().ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var excluded = device.Model.ExcludedSegments.Where(i => i >= 0 && i < maxSegments).ToHashSet();
        if (selected.All(excluded.Contains))
        {
            foreach (var index in selected)
            {
                excluded.Remove(index);
            }
        }
        else
        {
            foreach (var index in selected)
            {
                excluded.Add(index);
            }
        }

        device.Model.ExcludedSegments = excluded.OrderBy(i => i).ToList();
        _lastEdgePreset = null;
        NotifyCustomRegionsChanged(device);
    }

    [RelayCommand]
    private void ClearCustomRegions()
    {
        if (SelectedDevice is not { } device || device.Model.SegmentRegions.Count == 0)
        {
            return;
        }

        device.Model.SegmentRegions.Clear();
        NotifyCustomRegionsChanged(device);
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
        device.Model.ExcludedSegments.RemoveAll(selectedSet.Contains);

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

            // Slices go to segments in the order they sit on the light, so a strip counted bottom-to-top still has
            // its lowest segment take the lowest slice. Segments level with each other (a bar's front and back at the
            // same height) share a slice.
            var levels = SegmentSpread.Levels(DeviceLayout, sorted, horizontal);
            for (var i = 0; i < levels.Count; i++)
            {
                var slice = SegmentSpread.Slice(clamped, i, levels.Count, horizontal).Clamped();
                foreach (var segment in levels[i])
                {
                    device.Model.SegmentRegions.Add(new SegmentRegionMapping { SegmentIndex = segment, Area = slice });
                }
            }
        }

        device.Model.SegmentRegions.Sort((a, b) => a.SegmentIndex.CompareTo(b.SegmentIndex));
        NotifyCustomRegionsChanged(device);
    }

    private void NotifyCustomRegionsChanged(DeviceViewModel device)
    {
        if ((_pendingRoomConfirm is RoomPlacementConfirmKind.SyncSingleLight or RoomPlacementConfirmKind.ResetPosition && !HasCustomRegions) ||
            (_pendingRoomConfirm == RoomPlacementConfirmKind.SyncAllLights && !Devices.Any(d => d.Model.HasRoomTransform && d.Model.SegmentRegions.Count > 0)) ||
            (_pendingRoomConfirm == RoomPlacementConfirmKind.EnableLiveLink && !Devices.Any(d => d.Model.SegmentRegions.Count > 0)))
        {
            SetPendingRoomConfirm(RoomPlacementConfirmKind.None);
        }

        OnPropertyChanged(nameof(HasCustomRegions));
        OnPropertyChanged(nameof(HasExcludedSegments));
        OnPropertyChanged(nameof(IsSelectionExcluded));
        OnPropertyChanged(nameof(ToggleExcludeButtonText));
        OnPropertyChanged(nameof(SyncZonesConfirmText));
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
            var gap = Math.Clamp((int)(PerimeterBottomGap ?? 0), 0, (int)(PerimeterBottom ?? 0));
            var excluded = LayoutBuilder.PerimeterBottomGapSegments(runs, gap);
            SetRuns(device, runs, excluded);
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
            if (group.HasMembers)
            {
                group.Members = group.Members!.Select(m => total - 1 - m).ToList();
                group.NormalizeMembers();
            }
            else
            {
                group.Start = total - group.Start - group.Count;
            }
        }

        device.Model.Groups.RemoveAll(g => g.Start < 0 || g.Start + g.Count > total);
        device.Model.Groups.Sort((a, b) => a.Start.CompareTo(b.Start));
        device.Model.SegmentRegions.Clear();
        if (device.Model.ExcludedSegments.Count > 0)
        {
            device.Model.ExcludedSegments = device.Model.ExcludedSegments
                .Select(i => total - 1 - i)
                .Where(i => i >= 0 && i < total)
                .Distinct()
                .OrderBy(i => i)
                .ToList();
        }
        RebuildRuns();
        RebuildDeviceGeometry();
        _main.NotifyDeviceChanged(device);
    }

    /// <summary>Re-reads the selected light's runs and physical geometry (after they were changed elsewhere).</summary>
    public void Refresh()
    {
        RebuildRuns();
        RebuildDeviceGeometry();
        SyncRegionSlidersFromSelection();
        DetectShapePreset();
        RequestIdleSnapshot();
    }

    [RelayCommand]
    private void RefreshPreviewSnapshot() => RequestIdleSnapshot(force: true);

    private bool IsEligibleForIdleSnapshot() =>
        !_disposed &&
        _main.CurrentPage == AppPage.Layout &&
        _main.IsWindowVisible &&
        HasSelection &&
        IsScreenAreasStep &&
        IsStageScreen &&
        !_main.IsScreenSyncActive;

    internal void RequestIdleSnapshot(bool force = false)
    {
        if (!IsEligibleForIdleSnapshot())
        {
            ClearIdleSnapshot();
            return;
        }

        if (!force && (_idleSnapshot is not null || _isCapturingSnapshot))
        {
            return;
        }

        CancelPendingSnapshot();
        var version = ++_snapshotRequestVersion;
        var cts = new CancellationTokenSource();
        _snapshotCts = cts;
        _isCapturingSnapshot = true;

        var settings = _main.Host.Config.Capture.Clone();
        _ = CaptureIdleSnapshotAsync(settings, version, cts);
    }

    internal void ClearIdleSnapshot()
    {
        _snapshotRequestVersion++;
        CancelPendingSnapshot();
        _isCapturingSnapshot = false;
        if (_idleSnapshot is not null)
        {
            _idleSnapshot = null;
            OnPropertyChanged(nameof(StageFrame));
            OnPropertyChanged(nameof(StageAspectRatio));
        }
    }

    private void CancelPendingSnapshot()
    {
        var previous = _snapshotCts;
        _snapshotCts = null;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    private async Task CaptureIdleSnapshotAsync(CaptureSettings settings, int version, CancellationTokenSource cts)
    {
        ScreenFrame? captured = null;
        var token = cts.Token;
        try
        {
            captured = await Task.Run(() => CaptureOneFrame(settings, token));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _main.Host.Log.Warn(Source, "Couldn't capture idle preview snapshot", ex);
        }

        void Apply()
        {
            if (_disposed || version != _snapshotRequestVersion)
            {
                return;
            }

            if (ReferenceEquals(_snapshotCts, cts))
            {
                _snapshotCts = null;
                cts.Dispose();
            }

            _isCapturingSnapshot = false;
            if (!IsEligibleForIdleSnapshot())
            {
                ClearIdleSnapshot();
                return;
            }

            if (captured is not null)
            {
                _idleSnapshot = captured;
                OnPropertyChanged(nameof(StageFrame));
                OnPropertyChanged(nameof(StageAspectRatio));
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Apply();
        }
        else
        {
            Dispatcher.UIThread.Post(Apply);
        }
    }

    private ScreenFrame? CaptureOneFrame(CaptureSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var capture = _main.Host.Platform.Capture.Create(settings);

        const int totalBudgetMs = 400;
        const int attemptTimeoutMs = 80;
        var deadline = Environment.TickCount64 + totalBudgetMs;

        while (!ct.IsCancellationRequested)
        {
            var remaining = (int)(deadline - Environment.TickCount64);
            var timeout = Math.Clamp(remaining, 1, attemptTimeoutMs);
            var frame = capture.CaptureFrame(timeout);
            if (frame is not null)
            {
                var length = checked(frame.Width * frame.Height * 4);
                var copy = new byte[length];
                Buffer.BlockCopy(frame.Bgra, 0, copy, 0, length);
                return new ScreenFrame(frame.Width, frame.Height, copy, frame.Sequence);
            }

            if (Environment.TickCount64 >= deadline)
            {
                break;
            }
        }

        return null;
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_main.IsScreenSyncActive)
        {
            if (e.PropertyName == nameof(PreviewState.AspectRatio) && _idleSnapshot is null)
            {
                OnPropertyChanged(nameof(StageAspectRatio));
            }

            return;
        }

        if (e.PropertyName == nameof(PreviewState.Frame))
        {
            OnPropertyChanged(nameof(StageFrame));
        }
        else if (e.PropertyName == nameof(PreviewState.AspectRatio))
        {
            OnPropertyChanged(nameof(StageAspectRatio));
        }
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsScreenSyncActive))
        {
            HandleScreenSyncStateChanged();
        }
    }

    private void OnSyncStateChanged()
    {
        RequestSelectionLight();
        HandleScreenSyncStateChanged();
    }

    private void HandleScreenSyncStateChanged()
    {
        OnPropertyChanged(nameof(ShowRefreshSnapshotButton));
        if (_main.IsScreenSyncActive)
        {
            ClearIdleSnapshot();
            OnPropertyChanged(nameof(StageFrame));
            OnPropertyChanged(nameof(StageAspectRatio));
        }
        else
        {
            OnPropertyChanged(nameof(StageFrame));
            OnPropertyChanged(nameof(StageAspectRatio));
            RequestIdleSnapshot();
        }
    }

    internal void OnDeviceModelChanged(DeviceViewModel device)
    {
        // Every layout change comes through here, so every one of them can be undone.
        ObserveLayout(device);
        OnPropertyChanged(nameof(CanSyncAllLights));
        if (device == SelectedDevice)
        {
            SaveStatus = string.Empty;
            RebuildDeviceGeometry();
            UpdateSummary();
            SyncRegionSlidersFromSelection();
            OnPropertyChanged(nameof(HasCustomRegions));
            OnPropertyChanged(nameof(HasExcludedSegments));
            OnPropertyChanged(nameof(IsSelectionExcluded));
            OnPropertyChanged(nameof(ToggleExcludeButtonText));
            NotifyRoomPlacement();
        }
    }

    bool IRunGrouping.IsGrouped(int start, int count) =>
        SelectedDevice?.Model.Groups.Any(g => !g.HasMembers && g.Start == start && g.Count == count) ?? false;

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
            device.Model.Groups.RemoveAll(g => !g.HasMembers && g.Start == start && g.Count == count);
        }

        GroupStatus = string.Empty;
        OnGroupsChanged(device);
    }

    private void OnVisualColorsChanged() => OnPropertyChanged(nameof(SelectedDeviceVisualColors));

    /// <summary>
    /// Saves a change to the light's drawing or wiring. Telling the app rebuilds the drawing too (through
    /// <see cref="OnDeviceModelChanged"/>), so it is done once rather than again here.
    /// </summary>
    private void CommitCalibrationChange(DeviceViewModel device) => _main.NotifyDeviceChanged(device);

    private void RebuildDeviceGeometry()
    {
        if (SelectedDevice is not { } device)
        {
            DeviceLayout = null;
            VisualToHardware = [];
            RefreshArrangeLayout();
            RebuildSegmentGroupIds();
            NotifyArrangeGrid();
            OnPropertyChanged(nameof(CalibrationSummary));
            OnPropertyChanged(nameof(SelectionSummary));
            return;
        }

        var layout = DeviceGeometryBuilder.Build(device.Model);
        DeviceLayout = layout;
        VisualToHardware = device.Model.Calibration.ResolveVisualToHardware(layout);
        RefreshArrangeLayout();
        _selectedSegments = NormalizeSelection(_selectedSegments);
        OnPropertyChanged(nameof(SelectedSegments));
        OnPropertyChanged(nameof(HasSelectedSegments));
        OnPropertyChanged(nameof(SelectionSummary));
        ShowSelectionAsRanges();
        RebuildSegmentGroupIds();
        NotifyArrangeGrid();
        OnPropertyChanged(nameof(CalibrationSummary));
        OnPropertyChanged(nameof(SupportsOrientationToggle));
        OnPropertyChanged(nameof(IsOrientationVertical));
        OnPropertyChanged(nameof(IsOrientationHorizontal));
        OnPropertyChanged(nameof(HasCustomRegions));
        OnPropertyChanged(nameof(HasExcludedSegments));
        OnPropertyChanged(nameof(HasCustomArrangement));
        NotifySelectionTools();
    }

    private int[] NormalizeSelection(IReadOnlyList<int>? raw)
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

        _lastEdgePreset = null;
        var x = Math.Clamp(_regionXPercent / 100.0, 0, 0.99);
        var y = Math.Clamp(_regionYPercent / 100.0, 0, 0.99);
        var w = Math.Clamp(_regionWPercent / 100.0, 0.01, 1.0 - x);
        var h = Math.Clamp(_regionHPercent / 100.0, 0.01, 1.0 - y);
        AsOneStep("area-sliders", () => AssignRegionToSelection(new RectN(x, y, w, h).Clamped()));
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

    private void SelectGroup(GroupViewModel group)
    {
        var count = DeviceLayout?.Nodes.Count ?? 0;
        SelectedSegments = Enumerable.Range(0, count).Where(group.Model.Contains).ToArray();
    }

    private void OnGroupsChanged(DeviceViewModel device)
    {
        OnPropertyChanged(nameof(CanSplitSelection));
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
                Groups.Add(new GroupViewModel(group, Separate, SelectGroup));
            }
        }

        OnPropertyChanged(nameof(HasGroups));
    }

    private void SetRuns(DeviceViewModel device, List<SegmentRun> runs, List<int>? excludedSegments = null)
    {
        device.Model.Runs = runs;
        device.Model.Groups.Clear();
        device.Model.SegmentRegions.Clear();
        device.Model.ExcludedSegments = excludedSegments is { Count: > 0 } ? [.. excludedSegments] : [];
        RebuildRuns();

        // Rebuilds the drawing, the summary and the sliders (OnDeviceModelChanged).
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

    /// <summary>
    /// Picks the step 1 preset that matches the selected light's runs (reading a strip's side counts, start corner
    /// and direction back), so the shape step shows what the light already uses.
    /// </summary>
    private void DetectShapePreset()
    {
        if (SelectedDevice is not { } device)
        {
            IsCustomShape = false;
            return;
        }

        var runs = device.Model.Runs;
        var custom = false;
        if (runs.Count == 0)
        {
            ShapePreset = ShapePresetKind.StripAround;
        }
        else if (runs.Count == 1 && runs[0].Edge is EdgePreset.Left or EdgePreset.Top or EdgePreset.Right or EdgePreset.Bottom)
        {
            ShapePreset = ShapePresetKind.OneEdge;
            OneEdge = OneEdgeChoiceList.First(c => c.Value == runs[0].Edge);
        }
        else if (runs.Count == 1 && runs[0].Edge == EdgePreset.FullScreen)
        {
            ShapePreset = ShapePresetKind.WholeScreen;
        }
        else if (runs.Count == 2 && runs.Any(r => r.Edge == EdgePreset.Left) && runs.Any(r => r.Edge == EdgePreset.Right))
        {
            ShapePreset = ShapePresetKind.SideBars;
        }
        else if (runs.Count >= 3 && runs.Count <= 4 &&
                 runs.All(r => r.Edge is EdgePreset.Left or EdgePreset.Top or EdgePreset.Right or EdgePreset.Bottom) &&
                 runs.Select(r => r.Edge).Distinct().Count() == runs.Count)
        {
            ShapePreset = ShapePresetKind.StripAround;
            custom = !ReadPerimeterFromRuns(runs);
        }
        else
        {
            ShapePreset = ShapePresetKind.StripAround;
            custom = true;
        }

        IsCustomShape = custom;
    }

    /// <summary>Fills the strip settings from runs made by <see cref="LayoutBuilder.Perimeter"/>; false when they don't match one.</summary>
    private bool ReadPerimeterFromRuns(List<SegmentRun> runs)
    {
        int Count(EdgePreset edge) => runs.Where(r => r.Edge == edge).Sum(r => r.Count);
        var left = Count(EdgePreset.Left);
        var top = Count(EdgePreset.Top);
        var right = Count(EdgePreset.Right);
        var bottom = Count(EdgePreset.Bottom);
        SetPerimeterCounts(left, top, right, bottom);

        var gap = 0;
        if (SelectedDevice is { } device && device.Model.ExcludedSegments is { Count: > 0 } excluded && excluded.Count <= bottom)
        {
            var normalized = excluded.Where(i => i >= 0).Distinct().OrderBy(i => i).ToList();
            if (normalized.Count > 0 && normalized.Count <= bottom &&
                LayoutBuilder.PerimeterBottomGapSegments(runs, normalized.Count).SequenceEqual(normalized))
            {
                gap = normalized.Count;
            }
        }

        SetPerimeterBottomGap(gap);

        foreach (var corner in Choices.Corners)
        {
            foreach (var clockwise in new[] { true, false })
            {
                var expected = LayoutBuilder.Perimeter(left, top, right, bottom, corner.Value, clockwise);
                if (expected.Count == runs.Count && expected.Zip(runs).All(p =>
                        p.First.Start == p.Second.Start && p.First.Count == p.Second.Count &&
                        p.First.Edge == p.Second.Edge && p.First.Reverse == p.Second.Reverse &&
                        MatchesPerimeterSpan(p.Second, top > 0, bottom > 0)))
                {
                    PerimeterStart = corner;
                    PerimeterClockwise = clockwise;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesPerimeterSpan(SegmentRun run, bool hasTop, bool hasBottom)
    {
        const double tolerance = 0.0001;
        // Legacy full-span saved runs (From = 0, To = 1) and horizontal runs.
        if (run.From <= tolerance && run.To >= 1 - tolerance)
        {
            return true;
        }

        if (run.Edge is EdgePreset.Left or EdgePreset.Right)
        {
            var expectedFrom = hasTop ? run.Depth : 0;
            var expectedTo = hasBottom ? 1 - run.Depth : 1;
            return Math.Abs(run.From - expectedFrom) <= tolerance &&
                   Math.Abs(run.To - expectedTo) <= tolerance;
        }

        return false;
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

        SetPerimeterCounts(left, top, right, bottom);
        SetPerimeterBottomGap(0);
    }

    private void SetPerimeterCounts(int left, int top, int right, int bottom)
    {
        _perimeterLeft = left;
        _perimeterTop = top;
        _perimeterRight = right;
        _perimeterBottom = bottom;
        OnPropertyChanged(nameof(PerimeterLeft));
        OnPropertyChanged(nameof(PerimeterTop));
        OnPropertyChanged(nameof(PerimeterRight));
        OnPropertyChanged(nameof(PerimeterBottom));
        ClampPerimeterBottomGap();
        OnPropertyChanged(nameof(PerimeterTotal));
        OnPropertyChanged(nameof(PerimeterTotalText));
    }

    private void SetPerimeterBottomGap(int gap)
    {
        _perimeterBottomGap = Math.Clamp(gap, 0, (int)PerimeterBottomGapMax);
        OnPropertyChanged(nameof(PerimeterBottomGapMax));
        OnPropertyChanged(nameof(PerimeterBottomGap));
        OnPropertyChanged(nameof(PerimeterTotalText));
    }

    private void ClampPerimeterBottomGap()
    {
        OnPropertyChanged(nameof(PerimeterBottomGapMax));
        var clamped = Math.Clamp(_perimeterBottomGap ?? 0, 0, PerimeterBottomGapMax);
        if (_perimeterBottomGap != clamped)
        {
            _perimeterBottomGap = clamped;
            OnPropertyChanged(nameof(PerimeterBottomGap));
        }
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
        OnPropertyChanged(nameof(HasExcludedSegments));
        OnPropertyChanged(nameof(IsSelectionExcluded));
        OnPropertyChanged(nameof(ToggleExcludeButtonText));
        OnPropertyChanged(nameof(PerimeterTotalText));
        OnPropertyChanged(nameof(IsShapeStepDone));
        OnPropertyChanged(nameof(IsAreasStepDone));
    }

    private void OnRunChanged(DeviceViewModel device)
    {
        foreach (var run in device.Model.Runs)
        {
            ClearConflictingSegmentRegions(device, run.Start, run.Count);
        }

        // Rebuilds the drawing, the summary and the sliders (OnDeviceModelChanged).
        _main.NotifyDeviceChanged(device);
    }

    private void UpdateSummary()
    {
        if (SelectedDevice is not { } device)
        {
            MappingSummary = string.Empty;
            HasMappingWarning = false;
            UnplacedSegments = [];
            ExcludedSegments = [];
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
        int[] excluded =
        [
            .. device.Model.ExcludedSegments
                .Where(i => i >= 0 && i < count)
                .Distinct()
                .OrderBy(i => i),
        ];
        var excludedSet = excluded.ToHashSet();
        ExcludedSegments = excluded;

        int[] unplaced = count == 1
            ? (resolvedZones.Any(z => z is not null) || excludedSet.Contains(0) ? [] : [0])
            : [.. Enumerable.Range(0, count).Where(i => !excludedSet.Contains(i) && (i >= resolvedZones.Length || resolvedZones[i] is null))];
        UnplacedSegments = unplaced;
        var unmapped = SegmentGroups.Ranges(unplaced);
        var overlapping = SegmentGroups.Ranges(Enumerable.Range(0, count).Where(i => covered[i] > 1 && !customSet.Contains(i) && !excludedSet.Contains(i)));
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

        var excludedRanges = excludedSet.Count > 0 ? SegmentGroups.Ranges(excludedSet.OrderBy(i => i)) : string.Empty;
        HasMappingWarning = problems.Count > 0;
        if (problems.Count > 0)
        {
            MappingSummary = excludedRanges.Length > 0
                ? $"{string.Join(" ", problems)} {(excludedSet.Count == 1 ? $"Segment {excludedRanges} is" : $"Segments {excludedRanges} are")} turned off."
                : string.Join(" ", problems);
        }
        else if (excludedSet.Count > 0)
        {
            MappingSummary = count == 1
                ? "This light is turned off."
                : excludedSet.Count == count
                    ? $"All {count} segments are turned off."
                    : $"{count - excludedSet.Count} of {count} segments are placed; {(excludedSet.Count == 1 ? $"segment {excludedRanges} is" : $"segments {excludedRanges} are")} turned off.";
        }
        else
        {
            MappingSummary = count == 1 ? "The light's colour is the average of its area." : $"All {count} segments are placed.";
        }
    }

    private bool SetPerimeter(ref decimal? field, decimal? value)
    {
        if (SetProperty(ref field, Math.Clamp(value ?? 0, 0, 255)))
        {
            OnPropertyChanged(nameof(PerimeterTotal));
            OnPropertyChanged(nameof(PerimeterTotalText));
            return true;
        }

        return false;
    }
}

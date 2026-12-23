using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Controls;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>
/// The Layout page's arranging tools (the grid, lines in number order, mirroring and turning, repeating a bar's shape
/// for the next one, placing segments by lighting them one at a time), picking segments by number, and undo and redo
/// for every layout change.
/// </summary>
public sealed partial class LayoutPageViewModel
{
    private const string NudgeStep = "nudge";
    private const string PlacingStep = "placing";

    private readonly Dictionary<string, LayoutHistory> _histories = new(StringComparer.Ordinal);
    private string? _undoMergeKey;
    private long _nextUndoGroupId;
    private long? _activeUndoGroupId;
    private long? _lastBulkUndoGroupId;
    private string _segmentRangeText = string.Empty;
    private IReadOnlyList<int> _segmentGroupIds = [];
    private IReadOnlyList<int> _unplacedSegments = [];
    private IReadOnlyList<int> _excludedSegments = [];

    // Placing by lighting: the segments still to place, and what each step changed so Back can put it back.
    private List<int> _placeQueue = [];
    private int _placePosition;
    private int _placedCount;
    private readonly Stack<PlacementStep> _placeSteps = new();
    private (int Column, int Row)? _previousPlacedCell;
    private (int Column, int Row)? _lastPlacedCell;

    /// <summary>One placement: the node and where it was, the node it swapped with (or -1), and the cells placed before.</summary>
    private readonly record struct PlacementStep(
        int Node,
        RectN? Before,
        int Other,
        RectN? OtherBefore,
        (int Column, int Row)? PreviousCell,
        (int Column, int Row)? LastCell);

    // ---- Undo and redo ----------------------------------------------------------------------------------------

    /// <summary>The selected light's last layout change (or last bulk room sync) can be undone (Ctrl+Z).</summary>
    public bool CanUndo => CanStepHistory && (
        (_histories.TryGetValue(SelectedDevice!.Id, out var history) && history.CanUndo) ||
        (_lastBulkUndoGroupId is long groupId && HasGroupedHistoryStep(groupId, undo: true)));

    /// <summary>An undone change can be made again (Ctrl+Y).</summary>
    public bool CanRedo => CanStepHistory && (
        (_histories.TryGetValue(SelectedDevice!.Id, out var history) && history.CanRedo) ||
        (_lastBulkUndoGroupId is long groupId && HasGroupedHistoryStep(groupId, undo: false)));

    private bool CanStepHistory => SelectedDevice is not null && !IsPickingPoints && !IsSegmentCalibrationActive;

    [RelayCommand]
    private void Undo() => StepHistory(undo: true);

    [RelayCommand]
    private void Redo() => StepHistory(undo: false);

    private void StepHistory(bool undo)
    {
        if (!CanStepHistory || SelectedDevice is not { } device)
        {
            return;
        }

        var history = HistoryOf(device);
        var selectedGroupId = undo ? history.PeekUndoGroupId() : history.PeekRedoGroupId();
        var groupId = selectedGroupId
            ?? (!(undo ? history.CanUndo : history.CanRedo) && _lastBulkUndoGroupId is long bulkId && HasGroupedHistoryStep(bulkId, undo)
                ? bulkId
                : (long?)null);

        List<DeviceViewModel> changedDevices = [];
        if (groupId is long gid)
        {
            foreach (var candidate in Devices)
            {
                if (_histories.TryGetValue(candidate.Id, out var h) &&
                    (undo ? h.PeekUndoGroupId() : h.PeekRedoGroupId()) == gid &&
                    (undo ? h.Undo(candidate.Model) : h.Redo(candidate.Model)))
                {
                    changedDevices.Add(candidate);
                }
            }
        }
        else if (undo ? history.Undo(device.Model) : history.Redo(device.Model))
        {
            changedDevices.Add(device);
        }

        if (changedDevices.Count == 0)
        {
            NotifyHistory();
            return;
        }

        _lastEdgePreset = null;
        NeedsSyncZonesConfirm = false;
        SyncZonesStatus = string.Empty;

        // The runs, merged segments and arrangement are new objects now: rebuild everything that shows them.
        RebuildRuns();
        DetectShapePreset();
        OnPropertyChanged(nameof(CalibrationSummary));
        OnPropertyChanged(nameof(HasCustomArrangement));
        NotifyRoomPlacement();
        ArrangeStatus = undo ? "Undid the last change." : "Made the change again.";
        foreach (var changed in changedDevices)
        {
            _main.NotifyDeviceChanged(changed);
        }

        NotifyHistory();
    }

    private bool HasGroupedHistoryStep(long groupId, bool undo)
    {
        foreach (var candidate in Devices)
        {
            if (_histories.TryGetValue(candidate.Id, out var h) &&
                (undo ? h.PeekUndoGroupId() : h.PeekRedoGroupId()) == groupId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The light's history, started from its layout as it is now the first time it is asked for.</summary>
    private LayoutHistory HistoryOf(DeviceViewModel device)
    {
        if (!_histories.TryGetValue(device.Id, out var history))
        {
            history = new LayoutHistory();
            history.Reset(device.Model);
            _histories[device.Id] = history;
        }

        return history;
    }

    /// <summary>Looks at a light's layout after it changed, so the change can be undone.</summary>
    private void ObserveLayout(DeviceViewModel device)
    {
        var changed = HistoryOf(device).Observe(device.Model, _undoMergeKey, _activeUndoGroupId);
        if (changed && _activeUndoGroupId is null && device == SelectedDevice)
        {
            _lastBulkUndoGroupId = null;
        }

        if (device == SelectedDevice || _activeUndoGroupId is not null)
        {
            NotifyHistory();
        }
    }

    /// <summary>Runs a multi-device mutation under a single grouped undo id so Ctrl+Z/Ctrl+Y step all affected lights together.</summary>
    private void AsGroupedStep(Action change)
    {
        var previous = _activeUndoGroupId;
        var groupId = ++_nextUndoGroupId;
        _activeUndoGroupId = groupId;
        try
        {
            change();
        }
        finally
        {
            _activeUndoGroupId = previous;
        }

        if (HasGroupedHistoryStep(groupId, undo: true))
        {
            _lastBulkUndoGroupId = groupId;
        }

        NotifyHistory();
    }

    /// <summary>Makes <paramref name="change"/>, and the changes right before it made with the same key, one undo step.</summary>
    private void AsOneStep(string key, Action change)
    {
        var previous = _undoMergeKey;
        _undoMergeKey = key;
        try
        {
            change();
        }
        finally
        {
            _undoMergeKey = previous;
        }
    }

    /// <summary>The next change is an undo step of its own (another selection was picked, so it is another edit).</summary>
    private void BreakUndoStep()
    {
        if (SelectedDevice is { } device && _histories.TryGetValue(device.Id, out var history))
        {
            history.BreakMerge();
        }
    }

    private void NotifyHistory()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private void ForgetRemovedHistories()
    {
        foreach (var id in _histories.Keys.Where(id => !Devices.Any(d => d.Id == id)).ToList())
        {
            _histories.Remove(id);
        }
    }

    // ---- The arranging grid -----------------------------------------------------------------------------------

    /// <summary>Dragged tiles land on whole grid cells. Off: they go exactly where they are dropped.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridExpanderHeader))]
    public partial bool SnapToGrid { get; set; }

    private ArrangeGrid? CurrentGrid
    {
        get
        {
            if (SelectedDevice?.Model.CustomLayout is { Nodes.Count: > 0 } custom)
            {
                return custom.Grid;
            }

            if (IsArrangeMode && DeviceLayout is { Nodes.Count: > 0 } layout)
            {
                return CustomSegmentLayout.FromLayout(layout).Grid;
            }

            return null;
        }
    }

    /// <summary>Columns of the arranging grid (0 when the light isn't arranged by hand).</summary>
    public int ArrangeGridColumns => CurrentGrid?.Columns ?? 0;

    /// <summary>Rows of the arranging grid (0 when the light isn't arranged by hand).</summary>
    public int ArrangeGridRows => CurrentGrid?.Rows ?? 0;

    /// <summary>"20 × 13": the grid's columns and rows.</summary>
    public string GridSizeText => CurrentGrid is { } grid ? $"{grid.Columns} × {grid.Rows}" : string.Empty;

    /// <summary>"Grid (Snap on · 18×12)": compact summary shown in the Grid expander header.</summary>
    public string GridExpanderHeader => CurrentGrid is { } grid
        ? $"Grid ({(SnapToGrid ? "Snap on" : "Snap off")} · {grid.Columns}×{grid.Rows})"
        : "Grid";

    /// <summary>Smaller cells, for small segments or more of them.</summary>
    [RelayCommand]
    private void FinerGrid() => ResizeGrid(finer: true);

    /// <summary>Bigger cells, easier to hit.</summary>
    [RelayCommand]
    private void CoarserGrid() => ResizeGrid(finer: false);

    private void ResizeGrid(bool finer)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        int rows;
        if (device.Model.CustomLayout is { } existing)
        {
            rows = existing.Grid.Rows;
        }
        else if (DeviceLayout is { } layout)
        {
            rows = CustomSegmentLayout.AutoGridRows(layout.Nodes.Count);
        }
        else
        {
            return;
        }

        var next = finer
            ? Math.Max(rows + 1, (int)Math.Round(rows * 1.25))
            : Math.Min(rows - 1, (int)Math.Round(rows / 1.25));
        next = Math.Clamp(next, CustomSegmentLayout.MinGridRows, CustomSegmentLayout.MaxGridRows);
        if (next == rows || EditableArrangement() is not { } custom)
        {
            return;
        }

        custom.GridRows = next;
        ArrangeStatus = $"The grid has {custom.Grid.Columns} × {custom.Grid.Rows} cells now.";
        CommitCalibrationChange(device);
    }

    private void NotifyArrangeGrid()
    {
        OnPropertyChanged(nameof(ArrangeGridColumns));
        OnPropertyChanged(nameof(ArrangeGridRows));
        OnPropertyChanged(nameof(GridSizeText));
        OnPropertyChanged(nameof(GridExpanderHeader));
    }

    // ---- Arranging tools --------------------------------------------------------------------------------------

    /// <summary>What the last arranging tool did, or how to use it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArrangeStatus), nameof(ArrangeFooterText))]
    public partial string ArrangeStatus { get; private set; }

    public bool HasArrangeStatus => ArrangeStatus.Length > 0;

    /// <summary>Two or more segments are selected, for the tools that lay out, mirror or repeat several.</summary>
    public bool HasSeveralSelected => SelectedSegments.Count >= 2;

    /// <summary>
    /// Lays the selected segments out in a line of grid cells in number order, running the given way (a
    /// <see cref="ArrangeDirection"/> name): the quickest way to set up a bar or one side of one.
    /// </summary>
    [RelayCommand]
    private void ArrangeInLine(string? direction)
    {
        if (!Enum.TryParse<ArrangeDirection>(direction, out var way) || !Enum.IsDefined(way) || SelectedSegments.Count < 2 ||
            EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        custom.ArrangeInLine(SelectedSegments, way);
        ArrangeStatus = $"Segments {SegmentGroups.Ranges(SelectedSegments)} run {Describe(way)} now.";
        CommitCalibrationChange(device);
    }

    /// <summary>Mirrors the selected segments left to right ("Horizontal") or top to bottom ("Vertical").</summary>
    [RelayCommand]
    private void MirrorSelection(string? axis)
    {
        if (SelectedSegments.Count < 2 || EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        var horizontal = !string.Equals(axis, "Vertical", StringComparison.OrdinalIgnoreCase);
        custom.Mirror(SelectedSegments, horizontal);
        ArrangeStatus = horizontal ? "Mirrored left to right." : "Mirrored top to bottom.";
        CommitCalibrationChange(device);
    }

    /// <summary>Turns the selected segments a quarter turn clockwise: a row becomes a column.</summary>
    [RelayCommand]
    private void TurnSelection()
    {
        if (SelectedSegments.Count == 0 || EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        custom.Rotate90(SelectedSegments);
        ArrangeStatus = "Turned a quarter turn clockwise.";
        CommitCalibrationChange(device);
    }

    /// <summary>
    /// Gives the selected segments (or all of them, with none selected) a grid cell each, nearest where they are. When
    /// they sit closer together than the grid's cells (a long strip), the grid gets finer first so they keep their lines.
    /// </summary>
    [RelayCommand]
    private void TidyToGrid()
    {
        if (EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        IReadOnlyList<int> nodes = SelectedSegments.Count > 0 ? SelectedSegments : Enumerable.Range(0, count).ToArray();
        var rows = custom.RowsToFit(nodes);
        var finer = rows > custom.Grid.Rows;
        if (finer)
        {
            custom.GridRows = rows;
        }

        custom.FitToGrid(nodes, count);
        ArrangeStatus = (SelectedSegments.Count > 0
            ? "The selected segments sit in grid cells of their own now."
            : "Every segment sits in a grid cell of its own now.") +
            (finer ? $" The grid got finer ({custom.Grid.Columns} × {custom.Grid.Rows}) to keep them in line." : string.Empty);
        CommitCalibrationChange(device);
    }

    /// <summary>
    /// Lays out the segments after the selected ones the same way, beside them (a second bar wired like the first),
    /// and selects them, so pressing again does the next ones.
    /// </summary>
    [RelayCommand]
    private void RepeatShape()
    {
        if (SelectedDevice is not { } device || SelectedSegments.Count == 0 || (device.Model.CustomLayout is null && DeviceLayout is null))
        {
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var source = SelectedSegments.Where(i => (uint)i < (uint)count).Distinct().Order().ToArray();
        if (source.Length == 0)
        {
            ArrangeStatus = "There are no segments after these to lay out the same way.";
            return;
        }

        var offset = source[^1] - source[0] + 1;
        if (!source.Any(i => i + offset < count))
        {
            ArrangeStatus = "There are no segments after these to lay out the same way.";
            return;
        }

        if (EditableArrangement() is not { } custom)
        {
            return;
        }

        var targets = custom.RepeatShape(source);
        var moved = targets.Where(i => i < count).ToArray();
        if (moved.Length == 0)
        {
            ArrangeStatus = "There are no segments after these to lay out the same way.";
            return;
        }

        ArrangeStatus = $"Segments {SegmentGroups.Ranges(moved)} are laid out like {SegmentGroups.Ranges(source)} now. Press again for the next ones.";
        CommitCalibrationChange(device);
        SelectedSegments = moved;
    }

    private static string Describe(ArrangeDirection way) => way switch
    {
        ArrangeDirection.RightToLeft => "right to left",
        ArrangeDirection.TopToBottom => "top to bottom",
        ArrangeDirection.BottomToTop => "bottom to top",
        _ => "left to right",
    };

    // ---- Picking segments by number and by state --------------------------------------------------------------

    /// <summary>The selection as segment numbers ("1–6, 9"); typing numbers here and pressing Select picks them.</summary>
    public string SegmentRangeText
    {
        get => _segmentRangeText;
        set
        {
            if (SetProperty(ref _segmentRangeText, value ?? string.Empty))
            {
                RangeError = string.Empty;
            }
        }
    }

    /// <summary>Why the typed segment numbers couldn't be picked, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRangeError))]
    public partial string RangeError { get; private set; }

    public bool HasRangeError => RangeError.Length > 0;

    /// <summary>Selects the segments typed in <see cref="SegmentRangeText"/>, like "1-6, 9" or "12 to 15".</summary>
    [RelayCommand]
    private void SelectRange()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var count = DeviceLayout?.Nodes.Count ?? Math.Max(1, device.Model.EffectiveSegmentCount);
        if (!SegmentGroups.TryParseRanges(SegmentRangeText, count, out var segments, out var error))
        {
            RangeError = error;
            return;
        }

        SelectedSegments = segments;
        ShowSelectionAsRanges();
    }

    /// <summary>Shows the selection in the segment-number box (unless it already says the same).</summary>
    private void ShowSelectionAsRanges()
    {
        var text = SelectedSegments.Count == 0 ? string.Empty : SegmentGroups.Ranges(SelectedSegments);
        if (SetProperty(ref _segmentRangeText, text, nameof(SegmentRangeText)))
        {
            RangeError = string.Empty;
        }
    }

    /// <summary>Segments with no screen area to follow: they stay dark until they get one.</summary>
    public IReadOnlyList<int> UnplacedSegments
    {
        get => _unplacedSegments;
        private set
        {
            if (!_unplacedSegments.SequenceEqual(value))
            {
                _unplacedSegments = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasUnplacedSegments));
                OnPropertyChanged(nameof(SelectUnplacedText));
            }
        }
    }

    public bool HasUnplacedSegments => _unplacedSegments.Count > 0;

    public string SelectUnplacedText => $"Unplaced ({_unplacedSegments.Count})";

    /// <summary>Selects the segments that have no screen area yet, ready to give them one.</summary>
    [RelayCommand]
    private void SelectUnplaced()
    {
        if (_unplacedSegments.Count > 0)
        {
            SelectedSegments = _unplacedSegments;
        }
    }

    /// <summary>Segments kept turned off (blackout) in Screen Sync and Ambient modes.</summary>
    public IReadOnlyList<int> ExcludedSegments
    {
        get => _excludedSegments;
        private set
        {
            if (!_excludedSegments.SequenceEqual(value))
            {
                _excludedSegments = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasExcludedSegments));
                OnPropertyChanged(nameof(SelectExcludedText));
            }
        }
    }

    public string SelectExcludedText => $"Turned off ({_excludedSegments.Count})";

    /// <summary>Selects all turned-off (blackout) segments so the user can inspect or re-enable them.</summary>
    [RelayCommand]
    private void SelectExcluded()
    {
        if (_excludedSegments.Count > 0)
        {
            SelectedSegments = _excludedSegments;
        }
    }

    /// <summary>For each segment (by visual index), the merged group it belongs to (in the order they are listed), or -1.</summary>
    public IReadOnlyList<int> SegmentGroupIds => _segmentGroupIds;

    private void RebuildSegmentGroupIds()
    {
        var count = DeviceLayout?.Nodes.Count ?? 0;
        int[] ids = [];
        if (SelectedDevice is { } device && count > 0 && device.Model.Groups.Count > 0)
        {
            ids = new int[count];
            Array.Fill(ids, -1);
            var next = 0;
            foreach (var group in device.Model.Groups.OrderBy(g => g.Start))
            {
                var used = false;
                for (var i = 0; i < count; i++)
                {
                    if (ids[i] < 0 && group.Contains(i))
                    {
                        ids[i] = next;
                        used = true;
                    }
                }

                if (used)
                {
                    next++;
                }
            }
        }

        if (!_segmentGroupIds.SequenceEqual(ids))
        {
            _segmentGroupIds = ids;
            OnPropertyChanged(nameof(SegmentGroupIds));
        }
    }

    // ---- Placing segments by lighting them ---------------------------------------------------------------------

    /// <summary>
    /// Placing segments one at a time: each lights up white on the real light and a click on the grid says where it
    /// is. The fastest way to arrange a light nothing is known about.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPlacing { get; private set; }

    partial void OnIsPlacingChanged(bool value) => NotifyPickingPoints();

    /// <summary>"Segment 5 is lit white on your light…": what to do for the segment being placed.</summary>
    [ObservableProperty]
    public partial string PlacementPrompt { get; private set; }

    /// <summary>"3 of 20".</summary>
    public string PlacementProgress => IsPlacing ? $"{Math.Min(_placePosition + 1, _placeQueue.Count)} of {_placeQueue.Count}" : string.Empty;

    /// <summary>Where the next segment probably is (the line the last two continued), drawn dashed; Enter takes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlacementGhost))]
    public partial RectN? PlacementGhost { get; private set; }

    public bool HasPlacementGhost => PlacementGhost is not null;

    public bool CanPlacementGoBack => IsPlacing && _placeSteps.Count > 0;

    /// <summary>
    /// Starts placing: the selected segments (two or more), else every segment from the selected one (or segment 1)
    /// on, in number order.
    /// </summary>
    [RelayCommand]
    private void StartPlacing()
    {
        if (!IsArrangeMode || DeviceLayout is null || SelectedDevice is not { } device)
        {
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var selected = SelectedSegments.Where(i => i < count).ToList();
        var first = selected.Count == 1 ? selected[0] : 0;
        _placeQueue = selected.Count >= 2 ? selected : Enumerable.Range(first, count - first).ToList();
        _placePosition = 0;
        _placedCount = 0;
        _placeSteps.Clear();
        _previousPlacedCell = null;
        _lastPlacedCell = null;
        BreakUndoStep();

        // The whole point is seeing each segment on the light.
        ShowSelectionOnLight = true;
        ArrangeStatus = string.Empty;
        IsPlacing = true;
        ShowPlacement();
    }

    /// <summary>Puts the lit segment in the grid cell clicked on the canvas.</summary>
    private void PlaceAt(CanvasPoint? point)
    {
        if (IsPlacing && point is not null && CurrentGrid is { } grid)
        {
            PlaceCurrent(grid.CellAt(point.X, point.Y));
        }
    }

    /// <summary>Puts the lit segment where the dashed guess is (Enter).</summary>
    [RelayCommand]
    private void AcceptPlacementGuess()
    {
        if (IsPlacing && PredictedCell() is { } cell)
        {
            PlaceCurrent(cell);
        }
    }

    /// <summary>Leaves the lit segment where it is and goes on to the next one.</summary>
    [RelayCommand]
    private void SkipPlacement()
    {
        if (!IsPlacing || _placePosition >= _placeQueue.Count)
        {
            return;
        }

        _placeSteps.Push(new PlacementStep(_placeQueue[_placePosition], null, -1, null, _previousPlacedCell, _lastPlacedCell));
        _placePosition++;
        ShowPlacement();
    }

    /// <summary>Goes back to the previous segment, putting it back where it was (Backspace).</summary>
    [RelayCommand]
    private void PlacementBack()
    {
        if (!IsPlacing || !_placeSteps.TryPop(out var step) || SelectedDevice is not { } device)
        {
            return;
        }

        if (step.Before is { } before && EditableArrangement() is { } custom && (uint)step.Node < (uint)custom.Nodes.Count)
        {
            custom.Nodes[step.Node].Bounds = before;
            if (step.OtherBefore is { } otherBefore && (uint)step.Other < (uint)custom.Nodes.Count)
            {
                custom.Nodes[step.Other].Bounds = otherBefore;
            }

            _placedCount = Math.Max(0, _placedCount - 1);
            AsOneStep(PlacingStep, () => CommitCalibrationChange(device));
        }

        _previousPlacedCell = step.PreviousCell;
        _lastPlacedCell = step.LastCell;
        _placePosition = Math.Max(0, _placePosition - 1);
        ShowPlacement();
    }

    /// <summary>Stops placing (Esc); what was placed stays, and Undo takes it all back in one step.</summary>
    [RelayCommand]
    private void FinishPlacing()
    {
        if (!IsPlacing)
        {
            return;
        }

        var placed = _placedCount;
        StopPlacing();
        ArrangeStatus = PlacedMessage(placed);
    }

    private static string PlacedMessage(int placed) => placed switch
    {
        0 => string.Empty,
        1 => "Placed 1 segment. Undo takes it back.",
        _ => $"Placed {placed} segments. Undo takes them all back.",
    };

    /// <summary>Ends placing without a word (leaving arrange mode, switching light).</summary>
    private void StopPlacing()
    {
        if (!IsPlacing)
        {
            return;
        }

        IsPlacing = false;
        _placeSteps.Clear();
        _placeQueue = [];
        PlacementGhost = null;
        PlacementPrompt = string.Empty;
        BreakUndoStep();
        OnPropertyChanged(nameof(PlacementProgress));
        OnPropertyChanged(nameof(CanPlacementGoBack));
    }

    private void PlaceCurrent((int Column, int Row) cell)
    {
        if (_placePosition >= _placeQueue.Count || EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        var node = _placeQueue[_placePosition];
        if ((uint)node >= (uint)custom.Nodes.Count)
        {
            return;
        }

        // A segment already in that cell makes room: it takes this one's place, as when a tile is dropped on another.
        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var target = custom.Grid.Tile(cell.Column, cell.Row);
        var before = custom.Nodes[node].Bounds;
        var tiles = custom.Nodes.Take(count).Select(n => n?.Bounds ?? default).ToList();
        var other = CustomSegmentLayout.TileAt(tiles, target.X + (target.W * 0.5), target.Y + (target.H * 0.5), except: node);
        RectN? otherBefore = null;
        if (other >= 0)
        {
            otherBefore = custom.Nodes[other].Bounds;
            custom.Nodes[other].Bounds = before;
        }

        custom.PlaceInCell(node, cell.Column, cell.Row);
        _placeSteps.Push(new PlacementStep(node, before, other, otherBefore, _previousPlacedCell, _lastPlacedCell));
        _previousPlacedCell = _lastPlacedCell;
        _lastPlacedCell = cell;
        _placedCount++;
        _placePosition++;
        AsOneStep(PlacingStep, () => CommitCalibrationChange(device));
        ShowPlacement();
    }

    /// <summary>Lights the segment to place next and asks where it is; ends placing after the last one.</summary>
    private void ShowPlacement()
    {
        if (_placePosition >= _placeQueue.Count)
        {
            var placed = _placedCount;
            StopPlacing();
            ArrangeStatus = PlacedMessage(placed);
            return;
        }

        var node = _placeQueue[_placePosition];
        PlacementGhost = PredictedCell() is { } guess && CurrentGrid is { } grid ? grid.Tile(guess.Column, guess.Row) : null;
        PlacementPrompt = $"Segment {node + 1} is lit white on your light. Click where it is on the grid.";
        OnPropertyChanged(nameof(PlacementProgress));
        OnPropertyChanged(nameof(CanPlacementGoBack));
        SelectedSegments = [node];
    }

    private (int Column, int Row)? PredictedCell() =>
        _previousPlacedCell is { } previous && _lastPlacedCell is { } last && CurrentGrid is { } grid
            ? grid.PredictNext(previous, last)
            : null;
}

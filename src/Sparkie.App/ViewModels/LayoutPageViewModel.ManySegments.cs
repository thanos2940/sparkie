using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Sparkie.App.Controls;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>
/// Arranging lights with many segments (a long strip can have a hundred or more): zooming into the grid, laying a run
/// of segments along a line drawn on it, working through a long light a block at a time, and splitting it into parts.
/// </summary>
public sealed partial class LayoutPageViewModel
{
    private const double ZoomStep = 1.5;

    private double _arrangeZoom = 1.0;
    private CanvasPoint _arrangeViewCenter = new(0.5, 0.5);

    // Drawing a line: the segments to spread along it, the corners clicked so far, and the selection to go back to.
    private bool _isDrawingPath;
    private List<int> _pathNodes = [];
    private readonly List<CanvasPoint> _pathPoints = [];
    private IReadOnlyList<int> _selectionBeforePath = [];
    private PathDraft? _pathDraft;
    private string _pathPrompt = string.Empty;
    private int _partSize = 10;

    // ---- Zoom -------------------------------------------------------------------------------------------------

    /// <summary>How much the arranging grid is magnified (1: all of it), kept in step with the canvas both ways.</summary>
    public double ArrangeZoom
    {
        get => _arrangeZoom;
        set
        {
            var zoom = double.IsFinite(value) ? Math.Clamp(value, 1.0, DeviceShapeView.MaxZoom) : 1.0;
            if (SetProperty(ref _arrangeZoom, zoom))
            {
                OnPropertyChanged(nameof(ZoomText));
                OnPropertyChanged(nameof(IsZoomedIn));
            }
        }
    }

    /// <summary>The middle of the arranging grid's view while zoomed in, in canvas units.</summary>
    public CanvasPoint ArrangeViewCenter
    {
        get => _arrangeViewCenter;
        set => SetProperty(ref _arrangeViewCenter, value ?? new CanvasPoint(0.5, 0.5));
    }

    /// <summary>"250%".</summary>
    public string ZoomText => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ArrangeZoom * 100):0}%");

    public bool IsZoomedIn => ArrangeZoom > 1.0001;

    [RelayCommand]
    private void ZoomIn() => ArrangeZoom *= ZoomStep;

    [RelayCommand]
    private void ZoomOut() => ArrangeZoom /= ZoomStep;

    /// <summary>Back to the whole light.</summary>
    [RelayCommand]
    private void ZoomToFit()
    {
        ArrangeZoom = 1.0;
        ArrangeViewCenter = new CanvasPoint(0.5, 0.5);
    }

    /// <summary>Zooms in on the picked segments, so a few among a hundred are big enough to see and drag.</summary>
    [RelayCommand]
    private void ZoomToPicked()
    {
        if ((ArrangeLayout ?? DeviceLayout) is not { } layout || SelectedSegments.Count == 0)
        {
            return;
        }

        var picked = SelectedSegments.ToHashSet();
        double x0 = 1, y0 = 1, x1 = 0, y1 = 0;
        var any = false;
        foreach (var node in layout.Nodes)
        {
            if (picked.Contains(node.VisualIndex))
            {
                any = true;
                x0 = Math.Min(x0, node.Bounds.X);
                y0 = Math.Min(y0, node.Bounds.Y);
                x1 = Math.Max(x1, node.Bounds.Right);
                y1 = Math.Max(y1, node.Bounds.Bottom);
            }
        }

        if (any)
        {
            // The picked tiles fill most of the view, with room round them.
            ArrangeZoom = 0.7 / Math.Max(Math.Max(x1 - x0, y1 - y0), 1e-3);
            ArrangeViewCenter = new CanvasPoint((x0 + x1) * 0.5, (y0 + y1) * 0.5);
        }
    }

    // ---- Drawing a line for segments to run along -------------------------------------------------------------

    /// <summary>A line is being drawn on the grid for the picked segments to be spread along.</summary>
    public bool IsDrawingPath
    {
        get => _isDrawingPath;
        private set
        {
            if (SetProperty(ref _isDrawingPath, value))
            {
                NotifyPickingPoints();
            }
        }
    }

    /// <summary>Clicks on the grid say where things are (placing by lighting, drawing a line) instead of picking tiles.</summary>
    public bool IsPickingPoints => IsPlacing || IsDrawingPath;

    /// <summary>Neither placing nor drawing a line, so the other arranging tools can be used.</summary>
    public bool IsArrangeIdle => !IsPickingPoints;

    /// <summary>The line drawn so far, for the canvas to show with the tiles it would give.</summary>
    public PathDraft? PathDraft
    {
        get => _pathDraft;
        private set => SetProperty(ref _pathDraft, value);
    }

    /// <summary>What to click next while drawing a line.</summary>
    public string PathPrompt
    {
        get => _pathPrompt;
        private set => SetProperty(ref _pathPrompt, value);
    }

    /// <summary>The line has both ends, so the segments can be laid along it (Enter).</summary>
    public bool CanFinishPath => _pathPoints.Count >= 2;

    public bool CanRemovePathPoint => _pathPoints.Count > 0;

    /// <summary>
    /// Starts drawing a line for the picked segments (or every segment, with none picked) to be spread along in number
    /// order: click where the first one is, each corner where the light turns, and double-click where the last one is.
    /// The two ends light up on the light in turn, so you can see where to click.
    /// </summary>
    [RelayCommand]
    private void StartPath()
    {
        if (!IsArrangeMode || IsPickingPoints || DeviceLayout is null || SelectedDevice is not { } device)
        {
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var picked = SelectedSegments.Where(i => i < count).Order().ToList();
        var nodes = picked.Count > 0 ? picked : Enumerable.Range(0, count).ToList();
        if (nodes.Count < 2)
        {
            ArrangeStatus = "Pick two or more segments (or none, for all of them) to lay along a line.";
            return;
        }

        _pathNodes = nodes;
        _pathPoints.Clear();
        _selectionBeforePath = SelectedSegments;
        BreakUndoStep();
        ShowSelectionOnLight = true;
        ArrangeStatus = string.Empty;
        IsDrawingPath = true;
        ShowPathStep();
    }

    /// <summary>A click on the grid: where the lit segment is while placing, the next corner while drawing a line.</summary>
    [RelayCommand]
    private void CanvasClick(CanvasPoint? point)
    {
        if (point is null)
        {
            return;
        }

        if (IsDrawingPath)
        {
            AddPathPoint(point);
        }
        else if (IsPlacing)
        {
            PlaceAt(point);
        }
    }

    /// <summary>Lays the segments along the line drawn so far (Enter).</summary>
    [RelayCommand]
    private void FinishPath()
    {
        if (!IsDrawingPath || _pathPoints.Count < 2 || EditableArrangement() is not { } custom || SelectedDevice is not { } device)
        {
            return;
        }

        var nodes = _pathNodes;
        var points = _pathPoints.Select(p => (p.X, p.Y)).ToList();
        StopDrawingPath(restoreSelection: false);
        custom.LayAlongPath(nodes, points);
        ArrangeStatus = $"Segments {SegmentGroups.Ranges(nodes)} run along the line now.";
        CommitCalibrationChange(device);
        SelectedSegments = nodes;
    }

    /// <summary>Takes back the last corner clicked (Backspace).</summary>
    [RelayCommand]
    private void RemovePathPoint()
    {
        if (IsDrawingPath && _pathPoints.Count > 0)
        {
            _pathPoints.RemoveAt(_pathPoints.Count - 1);
            ShowPathStep();
        }
    }

    /// <summary>Stops drawing without changing anything (Esc).</summary>
    [RelayCommand]
    private void CancelPath()
    {
        if (IsDrawingPath)
        {
            StopDrawingPath(restoreSelection: true);
            ArrangeStatus = string.Empty;
        }
    }

    private void AddPathPoint(CanvasPoint point)
    {
        var (x, y) = SnapToGrid && CurrentGrid is { } grid
            ? grid.SnapPoint(point.X, point.Y)
            : (Math.Clamp(point.X, 0, 1), Math.Clamp(point.Y, 0, 1));
        var repeat = _pathPoints.Count > 0 && Math.Abs(_pathPoints[^1].X - x) < 1e-9 && Math.Abs(_pathPoints[^1].Y - y) < 1e-9;
        if (!repeat)
        {
            _pathPoints.Add(new CanvasPoint(x, y));
        }

        // A double-click (or a second click on the same spot) ends the line there.
        if ((point.Clicks >= 2 || repeat) && _pathPoints.Count >= 2)
        {
            FinishPath();
            return;
        }

        ShowPathStep();
    }

    /// <summary>Shows the line so far and what to click next, lighting the end to click: the first segment, then the last.</summary>
    private void ShowPathStep()
    {
        var first = _pathNodes[0];
        var last = _pathNodes[^1];
        PathDraft = new PathDraft([.. _pathPoints], _pathNodes.Count, (CurrentGrid?.CellHeight ?? 0.05) * ArrangeGrid.TileFill, first + 1, last + 1);
        PathPrompt = _pathPoints.Count == 0
            ? $"Segment {first + 1} is lit white on your light: click where it is."
            : $"Segment {last + 1} is lit now: click each corner where the light turns on the way to it, then double-click where it is.";
        OnPropertyChanged(nameof(CanFinishPath));
        OnPropertyChanged(nameof(CanRemovePathPoint));
        SelectedSegments = [_pathPoints.Count == 0 ? first : last];
    }

    /// <summary>Ends drawing (finished, cancelled, leaving arrange mode or switching light).</summary>
    private void StopDrawingPath(bool restoreSelection)
    {
        if (!IsDrawingPath)
        {
            return;
        }

        var before = _selectionBeforePath;
        IsDrawingPath = false;
        _pathPoints.Clear();
        _pathNodes = [];
        _selectionBeforePath = [];
        PathDraft = null;
        PathPrompt = string.Empty;
        OnPropertyChanged(nameof(CanFinishPath));
        OnPropertyChanged(nameof(CanRemovePathPoint));
        BreakUndoStep();
        if (restoreSelection)
        {
            SelectedSegments = before;
        }
    }

    private void NotifyPickingPoints()
    {
        OnPropertyChanged(nameof(IsPickingPoints));
        OnPropertyChanged(nameof(IsArrangeIdle));
        NotifyHistory();
    }

    // ---- A block at a time ------------------------------------------------------------------------------------

    /// <summary>Picks as many segments again just after the picked ones ("the next 10"), to work through a long light a block at a time.</summary>
    [RelayCommand]
    private void PickNext() => ShiftPick(1);

    /// <summary>Picks as many segments again just before the picked ones.</summary>
    [RelayCommand]
    private void PickPrevious() => ShiftPick(-1);

    private void ShiftPick(int direction)
    {
        var count = DeviceLayout?.Nodes.Count ?? 0;
        if (count == 0 || SelectedSegments.Count == 0)
        {
            return;
        }

        var span = SelectedSegments.Max() - SelectedSegments.Min() + 1;
        var shifted = SelectedSegments.Select(i => i + (direction * span)).Where(i => i >= 0 && i < count).Order().ToArray();
        if (shifted.Length > 0)
        {
            SelectedSegments = shifted;
        }
    }

    // ---- Parts ------------------------------------------------------------------------------------------------

    /// <summary>How many segments each part gets when a long light is split into parts.</summary>
    public decimal? PartSize
    {
        get => _partSize;
        set => SetProperty(ref _partSize, (int)Math.Clamp(Math.Round(value ?? 10), 1, 255));
    }

    /// <summary>
    /// Splits the picked segments (or all of them) into parts of <see cref="PartSize"/> in number order, named by their
    /// numbers ("1–10", "11–20", …): each part gets a button, and double-clicking a tile picks its part.
    /// </summary>
    [RelayCommand]
    private void MakeParts()
    {
        if (SelectedDevice is not { } device || _partSize < 1)
        {
            return;
        }

        var count = Math.Max(1, device.Model.EffectiveSegmentCount);
        var targets = SelectedSegments.Count > 0
            ? SelectedSegments.Where(i => (uint)i < (uint)count).Distinct().ToList()
            : Enumerable.Range(0, count).ToList();
        if (targets.Count == 0 || EditableArrangement() is not { } custom)
        {
            return;
        }

        var names = custom.SplitIntoParts(targets, _partSize);
        if (names.Count == 0)
        {
            return;
        }

        ArrangeStatus = names.Count == 1
            ? $"Segments {names[0]} are one part now."
            : $"Made {names.Count} parts of up to {_partSize} segments. Pick one with its button, or double-click any of its tiles.";
        CommitCalibrationChange(device);
    }
}

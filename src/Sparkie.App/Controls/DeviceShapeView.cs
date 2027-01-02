using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

/// <summary>
/// Interactive natural-shape visualization of a <see cref="DevicePhysicalLayout"/>.
/// Renders each segment in its canonical physical geometry with live colours, index/assignment badges,
/// selection highlights, and pointer click / Ctrl+Click / Shift+Click / swipe-marquee selection.
/// </summary>
public sealed partial class DeviceShapeView : Control, ICustomHitTest
{
    public static readonly StyledProperty<DevicePhysicalLayout?> LayoutProperty =
        AvaloniaProperty.Register<DeviceShapeView, DevicePhysicalLayout?>(nameof(Layout));

    public static readonly StyledProperty<IReadOnlyList<Rgb>?> ColorsProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<Rgb>?>(nameof(Colors));

    public static readonly StyledProperty<IReadOnlyList<int>?> SelectedSegmentsProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<int>?>(
            nameof(SelectedSegments),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<int>?> VisualToHardwareProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<int>?>(nameof(VisualToHardware));

    public static readonly StyledProperty<IReadOnlyList<int?>?> CalibrationAssignmentsProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<int?>?>(nameof(CalibrationAssignments));

    public static readonly StyledProperty<int?> HighlightedVisualIndexProperty =
        AvaloniaProperty.Register<DeviceShapeView, int?>(nameof(HighlightedVisualIndex));

    public static readonly StyledProperty<bool> IsCalibrationTargetModeProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(IsCalibrationTargetMode));

    public static readonly StyledProperty<bool> InteractiveProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(Interactive), true);

    public static readonly StyledProperty<bool> CompactProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(Compact));

    public static readonly StyledProperty<bool> ShowLabelsProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(ShowLabels), true);

    /// <summary>Outlines segment 1 (visual index 0) in white with a small "1" badge, without hiding its colour.</summary>
    public static readonly StyledProperty<bool> ShowFirstSegmentMarkerProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(ShowFirstSegmentMarker));

    public static readonly StyledProperty<ICommand?> NodeClickedCommandProperty =
        AvaloniaProperty.Register<DeviceShapeView, ICommand?>(nameof(NodeClickedCommand));

    /// <summary>Arrange mode: dragging a segment moves it (and every other selected segment) on the drawing.</summary>
    public static readonly StyledProperty<bool> AllowNodeDraggingProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(AllowNodeDragging));

    /// <summary>Executed with a <see cref="NodeMove"/> when selected segments were dragged in arrange mode.</summary>
    public static readonly StyledProperty<ICommand?> NodesMovedCommandProperty =
        AvaloniaProperty.Register<DeviceShapeView, ICommand?>(nameof(NodesMovedCommand));

    /// <summary>Columns of the arranging grid drawn behind the tiles in arrange mode (0: no grid).</summary>
    public static readonly StyledProperty<int> GridColumnsProperty =
        AvaloniaProperty.Register<DeviceShapeView, int>(nameof(GridColumns));

    /// <summary>Rows of the arranging grid drawn behind the tiles in arrange mode (0: no grid).</summary>
    public static readonly StyledProperty<int> GridRowsProperty =
        AvaloniaProperty.Register<DeviceShapeView, int>(nameof(GridRows));

    /// <summary>Dragged tiles are shown landing on the grid (the page snaps them when they are dropped).</summary>
    public static readonly StyledProperty<bool> SnapToGridProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(SnapToGrid));

    /// <summary>For each segment, the merged group it belongs to (-1: none); merged segments are marked alike.</summary>
    public static readonly StyledProperty<IReadOnlyList<int>?> GroupIdsProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<int>?>(nameof(GroupIds));

    /// <summary>Clicking a merged segment picks every segment of its group (they act as one); Ctrl+click picks one.</summary>
    public static readonly StyledProperty<bool> SelectGroupsTogetherProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(SelectGroupsTogether));

    /// <summary>Segments that follow no part of the screen yet, drawn with a dashed outline.</summary>
    public static readonly StyledProperty<IReadOnlyList<int>?> UnplacedSegmentsProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<int>?>(nameof(UnplacedSegments));

    /// <summary>Segments turned off (blacked out), drawn dark with a muted dashed outline and diagonal hatch.</summary>
    public static readonly StyledProperty<IReadOnlyList<int>?> ExcludedSegmentsProperty =
        AvaloniaProperty.Register<DeviceShapeView, IReadOnlyList<int>?>(nameof(ExcludedSegments));

    /// <summary>Placing by lighting: a click anywhere on the canvas runs <see cref="CanvasClickedCommand"/> instead of selecting.</summary>
    public static readonly StyledProperty<bool> IsPlacingProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(IsPlacing));

    /// <summary>Where the next segment probably goes while placing (drawn as a dashed tile), or null.</summary>
    public static readonly StyledProperty<RectN?> PlacementGhostProperty =
        AvaloniaProperty.Register<DeviceShapeView, RectN?>(nameof(PlacementGhost));

    /// <summary>Executed with a <see cref="CanvasPoint"/> for a click on the canvas while <see cref="IsPlacing"/>.</summary>
    public static readonly StyledProperty<ICommand?> CanvasClickedCommandProperty =
        AvaloniaProperty.Register<DeviceShapeView, ICommand?>(nameof(CanvasClickedCommand));

    /// <summary>Direct paint mode: clicking a segment invokes <see cref="NodePaintedCommand"/> instead of changing selection.</summary>
    public static readonly StyledProperty<bool> IsPaintModeProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(IsPaintMode));

    /// <summary>When true in <see cref="IsPaintMode"/>, dragging across segments continuously invokes <see cref="NodePaintedCommand"/>.</summary>
    public static readonly StyledProperty<bool> AllowDragPaintProperty =
        AvaloniaProperty.Register<DeviceShapeView, bool>(nameof(AllowDragPaint));

    /// <summary>Executed with the hit visual segment index (<see cref="int"/>) during <see cref="IsPaintMode"/>.</summary>
    public static readonly StyledProperty<ICommand?> NodePaintedCommandProperty =
        AvaloniaProperty.Register<DeviceShapeView, ICommand?>(nameof(NodePaintedCommand));

    private const double DragThresholdPx = 4.0;

    private static readonly IBrush HousingBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x11, 0x13, 0x19));
    private static readonly IPen HousingPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x2A, 0x2F, 0x3C)), 1.2);
    private static readonly IBrush TvScreenBrush = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromRgb(0x1B, 0x1F, 0x28)), new ImmutableGradientStop(1, Color.FromRgb(0x13, 0x16, 0x1D))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(1, 1, RelativeUnit.Relative));
    private static readonly IBrush UnassignedNodeBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x35));
    private static readonly IBrush AssignedNodeTintBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x2B, 0x4C, 0x3B));
    private static readonly IBrush BulbBaseBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x42, 0x48, 0x56));
    private static readonly IBrush LabelBrush = Brushes.White;
    private static readonly IBrush MutedLabelBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xC2, 0xC8, 0xD4));
    private static readonly IBrush LabelShadowBrush = new ImmutableSolidColorBrush(Avalonia.Media.Colors.Black, 0.78);
    private static readonly IPen NodePen = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Colors.Black, 0.55), 1);
    private static readonly IPen SelectedPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2.5);
    private static readonly IPen ActiveHighlightPen = new ImmutablePen(Brushes.White, 3.0);
    private static readonly IPen FirstSegmentPen = new ImmutablePen(Brushes.White, 2.0);
    private static readonly IPen FirstSegmentBadgePen = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Colors.Black, 0.45), 1.0);
    private static readonly IBrush FirstSegmentBadgeTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x15));
    private static readonly IBrush MarqueeFillBrush = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor, 0.16);
    private static readonly IPen MarqueePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5, new ImmutableDashStyle([4, 3], 0));
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private readonly TextLayoutCache _text = new(LabelTypeface);
    private static readonly IPen GridLinePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x2C, 0x31, 0x3D)), 1.0);
    private static readonly IPen MovingPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2.0, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen SwapPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x7F, 0xD3, 0xFF)), 2.0, new ImmutableDashStyle([4, 3], 0));
    private static readonly IBrush SwapFillBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x7F, 0xD3, 0xFF), 0.18);
    private static readonly IPen GhostPen = new ImmutablePen(Brushes.White, 1.5, new ImmutableDashStyle([3, 3], 0));
    private static readonly IBrush GhostFillBrush = new ImmutableSolidColorBrush(Avalonia.Media.Colors.White, 0.12);
    private static readonly IPen UnplacedPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xF2, 0xC1, 0x4E)), 1.6, new ImmutableDashStyle([3, 2], 0));

    // Merged groups are marked in these colours, in turn.
    private static readonly Color[] GroupColors =
    [
        Color.FromRgb(0x7F, 0xD3, 0xFF), Color.FromRgb(0xC3, 0x9B, 0xFF), Color.FromRgb(0x7D, 0xE3, 0xA0),
        Color.FromRgb(0xFF, 0x8F, 0xB1), Color.FromRgb(0xF2, 0xC1, 0x4E), Color.FromRgb(0x9F, 0xB4, 0xFF),
    ];

    private static readonly IBrush[] GroupBrushes = GroupColors.Select(c => (IBrush)new ImmutableSolidColorBrush(c)).ToArray();
    private static readonly IPen[] GroupLinePens = GroupColors
        .Select(c => (IPen)new ImmutablePen(new ImmutableSolidColorBrush(c, 0.55), 1.4, new ImmutableDashStyle([2, 3], 0)))
        .ToArray();

    private readonly BrushCache _brushes = new();
    private bool[] _selectedMask = [];
    private bool[] _unplacedMask = [];
    private bool[] _excludedMask = [];
    private readonly List<(int PartIndex, Rect Bounds)> _partUnionBuffer = [];
    private bool _isPointerDown;
    private bool _isDragging;
    private Point _pressPoint;
    private Point _dragCurrent;
    private KeyModifiers _pressModifiers;
    private int? _pressNode;
    private int? _anchorIndex;
    private HashSet<int> _preDragSelection = [];
    private bool _isMovingNodes;
    private bool _isPainting;
    private int? _lastPaintedNode;
    private bool _selectedOnPress;
    private int _pressClicks = 1;
    private (Rect Canvas, int Columns, int Rows, Geometry? Lines) _gridLines;
    private Rect? _firstSegmentBadgeRect;

    static DeviceShapeView()
    {
        AffectsRender<DeviceShapeView>(
            LayoutProperty,
            ColorsProperty,
            SelectedSegmentsProperty,
            VisualToHardwareProperty,
            CalibrationAssignmentsProperty,
            HighlightedVisualIndexProperty,
            IsCalibrationTargetModeProperty,
            CompactProperty,
            ShowLabelsProperty,
            ShowFirstSegmentMarkerProperty,
            AllowNodeDraggingProperty,
            GridColumnsProperty,
            GridRowsProperty,
            GroupIdsProperty,
            UnplacedSegmentsProperty,
            ExcludedSegmentsProperty,
            IsPlacingProperty,
            PlacementGhostProperty,
            ZoomProperty,
            ViewCenterProperty,
            PathDraftProperty);
        AffectsMeasure<DeviceShapeView>(LayoutProperty, CompactProperty);
    }

    public bool AllowNodeDragging
    {
        get => GetValue(AllowNodeDraggingProperty);
        set => SetValue(AllowNodeDraggingProperty, value);
    }

    public ICommand? NodesMovedCommand
    {
        get => GetValue(NodesMovedCommandProperty);
        set => SetValue(NodesMovedCommandProperty, value);
    }

    public int GridColumns
    {
        get => GetValue(GridColumnsProperty);
        set => SetValue(GridColumnsProperty, value);
    }

    public int GridRows
    {
        get => GetValue(GridRowsProperty);
        set => SetValue(GridRowsProperty, value);
    }

    public bool SnapToGrid
    {
        get => GetValue(SnapToGridProperty);
        set => SetValue(SnapToGridProperty, value);
    }

    public IReadOnlyList<int>? GroupIds
    {
        get => GetValue(GroupIdsProperty);
        set => SetValue(GroupIdsProperty, value);
    }

    public bool SelectGroupsTogether
    {
        get => GetValue(SelectGroupsTogetherProperty);
        set => SetValue(SelectGroupsTogetherProperty, value);
    }

    public IReadOnlyList<int>? UnplacedSegments
    {
        get => GetValue(UnplacedSegmentsProperty);
        set => SetValue(UnplacedSegmentsProperty, value);
    }

    public IReadOnlyList<int>? ExcludedSegments
    {
        get => GetValue(ExcludedSegmentsProperty);
        set => SetValue(ExcludedSegmentsProperty, value);
    }

    public bool IsPlacing
    {
        get => GetValue(IsPlacingProperty);
        set => SetValue(IsPlacingProperty, value);
    }

    public RectN? PlacementGhost
    {
        get => GetValue(PlacementGhostProperty);
        set => SetValue(PlacementGhostProperty, value);
    }

    public ICommand? CanvasClickedCommand
    {
        get => GetValue(CanvasClickedCommandProperty);
        set => SetValue(CanvasClickedCommandProperty, value);
    }

    public bool IsPaintMode
    {
        get => GetValue(IsPaintModeProperty);
        set => SetValue(IsPaintModeProperty, value);
    }

    public bool AllowDragPaint
    {
        get => GetValue(AllowDragPaintProperty);
        set => SetValue(AllowDragPaintProperty, value);
    }

    public ICommand? NodePaintedCommand
    {
        get => GetValue(NodePaintedCommandProperty);
        set => SetValue(NodePaintedCommandProperty, value);
    }

    public DevicePhysicalLayout? Layout
    {
        get => GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    public IReadOnlyList<Rgb>? Colors
    {
        get => GetValue(ColorsProperty);
        set => SetValue(ColorsProperty, value);
    }

    public IReadOnlyList<int>? SelectedSegments
    {
        get => GetValue(SelectedSegmentsProperty);
        set => SetValue(SelectedSegmentsProperty, value);
    }

    public IReadOnlyList<int>? VisualToHardware
    {
        get => GetValue(VisualToHardwareProperty);
        set => SetValue(VisualToHardwareProperty, value);
    }

    public IReadOnlyList<int?>? CalibrationAssignments
    {
        get => GetValue(CalibrationAssignmentsProperty);
        set => SetValue(CalibrationAssignmentsProperty, value);
    }

    public int? HighlightedVisualIndex
    {
        get => GetValue(HighlightedVisualIndexProperty);
        set => SetValue(HighlightedVisualIndexProperty, value);
    }

    public bool IsCalibrationTargetMode
    {
        get => GetValue(IsCalibrationTargetModeProperty);
        set => SetValue(IsCalibrationTargetModeProperty, value);
    }

    public bool Interactive
    {
        get => GetValue(InteractiveProperty);
        set => SetValue(InteractiveProperty, value);
    }

    public bool ShowFirstSegmentMarker
    {
        get => GetValue(ShowFirstSegmentMarkerProperty);
        set => SetValue(ShowFirstSegmentMarkerProperty, value);
    }

    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool ShowLabels
    {
        get => GetValue(ShowLabelsProperty);
        set => SetValue(ShowLabelsProperty, value);
    }

    /// <summary>The rendered bounding rectangle of the segment 1 badge when last drawn, or null if not drawn.</summary>
    internal Rect? FirstSegmentBadgeRect => _firstSegmentBadgeRect;

    public ICommand? NodeClickedCommand
    {
        get => GetValue(NodeClickedCommandProperty);
        set => SetValue(NodeClickedCommandProperty, value);
    }

    /// <summary>Returns the visual segment index at <paramref name="point"/> in control coordinates, or null.</summary>
    public bool HitTest(Point point) => IsHitTestVisible && new Rect(Bounds.Size).Contains(point);

    /// <summary>Returns the visual segment index at <paramref name="point"/> in control coordinates, or null.</summary>
    public int? HitTestNode(Point point)
    {
        if (Layout is not { Nodes.Count: > 0 } layout)
        {
            return null;
        }

        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (canvas.Width <= 0 || canvas.Height <= 0 || (IsZoomed && !Viewport(layout).Inflate(2).Contains(point)))
        {
            return null;
        }

        for (var i = layout.Nodes.Count - 1; i >= 0; i--)
        {
            var rect = MapNodeRect(layout.Nodes[i].Bounds, canvas);
            if (rect.Inflate(2).Contains(point))
            {
                return layout.Nodes[i].VisualIndex;
            }
        }

        return null;
    }

    /// <summary>Returns the rendered rectangle for visual node <paramref name="visualIndex"/> in control coordinates.</summary>
    public Rect? GetNodeRenderRect(int visualIndex)
    {
        if (Layout is not { Nodes.Count: > 0 } layout || visualIndex < 0 || visualIndex >= layout.Nodes.Count)
        {
            return null;
        }

        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        return MapNodeRect(layout.Nodes[visualIndex].Bounds, canvas);
    }

    /// <summary>The control point for the canvas point (<paramref name="x"/>, <paramref name="y"/>) in canvas units, or null.</summary>
    public Point? GetCanvasPoint(double x, double y)
    {
        if (Layout is not { } layout)
        {
            return null;
        }

        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        return canvas.Width > 0 && canvas.Height > 0 ? new Point(canvas.X + (x * canvas.Width), canvas.Y + (y * canvas.Height)) : null;
    }

    /// <summary>Selects all nodes belonging to <paramref name="partLabel"/> (e.g. "Left Bar", "Top").</summary>
    public void SelectPart(string partLabel)
    {
        if (Layout is not { Nodes.Count: > 0 } layout || string.IsNullOrWhiteSpace(partLabel))
        {
            return;
        }

        var matches = layout.Nodes
            .Where(n => string.Equals(n.PartLabel, partLabel, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.VisualIndex)
            .OrderBy(i => i)
            .ToArray();

        if (matches.Length > 0)
        {
            _anchorIndex = matches[0];
            ApplySelection(matches);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var ratio = Layout is { AspectRatio: > 0.1 } l ? l.AspectRatio : 1.3;
        var pad = Compact ? 8.0 : 16.0;
        var defaultW = Compact ? 140.0 : 340.0;
        var maxH = Compact ? 120.0 : 320.0;

        var width = double.IsInfinity(availableSize.Width) ? defaultW : availableSize.Width;
        var innerW = Math.Max(24, width - (2 * pad));
        var height = Math.Min(maxH, (innerW / ratio) + (2 * pad));
        if (!double.IsInfinity(availableSize.Height) && height > availableSize.Height)
        {
            height = availableSize.Height;
            var innerH = Math.Max(24, height - (2 * pad));
            width = (innerH * ratio) + (2 * pad);
        }

        return new Size(Math.Max(32, width), Math.Max(32, height));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!Interactive || Layout is null || TryStartPan(e))
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = point.Position;
        if (Focusable)
        {
            Focus();
        }

        if (IsCalibrationTargetMode)
        {
            if (HitTestNode(pos) is int target)
            {
                if (NodeClickedCommand?.CanExecute(target) == true)
                {
                    NodeClickedCommand.Execute(target);
                }

                e.Handled = true;
            }

            return;
        }

        if (IsPaintMode)
        {
            _isPointerDown = true;
            _isPainting = true;
            _lastPaintedNode = null;
            if (HitTestNode(pos) is int paintTarget)
            {
                _lastPaintedNode = paintTarget;
                if (NodePaintedCommand?.CanExecute(paintTarget) == true)
                {
                    NodePaintedCommand.Execute(paintTarget);
                }
            }

            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        _isDragging = false;
        _pressPoint = pos;
        _dragCurrent = pos;
        _pressModifiers = e.KeyModifiers;
        _pressNode = HitTestNode(pos);
        _preDragSelection = SelectedSegments is { Count: > 0 } sel ? [.. sel] : [];
        _isMovingNodes = false;
        _selectedOnPress = false;
        if (IsPlacing)
        {
            // Placing by lighting or drawing a line: the click says where (handled on release).
            _pressClicks = Math.Max(1, e.ClickCount);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2 && _pressNode is int twice && SelectPartOf(twice, e.KeyModifiers.HasFlag(KeyModifiers.Control)))
        {
            // Double-click: the whole part (a bar, its back, …), which a drag then moves together.
            _selectedOnPress = true;
            _isMovingNodes = AllowNodeDragging && SelectedSegments?.Contains(twice) == true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (AllowNodeDragging && _pressNode is int pressed)
        {
            // Grabbing a segment that isn't selected selects it first, so the drag moves what was grabbed.
            if (SelectedSegments?.Contains(pressed) != true)
            {
                HandleClickSelection(pressed, e.KeyModifiers);
                _selectedOnPress = true;
            }

            _isMovingNodes = SelectedSegments?.Contains(pressed) == true;
        }

        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (ContinuePan(e) || Layout is null)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (!_isPointerDown)
        {
            UpdateHover(pos);
            return;
        }

        if (IsCalibrationTargetMode)
        {
            return;
        }

        if (_isPainting)
        {
            if (AllowDragPaint && HitTestNode(pos) is int dragTarget && dragTarget != _lastPaintedNode)
            {
                _lastPaintedNode = dragTarget;
                if (NodePaintedCommand?.CanExecute(dragTarget) == true)
                {
                    NodePaintedCommand.Execute(dragTarget);
                }
            }

            e.Handled = true;
            return;
        }
        var dx = pos.X - _pressPoint.X;
        var dy = pos.Y - _pressPoint.Y;
        if (!_isDragging && ((dx * dx) + (dy * dy)) >= (DragThresholdPx * DragThresholdPx))
        {
            _isDragging = true;
        }

        if (IsPlacing)
        {
            e.Handled = true;
            return;
        }

        if (_isDragging && _isMovingNodes)
        {
            _dragCurrent = pos;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isDragging)
        {
            _dragCurrent = pos;
            var marquee = NormalizeRect(_pressPoint, _dragCurrent);
            if (IsZoomed)
            {
                // Only what can be seen gets picked.
                marquee = marquee.Intersect(Viewport(Layout));
            }

            var canvas = ComputeCanvasRect(Bounds.Size, Layout.AspectRatio);
            var next = _pressModifiers.HasFlag(KeyModifiers.Control) ? new HashSet<int>(_preDragSelection) : [];
            foreach (var node in Layout.Nodes)
            {
                var rect = MapNodeRect(node.Bounds, canvas);
                if (marquee.Intersects(rect))
                {
                    next.Add(node.VisualIndex);
                }
            }

            ApplySelection([.. next.OrderBy(i => i)]);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (EndPan(e) || !_isPointerDown)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var wasDragging = _isDragging;
        var modifiers = _pressModifiers;
        var hit = _pressNode ?? HitTestNode(pos);

        var wasMoving = _isMovingNodes;
        var wasPainting = _isPainting;
        var selectedOnPress = _selectedOnPress;
        _isPointerDown = false;
        _isDragging = false;
        _isMovingNodes = false;
        _isPainting = false;
        _lastPaintedNode = null;
        _selectedOnPress = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        if (wasPainting)
        {
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (IsPlacing)
        {
            if (!wasDragging && Layout is not null && CanvasPointAt(Layout, pos) is { } at &&
                at with { Clicks = _pressClicks } is var clicked && CanvasClickedCommand?.CanExecute(clicked) == true)
            {
                CanvasClickedCommand.Execute(clicked);
            }
        }
        else if (wasMoving && wasDragging && Layout is not null && SelectedSegments is { Count: > 0 } moved)
        {
            // The raw distance: the page snaps it (and swaps a tile dropped on another) as the preview showed.
            var canvas = ComputeCanvasRect(Bounds.Size, Layout.AspectRatio);
            var (preview, swapWith) = PreviewDrop(Layout, pos);
            if (canvas.Width > 0 && canvas.Height > 0 && (swapWith >= 0 || Math.Abs(preview.Dx) > 1e-6 || Math.Abs(preview.Dy) > 1e-6))
            {
                var move = new NodeMove([.. moved], (pos.X - _pressPoint.X) / canvas.Width, (pos.Y - _pressPoint.Y) / canvas.Height)
                {
                    Anchor = hit ?? -1,
                };
                if (NodesMovedCommand?.CanExecute(move) == true)
                {
                    NodesMovedCommand.Execute(move);
                }
            }
        }
        else if (!wasDragging && !selectedOnPress && !IsCalibrationTargetMode && Layout is not null)
        {
            HandleClickSelection(hit, modifiers);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isPanning = false;
        _isPointerDown = false;
        _isDragging = false;
        _isMovingNodes = false;
        _isPainting = false;
        _lastPaintedNode = null;
        InvalidateVisual();
    }

    /// <summary>
    /// Where the selected segments land for the pointer at <paramref name="pos"/>, the way the page will place them
    /// (<see cref="CustomSegmentLayout.Drop"/> for one tile, <see cref="CustomSegmentLayout.MoveSnapped"/> or
    /// <see cref="CustomSegmentLayout.Move"/> for several): the distance in canvas units, and the tile a single
    /// dragged tile swaps places with (-1: none).
    /// </summary>
    private ((double Dx, double Dy) Move, int SwapWith) PreviewDrop(DevicePhysicalLayout layout, Point pos)
    {
        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (canvas.Width <= 0 || canvas.Height <= 0 || SelectedSegments is not { Count: > 0 } selected)
        {
            return ((0, 0), -1);
        }

        var tiles = new RectN[layout.Nodes.Count];
        foreach (var node in layout.Nodes)
        {
            if ((uint)node.VisualIndex < (uint)tiles.Length)
            {
                tiles[node.VisualIndex] = node.Bounds;
            }
        }

        var dx = (pos.X - _pressPoint.X) / canvas.Width;
        var dy = (pos.Y - _pressPoint.Y) / canvas.Height;
        var grid = GridColumns > 0 && GridRows > 0 ? new ArrangeGrid(GridColumns, GridRows) : (ArrangeGrid?)null;
        var snap = SnapToGrid && grid is not null;
        var grabbed = _pressNode is int p && (uint)p < (uint)tiles.Length && selected.Contains(p) ? p : -1;
        if (selected.Count == 1 && grabbed == selected[0])
        {
            var b = tiles[grabbed];
            var moved = new RectN(b.X + dx, b.Y + dy, b.W, b.H);
            var landed = snap ? grid!.Value.Snap(moved) : moved;
            var other = CustomSegmentLayout.TileAt(tiles, landed.X + (landed.W * 0.5), landed.Y + (landed.H * 0.5), except: grabbed);
            if (other >= 0)
            {
                return ((0, 0), other);
            }
        }

        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var i in selected)
        {
            if ((uint)i < (uint)tiles.Length)
            {
                x0 = Math.Min(x0, tiles[i].X);
                y0 = Math.Min(y0, tiles[i].Y);
                x1 = Math.Max(x1, tiles[i].Right);
                y1 = Math.Max(y1, tiles[i].Bottom);
            }
        }

        if (x0 > x1)
        {
            return ((0, 0), -1);
        }

        var union = new RectN(x0, y0, x1 - x0, y1 - y0);
        var anchor = grabbed >= 0 ? tiles[grabbed] : union;
        return (snap ? grid!.Value.SnapMove(anchor, union, dx, dy) : ArrangeGrid.ClampMove(union, dx, dy), -1);
    }

    /// <summary>The canvas point under <paramref name="pos"/>, in canvas units clamped to the canvas, or null off it.</summary>
    private CanvasPoint? CanvasPointAt(DevicePhysicalLayout layout, Point pos)
    {
        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (canvas.Width <= 0 || canvas.Height <= 0 || !canvas.Inflate(6).Contains(pos) || !Viewport(layout).Inflate(6).Contains(pos))
        {
            return null;
        }

        return new CanvasPoint(
            Math.Clamp((pos.X - canvas.X) / canvas.Width, 0, 1),
            Math.Clamp((pos.Y - canvas.Y) / canvas.Height, 0, 1));
    }

    /// <summary>Selects (or with <paramref name="add"/>, adds) every segment of <paramref name="visualIndex"/>'s part.</summary>
    private bool SelectPartOf(int visualIndex, bool add)
    {
        if (Layout is not { Nodes.Count: > 0 } layout || !layout.Nodes.Any(n => n.VisualIndex == visualIndex))
        {
            return false;
        }

        var hit = layout.Nodes.First(n => n.VisualIndex == visualIndex);

        var part = layout.Nodes
            .Where(n => n.PartIndex == hit.PartIndex && string.Equals(n.PartLabel, hit.PartLabel, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.VisualIndex);
        var next = add && SelectedSegments is { Count: > 0 } existing ? new HashSet<int>(existing) : [];
        next.UnionWith(part);
        _anchorIndex = visualIndex;
        ApplySelection([.. next.OrderBy(i => i)]);
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || HandleZoomKey(e) || !Interactive || IsCalibrationTargetMode || IsPlacing || Layout is not { Nodes.Count: > 0 } layout)
        {
            return;
        }

        if (e.Key == Key.A && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            ApplySelection([.. layout.Nodes.Select(n => n.VisualIndex).Order()]);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && SelectedSegments is { Count: > 0 })
        {
            _anchorIndex = null;
            ApplySelection([]);
            e.Handled = true;
            return;
        }

        if (!AllowNodeDragging || SelectedSegments is not { Count: > 0 } selected)
        {
            return;
        }

        var (sx, sy) = e.Key switch
        {
            Key.Left => (-1, 0),
            Key.Right => (1, 0),
            Key.Up => (0, -1),
            Key.Down => (0, 1),
            _ => (0, 0),
        };
        if (sx == 0 && sy == 0)
        {
            return;
        }

        // One grid cell per press; Shift moves a quarter of one, exactly.
        var fine = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var stepX = (GridColumns > 0 ? 1.0 / GridColumns : 0.02) * (fine ? 0.25 : 1.0);
        var stepY = (GridRows > 0 ? 1.0 / GridRows : 0.02) * (fine ? 0.25 : 1.0);
        var move = new NodeMove([.. selected], sx * stepX, sy * stepY) { Nudge = true, Fine = fine };
        if (NodesMovedCommand?.CanExecute(move) == true)
        {
            NodesMovedCommand.Execute(move);
        }

        e.Handled = true;
    }

    private void HandleClickSelection(int? hit, KeyModifiers modifiers)
    {
        if (hit is not int v)
        {
            if (!modifiers.HasFlag(KeyModifiers.Control) && !modifiers.HasFlag(KeyModifiers.Shift))
            {
                _anchorIndex = null;
                ApplySelection([]);
            }

            return;
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            var anchor = _anchorIndex ?? v;
            var lo = Math.Min(anchor, v);
            var hi = Math.Max(anchor, v);
            var next = modifiers.HasFlag(KeyModifiers.Control) && SelectedSegments is { Count: > 0 } existing
                ? new HashSet<int>(existing)
                : [];
            for (var i = lo; i <= hi; i++)
            {
                next.Add(i);
            }

            ApplySelection([.. next.OrderBy(i => i)]);
            return;
        }

        if (!modifiers.HasFlag(KeyModifiers.Control) && SelectGroupsTogether && GroupIds is { } groups &&
            (uint)v < (uint)groups.Count && groups[v] >= 0)
        {
            // Merged segments act as one, so a click picks the whole group.
            var group = groups[v];
            _anchorIndex = v;
            ApplySelection([.. Enumerable.Range(0, groups.Count).Where(i => groups[i] == group)]);
            return;
        }

        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            var next = SelectedSegments is { Count: > 0 } existing ? new HashSet<int>(existing) : [];
            if (next.Remove(v))
            {
                if (_anchorIndex == v)
                {
                    _anchorIndex = next.Count > 0 ? next.Max() : null;
                }
            }
            else
            {
                next.Add(v);
                _anchorIndex = v;
            }

            ApplySelection([.. next.OrderBy(i => i)]);
            return;
        }

        _anchorIndex = v;
        ApplySelection([v]);
    }

    private void ApplySelection(int[] selection)
    {
        var current = SelectedSegments;
        if (current is not null && current.Count == selection.Length && current.SequenceEqual(selection))
        {
            return;
        }

        SetCurrentValue(SelectedSegmentsProperty, selection);
    }

    public override void Render(DrawingContext context)
    {
        _numberTags.Clear();
        _numberTagRects.Clear();
        _firstSegmentBadgeRect = null;
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 16 || bounds.Height < 16 || Layout is not { Nodes.Count: > 0 } layout)
        {
            return;
        }

        var viewport = Viewport(layout);
        var canvas = ComputeCanvasRect(bounds.Size, layout.AspectRatio);
        using var zoomClip = IsZoomed ? context.PushClip(viewport.Inflate(3)) : (DrawingContext.PushedState?)null;
        DrawShapeBackdrop(context, layout, canvas);

        var count = layout.Nodes.Count;
        var maskCapacity = count;
        for (var i = 0; i < count; i++)
        {
            var vi = layout.Nodes[i].VisualIndex;
            if (vi >= maskCapacity)
            {
                maskCapacity = vi + 1;
            }
        }

        var selectedMask = MarkIndices(SelectedSegments, maskCapacity, ref _selectedMask, out var selectedCount);
        var hasSelection = selectedCount > 0;
        var assignments = CalibrationAssignments;
        var isCalMode = IsCalibrationTargetMode && assignments is not null;
        var colors = Colors;
        var unplacedMask = MarkIndices(UnplacedSegments, maskCapacity, ref _unplacedMask, out _);
        var excludedMask = MarkIndices(ExcludedSegments, maskCapacity, ref _excludedMask, out _);
        List<(SegmentNode Node, Rect Rect)>? small = null;
        if (AllowNodeDragging && !Compact && !isCalMode)
        {
            DrawPartLines(context, layout, canvas);
        }

        for (var i = 0; i < count; i++)
        {
            var node = layout.Nodes[i];
            var rect = MapNodeRect(node.Bounds, canvas);
            var isSelected = selectedMask is not null && (uint)node.VisualIndex < (uint)maskCapacity && selectedMask[node.VisualIndex];
            var isHighlighted = HighlightedVisualIndex == node.VisualIndex;
            var isExcluded = !isCalMode && excludedMask is not null && (uint)node.VisualIndex < (uint)maskCapacity && excludedMask[node.VisualIndex];

            IBrush fill;
            if (isHighlighted)
            {
                fill = Brushes.White;
            }
            else if (isCalMode)
            {
                var mappedHw = node.VisualIndex < assignments!.Count ? assignments[node.VisualIndex] : null;
                fill = mappedHw is not null ? AssignedNodeTintBrush : UnassignedNodeBrush;
            }
            else if (isExcluded)
            {
                fill = PreviewDrawing.ExcludedFillBrush;
            }
            else if (colors is not null && node.VisualIndex < colors.Count)
            {
                var rgb = colors[node.VisualIndex];
                var alpha = hasSelection && !isSelected ? (byte)0x78 : (byte)0xF0;
                fill = _brushes.Get(alpha, rgb.R, rgb.G, rgb.B);
            }
            else
            {
                var placeholder = ScreenPreview.PlaceholderColor(node.VisualIndex, count);
                var alpha = hasSelection && !isSelected ? (byte)0x5C : (byte)0xDA;
                fill = _brushes.Get(alpha, placeholder.R, placeholder.G, placeholder.B);
            }

            if (isExcluded && !isHighlighted)
            {
                var isCircle = node.Primitive is SegmentPrimitive.Circle or SegmentPrimitive.BulbDome;
                var outlinePen = isSelected ? NodePen : PreviewDrawing.ExcludedOutlinePen;
                DrawNode(context, node, rect, fill, outlinePen);
                PreviewDrawing.DrawExcludedHatch(context, rect, isCircle);
                if (isSelected)
                {
                    DrawNode(context, node, rect.Deflate(1.5), null, PreviewDrawing.ExcludedOutlinePen);
                    DrawNode(context, node, rect, null, SelectedPen);
                }

                if (!Compact)
                {
                    var hasLabel = ShowLabels && rect.Width >= 14 && rect.Height >= 12;
                    PreviewDrawing.DrawExcludedIcon(context, rect, centered: !hasLabel);
                }
            }
            else
            {
                var pen = isHighlighted ? ActiveHighlightPen
                    : isSelected ? SelectedPen
                    : NodePen;

                DrawNode(context, node, rect, fill, pen);
                if (unplacedMask is not null && (uint)node.VisualIndex < (uint)maskCapacity && unplacedMask[node.VisualIndex] && !isCalMode)
                {
                    // Follows no part of the screen yet.
                    DrawNode(context, node, rect.Inflate(2.5), null, UnplacedPen);
                }
            }

            if (!Compact && ShowLabels)
            {
                if (rect.Width >= 14 && rect.Height >= 12)
                {
                    DrawNodeLabel(context, node, rect, isCalMode, isExcluded && !isHighlighted, assignments);
                }
                else if (!isCalMode)
                {
                    // Too small for its number: some get a tag once every tile is drawn.
                    (small ??= []).Add((node, rect));
                }
            }
        }

        if (!isCalMode && GroupIds is { Count: > 0 } groupIds)
        {
            DrawGroups(context, layout, canvas, groupIds);
        }

        if (small is not null)
        {
            DrawNumberTags(context, layout, small, selectedMask, selectedCount, maskCapacity, viewport);
        }

        if (ShowFirstSegmentMarker)
        {
            DrawFirstSegmentMarker(context, layout, canvas, viewport);
        }

        if (IsPlacing && PlacementGhost is RectN ghost)
        {
            // Where the next segment probably is: Enter puts it there.
            context.DrawRectangle(GhostFillBrush, GhostPen, MapNodeRect(ghost, canvas), 3, 3);
        }

        if (IsPlacing && PathDraft is { } draft)
        {
            DrawPathDraft(context, layout, canvas, draft, viewport);
        }

        if (_isDragging && _isMovingNodes && selectedMask is not null)
        {
            // Where the selected segments will land, or the two tiles that will swap places.
            var ((dx, dy), swapWith) = PreviewDrop(layout, _dragCurrent);
            SegmentNode? partner = null;
            if (swapWith >= 0)
            {
                for (var i = 0; i < count; i++)
                {
                    if (layout.Nodes[i].VisualIndex == swapWith)
                    {
                        partner = layout.Nodes[i];
                        break;
                    }
                }
            }

            for (var i = 0; i < count; i++)
            {
                var node = layout.Nodes[i];
                if ((uint)node.VisualIndex >= (uint)maskCapacity || !selectedMask[node.VisualIndex])
                {
                    continue;
                }

                if (partner is { } other)
                {
                    DrawNode(context, node, MapNodeRect(other.Bounds, canvas).Inflate(2), MarqueeFillBrush, MovingPen);
                    DrawNode(context, other, MapNodeRect(node.Bounds, canvas).Inflate(2), SwapFillBrush, SwapPen);
                }
                else
                {
                    var target = MapNodeRect(new RectN(node.Bounds.X + dx, node.Bounds.Y + dy, node.Bounds.W, node.Bounds.H), canvas);
                    DrawNode(context, node, target, MarqueeFillBrush, MovingPen);
                }
            }
        }
        else if (_isDragging && !IsCalibrationTargetMode && !IsPlacing)
        {
            var marquee = NormalizeRect(_pressPoint, _dragCurrent);
            context.DrawRectangle(MarqueeFillBrush, MarqueePen, marquee, 3, 3);
        }
    }

    /// <summary>Merged segments: a dot in their group's colour on each, joined by a faint dashed line in number order.</summary>
    private static void DrawGroups(DrawingContext context, DevicePhysicalLayout layout, Rect canvas, IReadOnlyList<int> groupIds)
    {
        var last = new Dictionary<int, Point>();
        var rects = new List<(Rect Rect, int Group)>();
        foreach (var node in layout.Nodes.OrderBy(n => n.VisualIndex))
        {
            if ((uint)node.VisualIndex >= (uint)groupIds.Count || groupIds[node.VisualIndex] is var group && group < 0)
            {
                continue;
            }

            var rect = MapNodeRect(node.Bounds, canvas);
            var colour = group % GroupColors.Length;
            if (last.TryGetValue(group, out var previous))
            {
                context.DrawLine(GroupLinePens[colour], previous, rect.Center);
            }

            last[group] = rect.Center;
            rects.Add((rect, colour));
        }

        foreach (var (rect, colour) in rects)
        {
            var radius = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.16, 2.5, 4.5);
            context.DrawEllipse(GroupBrushes[colour], NodePen, new Point(rect.Right - radius - 1, rect.Top + radius + 1), radius, radius);
        }
    }

    private void DrawShapeBackdrop(DrawingContext context, DevicePhysicalLayout layout, Rect canvas)
    {
        switch (layout.Shape)
        {
            case DeviceShapeKind.TvPerimeter:
            {
                var screenRect = new Rect(
                    canvas.X + (canvas.Width * 0.145),
                    canvas.Y + (canvas.Height * 0.175),
                    canvas.Width * 0.71,
                    canvas.Height * 0.65);
                context.DrawRectangle(TvScreenBrush, HousingPen, screenRect, 6, 6);
                break;
            }
            case DeviceShapeKind.DualLightBars:
            {
                // Group each bar into a subtle housing behind its nodes without per-frame LINQ allocations.
                _partUnionBuffer.Clear();
                for (var i = 0; i < layout.Nodes.Count; i++)
                {
                    var node = layout.Nodes[i];
                    var part = node.PartIndex ?? 0;
                    var r = MapNodeRect(node.Bounds, canvas);
                    var found = false;
                    for (var p = 0; p < _partUnionBuffer.Count; p++)
                    {
                        if (_partUnionBuffer[p].PartIndex == part)
                        {
                            _partUnionBuffer[p] = (part, _partUnionBuffer[p].Bounds.Union(r));
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        _partUnionBuffer.Add((part, r));
                    }
                }

                for (var p = 0; p < _partUnionBuffer.Count; p++)
                {
                    context.DrawRectangle(HousingBrush, HousingPen, _partUnionBuffer[p].Bounds.Inflate(4), 6, 6);
                }

                break;
            }
            case DeviceShapeKind.TableLamp:
            {
                var shade = new Rect(
                    canvas.X + (canvas.Width * 0.10),
                    canvas.Y + (canvas.Height * 0.05),
                    canvas.Width * 0.80,
                    canvas.Height * 0.76);
                context.DrawRectangle(HousingBrush, HousingPen, shade, 14, 14);
                var neck = new Rect(
                    canvas.X + (canvas.Width * 0.43),
                    canvas.Y + (canvas.Height * 0.81),
                    canvas.Width * 0.14,
                    canvas.Height * 0.08);
                context.FillRectangle(BulbBaseBrush, neck);
                var baseFoot = new Rect(
                    canvas.X + (canvas.Width * 0.28),
                    canvas.Y + (canvas.Height * 0.88),
                    canvas.Width * 0.44,
                    canvas.Height * 0.08);
                context.DrawRectangle(BulbBaseBrush, HousingPen, baseFoot, 4, 4);
                break;
            }
            case DeviceShapeKind.FloorLamp:
            {
                var column = new Rect(
                    canvas.X + (canvas.Width * 0.30),
                    canvas.Y + (canvas.Height * 0.04),
                    canvas.Width * 0.40,
                    canvas.Height * 0.84);
                context.DrawRectangle(HousingBrush, HousingPen, column, 6, 6);
                var foot = new Rect(
                    canvas.X + (canvas.Width * 0.18),
                    canvas.Y + (canvas.Height * 0.89),
                    canvas.Width * 0.64,
                    canvas.Height * 0.07);
                context.DrawRectangle(BulbBaseBrush, HousingPen, foot, 4, 4);
                break;
            }
            case DeviceShapeKind.Bulb:
            {
                var screw = new Rect(
                    canvas.X + (canvas.Width * 0.36),
                    canvas.Y + (canvas.Height * 0.72),
                    canvas.Width * 0.28,
                    canvas.Height * 0.19);
                context.DrawRectangle(BulbBaseBrush, HousingPen, screw, 4, 4);
                var tip = new Rect(
                    canvas.X + (canvas.Width * 0.43),
                    canvas.Y + (canvas.Height * 0.90),
                    canvas.Width * 0.14,
                    canvas.Height * 0.05);
                context.DrawRectangle(BulbBaseBrush, null, tip, 2, 2);
                break;
            }
            case DeviceShapeKind.Custom:
            {
                // A free canvas with a faint frame; while arranging, the grid the tiles snap to.
                context.DrawRectangle(null, HousingPen, canvas.Inflate(3), 8, 8);
                if (AllowNodeDragging && GridColumns > 0 && GridRows > 0)
                {
                    context.DrawGeometry(null, GridLinePen, GridLines(canvas, GridColumns, GridRows));
                }

                break;
            }
            case DeviceShapeKind.CurtainGrid:
            {
                var rail = new Rect(
                    canvas.X + (canvas.Width * 0.02),
                    canvas.Y + (canvas.Height * 0.02),
                    canvas.Width * 0.96,
                    Math.Max(4, canvas.Height * 0.04));
                context.DrawRectangle(BulbBaseBrush, HousingPen, rail, 2, 2);
                break;
            }
            default:
            {
                context.DrawRectangle(HousingBrush, HousingPen, canvas.Inflate(3), 8, 8);
                break;
            }
        }
    }

    /// <summary>
    /// The grid's lines for this canvas, built once and redrawn as they are until the canvas or grid changes. Cells
    /// smaller than a few pixels (a fine grid, zoomed out) get a line every so many cells instead of a grey wash.
    /// </summary>
    private Geometry GridLines(Rect canvas, int columns, int rows)
    {
        if (_gridLines.Lines is { } cached && _gridLines.Canvas == canvas && _gridLines.Columns == columns && _gridLines.Rows == rows)
        {
            return cached;
        }

        const double minSpacing = 5.0;
        var cell = Math.Min(canvas.Width / columns, canvas.Height / rows);
        var every = cell >= minSpacing ? 1 : (int)Math.Ceiling(minSpacing / Math.Max(cell, 0.01));
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var c = every; c < columns; c += every)
            {
                var x = canvas.X + (canvas.Width * c / columns);
                ctx.BeginFigure(new Point(x, canvas.Y), false);
                ctx.LineTo(new Point(x, canvas.Bottom));
                ctx.EndFigure(false);
            }

            for (var r = every; r < rows; r += every)
            {
                var y = canvas.Y + (canvas.Height * r / rows);
                ctx.BeginFigure(new Point(canvas.X, y), false);
                ctx.LineTo(new Point(canvas.Right, y));
                ctx.EndFigure(false);
            }
        }

        _gridLines = (canvas, columns, rows, geometry);
        return geometry;
    }

    /// <summary>White outline and a "1" badge at the outer corner of segment 1 (visual index 0).</summary>
    private void DrawFirstSegmentMarker(DrawingContext context, DevicePhysicalLayout layout, Rect canvas, Rect viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            return;
        }

        SegmentNode? first = null;
        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            if (node.VisualIndex == 0)
            {
                first = node;
                break;
            }
        }

        if (first is not SegmentNode marked)
        {
            return;
        }

        var rect = MapNodeRect(marked.Bounds, canvas);
        if (!rect.Intersects(viewport))
        {
            return;
        }

        DrawNode(context, marked, rect.Inflate(1.5), null, FirstSegmentPen);

        var diameter = Compact ? 10.0 : 14.0;
        diameter = Math.Max(8.0, Math.Min(diameter, Math.Min(viewport.Width, viewport.Height) / 3));
        var radius = diameter * 0.5;

        // The corner of the segment that points away from the middle of the light, kept inside the viewport.
        var middle = canvas.Center;
        var cx = rect.Center.X >= middle.X ? rect.Right : rect.Left;
        var cy = rect.Center.Y >= middle.Y ? rect.Bottom : rect.Top;
        cx = viewport.Width >= diameter
            ? Math.Clamp(cx, viewport.Left + radius, viewport.Right - radius)
            : viewport.Center.X;
        cy = viewport.Height >= diameter
            ? Math.Clamp(cy, viewport.Top + radius, viewport.Bottom - radius)
            : viewport.Center.Y;
        var badge = new Rect(cx - radius, cy - radius, diameter, diameter);
        _firstSegmentBadgeRect = badge;
        context.DrawEllipse(Brushes.White, FirstSegmentBadgePen, badge);

        var ft = _text.Get("1", diameter * 0.68, FirstSegmentBadgeTextBrush);
        context.DrawText(ft, new Point(cx - (ft.Width * 0.5), cy - (ft.Height * 0.5)));
    }

    private static void DrawNode(DrawingContext context, SegmentNode node, Rect rect, IBrush? fill, IPen pen)
    {
        switch (node.Primitive)
        {
            case SegmentPrimitive.Circle:
            case SegmentPrimitive.BulbDome:
            {
                var diameter = Math.Min(rect.Width, rect.Height);
                var square = new Rect(
                    rect.Center.X - (diameter * 0.5),
                    rect.Center.Y - (diameter * 0.5),
                    diameter,
                    diameter);
                context.DrawEllipse(fill, pen, square);
                break;
            }
            case SegmentPrimitive.PanelTile:
                context.DrawRectangle(fill, pen, rect, 4, 4);
                break;
            default:
                var radius = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.22, 1.5, 6);
                context.DrawRectangle(fill, pen, rect, radius, radius);
                break;
        }
    }

    private void DrawNodeLabel(
        DrawingContext context,
        SegmentNode node,
        Rect rect,
        bool isCalMode,
        bool isExcluded,
        IReadOnlyList<int?>? assignments)
    {
        string text;
        IBrush textBrush;
        if (isCalMode && assignments is not null)
        {
            var hw = node.VisualIndex < assignments.Count ? assignments[node.VisualIndex] : null;
            if (hw is int h)
            {
                text = string.Create(CultureInfo.InvariantCulture, $"#{h + 1}");
                textBrush = LabelBrush;
            }
            else
            {
                text = TextLayoutCache.Number(node.VisualIndex + 1);
                textBrush = MutedLabelBrush;
            }
        }
        else
        {
            var v2h = VisualToHardware;
            var hw = v2h is not null && node.VisualIndex < v2h.Count ? v2h[node.VisualIndex] : node.VisualIndex;
            text = hw != node.VisualIndex && rect.Width >= 28 && rect.Height >= 22
                ? string.Create(CultureInfo.InvariantCulture, $"{node.VisualIndex + 1}→{hw + 1}")
                : TextLayoutCache.Number(node.VisualIndex + 1);
            textBrush = isExcluded ? MutedLabelBrush : LabelBrush;
        }

        var fontSize = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.42, 8.5, 13.0);
        if (_text.Get(text, fontSize, textBrush).Width > rect.Width - 2)
        {
            // Fall back to short visual number if combined arrow badge doesn't fit cleanly.
            text = TextLayoutCache.Number(node.VisualIndex + 1);
        }

        PreviewDrawing.DrawShadowedLabel(context, _text, text, fontSize, rect, textBrush, LabelShadowBrush);
    }

    private static Rect MapNodeRect(RectN bounds, Rect canvas) => PreviewDrawing.MapRect(bounds, canvas, minSize: 1.0);

    private static bool[]? MarkIndices(IReadOnlyList<int>? indices, int capacity, ref bool[] mask, out int markedCount)
    {
        markedCount = 0;
        if (indices is not { Count: > 0 } || capacity <= 0)
        {
            return null;
        }

        if (mask.Length < capacity)
        {
            mask = new bool[capacity];
        }
        else
        {
            Array.Clear(mask, 0, capacity);
        }

        for (var i = 0; i < indices.Count; i++)
        {
            var idx = indices[i];
            if ((uint)idx < (uint)capacity && !mask[idx])
            {
                mask[idx] = true;
                markedCount++;
            }
        }

        return markedCount > 0 ? mask : null;
    }

    private static Rect NormalizeRect(Point a, Point b) => new(
        Math.Min(a.X, b.X),
        Math.Min(a.Y, b.Y),
        Math.Abs(b.X - a.X),
        Math.Abs(b.Y - a.Y));
}

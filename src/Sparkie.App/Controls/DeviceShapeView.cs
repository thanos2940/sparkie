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
public sealed class DeviceShapeView : Control, ICustomHitTest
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
    private static readonly IPen SelectedPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D)), 2.5);
    private static readonly IPen ActiveHighlightPen = new ImmutablePen(Brushes.White, 3.0);
    private static readonly IPen FirstSegmentPen = new ImmutablePen(Brushes.White, 2.0);
    private static readonly IPen FirstSegmentBadgePen = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Colors.Black, 0.45), 1.0);
    private static readonly IBrush FirstSegmentBadgeTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x15));
    private static readonly IBrush MarqueeFillBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D), 0.16);
    private static readonly IPen MarqueePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D)), 1.5, new ImmutableDashStyle([4, 3], 0));
    private static readonly Typeface LabelTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly IBrush GridDotBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x3A, 0x40, 0x4E));
    private static readonly IPen MovingPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xA9, 0x4D)), 2.0, new ImmutableDashStyle([4, 3], 0));

    private readonly Dictionary<uint, ImmutableSolidColorBrush> _brushCache = [];
    private bool _isPointerDown;
    private bool _isDragging;
    private Point _pressPoint;
    private Point _dragCurrent;
    private KeyModifiers _pressModifiers;
    private int? _pressNode;
    private int? _anchorIndex;
    private HashSet<int> _preDragSelection = [];
    private bool _isMovingNodes;
    private bool _selectedOnPress;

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
            AllowNodeDraggingProperty);
        AffectsMeasure<DeviceShapeView>(LayoutProperty, CompactProperty);
    }

    public event EventHandler<IReadOnlyList<int>>? SelectionChanged;

    public event EventHandler<int>? CalibrationNodeClicked;

    public event EventHandler<NodeMove>? NodesMoved;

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
        if (canvas.Width <= 0 || canvas.Height <= 0)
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
        if (!Interactive || Layout is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = point.Position;
        if (IsCalibrationTargetMode)
        {
            if (HitTestNode(pos) is int target)
            {
                CalibrationNodeClicked?.Invoke(this, target);
                if (NodeClickedCommand?.CanExecute(target) == true)
                {
                    NodeClickedCommand.Execute(target);
                }

                e.Handled = true;
            }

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
        if (!_isPointerDown || IsCalibrationTargetMode || Layout is null)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var dx = pos.X - _pressPoint.X;
        var dy = pos.Y - _pressPoint.Y;
        if (!_isDragging && ((dx * dx) + (dy * dy)) >= (DragThresholdPx * DragThresholdPx))
        {
            _isDragging = true;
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
        if (!_isPointerDown)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var wasDragging = _isDragging;
        var modifiers = _pressModifiers;
        var hit = _pressNode ?? HitTestNode(pos);

        var wasMoving = _isMovingNodes;
        var selectedOnPress = _selectedOnPress;
        _isPointerDown = false;
        _isDragging = false;
        _isMovingNodes = false;
        _selectedOnPress = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        if (wasMoving && wasDragging && Layout is not null && SelectedSegments is { Count: > 0 } moved)
        {
            var (dx, dy) = MoveDelta(Layout, pos);
            if (Math.Abs(dx) > 1e-6 || Math.Abs(dy) > 1e-6)
            {
                var move = new NodeMove([.. moved], dx, dy);
                NodesMoved?.Invoke(this, move);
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
        _isPointerDown = false;
        _isDragging = false;
        _isMovingNodes = false;
        InvalidateVisual();
    }

    /// <summary>
    /// How far the selected segments move for the pointer at <paramref name="pos"/>, in canvas units, stopped at the
    /// canvas edge the way <see cref="CustomSegmentLayout.Move"/> stops them.
    /// </summary>
    private (double Dx, double Dy) MoveDelta(DevicePhysicalLayout layout, Point pos)
    {
        var canvas = ComputeCanvasRect(Bounds.Size, layout.AspectRatio);
        if (canvas.Width <= 0 || canvas.Height <= 0 || SelectedSegments is not { Count: > 0 } selected)
        {
            return (0, 0);
        }

        var dx = (pos.X - _pressPoint.X) / canvas.Width;
        var dy = (pos.Y - _pressPoint.Y) / canvas.Height;
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var node in layout.Nodes)
        {
            if (selected.Contains(node.VisualIndex))
            {
                x0 = Math.Min(x0, node.Bounds.X);
                y0 = Math.Min(y0, node.Bounds.Y);
                x1 = Math.Max(x1, node.Bounds.Right);
                y1 = Math.Max(y1, node.Bounds.Bottom);
            }
        }

        if (x0 > x1)
        {
            return (0, 0);
        }

        return (Math.Clamp(dx, -x0, 1.0 - x1), Math.Clamp(dy, -y0, 1.0 - y1));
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

    private void ApplySelection(IReadOnlyList<int> selection)
    {
        var current = SelectedSegments;
        if (current is not null && current.Count == selection.Count && current.SequenceEqual(selection))
        {
            return;
        }

        SetCurrentValue(SelectedSegmentsProperty, selection);
        SelectionChanged?.Invoke(this, selection);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 16 || bounds.Height < 16 || Layout is not { Nodes.Count: > 0 } layout)
        {
            return;
        }

        var canvas = ComputeCanvasRect(bounds.Size, layout.AspectRatio);
        DrawShapeBackdrop(context, layout, canvas);

        var selectedSet = SelectedSegments is { Count: > 0 } sel ? new HashSet<int>(sel) : null;
        var hasSelection = selectedSet is { Count: > 0 };
        var assignments = CalibrationAssignments;
        var isCalMode = IsCalibrationTargetMode && assignments is not null;
        var colors = Colors;
        var count = layout.Nodes.Count;

        for (var i = 0; i < count; i++)
        {
            var node = layout.Nodes[i];
            var rect = MapNodeRect(node.Bounds, canvas);
            var isSelected = selectedSet?.Contains(node.VisualIndex) == true;
            var isHighlighted = HighlightedVisualIndex == node.VisualIndex;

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
            else if (colors is not null && node.VisualIndex < colors.Count)
            {
                var rgb = colors[node.VisualIndex];
                var alpha = hasSelection && !isSelected ? (byte)0x78 : (byte)0xF0;
                fill = GetBrush(alpha, rgb.R, rgb.G, rgb.B);
            }
            else
            {
                var placeholder = ScreenPreview.PlaceholderColor(node.VisualIndex, count);
                var alpha = hasSelection && !isSelected ? (byte)0x5C : (byte)0xDA;
                fill = GetBrush(alpha, placeholder.R, placeholder.G, placeholder.B);
            }

            var pen = isHighlighted ? ActiveHighlightPen
                : isSelected ? SelectedPen
                : NodePen;

            DrawNode(context, node, rect, fill, pen);

            if (!Compact && ShowLabels && rect.Width >= 14 && rect.Height >= 12)
            {
                DrawNodeLabel(context, node, rect, isCalMode, assignments);
            }
        }

        if (ShowFirstSegmentMarker)
        {
            DrawFirstSegmentMarker(context, layout, canvas, bounds);
        }

        if (_isDragging && _isMovingNodes && selectedSet is not null)
        {
            // Where the selected segments will land.
            var (dx, dy) = MoveDelta(layout, _dragCurrent);
            foreach (var node in layout.Nodes)
            {
                if (selectedSet.Contains(node.VisualIndex))
                {
                    var target = MapNodeRect(new RectN(node.Bounds.X + dx, node.Bounds.Y + dy, node.Bounds.W, node.Bounds.H), canvas);
                    DrawNode(context, node, target, MarqueeFillBrush, MovingPen);
                }
            }
        }
        else if (_isDragging && !IsCalibrationTargetMode)
        {
            var marquee = NormalizeRect(_pressPoint, _dragCurrent);
            context.DrawRectangle(MarqueeFillBrush, MarqueePen, marquee, 3, 3);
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
                // Group each bar into a subtle housing behind its nodes.
                foreach (var group in layout.Nodes.GroupBy(n => n.PartIndex ?? 0))
                {
                    Rect? union = null;
                    foreach (var node in group)
                    {
                        var r = MapNodeRect(node.Bounds, canvas);
                        union = union is null ? r : union.Value.Union(r);
                    }

                    if (union is Rect u)
                    {
                        context.DrawRectangle(HousingBrush, HousingPen, u.Inflate(4), 6, 6);
                    }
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
                // A free canvas: a dot grid to place segments on, plus a faint frame.
                context.DrawRectangle(null, HousingPen, canvas.Inflate(3), 8, 8);
                if (AllowNodeDragging)
                {
                    const int steps = 20;
                    var dot = Math.Max(1.0, Math.Min(canvas.Width, canvas.Height) / 240);
                    for (var gx = 1; gx < steps; gx++)
                    {
                        for (var gy = 1; gy < steps; gy++)
                        {
                            var p = new Point(canvas.X + (canvas.Width * gx / steps), canvas.Y + (canvas.Height * gy / steps));
                            context.DrawEllipse(GridDotBrush, null, p, dot, dot);
                        }
                    }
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

    /// <summary>White outline and a "1" badge at the outer corner of segment 1 (visual index 0).</summary>
    private void DrawFirstSegmentMarker(DrawingContext context, DevicePhysicalLayout layout, Rect canvas, Rect bounds)
    {
        SegmentNode? first = null;
        foreach (var node in layout.Nodes)
        {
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
        DrawNode(context, marked, rect.Inflate(1.5), null, FirstSegmentPen);

        var diameter = Compact ? 10.0 : 14.0;
        diameter = Math.Max(8.0, Math.Min(diameter, Math.Min(bounds.Width, bounds.Height) / 3));
        var radius = diameter * 0.5;

        // The corner of the segment that points away from the middle of the light, kept inside the control.
        var middle = canvas.Center;
        var cx = rect.Center.X >= middle.X ? rect.Right : rect.Left;
        var cy = rect.Center.Y >= middle.Y ? rect.Bottom : rect.Top;
        cx = Math.Clamp(cx, bounds.Left + radius, Math.Max(bounds.Left + radius, bounds.Right - radius));
        cy = Math.Clamp(cy, bounds.Top + radius, Math.Max(bounds.Top + radius, bounds.Bottom - radius));
        var badge = new Rect(cx - radius, cy - radius, diameter, diameter);
        context.DrawEllipse(Brushes.White, FirstSegmentBadgePen, badge);

        var ft = new FormattedText("1", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, diameter * 0.68, FirstSegmentBadgeTextBrush);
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
        IReadOnlyList<int?>? assignments)
    {
        string text;
        IBrush textBrush;
        if (isCalMode && assignments is not null)
        {
            var hw = node.VisualIndex < assignments.Count ? assignments[node.VisualIndex] : null;
            if (hw is int h)
            {
                text = $"#{h + 1}";
                textBrush = LabelBrush;
            }
            else
            {
                text = (node.VisualIndex + 1).ToString(CultureInfo.InvariantCulture);
                textBrush = MutedLabelBrush;
            }
        }
        else
        {
            var v2h = VisualToHardware;
            var hw = v2h is not null && node.VisualIndex < v2h.Count ? v2h[node.VisualIndex] : node.VisualIndex;
            text = hw != node.VisualIndex && rect.Width >= 28 && rect.Height >= 22
                ? $"{node.VisualIndex + 1}→{hw + 1}"
                : (node.VisualIndex + 1).ToString(CultureInfo.InvariantCulture);
            textBrush = LabelBrush;
        }

        var fontSize = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.42, 8.5, 13.0);
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, fontSize, textBrush);
        if (ft.Width > rect.Width - 2)
        {
            // Fall back to short visual number if combined arrow badge doesn't fit cleanly.
            var shortText = (node.VisualIndex + 1).ToString(CultureInfo.InvariantCulture);
            ft = new FormattedText(shortText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, fontSize, textBrush);
            text = shortText;
        }

        var origin = new Point(rect.Center.X - (ft.Width * 0.5), rect.Center.Y - (ft.Height * 0.5));
        var shadow = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, fontSize, LabelShadowBrush);
        context.DrawText(shadow, origin + new Point(1, 1));
        context.DrawText(ft, origin);
    }

    private Rect ComputeCanvasRect(Size size, double aspectRatio)
    {
        var pad = Compact ? 6.0 : 12.0;
        var ratio = aspectRatio > 0.1 ? aspectRatio : 1.0;
        var availW = Math.Max(0, size.Width - (2 * pad));
        var availH = Math.Max(0, size.Height - (2 * pad));
        if (availW <= 0 || availH <= 0)
        {
            return default;
        }

        var width = Math.Min(availW, availH * ratio);
        var height = width / ratio;
        return new Rect((size.Width - width) * 0.5, (size.Height - height) * 0.5, width, height);
    }

    private static Rect MapNodeRect(RectN bounds, Rect canvas) => new(
        canvas.X + (bounds.X * canvas.Width),
        canvas.Y + (bounds.Y * canvas.Height),
        Math.Max(1.0, bounds.W * canvas.Width),
        Math.Max(1.0, bounds.H * canvas.Height));

    private static Rect NormalizeRect(Point a, Point b) => new(
        Math.Min(a.X, b.X),
        Math.Min(a.Y, b.Y),
        Math.Abs(b.X - a.X),
        Math.Abs(b.Y - a.Y));

    private ImmutableSolidColorBrush GetBrush(byte a, byte r, byte g, byte b)
    {
        var key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        if (!_brushCache.TryGetValue(key, out var brush))
        {
            if (_brushCache.Count >= 512)
            {
                _brushCache.Clear();
            }

            brush = new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));
            _brushCache[key] = brush;
        }

        return brush;
    }
}

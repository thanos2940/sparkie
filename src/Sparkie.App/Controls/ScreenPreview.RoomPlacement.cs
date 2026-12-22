using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

public sealed partial class ScreenPreview
{
    private const double RoomPlacementMargin = 80;
    private const double RoomRotateStem = 20;
    private const double RoomRotateHandleRadius = 5.5;
    private const double RoomScaleHandleHitRadius = 7.0;
    private const double RoomViewportInset = 12.0;

    private static readonly IBrush RoomBackdropBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x13, 0x16, 0x1E), 0.78);
    private static readonly IPen RoomBackdropPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.20), 1);
    private static readonly IPen RoomSelectedFramePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.75, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen RoomRotateStemPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5);
    private static readonly IBrush RoomTagFill = new ImmutableSolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18), 0.86);
    private static readonly IBrush RoomTagTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xF4));

    private readonly List<RoomHit> _roomHits = [];
    private bool _hasRoomTransforms;

    private string? _roomEditLayerId;
    private RoomTransform _roomEditStart;
    private RoomTransform _roomEditCurrent;
    private Point _roomEditCenterPx;
    private double _roomScaleStartDist;
    private double _roomRotateStartAngle;
    private bool _roomDragged;

    private readonly record struct RoomHit(
        string LayerId,
        RoomTransform Transform,
        Point CenterPx,
        double WidthPx,
        double HeightPx,
        double RotationDeg,
        Rect AxisAlignedBounds,
        Point[] CornersPx,
        Point RotateHandlePx);

    /// <summary>Last rendered axis-aligned bounds of a room-placed light in control coordinates, or null if not drawn in room space.</summary>
    public Rect? GetRoomDeviceBounds(string layerId)
    {
        for (var i = _roomHits.Count - 1; i >= 0; i--)
        {
            if (_roomHits[i].LayerId == layerId)
            {
                return _roomHits[i].AxisAlignedBounds;
            }
        }

        return null;
    }

    /// <summary>Last rendered corner scale handle centre (0=TL, 1=TR, 2=BR, 3=BL) for a room-placed light, or null.</summary>
    public Point? GetRoomScaleHandle(string layerId, int corner)
    {
        if ((uint)corner >= 4)
        {
            return null;
        }

        for (var i = _roomHits.Count - 1; i >= 0; i--)
        {
            if (_roomHits[i].LayerId == layerId)
            {
                return _roomHits[i].CornersPx[corner];
            }
        }

        return null;
    }

    /// <summary>Last rendered rotation handle centre for a room-placed light, or null.</summary>
    public Point? GetRoomRotateHandle(string layerId)
    {
        for (var i = _roomHits.Count - 1; i >= 0; i--)
        {
            if (_roomHits[i].LayerId == layerId)
            {
                return _roomHits[i].RotateHandlePx;
            }
        }

        return null;
    }

    private static bool HasAnyRoomTransform(IReadOnlyList<PreviewLayer>? layers)
    {
        if (layers is null)
        {
            return false;
        }

        for (var i = 0; i < layers.Count; i++)
        {
            if (layers[i].RoomTransform.HasValue)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsLayerRoomPlaced(PreviewLayer layer) =>
        layer.PhysicalLayout is not null && (layer.RoomTransform.HasValue || IsRoomPlacementMode);

    private RoomTransform ResolveRoomTransform(PreviewLayer layer, int layerIndex, Rect screen)
    {
        if (_roomEditLayerId == layer.Id && _mode is DragMode.RoomMove or DragMode.RoomScale or DragMode.RoomRotate)
        {
            return _roomEditCurrent;
        }

        if (layer.RoomTransform is { } saved)
        {
            return saved.Clamped();
        }

        var screenAspect = screen.Height > 1 ? screen.Width / screen.Height : RoomPlacement.DefaultScreenAspect;
        return RoomPlacement.DefaultTransform(layer.PhysicalLayout!, layer.Zones, layerIndex, screenAspect);
    }

    private void DrawRoomPlacedLight(
        DrawingContext context,
        PreviewLayer layer,
        int layerIndex,
        Rect screen,
        bool isHighlighted)
    {
        var layout = layer.PhysicalLayout!;
        var transform = ResolveRoomTransform(layer, layerIndex, screen);
        var screenAspect = screen.Height > 1 ? screen.Width / screen.Height : RoomPlacement.DefaultScreenAspect;
        var (baseW, baseH) = RoomPlacement.BaseFootprint(layout, screenAspect);

        var widthPx = Math.Max(14, baseW * transform.Scale * screen.Height);
        var heightPx = Math.Max(14, baseH * transform.Scale * screen.Height);
        var centerPx = new Point(
            screen.X + (transform.X * screen.Width),
            screen.Y + (transform.Y * screen.Height));
        var localRect = new Rect(centerPx.X - (widthPx * 0.5), centerPx.Y - (heightPx * 0.5), widthPx, heightPx);

        var rad = transform.RotationDeg * (Math.PI / 180.0);
        var matrix = Matrix.CreateTranslation(-centerPx.X, -centerPx.Y)
            * Matrix.CreateRotation(rad)
            * Matrix.CreateTranslation(centerPx.X, centerPx.Y);

        var colors = layer.Colors;
        var count = Math.Max(1, layout.Nodes.Count);
        var walk = isHighlighted && HighlightSegment is int w && (uint)w < (uint)count ? HighlightSegment : null;
        var selected = isHighlighted && !IsRoomPlacementMode ? MarkSelected(count) : null;

        using (context.PushTransform(matrix))
        {
            // Subtle dark housing behind the light's segments so overlapping shapes read clearly.
            var housing = localRect.Inflate(3);
            context.DrawRectangle(RoomBackdropBrush, RoomBackdropPen, housing, 5, 5);

            Rect? firstNodeRect = null;
            for (var i = 0; i < layout.Nodes.Count; i++)
            {
                var node = layout.Nodes[i];
                var nx = transform.FlipX ? 1.0 - (node.Bounds.X + node.Bounds.W) : node.Bounds.X;
                var ny = transform.FlipY ? 1.0 - (node.Bounds.Y + node.Bounds.H) : node.Bounds.Y;
                var segRect = new Rect(
                    localRect.X + (nx * localRect.Width),
                    localRect.Y + (ny * localRect.Height),
                    Math.Max(3, node.Bounds.W * localRect.Width),
                    Math.Max(3, node.Bounds.H * localRect.Height));

                Rgb rgb;
                IPen? pen = null;
                if (walk is int lit)
                {
                    rgb = node.VisualIndex == lit ? (node.VisualIndex == 0 ? WalkFirst : Rgb.White) : WalkDark;
                    if (node.VisualIndex == lit)
                    {
                        pen = WalkBlockPen;
                    }
                }
                else
                {
                    rgb = colors is not null && (uint)node.VisualIndex < (uint)colors.Count
                        ? colors[node.VisualIndex]
                        : PlaceholderColor(node.VisualIndex, count);
                }

                var brush = _brushes.Get(rgb);
                if (node.Primitive is SegmentPrimitive.Circle or SegmentPrimitive.BulbDome)
                {
                    context.DrawEllipse(brush, pen, segRect.Center, segRect.Width * 0.5, segRect.Height * 0.5);
                }
                else
                {
                    var cornerR = Math.Min(3.0, Math.Min(segRect.Width, segRect.Height) * 0.3);
                    context.DrawRectangle(brush, pen, segRect, cornerR, cornerR);
                }

                if (selected is not null && (uint)node.VisualIndex < (uint)count && selected[node.VisualIndex])
                {
                    context.DrawRectangle(SelectedBlockPen, segRect.Inflate(1.5), 3);
                }

                if (node.VisualIndex == 0)
                {
                    firstNodeRect = segRect;
                }

                if (!IsRoomPlacementMode)
                {
                    _blockHits.Add((layer.Id, node.VisualIndex, TransformRect(segRect, matrix)));
                }
            }

            if (isHighlighted && firstNodeRect is { } first && !IsRoomPlacementMode)
            {
                context.DrawRectangle(FirstBlockPen, first.Inflate(1.5), 3);
                DrawFirstBadge(context, first);
            }
        }

        // Compute rotated corners and rotation handle in control coordinates for handles and hit-testing.
        var frameRect = localRect.Inflate(4);
        var corners = new Point[]
        {
            matrix.Transform(frameRect.TopLeft),
            matrix.Transform(frameRect.TopRight),
            matrix.Transform(frameRect.BottomRight),
            matrix.Transform(frameRect.BottomLeft),
        };
        var topMid = matrix.Transform(new Point(frameRect.Center.X, frameRect.Top));
        var rotateHandle = matrix.Transform(new Point(frameRect.Center.X, frameRect.Top - RoomRotateStem));

        var aabb = BoundsOf(corners);
        _roomHits.Add(new RoomHit(
            layer.Id,
            transform,
            centerPx,
            frameRect.Width,
            frameRect.Height,
            transform.RotationDeg,
            aabb,
            corners,
            rotateHandle));

        if (IsRoomPlacementMode)
        {
            if (isHighlighted)
            {
                using (context.PushTransform(matrix))
                {
                    context.DrawRectangle(RoomSelectedFramePen, frameRect, 4);
                }

                context.DrawLine(RoomRotateStemPen, topMid, rotateHandle);
                context.DrawEllipse(HandleBrush, HandlePen, rotateHandle, RoomRotateHandleRadius, RoomRotateHandleRadius);

                for (var c = 0; c < corners.Length; c++)
                {
                    var p = corners[c];
                    var h = new Rect(p.X - (HandleSize * 0.5), p.Y - (HandleSize * 0.5), HandleSize, HandleSize);
                    context.DrawRectangle(HandleBrush, HandlePen, h, 1.5, 1.5);
                }
            }

            DrawRoomDeviceTag(context, layer.Name, aabb, isHighlighted);
        }
    }

    private void DrawRoomDeviceTag(DrawingContext context, string name, Rect aabb, bool isHighlighted)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var text = _text.Get(name, 10.5, RoomTagTextBrush);
        var padX = 6.0;
        var padY = 2.0;
        var tagW = text.Width + (padX * 2);
        var tagH = text.Height + (padY * 2);
        var x = Math.Clamp(aabb.Center.X - (tagW * 0.5), 4, Math.Max(4, Bounds.Width - tagW - 4));
        var y = aabb.Bottom + 4;
        if (y + tagH > Bounds.Height - 2)
        {
            y = Math.Max(2, aabb.Top - tagH - 4);
        }

        var tagRect = new Rect(x, y, tagW, tagH);
        var borderPen = isHighlighted ? HandlePen : RoomBackdropPen;
        context.DrawRectangle(RoomTagFill, borderPen, tagRect, 4, 4);
        context.DrawText(text, new Point(tagRect.X + padX, tagRect.Y + padY));
    }

    private void OnRoomPointerPressed(PointerPressedEventArgs e, Rect screen)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var pos = point.Position;
        Focus();
        _dragStartPoint = pos;
        _dragCurrentPoint = pos;
        _roomDragged = false;

        // 1. Check highlighted device's rotation handle and corner scale handles first.
        if (HighlightId is { } highlightId && FindRoomHit(highlightId) is { } selectedHit)
        {
            if (Distance(pos, selectedHit.RotateHandlePx) <= RoomRotateHandleRadius + 4.5)
            {
                BeginRoomEdit(selectedHit, DragMode.RoomRotate, pos, e);
                return;
            }

            var corner = HitRoomCorner(selectedHit, pos);
            if (corner >= 0)
            {
                BeginRoomEdit(selectedHit, DragMode.RoomScale, pos, e);
                return;
            }
        }

        // 2. Check any visible room-placed device body (top-most drawn first).
        if (HitRoomBody(pos) is { } hit)
        {
            if (hit.LayerId != HighlightId)
            {
                var pick = new PreviewPick(hit.LayerId, 0);
                if (LightPickedCommand?.CanExecute(pick) == true)
                {
                    LightPickedCommand.Execute(pick);
                }
            }

            BeginRoomEdit(hit, DragMode.RoomMove, pos, e);
            return;
        }

        _ = screen;
    }

    private void BeginRoomEdit(RoomHit hit, DragMode mode, Point pos, PointerPressedEventArgs e)
    {
        _mode = mode;
        _roomEditLayerId = hit.LayerId;
        _roomEditStart = hit.Transform;
        _roomEditCurrent = hit.Transform;
        _roomEditCenterPx = hit.CenterPx;
        _roomScaleStartDist = Math.Max(8.0, Distance(pos, hit.CenterPx));
        _roomRotateStartAngle = Math.Atan2(pos.Y - hit.CenterPx.Y, pos.X - hit.CenterPx.X) * (180.0 / Math.PI);
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    private void OnRoomPointerMoved(PointerEventArgs e, Rect screen)
    {
        var pos = e.GetPosition(this);
        if (_mode == DragMode.None)
        {
            UpdateRoomHoverCursor(pos);
            return;
        }

        if (_roomEditLayerId is null)
        {
            return;
        }

        _dragCurrentPoint = pos;
        if (Distance(_dragStartPoint, pos) >= MinDragPixels)
        {
            _roomDragged = true;
        }

        switch (_mode)
        {
            case DragMode.RoomMove:
            {
                var dxPx = pos.X - _dragStartPoint.X;
                var dyPx = pos.Y - _dragStartPoint.Y;
                var newCenterX = _roomEditCenterPx.X + dxPx;
                var newCenterY = _roomEditCenterPx.Y + dyPx;

                // Keep the device center inside the visible ScreenPreview viewport AND within normalized room bounds.
                var minPxX = Math.Min(RoomViewportInset, Bounds.Width * 0.5);
                var maxPxX = Math.Max(minPxX, Bounds.Width - RoomViewportInset);
                var minPxY = Math.Min(RoomViewportInset, Bounds.Height * 0.5);
                var maxPxY = Math.Max(minPxY, Bounds.Height - RoomViewportInset);
                newCenterX = Math.Clamp(newCenterX, minPxX, maxPxX);
                newCenterY = Math.Clamp(newCenterY, minPxY, maxPxY);

                var nx = screen.Width > 0 ? (newCenterX - screen.X) / screen.Width : _roomEditStart.X;
                var ny = screen.Height > 0 ? (newCenterY - screen.Y) / screen.Height : _roomEditStart.Y;
                _roomEditCurrent = new RoomTransform(
                    nx,
                    ny,
                    _roomEditStart.Scale,
                    _roomEditStart.RotationDeg,
                    _roomEditStart.FlipX,
                    _roomEditStart.FlipY).Clamped();
                break;
            }

            case DragMode.RoomScale:
            {
                var dist = Distance(pos, _roomEditCenterPx);
                var ratio = _roomScaleStartDist > 1e-6 ? dist / _roomScaleStartDist : 1.0;
                _roomEditCurrent = new RoomTransform(
                    _roomEditStart.X,
                    _roomEditStart.Y,
                    _roomEditStart.Scale * ratio,
                    _roomEditStart.RotationDeg,
                    _roomEditStart.FlipX,
                    _roomEditStart.FlipY).Clamped();
                break;
            }

            case DragMode.RoomRotate:
            {
                var angle = Math.Atan2(pos.Y - _roomEditCenterPx.Y, pos.X - _roomEditCenterPx.X) * (180.0 / Math.PI);
                var nextDeg = _roomEditStart.RotationDeg + (angle - _roomRotateStartAngle);
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    nextDeg = Math.Round(nextDeg / 15.0) * 15.0;
                }

                _roomEditCurrent = new RoomTransform(
                    _roomEditStart.X,
                    _roomEditStart.Y,
                    _roomEditStart.Scale,
                    nextDeg,
                    _roomEditStart.FlipX,
                    _roomEditStart.FlipY).Clamped();
                break;
            }
        }

        SetCurrentValue(LiveRoomTransformProperty, new RoomTransformEdit(_roomEditLayerId, _roomEditCurrent));
        InvalidateVisual();
        e.Handled = true;
    }

    private void OnRoomPointerReleased(PointerReleasedEventArgs e)
    {
        var mode = _mode;
        var layerId = _roomEditLayerId;
        var edited = _roomEditCurrent;
        var start = _roomEditStart;
        var dragged = _roomDragged;

        _mode = DragMode.None;
        _roomEditLayerId = null;
        _roomDragged = false;
        SetCurrentValue(LiveRoomTransformProperty, null);

        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }

        InvalidateVisual();
        e.Handled = true;

        if (mode is not (DragMode.RoomMove or DragMode.RoomScale or DragMode.RoomRotate) || layerId is null)
        {
            return;
        }

        if (dragged && !SameTransform(start, edited))
        {
            var commit = new RoomTransformEdit(layerId, edited.Clamped());
            if (RoomTransformCommittedCommand?.CanExecute(commit) == true)
            {
                RoomTransformCommittedCommand.Execute(commit);
            }
        }
    }

    private void UpdateRoomHoverCursor(Point pos)
    {
        Cursor? cursor = null;
        if (HighlightId is { } highlightId && FindRoomHit(highlightId) is { } selectedHit)
        {
            if (Distance(pos, selectedHit.RotateHandlePx) <= RoomRotateHandleRadius + 4.5)
            {
                cursor = _handCursor ??= new Cursor(StandardCursorType.Hand);
            }
            else
            {
                var corner = HitRoomCorner(selectedHit, pos);
                if (corner >= 0)
                {
                    cursor = corner is 0 or 2
                        ? _resizeNwseCursor ??= new Cursor(StandardCursorType.TopLeftCorner)
                        : _resizeNeswCursor ??= new Cursor(StandardCursorType.TopRightCorner);
                }
            }
        }

        if (cursor is null && HitRoomBody(pos) is { } hit)
        {
            cursor = hit.LayerId == HighlightId
                ? _moveCursor ??= new Cursor(StandardCursorType.SizeAll)
                : _handCursor ??= new Cursor(StandardCursorType.Hand);
        }

        if (!ReferenceEquals(Cursor, cursor))
        {
            Cursor = cursor;
        }
    }

    private RoomHit? FindRoomHit(string layerId)
    {
        for (var i = _roomHits.Count - 1; i >= 0; i--)
        {
            if (_roomHits[i].LayerId == layerId)
            {
                return _roomHits[i];
            }
        }

        return null;
    }

    private RoomHit? HitRoomBody(Point pos)
    {
        for (var i = _roomHits.Count - 1; i >= 0; i--)
        {
            var hit = _roomHits[i];
            var dx = pos.X - hit.CenterPx.X;
            var dy = pos.Y - hit.CenterPx.Y;
            var rad = -hit.RotationDeg * (Math.PI / 180.0);
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            var localX = (dx * cos) - (dy * sin);
            var localY = (dx * sin) + (dy * cos);
            if (Math.Abs(localX) <= (hit.WidthPx * 0.5) + 4 && Math.Abs(localY) <= (hit.HeightPx * 0.5) + 4)
            {
                return hit;
            }
        }

        return null;
    }

    private static int HitRoomCorner(RoomHit hit, Point pos)
    {
        for (var i = 0; i < hit.CornersPx.Length; i++)
        {
            if (Distance(pos, hit.CornersPx[i]) <= RoomScaleHandleHitRadius)
            {
                return i;
            }
        }

        return -1;
    }

    private static Rect TransformRect(Rect rect, Matrix matrix)
    {
        Span<Point> pts =
        [
            matrix.Transform(rect.TopLeft),
            matrix.Transform(rect.TopRight),
            matrix.Transform(rect.BottomRight),
            matrix.Transform(rect.BottomLeft),
        ];
        return BoundsOf(pts);
    }

    private static Rect BoundsOf(ReadOnlySpan<Point> pts)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (var i = 0; i < pts.Length; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    private static bool SameTransform(RoomTransform a, RoomTransform b) =>
        Math.Abs(a.X - b.X) < 1e-5
        && Math.Abs(a.Y - b.Y) < 1e-5
        && Math.Abs(a.Scale - b.Scale) < 1e-5
        && Math.Abs(a.RotationDeg - b.RotationDeg) < 1e-4
        && a.FlipX == b.FlipX
        && a.FlipY == b.FlipY;
}

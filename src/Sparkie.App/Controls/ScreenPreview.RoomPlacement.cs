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
    private const double RoomCornerHandlePad = (HandleSize * 0.5) + 1.0;
    private const double RoomRotateHandlePad = RoomRotateHandleRadius + 1.0;
    private const double RoomHandleEdgePad = 2.0;

    private static readonly IBrush RoomBackdropBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x13, 0x16, 0x1E), 0.78);
    private static readonly IPen RoomBackdropPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.20), 1);
    private static readonly IPen RoomSelectedFramePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.75, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen RoomRotateStemPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5);
    private static readonly IBrush RoomRotateHandleBrush = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor);
    private static readonly IPen RoomRotateHandlePen = new ImmutablePen(Brushes.White, 1.5);
    private static readonly IBrush RoomTagFill = new ImmutableSolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18), 0.86);
    private static readonly IBrush RoomTagTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xF4));

    private readonly List<RoomHit> _roomHits = [];

    private string? _roomEditLayerId;
    private DevicePhysicalLayout? _roomEditLayout;
    private RoomTransform _roomEditStart;
    private RoomTransform _roomEditCurrent;
    private Point _roomEditCenterPx;
    private double _roomScaleStartDist;
    private double _roomRotateStartAngle;
    private bool _roomDragged;

    private readonly record struct RoomGeometry(
        Point CenterPx,
        Rect LocalRect,
        Rect FrameRect,
        Matrix Matrix,
        Point[] CornersPx,
        Point RotateStemAnchorPx,
        Point RotateHandlePx,
        Rect AxisAlignedBounds);

    private readonly record struct RoomSegmentHit(int VisualIndex, Rect LocalRect, Rect TransformedBounds);

    private readonly record struct RoomHit(
        string LayerId,
        RoomTransform Transform,
        Point CenterPx,
        double WidthPx,
        double HeightPx,
        double RotationDeg,
        Rect AxisAlignedBounds,
        Point[] CornersPx,
        Point RotateHandlePx,
        RoomSegmentHit[] Segments);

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

    /// <summary>Last rendered axis-aligned bounds of a room-placed light's segment in control coordinates, or null.</summary>
    public Rect? GetRoomSegmentBounds(string layerId, int visualIndex)
    {
        if (FindRoomHit(layerId) is { } hit)
        {
            foreach (var segment in hit.Segments)
            {
                if (segment.VisualIndex == visualIndex)
                {
                    return segment.TransformedBounds;
                }
            }
        }

        return null;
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
        var defaultTransform = RoomPlacement.DefaultTransform(layer.PhysicalLayout!, layer.Zones, layerIndex, screenAspect);
        return ClampTransformCenterToViewport(layer.PhysicalLayout!, defaultTransform, screen, new Rect(Bounds.Size));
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
        var viewport = new Rect(Bounds.Size);
        var geo = ComputeRoomGeometry(layout, transform, screen, viewport);
        var localRect = geo.LocalRect;
        var matrix = geo.Matrix;

        var segments = new RoomSegmentHit[layout.Nodes.Count];
        for (var i = 0; i < segments.Length; i++)
        {
            var node = layout.Nodes[i];
            var segRect = SegmentLocalRect(node, transform, localRect);
            segments[i] = new RoomSegmentHit(node.VisualIndex, segRect, TransformRect(segRect, matrix));
        }

        var colors = layer.Colors;
        var count = Math.Max(1, layout.Nodes.Count);
        var walk = isHighlighted && HighlightSegment is int w && (uint)w < (uint)count ? HighlightSegment : null;

        if (IsRoomPlacementMode)
        {
            using (context.PushTransform(matrix))
            {
                // Subtle dark housing behind the light's segments so overlapping shapes read clearly.
                var housing = localRect.Inflate(3);
                context.DrawRectangle(RoomBackdropBrush, RoomBackdropPen, housing, 5, 5);
                DrawRoomSegments(context, layout, segments, colors, count, walk);
            }
        }
        else
        {
            // Outside Room Placement mode, saved room lights render as subtle perimeter ghosts strictly outside the monitor interior.
            using (context.PushGeometryClip(CreateOutsideMonitorClip(viewport, screen)))
            using (context.PushOpacity(isHighlighted ? 0.42 : 1.0))
            using (context.PushTransform(matrix))
            {
                DrawRoomSegments(context, layout, segments, colors, count, walk);
            }

            // Only register non-overlapping perimeter segments for single-click light switching outside the monitor bounds.
            foreach (var segment in segments)
            {
                if (!segment.TransformedBounds.Intersects(screen) && segment.TransformedBounds.Intersects(viewport))
                {
                    _blockHits.Add((layer.Id, segment.VisualIndex, segment.TransformedBounds));
                }
            }
        }

        _roomHits.Add(new RoomHit(
            layer.Id,
            transform,
            geo.CenterPx,
            geo.FrameRect.Width,
            geo.FrameRect.Height,
            transform.RotationDeg,
            geo.AxisAlignedBounds,
            geo.CornersPx,
            geo.RotateHandlePx,
            segments));

        if (IsRoomPlacementMode)
        {
            if (isHighlighted)
            {
                using (context.PushTransform(matrix))
                {
                    context.DrawRectangle(RoomSelectedFramePen, geo.FrameRect, 4);
                }

                context.DrawLine(RoomRotateStemPen, geo.RotateStemAnchorPx, geo.RotateHandlePx);
                context.DrawEllipse(RoomRotateHandleBrush, RoomRotateHandlePen, geo.RotateHandlePx, RoomRotateHandleRadius, RoomRotateHandleRadius);

                for (var c = 0; c < geo.CornersPx.Length; c++)
                {
                    var p = geo.CornersPx[c];
                    var h = new Rect(p.X - (HandleSize * 0.5), p.Y - (HandleSize * 0.5), HandleSize, HandleSize);
                    context.DrawRectangle(HandleBrush, HandlePen, h, 1.5, 1.5);
                }
            }

            var tagBounds = geo.AxisAlignedBounds;
            if (isHighlighted && geo.RotateHandlePx.Y > tagBounds.Bottom)
            {
                var bottom = geo.RotateHandlePx.Y + RoomRotateHandleRadius + 2;
                tagBounds = new Rect(tagBounds.X, tagBounds.Y, tagBounds.Width, bottom - tagBounds.Y);
            }

            DrawRoomDeviceTag(context, layer.Name, tagBounds, isHighlighted);
        }
    }

    /// <summary>A segment's rectangle inside the light's unrotated box, mirrored the way the light is flipped.</summary>
    private static Rect SegmentLocalRect(SegmentNode node, RoomTransform transform, Rect localRect)
    {
        var nx = transform.FlipX ? 1.0 - (node.Bounds.X + node.Bounds.W) : node.Bounds.X;
        var ny = transform.FlipY ? 1.0 - (node.Bounds.Y + node.Bounds.H) : node.Bounds.Y;
        return new Rect(
            localRect.X + (nx * localRect.Width),
            localRect.Y + (ny * localRect.Height),
            Math.Max(3, node.Bounds.W * localRect.Width),
            Math.Max(3, node.Bounds.H * localRect.Height));
    }

    private void DrawRoomSegments(
        DrawingContext context,
        DevicePhysicalLayout layout,
        RoomSegmentHit[] segments,
        IReadOnlyList<Rgb>? colors,
        int count,
        int? walk)
    {
        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            var segRect = segments[i].LocalRect;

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
        }
    }

    private static StreamGeometry CreateOutsideMonitorClip(Rect viewport, Rect screen)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.SetFillRule(FillRule.EvenOdd);
            AddRect(ctx, viewport);
            AddRect(ctx, screen);
        }

        return geometry;

        static void AddRect(StreamGeometryContext ctx, Rect rect)
        {
            ctx.BeginFigure(rect.TopLeft, isFilled: true);
            ctx.LineTo(rect.TopRight);
            ctx.LineTo(rect.BottomRight);
            ctx.LineTo(rect.BottomLeft);
            ctx.EndFigure(isClosed: true);
        }
    }

    private static RoomGeometry ComputeRoomGeometry(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        Rect screen,
        Rect viewport)
    {
        var screenAspect = screen.Height > 1 ? screen.Width / screen.Height : RoomPlacement.DefaultScreenAspect;
        var (baseW, baseH) = RoomPlacement.BaseFootprint(layout, screenAspect);

        var widthPx = Math.Max(14, baseW * transform.Scale * screen.Height);
        var heightPx = Math.Max(14, baseH * transform.Scale * screen.Height);
        var centerPx = new Point(
            screen.X + (transform.X * screen.Width),
            screen.Y + (transform.Y * screen.Height));
        var localRect = new Rect(centerPx.X - (widthPx * 0.5), centerPx.Y - (heightPx * 0.5), widthPx, heightPx);
        var frameRect = localRect.Inflate(4);

        var rad = transform.RotationDeg * (Math.PI / 180.0);
        var matrix = Matrix.CreateTranslation(-centerPx.X, -centerPx.Y)
            * Matrix.CreateRotation(rad)
            * Matrix.CreateTranslation(centerPx.X, centerPx.Y);

        var corners = new Point[]
        {
            matrix.Transform(frameRect.TopLeft),
            matrix.Transform(frameRect.TopRight),
            matrix.Transform(frameRect.BottomRight),
            matrix.Transform(frameRect.BottomLeft),
        };
        var topMid = matrix.Transform(new Point(frameRect.Center.X, frameRect.Top));
        var topRotate = matrix.Transform(new Point(frameRect.Center.X, frameRect.Top - RoomRotateStem));
        var bottomMid = matrix.Transform(new Point(frameRect.Center.X, frameRect.Bottom));
        var bottomRotate = matrix.Transform(new Point(frameRect.Center.X, frameRect.Bottom + RoomRotateStem));
        var (stemAnchor, rotateHandle) = ResolveRotateHandle(topMid, topRotate, bottomMid, bottomRotate, viewport);

        var aabb = BoundsOf(corners);
        return new RoomGeometry(centerPx, localRect, frameRect, matrix, corners, stemAnchor, rotateHandle, aabb);
    }

    private static (Point Anchor, Point Handle) ResolveRotateHandle(
        Point topMid,
        Point topRotate,
        Point bottomMid,
        Point bottomRotate,
        Rect viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            return (topMid, topRotate);
        }

        var pad = RoomRotateHandlePad + RoomHandleEdgePad;
        var topExceedsTopInset = topRotate.Y < RoomViewportInset;
        var topOvershoot = PointOvershoot(topRotate, viewport, pad);
        if (!topExceedsTopInset && topOvershoot <= 0)
        {
            return (topMid, topRotate);
        }

        var bottomOvershoot = PointOvershoot(bottomRotate, viewport, pad);
        if (bottomOvershoot < topOvershoot || (topExceedsTopInset && bottomRotate.Y > topRotate.Y && bottomOvershoot <= topOvershoot))
        {
            return (bottomMid, bottomRotate);
        }

        return (topMid, topRotate);
    }

    private static double PointOvershoot(Point point, Rect viewport, double pad)
    {
        var ox = Math.Max(0, pad - point.X) + Math.Max(0, point.X - (viewport.Width - pad));
        var oy = Math.Max(0, pad - point.Y) + Math.Max(0, point.Y - (viewport.Height - pad));
        return ox + oy;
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
        _roomEditLayout = Layers is { } layers ? FindLayer(layers, hit.LayerId)?.PhysicalLayout : null;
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

        var viewport = new Rect(Bounds.Size);
        var layout = _roomEditLayout ?? (Layers is { } layers ? FindLayer(layers, _roomEditLayerId)?.PhysicalLayout : null);

        switch (_mode)
        {
            case DragMode.RoomMove:
            {
                var dxPx = pos.X - _dragStartPoint.X;
                var dyPx = pos.Y - _dragStartPoint.Y;
                var newCenterX = _roomEditCenterPx.X + dxPx;
                var newCenterY = _roomEditCenterPx.Y + dyPx;

                var nx = screen.Width > 0 ? (newCenterX - screen.X) / screen.Width : _roomEditStart.X;
                var ny = screen.Height > 0 ? (newCenterY - screen.Y) / screen.Height : _roomEditStart.Y;
                var candidate = new RoomTransform(nx, ny, _roomEditStart.Scale, _roomEditStart.RotationDeg, _roomEditStart.FlipX, _roomEditStart.FlipY).Clamped();
                _roomEditCurrent = layout is not null
                    ? ClampTransformCenterToViewport(layout, candidate, screen, viewport)
                    : candidate;
                break;
            }

            case DragMode.RoomScale:
            {
                var dist = Distance(pos, _roomEditCenterPx);
                var ratio = _roomScaleStartDist > 1e-6 ? dist / _roomScaleStartDist : 1.0;
                var candidate = new RoomTransform(
                    _roomEditStart.X,
                    _roomEditStart.Y,
                    _roomEditStart.Scale * ratio,
                    _roomEditStart.RotationDeg,
                    _roomEditStart.FlipX,
                    _roomEditStart.FlipY).Clamped();
                _roomEditCurrent = layout is not null
                    ? ClampTransformScaleToViewport(layout, candidate, screen, viewport)
                    : candidate;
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

                var candidate = new RoomTransform(
                    _roomEditStart.X,
                    _roomEditStart.Y,
                    _roomEditStart.Scale,
                    nextDeg,
                    _roomEditStart.FlipX,
                    _roomEditStart.FlipY).Clamped();
                _roomEditCurrent = layout is not null
                    ? ClampTransformRotateToViewport(layout, _roomEditStart, nextDeg, candidate, screen, viewport)
                    : candidate;
                break;
            }
        }

        SetCurrentValue(LiveRoomTransformProperty, new RoomTransformEdit(_roomEditLayerId, _roomEditCurrent));
        InvalidateVisual();
        e.Handled = true;
    }

    private static bool FitsAllHandles(DevicePhysicalLayout layout, RoomTransform transform, Rect screen, Rect viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0 || screen.Width <= 0 || screen.Height <= 0)
        {
            return true;
        }

        var geo = ComputeRoomGeometry(layout, transform, screen, viewport);
        var cornerPad = RoomCornerHandlePad + RoomHandleEdgePad;
        for (var i = 0; i < geo.CornersPx.Length; i++)
        {
            if (PointOvershoot(geo.CornersPx[i], viewport, cornerPad) > 0)
            {
                return false;
            }
        }

        var rotatePad = RoomRotateHandlePad + RoomHandleEdgePad;
        return PointOvershoot(geo.RotateHandlePx, viewport, rotatePad) <= 0;
    }

    private static RoomTransform ClampTransformCenterToViewport(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        Rect screen,
        Rect viewport)
    {
        var t = transform.Clamped();
        if (viewport.Width <= 0 || viewport.Height <= 0 || screen.Width <= 0 || screen.Height <= 0)
        {
            return t;
        }

        var geo = ComputeRoomGeometry(layout, t, screen, viewport);
        var cornerPad = RoomCornerHandlePad + RoomHandleEdgePad;
        var leftExt = geo.CenterPx.X - geo.AxisAlignedBounds.Left;
        var rightExt = geo.AxisAlignedBounds.Right - geo.CenterPx.X;
        var topExt = geo.CenterPx.Y - geo.AxisAlignedBounds.Top;
        var bottomExt = geo.AxisAlignedBounds.Bottom - geo.CenterPx.Y;

        var minX = Math.Min(viewport.Width * 0.5, leftExt + cornerPad);
        var maxX = Math.Max(minX, viewport.Width - rightExt - cornerPad);
        var minY = Math.Min(viewport.Height * 0.5, topExt + cornerPad);
        var maxY = Math.Max(minY, viewport.Height - bottomExt - cornerPad);

        var cx = Math.Clamp(geo.CenterPx.X, minX, maxX);
        var cy = Math.Clamp(geo.CenterPx.Y, minY, maxY);

        t = new RoomTransform((cx - screen.X) / screen.Width, (cy - screen.Y) / screen.Height, t.Scale, t.RotationDeg, t.FlipX, t.FlipY).Clamped();
        geo = ComputeRoomGeometry(layout, t, screen, viewport);

        // Also ensure the active (possibly flipped) rotation handle stays strictly inside the viewport.
        var rotatePad = RoomRotateHandlePad + RoomHandleEdgePad;
        var adjustedX = geo.CenterPx.X;
        var adjustedY = geo.CenterPx.Y;
        if (geo.RotateHandlePx.X < rotatePad)
        {
            adjustedX += rotatePad - geo.RotateHandlePx.X;
        }
        else if (geo.RotateHandlePx.X > viewport.Width - rotatePad)
        {
            adjustedX -= geo.RotateHandlePx.X - (viewport.Width - rotatePad);
        }

        if (geo.RotateHandlePx.Y < rotatePad)
        {
            adjustedY += rotatePad - geo.RotateHandlePx.Y;
        }
        else if (geo.RotateHandlePx.Y > viewport.Height - rotatePad)
        {
            adjustedY -= geo.RotateHandlePx.Y - (viewport.Height - rotatePad);
        }

        adjustedX = Math.Clamp(adjustedX, minX, maxX);
        adjustedY = Math.Clamp(adjustedY, minY, maxY);

        return new RoomTransform(
            (adjustedX - screen.X) / screen.Width,
            (adjustedY - screen.Y) / screen.Height,
            t.Scale,
            t.RotationDeg,
            t.FlipX,
            t.FlipY).Clamped();
    }

    private static RoomTransform ClampTransformScaleToViewport(
        DevicePhysicalLayout layout,
        RoomTransform candidate,
        Rect screen,
        Rect viewport)
    {
        var clamped = candidate.Clamped();
        if (FitsAllHandles(layout, clamped, screen, viewport))
        {
            return clamped;
        }

        var minCandidate = new RoomTransform(clamped.X, clamped.Y, RoomTransform.MinScale, clamped.RotationDeg, clamped.FlipX, clamped.FlipY).Clamped();
        if (!FitsAllHandles(layout, minCandidate, screen, viewport))
        {
            return ClampTransformCenterToViewport(layout, minCandidate, screen, viewport);
        }

        var lo = RoomTransform.MinScale;
        var hi = clamped.Scale;
        for (var i = 0; i < 20; i++)
        {
            var mid = (lo + hi) * 0.5;
            var probe = new RoomTransform(clamped.X, clamped.Y, mid, clamped.RotationDeg, clamped.FlipX, clamped.FlipY).Clamped();
            if (FitsAllHandles(layout, probe, screen, viewport))
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return new RoomTransform(clamped.X, clamped.Y, lo, clamped.RotationDeg, clamped.FlipX, clamped.FlipY).Clamped();
    }

    private static RoomTransform ClampTransformRotateToViewport(
        DevicePhysicalLayout layout,
        RoomTransform start,
        double targetDeg,
        RoomTransform candidate,
        Rect screen,
        Rect viewport)
    {
        if (FitsAllHandles(layout, candidate, screen, viewport))
        {
            return candidate;
        }

        // Preserve center and scale when the starting transform fits: clamp the rotation angle to the furthest valid angle.
        if (FitsAllHandles(layout, start, screen, viewport))
        {
            var lo = 0.0;
            var hi = 1.0;
            var delta = targetDeg - start.RotationDeg;
            for (var i = 0; i < 20; i++)
            {
                var mid = (lo + hi) * 0.5;
                var probe = new RoomTransform(start.X, start.Y, start.Scale, start.RotationDeg + (delta * mid), start.FlipX, start.FlipY).Clamped();
                if (FitsAllHandles(layout, probe, screen, viewport))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }

            return new RoomTransform(start.X, start.Y, start.Scale, start.RotationDeg + (delta * lo), start.FlipX, start.FlipY).Clamped();
        }

        // If the starting transform was already outside viewport bounds, shift inward (and shrink if needed) so handles stay inside Bounds.
        var shifted = ClampTransformCenterToViewport(layout, candidate, screen, viewport);
        if (FitsAllHandles(layout, shifted, screen, viewport))
        {
            return shifted;
        }

        var scaleLo = RoomTransform.MinScale;
        var scaleHi = shifted.Scale;
        for (var i = 0; i < 20; i++)
        {
            var mid = (scaleLo + scaleHi) * 0.5;
            var probe = ClampTransformCenterToViewport(
                layout,
                new RoomTransform(shifted.X, shifted.Y, mid, shifted.RotationDeg, shifted.FlipX, shifted.FlipY),
                screen,
                viewport);
            if (FitsAllHandles(layout, probe, screen, viewport))
            {
                scaleLo = mid;
            }
            else
            {
                scaleHi = mid;
            }
        }

        return ClampTransformCenterToViewport(
            layout,
            new RoomTransform(shifted.X, shifted.Y, scaleLo, shifted.RotationDeg, shifted.FlipX, shifted.FlipY),
            screen,
            viewport);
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
        _roomEditLayout = null;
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

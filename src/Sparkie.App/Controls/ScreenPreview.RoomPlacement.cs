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
    private const double RoomSegmentHitPadding = 6.0;
    private const double RoomBorderHitPadding = 6.0;
    private const double RoomViewportInset = 12.0;
    private const double RoomHandleViewportInset = 10.0;
    private const double RoomRotateMinCenterDistance = 14.0;
    private const double RoomCornerMinCenterDistance = 12.0;
    private const double RoomCornerHandlePad = (HandleSize * 0.5) + 1.0;
    private const double RoomRotateHandlePad = RoomRotateHandleRadius + 1.0;
    private const double RoomHandleEdgePad = 2.0;
    private const double RoomTagCollisionGap = 3.0;

    private static readonly IBrush RoomBackdropBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x13, 0x16, 0x1E), 0.78);
    private static readonly IPen RoomBackdropPen = new ImmutablePen(new ImmutableSolidColorBrush(Colors.White, 0.20), 1);
    private static readonly IPen RoomSelectedFramePen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.75, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen RoomRotateStemPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5);
    private static readonly IBrush RoomRotateHandleBrush = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor);
    private static readonly IPen RoomRotateHandlePen = new ImmutablePen(Brushes.White, 1.5);
    private static readonly IBrush RoomTagFill = new ImmutableSolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18), 0.86);
    private static readonly IBrush RoomTagTextBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xF4));

    private readonly List<RoomHit> _roomHits = [];
    private readonly Dictionary<int, Rect> _roomPartHousings = [];
    private readonly Dictionary<string, RoomGeometryCacheEntry> _roomGeometryCache = [];
    private readonly List<string> _staleRoomCacheKeys = [];
    private readonly Point[] _clampCornersScratch = new Point[4];
    private long _roomCacheGeneration;
    private int _roomGeometryRecomputeCount;
    private int _roomTagRecomputeCount;
    private int _roomDefaultTransformRecomputeCount;

    private string? _roomEditLayerId;
    private DevicePhysicalLayout? _roomEditLayout;
    private RoomTransform _roomEditStart;
    private RoomTransform _roomEditCurrent;
    private Point _roomEditCenterPx;
    private double _roomScaleStartDist;
    private double _roomRotateStartAngle;
    private bool _roomDragged;

    private readonly record struct RoomPartHousing(Rect Rect, double Radius);

    private sealed class RoomGeometryCacheEntry
    {
        public long LastSeenGeneration;

        // Geometry cache key and reusable buffers.
        public bool HasGeometry;
        public DevicePhysicalLayout? Layout;
        public RoomTransform Transform;
        public Rect Screen;
        public Rect Viewport;
        public bool IsEditMode;
        public bool IsHollow;
        public readonly Point[] CornersBuffer = new Point[4];
        public RoomSegmentHit[] Segments = [];
        public RoomGeometry Geometry;
        public List<RoomPartHousing>? PartHousings;

        // Tag cache key and value (separate so highlight/name changes keep cached segment geometry).
        public bool HasTagRect;
        public string? TagName;
        public bool TagIsHighlighted;
        public bool TagIsEditMode;
        public Rect TagRect;

        // Default transform cache for unplaced lights (layer.RoomTransform == null).
        public bool HasDefaultTransform;
        public DevicePhysicalLayout? DefaultTransformLayout;
        public IReadOnlyList<RectN?>? DefaultTransformZones;
        public int DefaultTransformLayerIndex;
        public Rect DefaultTransformScreen;
        public Rect DefaultTransformViewport;
        public RoomTransform DefaultTransform;
    }

    internal int RoomGeometryCacheCountForTesting => _roomGeometryCache.Count;

    internal int RoomGeometryRecomputeCountForTesting => _roomGeometryRecomputeCount;

    internal int RoomTagRecomputeCountForTesting => _roomTagRecomputeCount;

    internal int RoomDefaultTransformRecomputeCountForTesting => _roomDefaultTransformRecomputeCount;

    internal void RenderRoomPlacedLightsForTesting(DrawingContext context, Rect screen, IReadOnlyList<PreviewLayer> layers, bool includeOverlays)
    {
        _blockHits.Clear();
        _roomHits.Clear();
        DrawRoomPlacedLights(context, screen, layers);
        if (includeOverlays)
        {
            DrawRoomPlacedOverlays(context);
        }
    }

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
        string Name,
        bool IsHighlighted,
        double LayerOpacity,
        bool IsHollow,
        RoomTransform Transform,
        RoomGeometry Geometry,
        Rect TagRect,
        RoomSegmentHit[] Segments)
    {
        public Point CenterPx => Geometry.CenterPx;

        public Point[] CornersPx => Geometry.CornersPx;

        public Point RotateHandlePx => Geometry.RotateHandlePx;

        public Rect AxisAlignedBounds => Geometry.AxisAlignedBounds;
    }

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

    /// <summary>Last rendered device name tag rectangle in control coordinates for a room-placed light, or null.</summary>
    public Rect? GetRoomDeviceTagBounds(string layerId)
    {
        for (var i = _roomHits.Count - 1; i >= 0; i--)
        {
            if (_roomHits[i].LayerId == layerId)
            {
                var tag = _roomHits[i].TagRect;
                return tag.Width > 0 && tag.Height > 0 ? tag : null;
            }
        }

        return null;
    }

    private bool IsLayerRoomPlaced(PreviewLayer layer) =>
        layer.PhysicalLayout is not null && (layer.RoomTransform.HasValue || IsRoomPlacementMode);

    private static bool IsLayerRoomPlaced(PreviewLayer layer, bool isEditMode) =>
        layer.PhysicalLayout is not null && (layer.RoomTransform.HasValue || isEditMode);

    private void ClearRoomGeometryCache()
    {
        _roomGeometryCache.Clear();
        _roomPartHousings.Clear();
        _staleRoomCacheKeys.Clear();
    }

    private void PruneRoomGeometryCache()
    {
        _staleRoomCacheKeys.Clear();
        foreach (var pair in _roomGeometryCache)
        {
            if (pair.Value.LastSeenGeneration != _roomCacheGeneration)
            {
                _staleRoomCacheKeys.Add(pair.Key);
            }
        }

        for (var i = 0; i < _staleRoomCacheKeys.Count; i++)
        {
            _roomGeometryCache.Remove(_staleRoomCacheKeys[i]);
        }

        _staleRoomCacheKeys.Clear();
    }

    private RoomTransform ResolveRoomTransform(
        PreviewLayer layer,
        int layerIndex,
        Rect screen,
        Rect viewport,
        RoomGeometryCacheEntry entry)
    {
        if (_roomEditLayerId == layer.Id && _mode is DragMode.RoomMove or DragMode.RoomScale or DragMode.RoomRotate)
        {
            return _roomEditCurrent;
        }

        if (layer.RoomTransform is { } saved)
        {
            return saved.Clamped();
        }

        var layout = layer.PhysicalLayout!;
        if (entry.HasDefaultTransform
            && ReferenceEquals(entry.DefaultTransformLayout, layout)
            && ReferenceEquals(entry.DefaultTransformZones, layer.Zones)
            && entry.DefaultTransformLayerIndex == layerIndex
            && entry.DefaultTransformScreen == screen
            && entry.DefaultTransformViewport == viewport)
        {
            return entry.DefaultTransform;
        }

        var screenAspect = screen.Height > 1 ? screen.Width / screen.Height : RoomPlacement.DefaultScreenAspect;
        var defaultTransform = RoomPlacement.DefaultTransform(layout, layer.Zones, layerIndex, screenAspect);
        var clamped = ClampTransformCenterToViewport(layout, defaultTransform, screen, viewport, _clampCornersScratch);

        entry.DefaultTransformLayout = layout;
        entry.DefaultTransformZones = layer.Zones;
        entry.DefaultTransformLayerIndex = layerIndex;
        entry.DefaultTransformScreen = screen;
        entry.DefaultTransformViewport = viewport;
        entry.DefaultTransform = clamped;
        entry.HasDefaultTransform = true;
        _roomDefaultTransformRecomputeCount++;
        return clamped;
    }

    private static bool IsHollowRoomShape(DeviceShapeKind shape) =>
        shape is DeviceShapeKind.TvPerimeter or DeviceShapeKind.DualLightBars or DeviceShapeKind.Custom;

    private void DrawRoomPlacedLights(DrawingContext context, Rect screen, IReadOnlyList<PreviewLayer> layers)
    {
        var viewport = new Rect(Bounds.Size);
        using var clip = context.PushClip(viewport);
        var highlight = HighlightId;
        var isEditMode = IsRoomPlacementMode;
        var highlightSegment = HighlightSegment;
        var highlightedIndex = -1;
        var seenCount = 0;
        _roomCacheGeneration++;

        for (var li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            if (!IsLayerRoomPlaced(layer, isEditMode))
            {
                continue;
            }

            if (highlight is not null && layer.Id == highlight)
            {
                highlightedIndex = li;
                continue;
            }

            var baseOpacity = highlight is null ? 1.0 : (isEditMode ? 0.78 : 0.3);
            var opacity = baseOpacity * (layer.Enabled ? 1.0 : 0.45);
            using (context.PushOpacity(opacity))
            {
                DrawRoomPlacedLight(
                    context,
                    layer,
                    li,
                    screen,
                    viewport,
                    isEditMode,
                    isHighlighted: false,
                    layerOpacity: opacity,
                    highlightSegment,
                    ref seenCount);
            }
        }

        if (highlightedIndex >= 0)
        {
            var highlightedLayer = layers[highlightedIndex];
            DrawRoomPlacedLight(
                context,
                highlightedLayer,
                highlightedIndex,
                screen,
                viewport,
                isEditMode,
                isHighlighted: true,
                layerOpacity: 1.0,
                highlightSegment,
                ref seenCount);
        }

        if (_roomGeometryCache.Count > seenCount)
        {
            PruneRoomGeometryCache();
        }
    }

    private void DrawRoomPlacedOverlays(DrawingContext context)
    {
        if (_roomHits.Count == 0)
        {
            return;
        }

        using var clip = context.PushClip(new Rect(Bounds.Size));
        RoomHit? highlightedHit = null;
        foreach (var hit in _roomHits)
        {
            if (hit.IsHighlighted)
            {
                highlightedHit = hit;
                continue;
            }

            using (context.PushOpacity(hit.LayerOpacity))
            {
                DrawRoomDeviceTag(context, hit.Name, hit.TagRect, isHighlighted: false);
            }
        }

        if (highlightedHit is not { } selected)
        {
            return;
        }

        var geo = selected.Geometry;
        using (context.PushTransform(geo.Matrix))
        {
            context.DrawRectangle(RoomSelectedFramePen, geo.FrameRect, 4);
        }

        context.DrawLine(RoomRotateStemPen, geo.RotateStemAnchorPx, geo.RotateHandlePx);
        context.DrawEllipse(RoomRotateHandleBrush, RoomRotateHandlePen, geo.RotateHandlePx, RoomRotateHandleRadius, RoomRotateHandleRadius);

        foreach (var p in geo.CornersPx)
        {
            var h = new Rect(p.X - (HandleSize * 0.5), p.Y - (HandleSize * 0.5), HandleSize, HandleSize);
            context.DrawRectangle(HandleBrush, HandlePen, h, 1.5, 1.5);
        }

        DrawRoomDeviceTag(context, selected.Name, selected.TagRect, isHighlighted: true);
    }

    private void DrawRoomPlacedLight(
        DrawingContext context,
        PreviewLayer layer,
        int layerIndex,
        Rect screen,
        Rect viewport,
        bool isEditMode,
        bool isHighlighted,
        double layerOpacity,
        int? highlightSegment,
        ref int seenCount)
    {
        var layout = layer.PhysicalLayout!;
        if (!_roomGeometryCache.TryGetValue(layer.Id, out var entry))
        {
            entry = new RoomGeometryCacheEntry();
            _roomGeometryCache[layer.Id] = entry;
        }

        if (entry.LastSeenGeneration != _roomCacheGeneration)
        {
            entry.LastSeenGeneration = _roomCacheGeneration;
            seenCount++;
        }

        var transform = ResolveRoomTransform(layer, layerIndex, screen, viewport, entry);
        var geometryHit = entry.HasGeometry
            && ReferenceEquals(entry.Layout, layout)
            && entry.Transform == transform
            && entry.Screen == screen
            && entry.Viewport == viewport
            && entry.IsEditMode == isEditMode;

        if (!geometryHit)
        {
            var computedGeo = ComputeRoomGeometry(layout, transform, screen, viewport, entry.CornersBuffer);
            var nodeCount = layout.Nodes.Count;
            var cachedSegments = entry.Segments;
            if (cachedSegments.Length != nodeCount)
            {
                cachedSegments = new RoomSegmentHit[nodeCount];
                entry.Segments = cachedSegments;
            }

            var localRect = computedGeo.LocalRect;
            var computedMatrix = computedGeo.Matrix;
            for (var i = 0; i < nodeCount; i++)
            {
                var node = layout.Nodes[i];
                var segRect = SegmentLocalRect(node, transform, localRect);
                cachedSegments[i] = new RoomSegmentHit(node.VisualIndex, segRect, TransformRect(segRect, computedMatrix));
            }

            computedGeo = PullHandlesInsideInPlace(computedGeo, transform.RotationDeg, viewport);
            var computedIsHollow = IsHollowRoomShape(layout.Shape);
            if (isEditMode && computedIsHollow && layout.Shape != DeviceShapeKind.Custom)
            {
                entry.PartHousings ??= [];
                BuildRoomPartHousings(layout, cachedSegments, entry.PartHousings);
            }
            else
            {
                entry.PartHousings?.Clear();
            }

            entry.Layout = layout;
            entry.Transform = transform;
            entry.Screen = screen;
            entry.Viewport = viewport;
            entry.IsEditMode = isEditMode;
            entry.IsHollow = computedIsHollow;
            entry.Geometry = computedGeo;
            entry.HasGeometry = true;
            entry.HasTagRect = false;
            _roomGeometryRecomputeCount++;
        }

        var geo = entry.Geometry;
        var segments = entry.Segments;
        var isHollow = entry.IsHollow;
        var matrix = geo.Matrix;
        var colors = layer.Colors;
        var count = Math.Max(1, layout.Nodes.Count);
        var walk = isHighlighted && highlightSegment is int w && (uint)w < (uint)count ? highlightSegment : null;

        if (isEditMode)
        {
            using (context.PushTransform(matrix))
            {
                DrawRoomLightHousing(context, layout, geo.LocalRect, segments, isHollow, entry.PartHousings);
                DrawRoomSegments(context, layout, segments, colors, count, walk, layer.ExcludedSegments);
            }
        }
        else
        {
            // Outside Room Placement mode, saved room lights render as subtle perimeter ghosts; the monitor is drawn over them.
            using (context.PushOpacity(isHighlighted ? 0.42 : 1.0))
            using (context.PushTransform(matrix))
            {
                DrawRoomSegments(context, layout, segments, colors, count, walk, layer.ExcludedSegments);
            }

            // Only register non-overlapping perimeter segments for single-click light switching outside the monitor bounds.
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (!segment.TransformedBounds.Intersects(screen) && segment.TransformedBounds.Intersects(viewport))
                {
                    _blockHits.Add((layer.Id, segment.VisualIndex, segment.TransformedBounds));
                }
            }
        }

        geo = PullHandlesInside(geo, transform.RotationDeg, viewport);

        if (!entry.HasTagRect
            || !string.Equals(entry.TagName, layer.Name, StringComparison.Ordinal)
            || entry.TagIsHighlighted != isHighlighted
            || entry.TagIsEditMode != isEditMode
            || (isEditMode && CollidesWithPlacedTag(entry.TagRect, _roomHits)))
        {
            Rect tagRect = default;
            if (isEditMode)
            {
                var tagBounds = geo.AxisAlignedBounds;
                if (isHighlighted)
                {
                    if (geo.RotateHandlePx.Y > tagBounds.Bottom)
                    {
                        var bottom = geo.RotateHandlePx.Y + RoomRotateHandleRadius + 2;
                        tagBounds = new Rect(tagBounds.X, tagBounds.Y, tagBounds.Width, bottom - tagBounds.Y);
                    }
                    else if (geo.RotateHandlePx.Y < tagBounds.Top)
                    {
                        var top = geo.RotateHandlePx.Y - RoomRotateHandleRadius - 2;
                        tagBounds = new Rect(tagBounds.X, top, tagBounds.Width, tagBounds.Bottom - top);
                    }
                }

                tagRect = ComputeRoomDeviceTagRect(layer.Name, tagBounds, viewport);
            }

            entry.TagRect = tagRect;
            entry.TagName = layer.Name;
            entry.TagIsHighlighted = isHighlighted;
            entry.TagIsEditMode = isEditMode;
            entry.HasTagRect = true;
            _roomTagRecomputeCount++;
        }

        _roomHits.Add(new RoomHit(
            layer.Id,
            layer.Name,
            isHighlighted,
            layerOpacity,
            isHollow,
            transform,
            geo,
            entry.TagRect,
            segments));
    }

    private void BuildRoomPartHousings(
        DevicePhysicalLayout layout,
        RoomSegmentHit[] segments,
        List<RoomPartHousing> destination)
    {
        destination.Clear();
        _roomPartHousings.Clear();
        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            var segRect = segments[i].LocalRect;
            if (node.PartIndex is int partIndex)
            {
                _roomPartHousings[partIndex] = _roomPartHousings.TryGetValue(partIndex, out var existing)
                    ? existing.Union(segRect)
                    : segRect;
            }
            else
            {
                destination.Add(new RoomPartHousing(segRect.Inflate(2.5), 3.5));
            }
        }

        foreach (var partRect in _roomPartHousings.Values)
        {
            destination.Add(new RoomPartHousing(partRect.Inflate(3), 4.0));
        }
    }

    private static void DrawRoomLightHousing(
        DrawingContext context,
        DevicePhysicalLayout layout,
        Rect localRect,
        RoomSegmentHit[] segments,
        bool isHollow,
        List<RoomPartHousing>? partHousings)
    {
        if (!isHollow)
        {
            // Compact solid shapes keep a tight dark housing behind their segments.
            var housing = localRect.Inflate(3);
            context.DrawRectangle(RoomBackdropBrush, RoomBackdropPen, housing, 5, 5);
            return;
        }

        if (layout.Shape == DeviceShapeKind.Custom)
        {
            for (var i = 0; i < layout.Nodes.Count; i++)
            {
                var node = layout.Nodes[i];
                var segHousing = segments[i].LocalRect.Inflate(2.5);
                if (node.Primitive is SegmentPrimitive.Circle or SegmentPrimitive.BulbDome)
                {
                    context.DrawEllipse(RoomBackdropBrush, RoomBackdropPen, segHousing.Center, segHousing.Width * 0.5, segHousing.Height * 0.5);
                }
                else
                {
                    context.DrawRectangle(RoomBackdropBrush, RoomBackdropPen, segHousing, 3.5, 3.5);
                }
            }

            return;
        }

        // Hollow multi-part shapes (TvPerimeter, DualLightBars): draw cached per-part housings so the interior stays open.
        if (partHousings is null)
        {
            return;
        }

        for (var i = 0; i < partHousings.Count; i++)
        {
            var housing = partHousings[i];
            context.DrawRectangle(RoomBackdropBrush, RoomBackdropPen, housing.Rect, housing.Radius, housing.Radius);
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
        int? walk,
        IReadOnlyList<int>? excludedSegments)
    {
        var excluded = walk is null && excludedSegments is { Count: > 0 } off ? new HashSet<int>(off) : null;
        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            var segRect = segments[i].LocalRect;
            var isCircle = node.Primitive is SegmentPrimitive.Circle or SegmentPrimitive.BulbDome;

            if (excluded?.Contains(node.VisualIndex) == true)
            {
                if (isCircle)
                {
                    context.DrawEllipse(
                        PreviewDrawing.ExcludedFillBrush,
                        PreviewDrawing.ExcludedOutlinePen,
                        segRect.Center,
                        segRect.Width * 0.5,
                        segRect.Height * 0.5);
                }
                else
                {
                    var cornerR = Math.Min(3.0, Math.Min(segRect.Width, segRect.Height) * 0.3);
                    context.DrawRectangle(
                        PreviewDrawing.ExcludedFillBrush,
                        PreviewDrawing.ExcludedOutlinePen,
                        segRect,
                        cornerR,
                        cornerR);
                }

                PreviewDrawing.DrawExcludedHatch(context, segRect, isCircle);
                continue;
            }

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
            if (isCircle)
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

    private static RoomGeometry ComputeRoomGeometry(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        Rect screen,
        Rect viewport,
        Point[] cornersBuffer)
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

        cornersBuffer[0] = matrix.Transform(frameRect.TopLeft);
        cornersBuffer[1] = matrix.Transform(frameRect.TopRight);
        cornersBuffer[2] = matrix.Transform(frameRect.BottomRight);
        cornersBuffer[3] = matrix.Transform(frameRect.BottomLeft);
        var topMid = matrix.Transform(new Point(frameRect.Center.X, frameRect.Top));
        var topRotate = matrix.Transform(new Point(frameRect.Center.X, frameRect.Top - RoomRotateStem));
        var bottomMid = matrix.Transform(new Point(frameRect.Center.X, frameRect.Bottom));
        var bottomRotate = matrix.Transform(new Point(frameRect.Center.X, frameRect.Bottom + RoomRotateStem));
        var (stemAnchor, rotateHandle) = ResolveRotateHandle(topMid, topRotate, bottomMid, bottomRotate, viewport);

        var aabb = BoundsOf(cornersBuffer);
        return new RoomGeometry(centerPx, localRect, frameRect, matrix, cornersBuffer, stemAnchor, rotateHandle, aabb);
    }

    /// <summary>
    /// Keeps the handles of a light that reaches past the edge of the view (saved there, or scaled up by typing) reachable.
    /// Mutates <see cref="RoomGeometry.CornersPx"/> in place to avoid per-frame allocations.
    /// </summary>
    private static RoomGeometry PullHandlesInsideInPlace(RoomGeometry geo, double rotationDeg, Rect viewport)
    {
        var inset = GetRoomHandleViewport(viewport.Size);
        var corners = geo.CornersPx;
        for (var c = 0; c < corners.Length; c++)
        {
            corners[c] = ClampCornerHandle(geo.CenterPx, corners[c], inset);
        }

        var (anchor, handle) = (geo.RotateStemAnchorPx, geo.RotateHandlePx);
        if (!IsInsideInclusive(viewport.Deflate(RoomRotateHandlePad), handle))
        {
            var frame = geo.FrameRect;
            (anchor, handle) = PullRotateHandleInside(
                geo.CenterPx,
                geo.Matrix.Transform(new Point(frame.Center.X, frame.Top)),
                geo.Matrix.Transform(new Point(frame.Center.X, frame.Top - RoomRotateStem)),
                geo.Matrix.Transform(new Point(frame.Center.X, frame.Bottom)),
                geo.Matrix.Transform(new Point(frame.Center.X, frame.Bottom + RoomRotateStem)),
                rotationDeg * (Math.PI / 180.0),
                inset);
        }

        return geo with { RotateStemAnchorPx = anchor, RotateHandlePx = handle };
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

    private Rect ComputeRoomDeviceTagRect(string name, Rect aabb, Rect viewport)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return default;
        }

        var text = _text.Get(name, 10.5, RoomTagTextBrush);
        const double padX = 6.0;
        const double padY = 2.0;
        const double marginX = 4.0;
        const double marginY = 2.0;
        const double slotGap = 4.0;

        var tagW = text.Width + (padX * 2);
        var tagH = text.Height + (padY * 2);
        var minX = marginX;
        var maxX = Math.Max(minX, viewport.Width - tagW - marginX);
        var minY = marginY;
        var maxY = Math.Max(minY, viewport.Height - tagH - marginY);

        var centerX = Math.Clamp(aabb.Center.X - (tagW * 0.5), minX, maxX);
        var centerY = Math.Clamp(aabb.Center.Y - (tagH * 0.5), minY, maxY);

        var belowY = aabb.Bottom + slotGap;
        var aboveY = aabb.Top - tagH - slotGap;
        var leftX = aabb.Left - tagW - slotGap;
        var rightX = aabb.Right + slotGap;

        var hasNaturalBelow = belowY <= maxY;
        var hasNaturalAbove = aboveY >= minY;
        var hasNaturalLeft = leftX >= minX;
        var hasNaturalRight = rightX <= maxX;

        var bestRect = default(Rect);
        var bestOverlap = double.PositiveInfinity;

        bool TrySlot(double x, double y)
        {
            var candidate = new Rect(Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY), tagW, tagH);
            if (!CollidesWithPlacedTag(candidate, _roomHits))
            {
                bestRect = candidate;
                bestOverlap = 0;
                return true;
            }

            var overlap = PlacedTagOverlapArea(candidate, _roomHits);
            if (overlap < bestOverlap)
            {
                bestOverlap = overlap;
                bestRect = candidate;
            }

            return false;
        }

        // 1. Natural in-bounds slots around the light in priority order: below, above, left, right.
        if (hasNaturalBelow && TrySlot(centerX, belowY))
        {
            return bestRect;
        }

        if (hasNaturalAbove && TrySlot(centerX, aboveY))
        {
            return bestRect;
        }

        if (hasNaturalLeft && TrySlot(leftX, centerY))
        {
            return bestRect;
        }

        if (hasNaturalRight && TrySlot(rightX, centerY))
        {
            return bestRect;
        }

        // 2. Clamped above/below fallbacks for oversized lights whose bounds extend past the viewport.
        var clampedAboveY = Math.Clamp(aboveY, minY, maxY);
        var clampedBelowY = Math.Clamp(belowY, minY, maxY);
        if (TrySlot(centerX, clampedAboveY))
        {
            return bestRect;
        }

        if (TrySlot(centerX, clampedBelowY))
        {
            return bestRect;
        }

        // 3. Deterministic vertical nudges from the preferred slot, clamped to control bounds.
        var preferredY = hasNaturalBelow ? belowY : clampedAboveY;
        var step = tagH + RoomTagCollisionGap;
        var maxSteps = Math.Max(1, (int)Math.Ceiling(Bounds.Height / Math.Max(1.0, step)));
        for (var k = 1; k <= maxSteps; k++)
        {
            var offset = k * step;
            var upY = preferredY - offset;
            if (upY >= minY - step && TrySlot(centerX, upY))
            {
                return bestRect;
            }

            var downY = preferredY + offset;
            if (downY <= maxY + step && TrySlot(centerX, downY))
            {
                return bestRect;
            }
        }

        return bestRect;
    }

    private static bool CollidesWithPlacedTag(Rect candidate, List<RoomHit> placedHits)
    {
        var padded = candidate.Inflate(RoomTagCollisionGap * 0.5);
        for (var i = 0; i < placedHits.Count; i++)
        {
            var existing = placedHits[i].TagRect;
            if (existing.Width <= 0 || existing.Height <= 0)
            {
                continue;
            }

            if (padded.Intersects(existing.Inflate(RoomTagCollisionGap * 0.5)))
            {
                return true;
            }
        }

        return false;
    }

    private static double PlacedTagOverlapArea(Rect candidate, List<RoomHit> placedHits)
    {
        var total = 0.0;
        for (var i = 0; i < placedHits.Count; i++)
        {
            var existing = placedHits[i].TagRect;
            if (existing.Width <= 0 || existing.Height <= 0)
            {
                continue;
            }

            var intersection = candidate.Intersect(existing);
            if (intersection.Width > 0 && intersection.Height > 0)
            {
                total += intersection.Width * intersection.Height;
            }
        }

        return total;
    }

    private void DrawRoomDeviceTag(DrawingContext context, string name, Rect tagRect, bool isHighlighted)
    {
        if (string.IsNullOrWhiteSpace(name) || tagRect.Width <= 0 || tagRect.Height <= 0)
        {
            return;
        }

        var text = _text.Get(name, 10.5, RoomTagTextBrush);
        const double padX = 6.0;
        const double padY = 2.0;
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
                    ? ClampTransformCenterToViewport(layout, candidate, screen, viewport, _clampCornersScratch)
                    : candidate;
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

    private static RoomTransform ClampTransformCenterToViewport(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        Rect screen,
        Rect viewport,
        Point[] cornersBuffer)
    {
        var t = transform.Clamped();
        if (viewport.Width <= 0 || viewport.Height <= 0 || screen.Width <= 0 || screen.Height <= 0)
        {
            return t;
        }

        var geo = ComputeRoomGeometry(layout, t, screen, viewport, cornersBuffer);
        var cornerPad = RoomCornerHandlePad + RoomHandleEdgePad;
        var leftExt = geo.CenterPx.X - geo.AxisAlignedBounds.Left;
        var rightExt = geo.AxisAlignedBounds.Right - geo.CenterPx.X;
        var topExt = geo.CenterPx.Y - geo.AxisAlignedBounds.Top;
        var bottomExt = geo.AxisAlignedBounds.Bottom - geo.CenterPx.Y;

        var (minX, maxX) = CenterRange(viewport.Width, leftExt + cornerPad, rightExt + cornerPad);
        var (minY, maxY) = CenterRange(viewport.Height, topExt + cornerPad, bottomExt + cornerPad);

        var cx = Math.Clamp(geo.CenterPx.X, minX, maxX);
        var cy = Math.Clamp(geo.CenterPx.Y, minY, maxY);

        t = new RoomTransform((cx - screen.X) / screen.Width, (cy - screen.Y) / screen.Height, t.Scale, t.RotationDeg, t.FlipX, t.FlipY).Clamped();
        geo = ComputeRoomGeometry(layout, t, screen, viewport, cornersBuffer);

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

    /// <summary>Where the centre may go so the whole light stays in view; a light too big to fit only keeps its centre in view.</summary>
    private static (double Min, double Max) CenterRange(double length, double before, double after)
    {
        if (before + after <= length)
        {
            return (before, length - after);
        }

        var min = Math.Min(RoomViewportInset, length * 0.5);
        return (min, Math.Max(min, length - RoomViewportInset));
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
            if (!hit.IsHighlighted && IsOnRoomTag(hit, pos))
            {
                return hit;
            }

            var dx = pos.X - hit.CenterPx.X;
            var dy = pos.Y - hit.CenterPx.Y;
            var rad = -hit.Transform.RotationDeg * (Math.PI / 180.0);
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            var localX = (dx * cos) - (dy * sin);
            var localY = (dx * sin) + (dy * cos);
            var halfW = hit.Geometry.FrameRect.Width * 0.5;
            var halfH = hit.Geometry.FrameRect.Height * 0.5;

            if (!hit.IsHollow)
            {
                if (Math.Abs(localX) <= halfW + 4 && Math.Abs(localY) <= halfH + 4)
                {
                    return hit;
                }

                continue;
            }

            var localPoint = new Point(hit.CenterPx.X + localX, hit.CenterPx.Y + localY);
            for (var s = 0; s < hit.Segments.Length; s++)
            {
                if (hit.Segments[s].LocalRect.Inflate(RoomSegmentHitPadding).Contains(localPoint))
                {
                    return hit;
                }
            }

            if (hit.IsHighlighted)
            {
                var absX = Math.Abs(localX);
                var absY = Math.Abs(localY);
                if (absX <= halfW + RoomBorderHitPadding && absY <= halfH + RoomBorderHitPadding &&
                    (absX >= halfW - RoomBorderHitPadding || absY >= halfH - RoomBorderHitPadding))
                {
                    return hit;
                }
            }
        }

        // The selected light's own tag comes last, so it never blocks picking a light underneath it.
        return HighlightId is { } id && FindRoomHit(id) is { } selected && IsOnRoomTag(selected, pos) ? selected : null;
    }

    private static bool IsOnRoomTag(RoomHit hit, Point pos) =>
        hit.TagRect.Width > 0 && hit.TagRect.Height > 0 && hit.TagRect.Contains(pos);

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

    private static Rect GetRoomHandleViewport(Size bounds)
    {
        var w = Math.Max(0, bounds.Width);
        var h = Math.Max(0, bounds.Height);
        var insetX = Math.Min(RoomHandleViewportInset, w * 0.5);
        var insetY = Math.Min(RoomHandleViewportInset, h * 0.5);
        return new Rect(insetX, insetY, Math.Max(0, w - (2 * insetX)), Math.Max(0, h - (2 * insetY)));
    }

    private static bool IsInsideInclusive(Rect rect, Point point) =>
        point.X >= rect.Left
        && point.X <= rect.Right
        && point.Y >= rect.Top
        && point.Y <= rect.Bottom;

    private static Point ClampPoint(Point point, Rect rect) => new(
        Math.Clamp(point.X, rect.Left, rect.Right),
        Math.Clamp(point.Y, rect.Top, rect.Bottom));

    private static Point ClampCornerHandle(Point centerPx, Point rawCorner, Rect viewport)
    {
        if (IsInsideInclusive(viewport, rawCorner))
        {
            return rawCorner;
        }

        var directClamped = ClampPoint(rawCorner, viewport);
        if (!IsInsideInclusive(viewport, centerPx))
        {
            return directClamped;
        }

        var dx = rawCorner.X - centerPx.X;
        var dy = rawCorner.Y - centerPx.Y;
        var t = 1.0;

        if (dx < -1e-9 && rawCorner.X < viewport.Left)
        {
            t = Math.Min(t, (viewport.Left - centerPx.X) / dx);
        }
        else if (dx > 1e-9 && rawCorner.X > viewport.Right)
        {
            t = Math.Min(t, (viewport.Right - centerPx.X) / dx);
        }

        if (dy < -1e-9 && rawCorner.Y < viewport.Top)
        {
            t = Math.Min(t, (viewport.Top - centerPx.Y) / dy);
        }
        else if (dy > 1e-9 && rawCorner.Y > viewport.Bottom)
        {
            t = Math.Min(t, (viewport.Bottom - centerPx.Y) / dy);
        }

        if (t <= 0)
        {
            return directClamped;
        }

        var projected = ClampPoint(new Point(centerPx.X + (dx * t), centerPx.Y + (dy * t)), viewport);
        if (Distance(projected, centerPx) < RoomCornerMinCenterDistance
            && Distance(directClamped, centerPx) > Distance(projected, centerPx))
        {
            return directClamped;
        }

        return projected;
    }

    private static (Point StemStart, Point Handle) PullRotateHandleInside(
        Point centerPx,
        Point topMid,
        Point rawRotateHandle,
        Point bottomMid,
        Point flippedRotateHandle,
        double rad,
        Rect viewport)
    {
        if (IsInsideInclusive(viewport, rawRotateHandle))
        {
            return (topMid, rawRotateHandle);
        }

        if (IsInsideInclusive(viewport, flippedRotateHandle))
        {
            var stemStart = IsInsideInclusive(viewport, bottomMid)
                ? bottomMid
                : ClampCornerHandle(centerPx, bottomMid, viewport);
            return (stemStart, flippedRotateHandle);
        }

        // Both top and bottom handles fall outside the inset viewport: place inward along the top-mid axis.
        var upX = Math.Sin(rad);
        var upY = -Math.Cos(rad);
        var origin = centerPx;

        if (!TryIntersectLineWithRect(origin, upX, upY, viewport, out var sMin, out var sMax))
        {
            origin = ClampPoint(centerPx, viewport);
            if (!TryIntersectLineWithRect(origin, upX, upY, viewport, out sMin, out sMax))
            {
                return (origin, origin);
            }
        }

        var span = Math.Max(0, sMax - sMin);
        var inward = Math.Min(RoomRotateStem, span);
        var edgeS = sMax;
        var handleS = sMax - inward;

        var visibleEdge = ClampPoint(new Point(origin.X + (upX * edgeS), origin.Y + (upY * edgeS)), viewport);
        var handle = ClampPoint(new Point(origin.X + (upX * handleS), origin.Y + (upY * handleS)), viewport);

        if (Distance(handle, centerPx) < RoomRotateMinCenterDistance)
        {
            var topEdge = ClampPoint(new Point(origin.X + (upX * sMax), origin.Y + (upY * sMax)), viewport);
            var bottomEdge = ClampPoint(new Point(origin.X + (upX * sMin), origin.Y + (upY * sMin)), viewport);

            if (Distance(topEdge, centerPx) >= RoomRotateMinCenterDistance)
            {
                visibleEdge = topEdge;
                var candidateS = Math.Max(sMax - RoomRotateStem, sMin);
                var candidate = ClampPoint(new Point(origin.X + (upX * candidateS), origin.Y + (upY * candidateS)), viewport);
                handle = Distance(candidate, centerPx) >= RoomRotateMinCenterDistance ? candidate : topEdge;
            }
            else if (Distance(bottomEdge, centerPx) >= RoomRotateMinCenterDistance)
            {
                visibleEdge = bottomEdge;
                var candidateS = Math.Min(sMin + RoomRotateStem, sMax);
                var candidate = ClampPoint(new Point(origin.X + (upX * candidateS), origin.Y + (upY * candidateS)), viewport);
                handle = Distance(candidate, centerPx) >= RoomRotateMinCenterDistance ? candidate : bottomEdge;
            }
            else
            {
                handle = Distance(topEdge, centerPx) >= Distance(bottomEdge, centerPx) ? topEdge : bottomEdge;
                visibleEdge = handle;
            }
        }

        return (visibleEdge, handle);
    }

    private static bool TryIntersectLineWithRect(
        Point origin,
        double dirX,
        double dirY,
        Rect rect,
        out double sMin,
        out double sMax)
    {
        sMin = double.NegativeInfinity;
        sMax = double.PositiveInfinity;

        if (!ClipAxis(origin.X, dirX, rect.Left, rect.Right, ref sMin, ref sMax))
        {
            return false;
        }

        if (!ClipAxis(origin.Y, dirY, rect.Top, rect.Bottom, ref sMin, ref sMax))
        {
            return false;
        }

        return sMin <= sMax && double.IsFinite(sMin) && double.IsFinite(sMax);
    }

    private static bool ClipAxis(double origin, double dir, double min, double max, ref double sMin, ref double sMax)
    {
        if (Math.Abs(dir) < 1e-12)
        {
            return origin >= min && origin <= max;
        }

        var t0 = (min - origin) / dir;
        var t1 = (max - origin) / dir;
        if (t0 > t1)
        {
            (t0, t1) = (t1, t0);
        }

        sMin = Math.Max(sMin, t0);
        sMax = Math.Min(sMax, t1);
        return sMin <= sMax;
    }

    private static bool SameTransform(RoomTransform a, RoomTransform b) =>
        Math.Abs(a.X - b.X) < 1e-5
        && Math.Abs(a.Y - b.Y) < 1e-5
        && Math.Abs(a.Scale - b.Scale) < 1e-5
        && Math.Abs(a.RotationDeg - b.RotationDeg) < 1e-4
        && a.FlipX == b.FlipX
        && a.FlipY == b.FlipY;
}

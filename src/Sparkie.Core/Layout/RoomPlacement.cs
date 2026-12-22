using Sparkie.Core.Devices;

namespace Sparkie.Core.Layout;

/// <summary>
/// A light's 2D room-space placement relative to the monitor on the unified layout canvas:
/// center (<see cref="X"/>, <see cref="Y"/>) in monitor-normalized coordinates where (0.5, 0.5) is the monitor center,
/// uniform <see cref="Scale"/>, clockwise <see cref="RotationDeg"/> in degrees, and optional horizontal/vertical flips.
/// </summary>
public readonly record struct RoomTransform(
    double X,
    double Y,
    double Scale,
    double RotationDeg,
    bool FlipX = false,
    bool FlipY = false)
{
    public const double MinCanvasX = -0.35;
    public const double MaxCanvasX = 1.35;
    public const double MinCanvasY = -0.35;
    public const double MaxCanvasY = 1.35;
    public const double MinScale = 0.20;
    public const double MaxScale = 2.00;
    public const double DefaultX = 0.5;
    public const double DefaultY = 0.5;
    public const double DefaultScale = 1.0;

    /// <summary>Clamps position and scale to visible viewport bounds and normalizes rotation into (-180, 180].</summary>
    public RoomTransform Clamped() => new(
        ClampFinite(X, DefaultX, MinCanvasX, MaxCanvasX),
        ClampFinite(Y, DefaultY, MinCanvasY, MaxCanvasY),
        ClampFinite(Scale, DefaultScale, MinScale, MaxScale),
        NormalizeAngle(RotationDeg),
        FlipX,
        FlipY);

    /// <summary>Reads the saved room transform from <paramref name="device"/>, or null when none is set.</summary>
    public static RoomTransform? FromDevice(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.HasRoomTransform)
        {
            return null;
        }

        return new RoomTransform(
            device.CanvasX ?? DefaultX,
            device.CanvasY ?? DefaultY,
            device.CanvasScale ?? DefaultScale,
            device.CanvasRotationDeg ?? 0.0,
            device.CanvasFlipX == true,
            device.CanvasFlipY == true).Clamped();
    }

    /// <summary>Writes this clamped room transform onto <paramref name="device"/>.</summary>
    public void ApplyTo(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var clamped = Clamped();
        device.CanvasX = clamped.X;
        device.CanvasY = clamped.Y;
        device.CanvasScale = clamped.Scale;
        device.CanvasRotationDeg = clamped.RotationDeg;
        device.CanvasFlipX = clamped.FlipX ? true : null;
        device.CanvasFlipY = clamped.FlipY ? true : null;
    }

    /// <summary>Clears any saved room transform from <paramref name="device"/> so it uses legacy auto-slotting.</summary>
    public static void Clear(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);
        device.CanvasX = null;
        device.CanvasY = null;
        device.CanvasScale = null;
        device.CanvasRotationDeg = null;
        device.CanvasFlipX = null;
        device.CanvasFlipY = null;
    }

    public static double NormalizeAngle(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0.0;
        }

        var wrapped = degrees % 360.0;
        if (wrapped > 180.0)
        {
            wrapped -= 360.0;
        }
        else if (wrapped <= -180.0)
        {
            wrapped += 360.0;
        }

        return Math.Abs(wrapped) < 1e-9 ? 0.0 : wrapped;
    }

    private static double ClampFinite(double value, double fallback, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>
/// Geometry and screen-zone projection helpers for lights positioned in 2D room space around the monitor.
/// </summary>
public static class RoomPlacement
{
    public const double DefaultScreenAspect = 16.0 / 9.0;

    /// <summary>
    /// Unscaled footprint (width, height) in monitor-height units for <paramref name="layout"/> so rotation stays
    /// aspect-true on any monitor ratio.
    /// </summary>
    public static (double Width, double Height) BaseFootprint(DevicePhysicalLayout layout, double screenAspect = DefaultScreenAspect)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var aspect = SafeAspect(layout.AspectRatio);
        var monitorAspect = SafeScreenAspect(screenAspect);

        if (layout.Shape == DeviceShapeKind.TvPerimeter)
        {
            return (monitorAspect * 1.10, 1.10);
        }

        var height = layout.Shape switch
        {
            DeviceShapeKind.DualLightBars => 0.68,
            DeviceShapeKind.FloorLamp => 0.42,
            DeviceShapeKind.TableLamp or DeviceShapeKind.Bulb => 0.28,
            DeviceShapeKind.CurtainGrid or DeviceShapeKind.PanelCluster or DeviceShapeKind.Custom => 0.44,
            DeviceShapeKind.LedStrip or DeviceShapeKind.SingleZoneBar => aspect >= 1.2 ? 0.18 : 0.62,
            _ => 0.36,
        };

        var width = height * aspect;
        var maxWidth = monitorAspect * 0.95;
        if (width > maxWidth)
        {
            var shrink = maxWidth / width;
            width *= shrink;
            height *= shrink;
        }

        return (Math.Max(0.10, width), Math.Max(0.10, height));
    }

    /// <summary>
    /// Deterministic starting room placement for a light with no saved <see cref="RoomTransform"/> when entering
    /// Room Placement mode, derived from its shape and current zones so sibling lights start separated around the screen.
    /// </summary>
    public static RoomTransform DefaultTransform(
        DevicePhysicalLayout layout,
        IReadOnlyList<RectN?>? zones,
        int deviceIndex,
        double screenAspect = DefaultScreenAspect)
    {
        ArgumentNullException.ThrowIfNull(layout);

        if (layout.Shape == DeviceShapeKind.TvPerimeter)
        {
            return new RoomTransform(0.5, 0.5, 1.0, 0.0);
        }

        var (cx, cy, count) = AverageZoneCenter(zones);
        var slotOffset = ((deviceIndex % 5) - 2) * 0.08;
        if (count > 0)
        {
            // Place edge-biased devices just outside the side they sample; centered lamps below the monitor.
            if (cx <= 0.28)
            {
                return new RoomTransform(-0.14, Math.Clamp(cy, 0.15, 0.85), 1.0, 0.0).Clamped();
            }

            if (cx >= 0.72)
            {
                return new RoomTransform(1.14, Math.Clamp(cy, 0.15, 0.85), 1.0, 0.0).Clamped();
            }

            if (cy <= 0.28)
            {
                return new RoomTransform(Math.Clamp(cx, 0.15, 0.85), -0.16, 1.0, 0.0).Clamped();
            }

            if (cy >= 0.72)
            {
                return new RoomTransform(Math.Clamp(cx, 0.15, 0.85), 1.16, 1.0, 0.0).Clamped();
            }
        }

        // Centered/whole-screen lights (dual bars or desk lamps).
        if (layout.Shape == DeviceShapeKind.DualLightBars)
        {
            return new RoomTransform(0.5, 0.5, 1.0, 0.0);
        }

        var spreadX = Math.Clamp(0.5 + (slotOffset * (SafeScreenAspect(screenAspect) > 1.0 ? 1.5 : 1.0)), 0.1, 0.9);
        return new RoomTransform(spreadX, 1.18, 1.0, 0.0).Clamped();
    }

    /// <summary>
    /// Maps a device-local normalized coordinate (<paramref name="localX"/>, <paramref name="localY"/>) in [0..1]
    /// into monitor-normalized coordinates where [0..1] × [0..1] is the monitor screen.
    /// </summary>
    public static (double X, double Y) MapLocalPoint(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        double localX,
        double localY,
        double screenAspect = DefaultScreenAspect)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var t = transform.Clamped();
        var monitorAspect = SafeScreenAspect(screenAspect);
        var (baseW, baseH) = BaseFootprint(layout, monitorAspect);
        var footW = baseW * t.Scale;
        var footH = baseH * t.Scale;

        var lx = t.FlipX ? 1.0 - localX : localX;
        var ly = t.FlipY ? 1.0 - localY : localY;
        var ux = (lx - 0.5) * footW;
        var uy = (ly - 0.5) * footH;

        var rad = t.RotationDeg * (Math.PI / 180.0);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var rx = (ux * cos) - (uy * sin);
        var ry = (ux * sin) + (uy * cos);

        return (t.X + (rx / monitorAspect), t.Y + ry);
    }

    /// <summary>
    /// Projects each visual segment's placed room-space center onto a clamped [0..1] screen sampling region for
    /// <paramref name="device"/>. Does not mutate <paramref name="device"/>.
    /// </summary>
    public static List<SegmentRegionMapping> ProjectSegmentRegions(
        DeviceConfig device,
        double screenAspect = DefaultScreenAspect,
        int deviceIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        var layout = DeviceGeometryBuilder.Build(device);
        var zones = LayoutBuilder.ResolveVisualZones(device);
        var transform = RoomTransform.FromDevice(device) ?? DefaultTransform(layout, zones, deviceIndex, screenAspect);
        return ProjectSegmentRegions(layout, transform, device.EffectiveSegmentCount, screenAspect);
    }

    /// <summary>
    /// Projects each visual segment of <paramref name="layout"/> placed at <paramref name="transform"/> onto a
    /// normalized [0..1] <see cref="SegmentRegionMapping"/> list.
    /// </summary>
    public static List<SegmentRegionMapping> ProjectSegmentRegions(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        int segmentCount,
        double screenAspect = DefaultScreenAspect)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var t = transform.Clamped();
        var monitorAspect = SafeScreenAspect(screenAspect);
        var (baseW, baseH) = BaseFootprint(layout, monitorAspect);
        var footW = baseW * t.Scale;
        var footH = baseH * t.Scale;
        var rad = t.RotationDeg * (Math.PI / 180.0);
        var absCos = Math.Abs(Math.Cos(rad));
        var absSin = Math.Abs(Math.Sin(rad));

        var count = Math.Max(1, segmentCount);
        var result = new List<SegmentRegionMapping>(Math.Min(count, layout.Nodes.Count));

        foreach (var node in layout.Nodes.OrderBy(n => n.VisualIndex))
        {
            if (node.VisualIndex < 0 || node.VisualIndex >= count)
            {
                continue;
            }

            var localCx = node.Bounds.X + (node.Bounds.W * 0.5);
            var localCy = node.Bounds.Y + (node.Bounds.H * 0.5);
            var (nx, ny) = MapLocalPoint(layout, t, localCx, localCy, monitorAspect);

            // Project segment's rotated bounding size into monitor-normalized units, clamped to a stable sampling window.
            var segW = node.Bounds.W * footW;
            var segH = node.Bounds.H * footH;
            var rotW = ((segW * absCos) + (segH * absSin)) / monitorAspect;
            var rotH = (segW * absSin) + (segH * absCos);
            var boxW = Math.Clamp(rotW, 0.08, 0.35);
            var boxH = Math.Clamp(rotH, 0.08, 0.35);

            var clampedCx = Math.Clamp(nx, boxW * 0.5, 1.0 - (boxW * 0.5));
            var clampedCy = Math.Clamp(ny, boxH * 0.5, 1.0 - (boxH * 0.5));
            var area = new RectN(clampedCx - (boxW * 0.5), clampedCy - (boxH * 0.5), boxW, boxH).Clamped();
            result.Add(new SegmentRegionMapping { SegmentIndex = node.VisualIndex, Area = area });
        }

        return result;
    }

    private static (double X, double Y, int Count) AverageZoneCenter(IReadOnlyList<RectN?>? zones)
    {
        if (zones is null || zones.Count == 0)
        {
            return (0.5, 0.5, 0);
        }

        double sx = 0, sy = 0;
        var count = 0;
        for (var i = 0; i < zones.Count; i++)
        {
            if (zones[i] is RectN z)
            {
                sx += z.X + (z.W * 0.5);
                sy += z.Y + (z.H * 0.5);
                count++;
            }
        }

        return count == 0 ? (0.5, 0.5, 0) : (sx / count, sy / count, count);
    }

    private static double SafeAspect(double aspect) =>
        double.IsFinite(aspect) && aspect > 0.05 ? Math.Clamp(aspect, 0.15, 6.0) : 1.0;

    private static double SafeScreenAspect(double aspect) =>
        double.IsFinite(aspect) && aspect > 0.1 ? Math.Clamp(aspect, 0.5, 4.0) : DefaultScreenAspect;
}

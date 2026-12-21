namespace Sparkie.Core.Layout;

public enum RunAxis
{
    /// <summary>Segments are laid out left to right.</summary>
    Horizontal,

    /// <summary>Segments are laid out top to bottom.</summary>
    Vertical,
}

public enum EdgePreset
{
    Left,
    Right,
    Top,
    Bottom,
    FullScreen,
    Center,
    Custom,
}

public enum StartCorner
{
    BottomLeft,
    TopLeft,
    TopRight,
    BottomRight,
}

/// <summary>
/// A contiguous range of a device's segments mapped onto one strip of the screen.
/// Light bars usually need one run each; a strip wrapped around a monitor needs one run per side.
/// </summary>
public sealed class SegmentRun
{
    /// <summary>Index of the device segment that maps to the first zone of this run.</summary>
    public int Start { get; set; }

    public int Count { get; set; } = 1;

    public EdgePreset Edge { get; set; } = EdgePreset.FullScreen;

    /// <summary>Where the run starts along its edge, 0..1 (top-to-bottom for left/right, left-to-right for top/bottom).</summary>
    public double From { get; set; }

    /// <summary>Where the run ends along its edge, 0..1.</summary>
    public double To { get; set; } = 1;

    /// <summary>How far the sampled area reaches into the screen, 0..1 of the screen width or height.</summary>
    public double Depth { get; set; } = 0.2;

    /// <summary>
    /// Flips the segment order: right-to-left for horizontal runs, bottom-to-top for vertical runs.
    /// </summary>
    public bool Reverse { get; set; }

    /// <summary>Area used when <see cref="Edge"/> is <see cref="EdgePreset.Custom"/>.</summary>
    public RectN CustomArea { get; set; } = new(0.25, 0.25, 0.5, 0.5);

    public RunAxis CustomAxis { get; set; } = RunAxis.Horizontal;

    public SegmentRun Clone() => (SegmentRun)MemberwiseClone();

    /// <summary>The screen area this run samples and the direction its segments advance in.</summary>
    public (RectN Area, RunAxis Axis) Resolve()
    {
        var from = Math.Clamp(Math.Min(From, To), 0, 1);
        var to = Math.Clamp(Math.Max(From, To), 0, 1);
        var length = Math.Max(to - from, 0.001);
        var depth = Math.Clamp(Depth, 0.01, 1);
        return Edge switch
        {
            EdgePreset.Left => (new RectN(0, from, depth, length), RunAxis.Vertical),
            EdgePreset.Right => (new RectN(1 - depth, from, depth, length), RunAxis.Vertical),
            EdgePreset.Top => (new RectN(from, 0, length, depth), RunAxis.Horizontal),
            EdgePreset.Bottom => (new RectN(from, 1 - depth, length, depth), RunAxis.Horizontal),
            EdgePreset.FullScreen => (RectN.Full, RunAxis.Horizontal),
            EdgePreset.Center => (new RectN(0.25, 0.25, 0.5, 0.5), RunAxis.Horizontal),
            _ => (CustomArea.Clamped(), CustomAxis),
        };
    }

    /// <summary>Zone for the <paramref name="index"/>-th segment of this run (0 = first segment, at <see cref="Start"/>).</summary>
    public RectN ZoneAt(int index)
    {
        var (area, axis) = Resolve();
        var count = Math.Max(1, Count);
        var slot = Reverse ? count - 1 - index : index;
        if (axis == RunAxis.Horizontal)
        {
            var w = area.W / count;
            return new RectN(area.X + (slot * w), area.Y, w, area.H);
        }

        var h = area.H / count;
        return new RectN(area.X, area.Y + (slot * h), area.W, h);
    }

    /// <summary>
    /// Zone for the <paramref name="index"/>-th segment of this run with optional screen-border
    /// <paramref name="edgeInset"/> and inter-segment <paramref name="overlap"/>.
    /// </summary>
    public RectN ZoneAt(int index, double overlap, double edgeInset)
    {
        var (area, axis) = Resolve();
        var inset = Math.Clamp(edgeInset, 0, 0.15);
        if (inset > 0)
        {
            var (x0, x1) = InsetAxis(area.X, area.Right, inset);
            var (y0, y1) = InsetAxis(area.Y, area.Bottom, inset);
            area = new RectN(x0, y0, x1 - x0, y1 - y0);
        }

        var count = Math.Max(1, Count);
        var slot = Reverse ? count - 1 - index : index;
        var padFactor = Math.Clamp(overlap, 0, 0.5);
        if (axis == RunAxis.Horizontal)
        {
            var step = area.W / count;
            var pad = step * padFactor;
            var start = Math.Max(area.X, area.X + (slot * step) - pad);
            var end = Math.Min(area.Right, area.X + ((slot + 1) * step) + pad);
            return new RectN(start, area.Y, end - start, area.H);
        }

        var vStep = area.H / count;
        var vPad = vStep * padFactor;
        var vStart = Math.Max(area.Y, area.Y + (slot * vStep) - vPad);
        var vEnd = Math.Min(area.Bottom, area.Y + ((slot + 1) * vStep) + vPad);
        return new RectN(area.X, vStart, area.W, vEnd - vStart);
    }

    private static (double Start, double End) InsetAxis(double start, double end, double inset)
    {
        var touchesStart = start <= 0;
        var touchesEnd = end >= 1;
        var span = Math.Max(end - start, 0.001);

        if (touchesStart && touchesEnd)
        {
            return (inset, 1 - inset);
        }

        if (touchesStart)
        {
            return (inset, Math.Min(1 - inset, inset + span));
        }

        if (touchesEnd)
        {
            return (Math.Max(inset, 1 - inset - span), 1 - inset);
        }

        if (end <= start)
        {
            return (start, Math.Min(1, start + 0.001));
        }

        return (start, end);
    }
}

namespace Sparkie.Core.Layout;

/// <summary>One segment of a hand-arranged light, in normalized [0..1] device-canvas coordinates.</summary>
public sealed class CustomSegmentNode
{
    public RectN Bounds { get; set; } = new(0.4, 0.4, 0.2, 0.2);

    /// <summary>Optional part name (e.g. "Left bar"); segments with the same part can be selected together.</summary>
    public string Part { get; set; } = string.Empty;

    public CustomSegmentNode Clone() => (CustomSegmentNode)MemberwiseClone();
}

/// <summary>
/// A light whose segments the user placed freely, for lights whose real arrangement no preset shape matches (for
/// example light bars with segments on the front, the back and the bottom). Node <c>v</c> is visual segment
/// <c>v</c>; which hardware segment it drives stays in <see cref="SegmentCalibration.VisualToHardware"/>.
/// </summary>
public sealed class CustomSegmentLayout
{
    /// <summary>Smallest node edge, so a node never collapses to nothing.</summary>
    public const double MinNodeSize = 0.02;

    /// <summary>Width over height of the arranging canvas.</summary>
    public double AspectRatio { get; set; } = 1.6;

    public List<CustomSegmentNode> Nodes { get; set; } = [];

    public CustomSegmentLayout Clone() => new()
    {
        AspectRatio = AspectRatio,
        Nodes = Nodes.Select(n => n.Clone()).ToList(),
    };

    /// <summary>Narrowest arranging canvas: room beside a tall light (bars, lamps) for segments on its back or sides.</summary>
    public const double MinArrangeAspect = 1.5;

    /// <summary>Widest arranging canvas: room above and below a long strip.</summary>
    public const double MaxArrangeAspect = 2.0;

    /// <summary>
    /// Starts an arrangement from what a preset shape draws, so the user only moves what differs. The canvas is made
    /// at least <see cref="MinArrangeAspect"/> wide (and at most <see cref="MaxArrangeAspect"/>) with the preset
    /// centred in it, every segment keeping its drawn size and spacing, so there is free room to place segments that
    /// sit somewhere the preset doesn't draw.
    /// </summary>
    public static CustomSegmentLayout FromLayout(DevicePhysicalLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var source = SafeAspect(layout.AspectRatio);
        var target = Math.Clamp(source, MinArrangeAspect, MaxArrangeAspect);

        // A wider canvas squeezes x about the centre; a taller one squeezes y.
        var sx = Math.Min(1.0, source / target);
        var sy = Math.Min(1.0, target / source);
        var ordered = layout.Nodes.OrderBy(n => n.VisualIndex).ToList();
        return new CustomSegmentLayout
        {
            AspectRatio = target,
            Nodes = ordered.Select(n => new CustomSegmentNode
            {
                Bounds = Sanitize(sx == 1.0 && sy == 1.0
                    ? n.Bounds
                    : new RectN(
                        0.5 + ((n.Bounds.X - 0.5) * sx),
                        0.5 + ((n.Bounds.Y - 0.5) * sy),
                        n.Bounds.W * sx,
                        n.Bounds.H * sy)),
                Part = n.PartLabel ?? string.Empty,
            }).ToList(),
        };
    }

    /// <summary>
    /// The layout for a light with <paramref name="count"/> segments. Segments past the stored nodes (the segment
    /// count was raised) are lined up along the bottom of the canvas; extra stored nodes are ignored.
    /// </summary>
    public DevicePhysicalLayout ToLayout(int count)
    {
        count = Math.Max(1, count);
        var nodes = new List<SegmentNode>(count);
        var headers = new List<string>();
        var stored = Math.Min(count, Nodes.Count);
        for (var v = 0; v < stored; v++)
        {
            var node = Nodes[v] ?? new CustomSegmentNode();
            var part = string.IsNullOrWhiteSpace(node.Part) ? DefaultPart : node.Part.Trim();
            nodes.Add(new SegmentNode(v, Sanitize(node.Bounds), SegmentPrimitive.RoundedRect, part, PartIndex(headers, part)));
        }

        var extra = count - stored;
        if (extra > 0)
        {
            const double startX = 0.04;
            const double spanW = 0.92;
            var step = spanW / extra;
            var w = Math.Max(MinNodeSize, Math.Min(0.08, step * 0.85));
            for (var i = 0; i < extra; i++)
            {
                var x = startX + (i * step) + ((step - w) * 0.5);
                var bounds = Sanitize(new RectN(x, 0.86, w, 0.1));
                nodes.Add(new SegmentNode(stored + i, bounds, SegmentPrimitive.RoundedRect, NewPart, PartIndex(headers, NewPart)));
            }
        }

        return new DevicePhysicalLayout(DeviceShapeKind.Custom, SafeAspect(AspectRatio), nodes, headers);
    }

    /// <summary>
    /// Moves the given nodes together by (<paramref name="dx"/>, <paramref name="dy"/>), stopping at the canvas edge
    /// so the group keeps its shape. Nodes missing from <see cref="Nodes"/> are created first (see <see cref="EnsureCount"/>).
    /// </summary>
    public void Move(IEnumerable<int> indices, double dx, double dy)
    {
        var selected = ValidIndices(indices);
        if (selected.Count == 0 || !double.IsFinite(dx) || !double.IsFinite(dy))
        {
            return;
        }

        var union = Union(selected);
        dx = Math.Clamp(dx, -union.X, 1.0 - union.Right);
        dy = Math.Clamp(dy, -union.Y, 1.0 - union.Bottom);
        foreach (var i in selected)
        {
            var b = Nodes[i].Bounds;
            Nodes[i].Bounds = Sanitize(new RectN(b.X + dx, b.Y + dy, b.W, b.H));
        }
    }

    /// <summary>
    /// Lines the given nodes up in one row (<paramref name="row"/>) or column, evenly spaced across the space they
    /// already take, keeping their left-to-right (or top-to-bottom) order and giving them all the same size.
    /// </summary>
    public void LineUp(IEnumerable<int> indices, bool row)
    {
        var selected = ValidIndices(indices);
        if (selected.Count < 2)
        {
            return;
        }

        var ordered = selected
            .OrderBy(i => row ? Center(Nodes[i].Bounds).X : Center(Nodes[i].Bounds).Y)
            .ThenBy(i => i)
            .ToList();
        var union = Union(selected);
        var n = ordered.Count;
        var avgW = ordered.Average(i => Nodes[i].Bounds.W);
        var avgH = ordered.Average(i => Nodes[i].Bounds.H);

        if (row)
        {
            // Long enough to hold every node side by side, centred where they were.
            var span = Math.Min(1.0, Math.Max(union.W, n * avgW * 1.15));
            var start = Math.Clamp(Center(union).X - (span * 0.5), 0, 1.0 - span);
            var step = span / n;
            var w = Math.Max(MinNodeSize, Math.Min(avgW, step * 0.88));
            var h = Math.Max(MinNodeSize, Math.Min(avgH, 1.0));
            var y = Math.Clamp(Center(union).Y - (h * 0.5), 0, 1.0 - h);
            for (var k = 0; k < n; k++)
            {
                Nodes[ordered[k]].Bounds = Sanitize(new RectN(start + (k * step) + ((step - w) * 0.5), y, w, h));
            }
        }
        else
        {
            var span = Math.Min(1.0, Math.Max(union.H, n * avgH * 1.15));
            var start = Math.Clamp(Center(union).Y - (span * 0.5), 0, 1.0 - span);
            var step = span / n;
            var h = Math.Max(MinNodeSize, Math.Min(avgH, step * 0.88));
            var w = Math.Max(MinNodeSize, Math.Min(avgW, 1.0));
            var x = Math.Clamp(Center(union).X - (w * 0.5), 0, 1.0 - w);
            for (var k = 0; k < n; k++)
            {
                Nodes[ordered[k]].Bounds = Sanitize(new RectN(x, start + (k * step) + ((step - h) * 0.5), w, h));
            }
        }
    }

    /// <summary>Names the part the given nodes belong to (empty clears it), so they can be picked together.</summary>
    public void SetPart(IEnumerable<int> indices, string? part)
    {
        var name = part?.Trim() ?? string.Empty;
        foreach (var i in ValidIndices(indices))
        {
            Nodes[i].Part = name;
        }
    }

    /// <summary>Adds nodes (placed as <see cref="ToLayout"/> draws them) until there are at least <paramref name="count"/>.</summary>
    public void EnsureCount(int count)
    {
        if (Nodes.Count >= count)
        {
            return;
        }

        var layout = ToLayout(count);
        for (var v = Nodes.Count; v < count; v++)
        {
            Nodes.Add(new CustomSegmentNode { Bounds = layout.Nodes[v].Bounds, Part = string.Empty });
        }
    }

    /// <summary>Fixes what a hand-edited settings file could break: missing nodes, non-finite or off-canvas bounds.</summary>
    public void Normalize()
    {
        Nodes ??= [];
        Nodes.RemoveAll(n => n is null);
        AspectRatio = SafeAspect(AspectRatio);
        foreach (var node in Nodes)
        {
            node.Bounds = Sanitize(node.Bounds);
            node.Part ??= string.Empty;
        }
    }

    private const string DefaultPart = "Segments";

    private const string NewPart = "New segments";

    private static int PartIndex(List<string> headers, string part)
    {
        var index = headers.FindIndex(h => string.Equals(h, part, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            return index;
        }

        headers.Add(part);
        return headers.Count - 1;
    }

    private List<int> ValidIndices(IEnumerable<int>? indices) =>
        indices is null ? [] : indices.Where(i => (uint)i < (uint)Nodes.Count && Nodes[i] is not null).Distinct().ToList();

    private RectN Union(List<int> selected)
    {
        var first = Nodes[selected[0]].Bounds;
        double x0 = first.X, y0 = first.Y, x1 = first.Right, y1 = first.Bottom;
        foreach (var i in selected)
        {
            var b = Nodes[i].Bounds;
            x0 = Math.Min(x0, b.X);
            y0 = Math.Min(y0, b.Y);
            x1 = Math.Max(x1, b.Right);
            y1 = Math.Max(y1, b.Bottom);
        }

        return new RectN(x0, y0, x1 - x0, y1 - y0);
    }

    private static (double X, double Y) Center(RectN r) => (r.X + (r.W * 0.5), r.Y + (r.H * 0.5));

    private static double SafeAspect(double aspect) => double.IsFinite(aspect) ? Math.Clamp(aspect, 0.3, 4.0) : 1.6;

    /// <summary>Clamps to the canvas with a minimum size, keeping the node fully inside.</summary>
    private static RectN Sanitize(RectN bounds)
    {
        static double Finite(double v, double fallback) => double.IsFinite(v) ? v : fallback;
        var w = Math.Clamp(Finite(bounds.W, 0.1), MinNodeSize, 1.0);
        var h = Math.Clamp(Finite(bounds.H, 0.1), MinNodeSize, 1.0);
        var x = Math.Clamp(Finite(bounds.X, 0), 0, 1.0 - w);
        var y = Math.Clamp(Finite(bounds.Y, 0), 0, 1.0 - h);
        return new RectN(x, y, w, h);
    }
}

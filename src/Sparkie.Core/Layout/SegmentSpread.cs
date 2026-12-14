namespace Sparkie.Core.Layout;

/// <summary>
/// How selected segments share a screen area spread along one axis: one slice per level, in the order the levels sit
/// on the light's drawing. Segments level with each other (a light bar's front and back at the same height) share a slice.
/// </summary>
public static class SegmentSpread
{
    /// <summary>Tiles whose centres are closer than this share of the smaller tile's size sit level with each other.</summary>
    public const double LevelTolerance = 0.3;

    /// <summary>
    /// The given segments grouped into levels along the spread axis (<paramref name="horizontal"/>: left to right,
    /// otherwise top to bottom), each level in number order. When the drawing gives no order along the axis (every
    /// segment level with the others), each segment is its own level in number order; segments the drawing doesn't
    /// show come last, one level each.
    /// </summary>
    public static List<List<int>> Levels(DevicePhysicalLayout? layout, IEnumerable<int> segments, bool horizontal)
    {
        var sorted = segments?.Where(s => s >= 0).Distinct().Order().ToList() ?? [];
        if (sorted.Count == 0)
        {
            return [];
        }

        var nodes = new Dictionary<int, RectN>();
        foreach (var node in layout?.Nodes ?? [])
        {
            nodes.TryAdd(node.VisualIndex, node.Bounds);
        }

        var drawn = new List<(int Segment, double Centre, double Size)>(sorted.Count);
        var undrawn = new List<int>();
        foreach (var segment in sorted)
        {
            if (nodes.TryGetValue(segment, out var b))
            {
                drawn.Add(horizontal ? (segment, b.X + (b.W * 0.5), b.W) : (segment, b.Y + (b.H * 0.5), b.H));
            }
            else
            {
                undrawn.Add(segment);
            }
        }

        drawn.Sort((a, b) => a.Centre != b.Centre ? a.Centre.CompareTo(b.Centre) : a.Segment.CompareTo(b.Segment));
        var levels = new List<List<int>>();
        List<int>? current = null;
        double levelCentre = 0, levelSize = 0;
        foreach (var (segment, centre, size) in drawn)
        {
            if (current is not null && Math.Abs(centre - levelCentre) <= LevelTolerance * Math.Min(levelSize, size))
            {
                current.Add(segment);
                continue;
            }

            current = [segment];
            levels.Add(current);
            (levelCentre, levelSize) = (centre, size);
        }

        if (levels.Count == 1 && levels[0].Count > 1)
        {
            levels = levels[0].Order().Select(s => new List<int> { s }).ToList();
        }
        else
        {
            levels.ForEach(level => level.Sort());
        }

        levels.AddRange(undrawn.Select(s => new List<int> { s }));
        return levels;
    }

    /// <summary>Slice <paramref name="index"/> of <paramref name="count"/> equal slices of <paramref name="area"/> along the axis.</summary>
    public static RectN Slice(RectN area, int index, int count, bool horizontal)
    {
        count = Math.Max(1, count);
        return horizontal
            ? new RectN(area.X + (index * (area.W / count)), area.Y, area.W / count, area.H)
            : new RectN(area.X, area.Y + (index * (area.H / count)), area.W, area.H / count);
    }
}

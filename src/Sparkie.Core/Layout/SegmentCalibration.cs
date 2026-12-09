namespace Sparkie.Core.Layout;

public enum DeviceOrientation
{
    Default,
    Vertical,
    Horizontal,
    Rotated90,
    Rotated180,
    Rotated270,
}

public sealed class SegmentCalibration
{
    public DeviceOrientation Orientation { get; set; } = DeviceOrientation.Default;

    public bool FlipHorizontal { get; set; }

    public bool FlipVertical { get; set; }

    public bool Reversed { get; set; }

    /// <summary>
    /// Optional explicit bijection of length N: VisualToHardware[v] = h means visual slot v
    /// drives hardware segment h on the wire. Null or wrong-length falls back to transforms/identity.
    /// </summary>
    public List<int>? VisualToHardware { get; set; }

    public bool IsDefault =>
        Orientation == DeviceOrientation.Default &&
        !FlipHorizontal &&
        !FlipVertical &&
        !Reversed &&
        VisualToHardware is null;

    public SegmentCalibration Clone() => new()
    {
        Orientation = Orientation,
        FlipHorizontal = FlipHorizontal,
        FlipVertical = FlipVertical,
        Reversed = Reversed,
        VisualToHardware = VisualToHardware is { } list ? [.. list] : null,
    };

    public void Reset()
    {
        Orientation = DeviceOrientation.Default;
        FlipHorizontal = false;
        FlipVertical = false;
        Reversed = false;
        VisualToHardware = null;
    }

    public static bool IsValidBijection(IReadOnlyList<int>? map, int count)
    {
        if (map is null || count <= 0 || map.Count != count)
        {
            return false;
        }

        var seen = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var value = map[i];
            if ((uint)value >= (uint)count || seen[value])
            {
                return false;
            }

            seen[value] = true;
        }

        return true;
    }

    public int[] ResolveVisualToHardware(DevicePhysicalLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        var n = layout.Nodes.Count;
        if (n == 0)
        {
            return [];
        }

        if (IsValidBijection(VisualToHardware, n))
        {
            return [.. VisualToHardware!];
        }

        var map = new int[n];
        for (var i = 0; i < n; i++)
        {
            map[i] = i;
        }

        if (Reversed)
        {
            var next = new int[n];
            for (var v = 0; v < n; v++)
            {
                next[v] = map[n - 1 - v];
            }

            map = next;
        }

        if (FlipHorizontal)
        {
            map = Compose(map, PairReflection(layout, flipX: true, flipY: false));
        }

        if (FlipVertical)
        {
            map = Compose(map, PairReflection(layout, flipX: false, flipY: true));
        }

        if (Orientation is DeviceOrientation.Rotated180 or DeviceOrientation.Rotated270)
        {
            map = Compose(map, PairReflection(layout, flipX: true, flipY: true));
        }

        return map;
    }

    public int[] ResolveHardwareToVisual(DevicePhysicalLayout layout)
    {
        var v2h = ResolveVisualToHardware(layout);
        var h2v = new int[v2h.Length];
        for (var v = 0; v < v2h.Length; v++)
        {
            h2v[v2h[v]] = v;
        }

        return h2v;
    }

    public int[] ApplyReverse(DevicePhysicalLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var n = layout.Nodes.Count;

        if (IsValidBijection(VisualToHardware, n))
        {
            var resolved = ResolveVisualToHardware(layout);
            var next = new int[n];
            for (var v = 0; v < n; v++)
            {
                next[v] = resolved[n - 1 - v];
            }

            VisualToHardware = [.. next];
            return next;
        }

        VisualToHardware = null;
        Reversed = !Reversed;
        return ResolveVisualToHardware(layout);
    }

    public int[] ApplyFlipHorizontal(DevicePhysicalLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var n = layout.Nodes.Count;

        if (IsValidBijection(VisualToHardware, n))
        {
            var resolved = ResolveVisualToHardware(layout);
            var perm = PairReflection(layout, flipX: true, flipY: false);
            var next = Compose(resolved, perm);
            VisualToHardware = [.. next];
            return next;
        }

        VisualToHardware = null;
        FlipHorizontal = !FlipHorizontal;
        return ResolveVisualToHardware(layout);
    }

    public int[] ApplyFlipVertical(DevicePhysicalLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var n = layout.Nodes.Count;

        if (IsValidBijection(VisualToHardware, n))
        {
            var resolved = ResolveVisualToHardware(layout);
            var perm = PairReflection(layout, flipX: false, flipY: true);
            var next = Compose(resolved, perm);
            VisualToHardware = [.. next];
            return next;
        }

        VisualToHardware = null;
        FlipVertical = !FlipVertical;
        return ResolveVisualToHardware(layout);
    }

    public int[] ApplyRotate90(DevicePhysicalLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var n = layout.Nodes.Count;

        var previous = Orientation;
        var nextOrientation = previous switch
        {
            DeviceOrientation.Default or DeviceOrientation.Vertical => DeviceOrientation.Rotated90,
            DeviceOrientation.Rotated90 or DeviceOrientation.Horizontal => DeviceOrientation.Rotated180,
            DeviceOrientation.Rotated180 => DeviceOrientation.Rotated270,
            _ => DeviceOrientation.Default,
        };

        Orientation = nextOrientation;
        var targetLayout = DeviceGeometryBuilder.RebuildForOrientation(layout, nextOrientation);

        if (IsValidBijection(VisualToHardware, n))
        {
            var resolved = ResolveVisualToHardware(layout);
            var was180 = previous is DeviceOrientation.Rotated180 or DeviceOrientation.Rotated270;
            var now180 = nextOrientation is DeviceOrientation.Rotated180 or DeviceOrientation.Rotated270;
            if (was180 != now180)
            {
                var perm = PairReflection(targetLayout, flipX: true, flipY: true);
                var next = Compose(resolved, perm);
                VisualToHardware = [.. next];
                return next;
            }

            return resolved;
        }

        VisualToHardware = null;
        return ResolveVisualToHardware(targetLayout);
    }

    private static int[] Compose(int[] current, int[] perm)
    {
        var next = new int[current.Length];
        for (var v = 0; v < current.Length; v++)
        {
            next[v] = current[perm[v]];
        }

        return next;
    }

    /// <summary>
    /// Computes a deterministic symmetric pairwise reflection permutation over the layout's node centers.
    /// Reflects across the bounding midpoint of node centers and greedily pairs disjoint unordered pairs
    /// (i &lt; j) with positive swap benefit, mathematically guaranteeing an exact involution (perm[perm[i]] == i).
    /// </summary>
    private static int[] PairReflection(DevicePhysicalLayout layout, bool flipX, bool flipY)
    {
        var n = layout.Nodes.Count;
        if (n <= 1)
        {
            return n == 1 ? [0] : [];
        }

        var cx = new double[n];
        var cy = new double[n];
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;

        for (var i = 0; i < n; i++)
        {
            var b = layout.Nodes[i].Bounds;
            var x = b.X + (b.W * 0.5);
            var y = b.Y + (b.H * 0.5);
            cx[i] = x;
            cy[i] = y;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        var twoMidX = minX + maxX;
        var twoMidY = minY + maxY;

        var tx = new double[n];
        var ty = new double[n];
        var selfCost = new double[n];
        for (var i = 0; i < n; i++)
        {
            tx[i] = flipX ? twoMidX - cx[i] : cx[i];
            ty[i] = flipY ? twoMidY - cy[i] : cy[i];
            var dx = tx[i] - cx[i];
            var dy = ty[i] - cy[i];
            selfCost[i] = (dx * dx) + (dy * dy);
        }

        var candidates = new List<ReflectionPair>();
        for (var i = 0; i < n; i++)
        {
            for (var j = i + 1; j < n; j++)
            {
                var dx = tx[i] - cx[j];
                var dy = ty[i] - cy[j];
                var pairCost = (dx * dx) + (dy * dy);
                var benefit = (selfCost[i] + selfCost[j]) - (2.0 * pairCost);
                if (benefit > 1e-12)
                {
                    candidates.Add(new ReflectionPair(i, j, Math.Round(pairCost, 9), benefit));
                }
            }
        }

        candidates.Sort(static (a, b) =>
        {
            var cmp = a.RoundedCost.CompareTo(b.RoundedCost);
            if (cmp != 0) return cmp;
            cmp = b.Benefit.CompareTo(a.Benefit);
            if (cmp != 0) return cmp;
            cmp = a.I.CompareTo(b.I);
            return cmp != 0 ? cmp : a.J.CompareTo(b.J);
        });

        var perm = new int[n];
        for (var i = 0; i < n; i++)
        {
            perm[i] = i;
        }

        var paired = new bool[n];
        foreach (var pair in candidates)
        {
            if (paired[pair.I] || paired[pair.J])
            {
                continue;
            }

            perm[pair.I] = pair.J;
            perm[pair.J] = pair.I;
            paired[pair.I] = true;
            paired[pair.J] = true;
        }

        return perm;
    }

    private readonly record struct ReflectionPair(int I, int J, double RoundedCost, double Benefit);
}

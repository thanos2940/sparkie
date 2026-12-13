using Sparkie.Core.Devices;

namespace Sparkie.Core.Layout;

public enum DeviceShapeKind
{
    Auto,
    DualLightBars,
    TvPerimeter,
    LedStrip,
    TableLamp,
    FloorLamp,
    CurtainGrid,
    PanelCluster,
    Bulb,
    SingleZoneBar,

    /// <summary>Segments placed by hand (<see cref="CustomSegmentLayout"/>). Keep this member last.</summary>
    Custom,
}

public enum SegmentPrimitive
{
    RoundedRect,
    Circle,
    PanelTile,
    BulbDome,
}

/// <summary>
/// One clickable segment node in normalized [0..1] device-canvas coordinates.
/// VisualIndex is 0..N-1 in canonical natural-shape order (independent of hardware wiring order).
/// </summary>
public readonly record struct SegmentNode(
    int VisualIndex,
    RectN Bounds,
    SegmentPrimitive Primitive,
    string PartLabel,
    int? PartIndex = null);

public sealed record DevicePhysicalLayout(
    DeviceShapeKind Shape,
    double AspectRatio,
    IReadOnlyList<SegmentNode> Nodes,
    IReadOnlyList<string> PartHeaders);

public static class DeviceGeometryBuilder
{
    public static DevicePhysicalLayout Build(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);

        var n = Math.Max(1, device.EffectiveSegmentCount);
        if (device.CustomLayout is { Nodes.Count: > 0 } custom)
        {
            // Hand-arranged: the user's placement wins over every preset shape and orientation.
            return custom.ToLayout(n);
        }

        var orientation = device.Calibration?.Orientation ?? DeviceOrientation.Default;
        var shape = ResolveShape(device, n);

        return shape switch
        {
            DeviceShapeKind.DualLightBars => BuildDualLightBars(n, orientation),
            DeviceShapeKind.TvPerimeter => BuildTvPerimeter(n, device.Runs),
            DeviceShapeKind.TableLamp => BuildTableLamp(n),
            DeviceShapeKind.FloorLamp => BuildFloorLamp(n),
            DeviceShapeKind.CurtainGrid => BuildCurtainGrid(n, orientation),
            DeviceShapeKind.PanelCluster => BuildPanelCluster(n, orientation),
            DeviceShapeKind.Bulb => BuildBulb(n),
            DeviceShapeKind.SingleZoneBar => BuildSingleZoneBar(n, orientation),
            _ => BuildLedStrip(n, orientation),
        };
    }

    internal static DevicePhysicalLayout RebuildForOrientation(DevicePhysicalLayout layout, DeviceOrientation orientation)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var n = Math.Max(1, layout.Nodes.Count);
        return layout.Shape switch
        {
            DeviceShapeKind.DualLightBars => BuildDualLightBars(n, orientation),
            DeviceShapeKind.CurtainGrid => BuildCurtainGrid(n, orientation),
            DeviceShapeKind.PanelCluster => BuildPanelCluster(n, orientation),
            DeviceShapeKind.LedStrip => BuildLedStrip(n, orientation),
            DeviceShapeKind.SingleZoneBar => BuildSingleZoneBar(n, orientation),
            _ => layout,
        };
    }

    private static DeviceShapeKind ResolveShape(DeviceConfig device, int n)
    {
        var catalogShape = ModelCatalog.Find(device.Sku)?.Shape ?? DeviceShapeKind.Auto;
        if (catalogShape != DeviceShapeKind.Auto)
        {
            if (catalogShape == DeviceShapeKind.LedStrip && TryExtractPerimeterCounts(n, device.Runs, out _))
            {
                return DeviceShapeKind.TvPerimeter;
            }

            return catalogShape;
        }

        if (n == 1)
        {
            var isBulb = device.Sku.Contains("bulb", StringComparison.OrdinalIgnoreCase) ||
                         device.Name.Contains("bulb", StringComparison.OrdinalIgnoreCase);
            return isBulb ? DeviceShapeKind.Bulb : DeviceShapeKind.SingleZoneBar;
        }

        if (TryExtractPerimeterCounts(n, device.Runs, out _))
        {
            return DeviceShapeKind.TvPerimeter;
        }

        if (HasOpposingEdgeRuns(n, device.Runs))
        {
            return DeviceShapeKind.DualLightBars;
        }

        return DeviceShapeKind.LedStrip;
    }

    private static bool HasOpposingEdgeRuns(int n, IReadOnlyList<SegmentRun>? runs)
    {
        if (runs is null || runs.Count < 2 || n < 2)
        {
            return false;
        }

        var segEdges = AssignSegmentEdges(n, runs);
        var hasLeft = false;
        var hasRight = false;
        var hasTop = false;
        var hasBottom = false;
        var covered = 0;

        foreach (var edge in segEdges)
        {
            if (edge is null)
            {
                continue;
            }

            covered++;
            switch (edge.Value)
            {
                case EdgePreset.Left: hasLeft = true; break;
                case EdgePreset.Right: hasRight = true; break;
                case EdgePreset.Top: hasTop = true; break;
                case EdgePreset.Bottom: hasBottom = true; break;
                default: return false;
            }
        }

        if (covered != n)
        {
            return false;
        }

        return (hasLeft && hasRight && !hasTop && !hasBottom) ||
               (hasTop && hasBottom && !hasLeft && !hasRight);
    }

    private static bool TryExtractPerimeterCounts(
        int n,
        IReadOnlyList<SegmentRun>? runs,
        out (int Left, int Top, int Right, int Bottom) counts)
    {
        counts = default;
        if (runs is null || runs.Count < 3 || n < 3)
        {
            return false;
        }

        var segEdges = AssignSegmentEdges(n, runs);
        int left = 0, top = 0, right = 0, bottom = 0;
        var covered = 0;
        foreach (var edge in segEdges)
        {
            if (edge is null)
            {
                continue;
            }

            covered++;
            switch (edge.Value)
            {
                case EdgePreset.Left: left++; break;
                case EdgePreset.Top: top++; break;
                case EdgePreset.Right: right++; break;
                case EdgePreset.Bottom: bottom++; break;
                default: return false;
            }
        }

        if (covered != n)
        {
            return false;
        }

        var distinctSides = (left > 0 ? 1 : 0) + (top > 0 ? 1 : 0) + (right > 0 ? 1 : 0) + (bottom > 0 ? 1 : 0);
        if (distinctSides < 3)
        {
            return false;
        }

        counts = (left, top, right, bottom);
        return true;
    }

    private static EdgePreset?[] AssignSegmentEdges(int n, IReadOnlyList<SegmentRun> runs)
    {
        var segEdges = new EdgePreset?[n];
        foreach (var run in runs)
        {
            if (run is null || run.Count <= 0)
            {
                continue;
            }

            for (var i = 0; i < run.Count; i++)
            {
                var idx = run.Start + i;
                if ((uint)idx < (uint)n)
                {
                    segEdges[idx] = run.Edge;
                }
            }
        }

        return segEdges;
    }

    private static bool IsHorizontalBars(DeviceOrientation orientation) =>
        orientation is DeviceOrientation.Horizontal or DeviceOrientation.Rotated90 or DeviceOrientation.Rotated270;

    private static bool IsVerticalStrip(DeviceOrientation orientation) =>
        orientation is DeviceOrientation.Vertical or DeviceOrientation.Rotated90 or DeviceOrientation.Rotated270;

    private static DevicePhysicalLayout BuildDualLightBars(int n, DeviceOrientation orientation)
    {
        var horizontal = IsHorizontalBars(orientation);
        var nodes = new List<SegmentNode>(n);

        if (n == 1)
        {
            var bounds = horizontal
                ? new RectN(0.12, 0.40, 0.76, 0.20)
                : new RectN(0.40, 0.12, 0.20, 0.76);
            nodes.Add(new SegmentNode(0, bounds, SegmentPrimitive.RoundedRect, "Light Bar", 0));
            return new DevicePhysicalLayout(DeviceShapeKind.DualLightBars, horizontal ? 1.6 : 0.75, nodes, ["Light Bar"]);
        }

        var firstCount = (n + 1) / 2;
        var secondCount = n - firstCount;

        if (!horizontal)
        {
            const double leftX = 0.22;
            const double rightX = 0.62;
            const double barW = 0.16;

            AddVerticalColumn(nodes, 0, firstCount, leftX, barW, 0.08, 0.84, "Left Bar", 0);
            AddVerticalColumn(nodes, firstCount, secondCount, rightX, barW, 0.08, 0.84, "Right Bar", 1);
            return new DevicePhysicalLayout(DeviceShapeKind.DualLightBars, 1.15, nodes, ["Left Bar", "Right Bar"]);
        }

        const double topY = 0.24;
        const double bottomY = 0.60;
        const double barH = 0.16;

        AddHorizontalRow(nodes, 0, firstCount, 0.06, 0.88, topY, barH, "Top Bar", 0, reverseOrder: false);
        AddHorizontalRow(nodes, firstCount, secondCount, 0.06, 0.88, bottomY, barH, "Bottom Bar", 1, reverseOrder: false);
        return new DevicePhysicalLayout(DeviceShapeKind.DualLightBars, 1.6, nodes, ["Top Bar", "Bottom Bar"]);
    }

    private static DevicePhysicalLayout BuildTvPerimeter(int n, IReadOnlyList<SegmentRun>? runs)
    {
        int left, top, right, bottom;
        if (TryExtractPerimeterCounts(n, runs, out var custom))
        {
            (left, top, right, bottom) = custom;
        }
        else if (n < 4)
        {
            left = n >= 2 ? 1 : 0;
            top = n is 1 or 3 ? 1 : 0;
            right = n >= 2 ? 1 : 0;
            bottom = 0;
        }
        else
        {
            left = Math.Max(1, (int)Math.Round(n * 3.0 / 15.0));
            right = left;
            top = Math.Max(1, (int)Math.Round((n - left - right) * 5.0 / 9.0));
            while (left + right + top > n)
            {
                if (top > 1)
                {
                    top--;
                }
                else if (left > right && left > 0)
                {
                    left--;
                }
                else if (right > 0)
                {
                    right--;
                }
                else
                {
                    break;
                }
            }

            bottom = Math.Max(0, n - left - right - top);
        }

        var nodes = new List<SegmentNode>(n);
        var headers = new List<string>(4);
        var index = 0;

        // Clockwise loop from Bottom-Left: Left (bottom->top), Top (left->right), Right (top->bottom), Bottom (right->left)
        if (left > 0)
        {
            var partIdx = headers.Count;
            headers.Add("Left");
            AddVerticalColumn(nodes, index, left, 0.03, 0.09, 0.17, 0.66, "Left", partIdx, bottomToTop: true);
            index += left;
        }

        if (top > 0)
        {
            var partIdx = headers.Count;
            headers.Add("Top");
            AddHorizontalRow(nodes, index, top, 0.14, 0.72, 0.04, 0.12, "Top", partIdx, reverseOrder: false);
            index += top;
        }

        if (right > 0)
        {
            var partIdx = headers.Count;
            headers.Add("Right");
            AddVerticalColumn(nodes, index, right, 0.88, 0.09, 0.17, 0.66, "Right", partIdx, bottomToTop: false);
            index += right;
        }

        if (bottom > 0)
        {
            var partIdx = headers.Count;
            headers.Add("Bottom");
            AddHorizontalRow(nodes, index, bottom, 0.14, 0.72, 0.84, 0.12, "Bottom", partIdx, reverseOrder: true);
        }

        return new DevicePhysicalLayout(DeviceShapeKind.TvPerimeter, 16.0 / 9.0, nodes, headers);
    }

    private static DevicePhysicalLayout BuildTableLamp(int n)
    {
        var cols = n <= 24 ? Math.Min(3, n) : 12;
        var rows = (n + cols - 1) / cols;
        var nodes = new List<SegmentNode>(n);

        const double topY = 0.08;
        const double shadeH = 0.70;
        var gapY = Math.Min(0.012, shadeH / (rows * 4.0));
        var rowStep = shadeH / rows;
        var cellH = Math.Max(0.002, rowStep - gapY);

        var idx = 0;
        for (var r = 0; r < rows && idx < n; r++)
        {
            var itemsInRow = Math.Min(cols, n - idx);
            var t = rows == 1 ? 0.5 : (double)r / (rows - 1);
            var maxRowW = cols == 1 ? 0.44 : 0.64 + (0.14 * t);
            var gapX = Math.Min(0.012, maxRowW / (cols * 4.0));
            var cellStep = maxRowW / cols;
            var cellW = Math.Max(0.002, cellStep - gapX);
            var usedW = (itemsInRow * cellStep) - gapX;
            var startX = 0.5 - (usedW * 0.5);
            var y = topY + (r * rowStep) + (gapY * 0.5);

            for (var c = 0; c < itemsInRow; c++)
            {
                var x = startX + (c * cellStep);
                nodes.Add(new SegmentNode(
                    idx++,
                    new RectN(x, y, cellW, cellH).Clamped(),
                    SegmentPrimitive.RoundedRect,
                    "Shade",
                    0));
            }
        }

        return new DevicePhysicalLayout(DeviceShapeKind.TableLamp, 0.75, nodes, ["Shade"]);
    }

    private static DevicePhysicalLayout BuildFloorLamp(int n)
    {
        var nodes = new List<SegmentNode>(n);
        AddVerticalColumn(nodes, 0, n, 0.35, 0.30, 0.06, 0.80, "Column", 0, bottomToTop: false);
        return new DevicePhysicalLayout(DeviceShapeKind.FloorLamp, 0.35, nodes, ["Column"]);
    }

    private static DevicePhysicalLayout BuildCurtainGrid(int n, DeviceOrientation orientation)
    {
        var horizontal = IsHorizontalBars(orientation);
        var nodes = new List<SegmentNode>(n);

        if (!horizontal)
        {
            AddHorizontalRow(nodes, 0, n, 0.04, 0.92, 0.08, 0.84, "Curtain", 0, reverseOrder: false);
            return new DevicePhysicalLayout(DeviceShapeKind.CurtainGrid, 1.5, nodes, ["Curtain"]);
        }

        AddVerticalColumn(nodes, 0, n, 0.08, 0.84, 0.04, 0.92, "Curtain", 0, bottomToTop: false);
        return new DevicePhysicalLayout(DeviceShapeKind.CurtainGrid, 0.75, nodes, ["Curtain"]);
    }

    private static DevicePhysicalLayout BuildPanelCluster(int n, DeviceOrientation orientation)
    {
        var cols = (int)Math.Ceiling(Math.Sqrt(n));
        var rows = (n + cols - 1) / cols;
        if (IsHorizontalBars(orientation) && cols != rows)
        {
            (cols, rows) = (rows, cols);
        }

        var nodes = new List<SegmentNode>(n);
        const double areaY = 0.08;
        const double areaW = 0.84;
        const double areaH = 0.84;

        var gapX = Math.Min(0.018, areaW / (cols * 5.0));
        var gapY = Math.Min(0.018, areaH / (rows * 5.0));
        var stepX = areaW / cols;
        var stepY = areaH / rows;
        var tileW = Math.Max(0.002, stepX - gapX);
        var tileH = Math.Max(0.002, stepY - gapY);

        var idx = 0;
        for (var r = 0; r < rows && idx < n; r++)
        {
            var itemsInRow = Math.Min(cols, n - idx);
            var usedW = (itemsInRow * stepX) - gapX;
            var startX = 0.5 - (usedW * 0.5);
            var y = areaY + (r * stepY) + (gapY * 0.5);

            for (var c = 0; c < itemsInRow; c++)
            {
                var x = startX + (c * stepX);
                nodes.Add(new SegmentNode(
                    idx++,
                    new RectN(x, y, tileW, tileH).Clamped(),
                    SegmentPrimitive.PanelTile,
                    "Panels",
                    0));
            }
        }

        var aspect = Math.Clamp((double)cols / Math.Max(1, rows), 0.5, 2.0);
        return new DevicePhysicalLayout(DeviceShapeKind.PanelCluster, aspect, nodes, ["Panels"]);
    }

    private static DevicePhysicalLayout BuildBulb(int n)
    {
        var nodes = new List<SegmentNode>(n);
        if (n == 1)
        {
            nodes.Add(new SegmentNode(0, new RectN(0.20, 0.14, 0.60, 0.60), SegmentPrimitive.BulbDome, "Bulb", 0));
        }
        else
        {
            AddVerticalColumn(nodes, 0, n, 0.25, 0.50, 0.12, 0.64, "Bulb", 0, bottomToTop: false, primitive: SegmentPrimitive.BulbDome);
        }

        return new DevicePhysicalLayout(DeviceShapeKind.Bulb, 0.85, nodes, ["Bulb"]);
    }

    private static DevicePhysicalLayout BuildSingleZoneBar(int n, DeviceOrientation orientation)
    {
        var vertical = IsVerticalStrip(orientation);
        var nodes = new List<SegmentNode>(n);
        if (!vertical)
        {
            AddHorizontalRow(nodes, 0, n, 0.08, 0.84, 0.30, 0.40, "Light", 0, reverseOrder: false);
            return new DevicePhysicalLayout(DeviceShapeKind.SingleZoneBar, 2.4, nodes, ["Light"]);
        }

        AddVerticalColumn(nodes, 0, n, 0.30, 0.40, 0.08, 0.84, "Light", 0, bottomToTop: false);
        return new DevicePhysicalLayout(DeviceShapeKind.SingleZoneBar, 0.45, nodes, ["Light"]);
    }

    private static DevicePhysicalLayout BuildLedStrip(int n, DeviceOrientation orientation)
    {
        var vertical = IsVerticalStrip(orientation);
        var nodes = new List<SegmentNode>(n);

        if (n <= 10)
        {
            if (!vertical)
            {
                AddHorizontalRow(nodes, 0, n, 0.05, 0.90, 0.35, 0.30, "Strip", 0, reverseOrder: false);
                return new DevicePhysicalLayout(DeviceShapeKind.LedStrip, 2.4, nodes, ["Strip"]);
            }

            AddVerticalColumn(nodes, 0, n, 0.35, 0.30, 0.05, 0.90, "Strip", 0, bottomToTop: false);
            return new DevicePhysicalLayout(DeviceShapeKind.LedStrip, 0.42, nodes, ["Strip"]);
        }

        // 2-row/2-column U-fold serpentine ribbon for N > 10
        var firstCount = (n + 1) / 2;
        var secondCount = n - firstCount;

        if (!vertical)
        {
            const double spanX = 0.88;
            var gap = Math.Min(0.012, spanX / (firstCount * 4.0));
            var step = spanX / firstCount;
            var secondWidth = (secondCount * step) - gap;
            var secondStartX = 0.5 - (secondWidth * 0.5);

            AddHorizontalRow(nodes, 0, firstCount, 0.06, spanX, 0.24, 0.18, "Strip", 0, reverseOrder: false, stepOverride: step, gapOverride: gap);
            AddHorizontalRow(nodes, firstCount, secondCount, secondStartX, secondWidth + gap, 0.58, 0.18, "Strip", 0, reverseOrder: true, stepOverride: step, gapOverride: gap);
            return new DevicePhysicalLayout(DeviceShapeKind.LedStrip, 1.9, nodes, ["Strip"]);
        }

        const double spanY = 0.88;
        var vGap = Math.Min(0.012, spanY / (firstCount * 4.0));
        var vStep = spanY / firstCount;
        var secondHeight = (secondCount * vStep) - vGap;
        var secondStartY = 0.5 - (secondHeight * 0.5);

        AddVerticalColumn(nodes, 0, firstCount, 0.24, 0.18, 0.06, spanY, "Strip", 0, bottomToTop: false, stepOverride: vStep, gapOverride: vGap);
        AddVerticalColumn(nodes, firstCount, secondCount, 0.58, 0.18, secondStartY, secondHeight + vGap, "Strip", 0, bottomToTop: true, stepOverride: vStep, gapOverride: vGap);
        return new DevicePhysicalLayout(DeviceShapeKind.LedStrip, 0.55, nodes, ["Strip"]);
    }

    private static void AddVerticalColumn(
        List<SegmentNode> nodes,
        int startVisualIndex,
        int count,
        double x,
        double w,
        double startY,
        double spanH,
        string partLabel,
        int partIndex,
        bool bottomToTop = false,
        SegmentPrimitive primitive = SegmentPrimitive.RoundedRect,
        double? stepOverride = null,
        double? gapOverride = null)
    {
        if (count <= 0)
        {
            return;
        }

        var gap = gapOverride ?? Math.Min(0.012, spanH / (count * 4.0));
        var step = stepOverride ?? (spanH / count);
        var cellH = Math.Max(0.002, step - gap);

        for (var i = 0; i < count; i++)
        {
            var slot = bottomToTop ? count - 1 - i : i;
            var y = startY + (slot * step) + (gap * 0.5);
            nodes.Add(new SegmentNode(
                startVisualIndex + i,
                new RectN(x, y, w, cellH).Clamped(),
                primitive,
                partLabel,
                partIndex));
        }
    }

    private static void AddHorizontalRow(
        List<SegmentNode> nodes,
        int startVisualIndex,
        int count,
        double startX,
        double spanW,
        double y,
        double h,
        string partLabel,
        int partIndex,
        bool reverseOrder,
        SegmentPrimitive primitive = SegmentPrimitive.RoundedRect,
        double? stepOverride = null,
        double? gapOverride = null)
    {
        if (count <= 0)
        {
            return;
        }

        var gap = gapOverride ?? Math.Min(0.012, spanW / (count * 4.0));
        var step = stepOverride ?? (spanW / count);
        var cellW = Math.Max(0.002, step - gap);

        for (var i = 0; i < count; i++)
        {
            var slot = reverseOrder ? count - 1 - i : i;
            var x = startX + (slot * step) + (gap * 0.5);
            nodes.Add(new SegmentNode(
                startVisualIndex + i,
                new RectN(x, y, cellW, h).Clamped(),
                primitive,
                partLabel,
                partIndex));
        }
    }
}

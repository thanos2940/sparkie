using System.Text.Json.Serialization;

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
    /// <summary>
    /// Smallest node edge, so a node never collapses to nothing; small enough that the most segments a light can have
    /// (255) fit side by side across the canvas, and that a tile still fits a cell of the finest grid.
    /// </summary>
    public const double MinNodeSize = 0.002;

    /// <summary>Width over height of the arranging canvas.</summary>
    public double AspectRatio { get; set; } = 1.6;

    public List<CustomSegmentNode> Nodes { get; set; } = [];

    /// <summary>Rows of the arranging grid, or 0 to size it from the number of segments (see <see cref="Grid"/>).</summary>
    public int GridRows { get; set; }

    /// <summary>Coarsest grid the arrange tools offer.</summary>
    public const int MinGridRows = 4;

    /// <summary>
    /// Finest grid the arrange tools offer: fine enough that the most segments a light can have (255) each get a cell
    /// of their own in one line across the canvas.
    /// </summary>
    public const int MaxGridRows = 200;

    public CustomSegmentLayout Clone() => new()
    {
        AspectRatio = AspectRatio,
        GridRows = GridRows,
        Nodes = Nodes.Select(n => n.Clone()).ToList(),
    };

    /// <summary>
    /// The arranging grid: <see cref="GridRows"/> rows (or as many as suit the number of segments) and as many columns
    /// as make its cells square on this canvas.
    /// </summary>
    [JsonIgnore]
    public ArrangeGrid Grid
    {
        get
        {
            var rows = GridRows > 0 ? Math.Clamp(GridRows, MinGridRows, MaxGridRows) : AutoGridRows(Nodes?.Count ?? 0);
            return new ArrangeGrid(Math.Max(1, (int)Math.Round(rows * SafeAspect(AspectRatio))), rows);
        }
    }

    /// <summary>A grid with room for every segment that still keeps its cells big enough to hit.</summary>
    public static int AutoGridRows(int segmentCount) =>
        Math.Clamp((int)Math.Round(Math.Sqrt(Math.Max(1, segmentCount)) * 3), 12, 40);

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

    /// <summary>
    /// Moves the given nodes together like <see cref="Move"/>, but lands <paramref name="anchor"/> (the grabbed tile;
    /// the whole group when it isn't one of them) on the <see cref="Grid"/>.
    /// </summary>
    public void MoveSnapped(IEnumerable<int> indices, double dx, double dy, int anchor = -1)
    {
        var selected = ValidIndices(indices);
        if (selected.Count == 0 || !double.IsFinite(dx) || !double.IsFinite(dy))
        {
            return;
        }

        var union = Union(selected);
        var reference = selected.Contains(anchor) ? Nodes[anchor].Bounds : union;
        var (sx, sy) = Grid.SnapMove(reference, union, dx, dy);
        Move(selected, sx, sy);
    }

    /// <summary>
    /// Drops one node moved by (<paramref name="dx"/>, <paramref name="dy"/>). Dropped onto another node's tile, the
    /// two swap places (so a segment can be put where another one is); anywhere else it just moves, landing on the
    /// grid when <paramref name="snap"/>. Only the first <paramref name="visible"/> nodes (the light's segments) can
    /// be swapped with. Returns the node it swapped with, or -1.
    /// </summary>
    public int Drop(int node, double dx, double dy, bool snap, int visible = int.MaxValue)
    {
        if ((uint)node >= (uint)Nodes.Count || Nodes[node] is null || !double.IsFinite(dx) || !double.IsFinite(dy))
        {
            return -1;
        }

        var bounds = Nodes[node].Bounds;
        var moved = new RectN(bounds.X + dx, bounds.Y + dy, bounds.W, bounds.H);
        var landed = snap ? Grid.Snap(moved) : moved;
        var (cx, cy) = Center(landed);
        var other = TileAt(Nodes.Take(Math.Max(0, visible)).Select(n => n?.Bounds ?? default).ToList(), cx, cy, except: node);
        if (other >= 0)
        {
            Nodes[node].Bounds = Nodes[other].Bounds;
            Nodes[other].Bounds = bounds;
            return other;
        }

        if (snap)
        {
            MoveSnapped([node], dx, dy, node);
        }
        else
        {
            Move([node], dx, dy);
        }

        return -1;
    }

    /// <summary>The tile holding the canvas point (the one drawn on top, i.e. the highest number), or -1.</summary>
    public static int TileAt(IReadOnlyList<RectN> tiles, double x, double y, int except = -1)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        for (var i = tiles.Count - 1; i >= 0; i--)
        {
            var b = tiles[i];
            if (i != except && b.W > 0 && b.H > 0 && x >= b.X && x <= b.Right && y >= b.Y && y <= b.Bottom)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Places the given nodes one per grid cell in a straight line, in segment-number order running
    /// <paramref name="direction"/>. The line starts in the cell at the top-left of the space they take now (moved back
    /// if it would run off the canvas); with more segments than the canvas has cells across, they are squeezed to fit.
    /// </summary>
    public void ArrangeInLine(IEnumerable<int> indices, ArrangeDirection direction)
    {
        var selected = ValidIndices(indices);
        selected.Sort();
        var n = selected.Count;
        if (n == 0)
        {
            return;
        }

        var grid = Grid;
        var union = Union(selected);
        var (c0, r0) = grid.CellAt(union.X + 1e-9, union.Y + 1e-9);
        var horizontal = direction is ArrangeDirection.LeftToRight or ArrangeDirection.RightToLeft;
        var reversed = direction is ArrangeDirection.RightToLeft or ArrangeDirection.BottomToTop;
        var length = horizontal ? grid.Columns : grid.Rows;
        var start = Math.Max(0, Math.Min(horizontal ? c0 : r0, length - n));
        var step = 1.0 / n;
        for (var k = 0; k < n; k++)
        {
            var slot = reversed ? n - 1 - k : k;
            RectN tile;
            if (n <= length)
            {
                tile = horizontal ? grid.Tile(start + slot, r0) : grid.Tile(c0, start + slot);
            }
            else
            {
                var cell = grid.Tile(c0, r0);
                var along = step * ArrangeGrid.TileFill;
                var at = (slot * step) + ((step - along) * 0.5);
                tile = horizontal ? new RectN(at, cell.Y, along, cell.H) : new RectN(cell.X, at, cell.W, along);
            }

            Nodes[selected[k]].Bounds = Sanitize(tile);
        }
    }

    /// <summary>
    /// Gives each of the given nodes a one-cell tile in the free cell nearest to where it is now, tidying a
    /// hand-placed (or preset-shaped) arrangement onto the grid. Cells the other nodes among the first
    /// <paramref name="visible"/> (the light's segments) sit on count as taken.
    /// </summary>
    public void FitToGrid(IEnumerable<int> indices, int visible = int.MaxValue)
    {
        var selected = ValidIndices(indices);
        if (selected.Count == 0)
        {
            return;
        }

        var grid = Grid;
        var chosen = selected.ToHashSet();
        var taken = new HashSet<(int, int)>();
        for (var i = 0; i < Math.Min(Nodes.Count, Math.Max(0, visible)); i++)
        {
            if (Nodes[i] is { } other && !chosen.Contains(i))
            {
                MarkCells(grid, other.Bounds, taken);
            }
        }

        // The tile nearest a cell's middle gets that cell first; ties go by segment number.
        var order = selected
            .Select(i => (Index: i, Want: CellPoint(grid, Nodes[i].Bounds)))
            .OrderBy(t => Math.Pow(t.Want.X - (Math.Floor(t.Want.X) + 0.5), 2) + Math.Pow(t.Want.Y - (Math.Floor(t.Want.Y) + 0.5), 2))
            .ThenBy(t => t.Index)
            .ToList();
        foreach (var (index, want) in order)
        {
            var cell = NearestFreeCell(grid, want, taken) ?? grid.CellOf(Nodes[index].Bounds);
            taken.Add(cell);
            Nodes[index].Bounds = Sanitize(grid.Tile(cell.Column, cell.Row));
        }
    }

    /// <summary>Puts one node in the grid cell (<paramref name="column"/>, <paramref name="row"/>) as a one-cell tile.</summary>
    public void PlaceInCell(int node, int column, int row)
    {
        if ((uint)node >= (uint)Nodes.Count || Nodes[node] is null)
        {
            return;
        }

        var grid = Grid;
        Nodes[node].Bounds = Sanitize(grid.Tile(Math.Clamp(column, 0, grid.Columns - 1), Math.Clamp(row, 0, grid.Rows - 1)));
    }

    /// <summary>
    /// Spreads the given nodes evenly along the line through <paramref name="points"/> (canvas units: where the first
    /// segment is, the corners where the light turns, where the last one is) in segment-number order, one grid cell
    /// thick: the quickest way to lay out a long strip, however many segments it has.
    /// </summary>
    public void LayAlongPath(IEnumerable<int> indices, IReadOnlyList<(double X, double Y)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var selected = ValidIndices(indices);
        selected.Sort();
        var tiles = SpreadAlongPath(points, selected.Count, Grid.CellHeight * ArrangeGrid.TileFill, AspectRatio);
        if (tiles.Length != selected.Count)
        {
            return;
        }

        for (var k = 0; k < tiles.Length; k++)
        {
            Nodes[selected[k]].Bounds = Sanitize(tiles[k]);
        }
    }

    /// <summary>
    /// Tiles for <paramref name="count"/> segments spread evenly along the line through <paramref name="points"/>
    /// (canvas units): the first tile centred on the first point, the last on the last point, the rest evenly spaced
    /// between them along the line, round its corners. Each tile is <paramref name="thickness"/> (in canvas heights)
    /// across the line and most of the spacing along it. Empty when there are no points or no segments.
    /// </summary>
    public static RectN[] SpreadAlongPath(IReadOnlyList<(double X, double Y)> points, int count, double thickness, double aspectRatio)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (count <= 0)
        {
            return [];
        }

        // Measure with x stretched by the aspect ratio, so spacing and tile shapes are true on the canvas.
        var aspect = SafeAspect(aspectRatio);
        var path = new List<(double X, double Y)>(points.Count);
        foreach (var (x, y) in points)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                continue;
            }

            var point = (X: Math.Clamp(x, 0, 1) * aspect, Y: Math.Clamp(y, 0, 1));
            if (path.Count == 0 || Math.Abs(point.X - path[^1].X) + Math.Abs(point.Y - path[^1].Y) > 1e-9)
            {
                path.Add(point);
            }
        }

        if (path.Count == 0)
        {
            return [];
        }

        var lengths = new double[path.Count - 1];
        var total = 0.0;
        for (var i = 0; i < lengths.Length; i++)
        {
            lengths[i] = Math.Sqrt(Math.Pow(path[i + 1].X - path[i].X, 2) + Math.Pow(path[i + 1].Y - path[i].Y, 2));
            total += lengths[i];
        }

        var across = double.IsFinite(thickness) && thickness > 0 ? Math.Min(thickness, 1.0) : 0.05;
        var spacing = count > 1 ? total / (count - 1) : 0.0;
        var along = spacing > 0 ? spacing * ArrangeGrid.TileFill : across;
        var tiles = new RectN[count];
        var leg = 0;
        var walked = 0.0;
        for (var k = 0; k < count; k++)
        {
            var distance = k * spacing;
            while (leg < lengths.Length - 1 && walked + lengths[leg] < distance - 1e-12)
            {
                walked += lengths[leg];
                leg++;
            }

            (double X, double Y) centre = path[0];
            (double X, double Y) direction = (1.0, 0.0);
            if (lengths.Length > 0 && lengths[leg] > 0)
            {
                var (a, b) = (path[leg], path[leg + 1]);
                var f = Math.Clamp((distance - walked) / lengths[leg], 0, 1);
                centre = (a.X + ((b.X - a.X) * f), a.Y + ((b.Y - a.Y) * f));
                direction = ((b.X - a.X) / lengths[leg], (b.Y - a.Y) / lengths[leg]);
            }

            // The box round a tile lying along the line: long along it, the thickness across it.
            var w = (Math.Abs(direction.X) * along) + (Math.Abs(direction.Y) * across);
            var h = (Math.Abs(direction.Y) * along) + (Math.Abs(direction.X) * across);
            tiles[k] = new RectN((centre.X - (w * 0.5)) / aspect, centre.Y - (h * 0.5), w / aspect, h);
        }

        return tiles;
    }

    /// <summary>
    /// Rows of a grid fine enough to give each of the given tiles a cell of its own where it sits: more than now when
    /// consecutive segments sit closer than a cell apart (a long strip drawn small), so tidying them onto the grid
    /// keeps their lines instead of pushing them out of line. At most <see cref="MaxGridRows"/>; the current rows when
    /// they already fit, or when they are piled on one spot (no grid would pull those apart).
    /// </summary>
    public int RowsToFit(IEnumerable<int> indices)
    {
        var selected = ValidIndices(indices);
        selected.Sort();
        var grid = Grid;
        var pitches = new List<double>(selected.Count);
        for (var k = 1; k < selected.Count; k++)
        {
            if (selected[k] != selected[k - 1] + 1)
            {
                continue;
            }

            // Centres at least a cell apart along x or y can never share a cell.
            var (ax, ay) = Center(Nodes[selected[k - 1]].Bounds);
            var (bx, by) = Center(Nodes[selected[k]].Bounds);
            pitches.Add(Math.Max(Math.Abs(bx - ax) / grid.CellWidth, Math.Abs(by - ay) / grid.CellHeight));
        }

        if (pitches.Count < 2)
        {
            return grid.Rows;
        }

        pitches.Sort();
        var median = pitches[pitches.Count / 2];
        return median >= 0.98 || median < 1e-6
            ? grid.Rows
            : Math.Clamp((int)Math.Ceiling(grid.Rows * 1.1 / median), grid.Rows, MaxGridRows);
    }

    /// <summary>
    /// Splits the given nodes, in segment-number order, into parts of <paramref name="size"/> named by their numbers
    /// ("1–10", "11–20", …), so a long light can be picked and moved a block at a time. Returns the parts' names.
    /// </summary>
    public IReadOnlyList<string> SplitIntoParts(IEnumerable<int> indices, int size)
    {
        var selected = ValidIndices(indices);
        selected.Sort();
        if (selected.Count == 0 || size < 1)
        {
            return [];
        }

        var names = new List<string>((selected.Count + size - 1) / size);
        for (var start = 0; start < selected.Count; start += size)
        {
            var chunk = selected.GetRange(start, Math.Min(size, selected.Count - start));
            var name = SegmentGroups.Ranges(chunk);
            SetPart(chunk, name);
            names.Add(name);
        }

        return names;
    }

    /// <summary>
    /// Mirrors where the given nodes sit within the space they take, left to right (<paramref name="horizontal"/>) or
    /// top to bottom: a run of segments then counts the other way.
    /// </summary>
    public void Mirror(IEnumerable<int> indices, bool horizontal)
    {
        var selected = ValidIndices(indices);
        if (selected.Count < 2)
        {
            return;
        }

        var union = Union(selected);
        foreach (var i in selected)
        {
            var b = Nodes[i].Bounds;
            Nodes[i].Bounds = Sanitize(horizontal
                ? new RectN(union.X + (union.Right - b.Right), b.Y, b.W, b.H)
                : new RectN(b.X, union.Y + (union.Bottom - b.Bottom), b.W, b.H));
        }
    }

    /// <summary>
    /// Turns the given nodes a quarter turn clockwise about the middle of the space they take, as they look on the
    /// canvas: a row counting left to right becomes a column counting top to bottom. The turned group is kept on the canvas.
    /// </summary>
    public void Rotate90(IEnumerable<int> indices)
    {
        var selected = ValidIndices(indices);
        if (selected.Count == 0)
        {
            return;
        }

        // Turn in canvas units (x stretched by the aspect ratio) so squares stay square.
        var aspect = SafeAspect(AspectRatio);
        var (ux, uy) = Center(Union(selected));
        var turned = new List<(int Index, RectN Bounds)>(selected.Count);
        foreach (var i in selected)
        {
            var b = Nodes[i].Bounds;
            var (cx, cy) = Center(b);
            var du = (cx - ux) * aspect;
            var dv = cy - uy;
            var w = Math.Clamp(b.H / aspect, MinNodeSize, 1.0);
            var h = Math.Clamp(b.W * aspect, MinNodeSize, 1.0);
            var nx = ux - (dv / aspect);
            var ny = uy + du;
            turned.Add((i, new RectN(nx - (w * 0.5), ny - (h * 0.5), w, h)));
        }

        var x0 = turned.Min(t => t.Bounds.X);
        var y0 = turned.Min(t => t.Bounds.Y);
        var x1 = turned.Max(t => t.Bounds.Right);
        var y1 = turned.Max(t => t.Bounds.Bottom);
        var shiftX = x0 < 0 ? -x0 : x1 > 1.0 ? Math.Max(-x0, 1.0 - x1) : 0.0;
        var shiftY = y0 < 0 ? -y0 : y1 > 1.0 ? Math.Max(-y0, 1.0 - y1) : 0.0;
        foreach (var (index, bounds) in turned)
        {
            Nodes[index].Bounds = Sanitize(new RectN(bounds.X + shiftX, bounds.Y + shiftY, bounds.W, bounds.H));
        }
    }

    /// <summary>
    /// Gives the segments after the given ones the same shape, beside them (to the right, else below, left or above,
    /// whichever has room): for a second light bar wired like the first. The given segments' pattern repeats one
    /// selection-span further on: from 1–5 and 11–15, segments 16–20 and 26–30 take their places. Returns the segments moved.
    /// </summary>
    public IReadOnlyList<int> RepeatShape(IEnumerable<int> indices)
    {
        var source = ValidIndices(indices);
        source.Sort();
        if (source.Count == 0)
        {
            return [];
        }

        var offset = source[^1] - source[0] + 1;
        var pairs = source.Where(i => i + offset < Nodes.Count && Nodes[i + offset] is not null).Select(i => (From: i, To: i + offset)).ToList();
        if (pairs.Count == 0)
        {
            return [];
        }

        var grid = Grid;
        var union = Union(pairs.Select(p => p.From).ToList());
        var dx = Math.Ceiling((union.W / grid.CellWidth) + 0.5) * grid.CellWidth;
        var dy = Math.Ceiling((union.H / grid.CellHeight) + 0.5) * grid.CellHeight;
        (double X, double Y)[] tries = [(dx, 0), (0, dy), (-dx, 0), (0, -dy)];
        (double X, double Y) fallback = (Math.Max(0, Math.Min(dx, 1.0 - union.Right)), 0.0);
        var (ox, oy) = tries.FirstOrDefault(
            t => union.X + t.X >= -1e-9 && union.Right + t.X <= 1.0 + 1e-9 && union.Y + t.Y >= -1e-9 && union.Bottom + t.Y <= 1.0 + 1e-9,
            fallback);
        foreach (var (from, to) in pairs)
        {
            var b = Nodes[from].Bounds;
            Nodes[to].Bounds = Sanitize(new RectN(b.X + ox, b.Y + oy, b.W, b.H));
        }

        return pairs.Select(p => p.To).ToList();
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
        GridRows = GridRows <= 0 ? 0 : Math.Clamp(GridRows, MinGridRows, MaxGridRows);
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

    /// <summary>The centre of <paramref name="bounds"/> in cell units (cell (c, r) spans c..c+1, r..r+1).</summary>
    private static (double X, double Y) CellPoint(ArrangeGrid grid, RectN bounds)
    {
        var (cx, cy) = Center(bounds);
        return (cx / grid.CellWidth, cy / grid.CellHeight);
    }

    /// <summary>Marks the cells a tile covers: its own cell and every cell whose middle it covers.</summary>
    private static void MarkCells(ArrangeGrid grid, RectN bounds, HashSet<(int, int)> taken)
    {
        taken.Add(grid.CellOf(bounds));
        var (c0, r0) = grid.CellAt(bounds.X, bounds.Y);
        var (c1, r1) = grid.CellAt(bounds.Right, bounds.Bottom);
        for (var r = r0; r <= r1; r++)
        {
            for (var c = c0; c <= c1; c++)
            {
                var mx = (c + 0.5) * grid.CellWidth;
                var my = (r + 0.5) * grid.CellHeight;
                if (mx >= bounds.X && mx <= bounds.Right && my >= bounds.Y && my <= bounds.Bottom)
                {
                    taken.Add((c, r));
                }
            }
        }
    }

    /// <summary>The free cell whose middle is nearest <paramref name="want"/> (in cell units), or null when every cell is taken.</summary>
    private static (int Column, int Row)? NearestFreeCell(ArrangeGrid grid, (double X, double Y) want, HashSet<(int, int)> taken)
    {
        var (wc, wr) = (Math.Clamp((int)Math.Floor(want.X), 0, grid.Columns - 1), Math.Clamp((int)Math.Floor(want.Y), 0, grid.Rows - 1));
        (int Column, int Row)? best = null;
        var bestDistance = double.MaxValue;
        var maxRing = Math.Max(grid.Columns, grid.Rows);
        for (var ring = 0; ring <= maxRing; ring++)
        {
            // A cell in this ring is at least (ring - 1) cells away: stop once nothing here can beat the best.
            if (best is not null && ring - 1 > Math.Sqrt(bestDistance))
            {
                break;
            }

            for (var r = wr - ring; r <= wr + ring; r++)
            {
                // Whole rows at the ring's top and bottom, only its two ends in between.
                var edge = Math.Abs(r - wr) == ring;
                for (var c = wc - ring; c <= wc + ring; c += edge || ring == 0 ? 1 : 2 * ring)
                {
                    if (!grid.Contains(c, r) || taken.Contains((c, r)))
                    {
                        continue;
                    }

                    var distance = Math.Pow(c + 0.5 - want.X, 2) + Math.Pow(r + 0.5 - want.Y, 2);
                    if (distance < bestDistance - 1e-12)
                    {
                        bestDistance = distance;
                        best = (c, r);
                    }
                }
            }
        }

        return best;
    }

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

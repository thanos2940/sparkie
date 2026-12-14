namespace Sparkie.Core.Layout;

/// <summary>Which way segment numbers run along a line of tiles placed by <see cref="CustomSegmentLayout.ArrangeInLine"/>.</summary>
public enum ArrangeDirection
{
    LeftToRight,
    RightToLeft,
    TopToBottom,
    BottomToTop,
}

/// <summary>
/// The square-celled grid of an arranging canvas (see <see cref="CustomSegmentLayout.Grid"/>). Tiles placed by the
/// arrange tools fill one cell, with a small gap around them; dragged tiles snap so they cover whole cells.
/// </summary>
public readonly record struct ArrangeGrid(int Columns, int Rows)
{
    /// <summary>Share of a cell a placed tile fills, leaving a gap between neighbours.</summary>
    public const double TileFill = 0.8;

    public double CellWidth => 1.0 / Math.Max(1, Columns);

    public double CellHeight => 1.0 / Math.Max(1, Rows);

    /// <summary>The cell holding the canvas point (<paramref name="x"/>, <paramref name="y"/>), clamped to the grid.</summary>
    public (int Column, int Row) CellAt(double x, double y) => (
        Math.Clamp((int)Math.Floor(OnCanvas(x) * Math.Max(1, Columns)), 0, Math.Max(1, Columns) - 1),
        Math.Clamp((int)Math.Floor(OnCanvas(y) * Math.Max(1, Rows)), 0, Math.Max(1, Rows) - 1));

    /// <summary>The cell holding the centre of <paramref name="bounds"/>.</summary>
    public (int Column, int Row) CellOf(RectN bounds) => CellAt(bounds.X + (bounds.W * 0.5), bounds.Y + (bounds.H * 0.5));

    /// <summary>The whole cell at (<paramref name="column"/>, <paramref name="row"/>).</summary>
    public RectN Cell(int column, int row) => new(column * CellWidth, row * CellHeight, CellWidth, CellHeight);

    /// <summary>The middle of the cell at (<paramref name="column"/>, <paramref name="row"/>).</summary>
    public (double X, double Y) CellCentre(int column, int row) => ((column + 0.5) * CellWidth, (row + 0.5) * CellHeight);

    /// <summary>The middle of the cell holding the canvas point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public (double X, double Y) SnapPoint(double x, double y)
    {
        var (column, row) = CellAt(x, y);
        return CellCentre(column, row);
    }

    /// <summary>A tile filling the cell at (<paramref name="column"/>, <paramref name="row"/>), with the gap around it.</summary>
    public RectN Tile(int column, int row)
    {
        var w = CellWidth * TileFill;
        var h = CellHeight * TileFill;
        return new RectN((column * CellWidth) + ((CellWidth - w) * 0.5), (row * CellHeight) + ((CellHeight - h) * 0.5), w, h);
    }

    /// <summary>The cell is on the grid.</summary>
    public bool Contains(int column, int row) => column >= 0 && row >= 0 && column < Columns && row < Rows;

    /// <summary>
    /// Where the grid puts a tile: it keeps its size and moves the least it can to cover whole cells, centred on a
    /// cell along an axis where it covers an odd number of cells and on a grid line where it covers an even number.
    /// </summary>
    public RectN Snap(RectN bounds)
    {
        var cx = SnapCentre(bounds.X + (bounds.W * 0.5), bounds.W, CellWidth);
        var cy = SnapCentre(bounds.Y + (bounds.H * 0.5), bounds.H, CellHeight);
        return new RectN(cx - (bounds.W * 0.5), cy - (bounds.H * 0.5), bounds.W, bounds.H);
    }

    /// <summary>
    /// How far to move tiles taking up <paramref name="union"/> when they are dragged by (<paramref name="dx"/>,
    /// <paramref name="dy"/>): far enough that <paramref name="anchor"/> (the grabbed tile) lands on the grid, but no
    /// further than the canvas edge.
    /// </summary>
    public (double Dx, double Dy) SnapMove(RectN anchor, RectN union, double dx, double dy)
    {
        var target = Snap(new RectN(anchor.X + Finite(dx), anchor.Y + Finite(dy), anchor.W, anchor.H));
        return ClampMove(union, target.X - anchor.X, target.Y - anchor.Y);
    }

    /// <summary>The move (<paramref name="dx"/>, <paramref name="dy"/>) shortened so <paramref name="union"/> stays on the canvas.</summary>
    public static (double Dx, double Dy) ClampMove(RectN union, double dx, double dy) => (
        Math.Clamp(Finite(dx), Math.Min(0, -union.X), Math.Max(0, 1.0 - union.Right)),
        Math.Clamp(Finite(dy), Math.Min(0, -union.Y), Math.Max(0, 1.0 - union.Bottom)));

    /// <summary>
    /// Where the next segment probably is when placing them one by one: one more step in the direction from
    /// <paramref name="previous"/> to <paramref name="last"/> (segments usually run in lines), or null when the
    /// last two weren't near each other or the step would leave the grid.
    /// </summary>
    public (int Column, int Row)? PredictNext((int Column, int Row) previous, (int Column, int Row) last)
    {
        var dc = last.Column - previous.Column;
        var dr = last.Row - previous.Row;
        if ((dc == 0 && dr == 0) || Math.Abs(dc) > 2 || Math.Abs(dr) > 2)
        {
            return null;
        }

        var next = (last.Column + dc, last.Row + dr);
        return Contains(next.Item1, next.Item2) ? next : null;
    }

    private static double SnapCentre(double centre, double size, double cell)
    {
        var span = Math.Max(1, (int)Math.Round(size / cell));
        var offset = span % 2 == 1 ? cell * 0.5 : 0.0;
        return offset + (Math.Round((centre - offset) / cell, MidpointRounding.AwayFromZero) * cell);
    }

    private static double Finite(double value) => double.IsFinite(value) ? value : 0.0;

    /// <summary>A canvas coordinate made safe to scale: NaN is the near edge, anything past an edge is just past it.</summary>
    private static double OnCanvas(double value) => double.IsNaN(value) ? 0.0 : Math.Clamp(value, -1.0, 2.0);
}

using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

/// <summary>
/// What keeps a light with many segments readable: numbers on tiles too small to hold their own, the number of the
/// tile under the pointer, a faint line through each part in number order, and the line being drawn to lay segments
/// along with the tiles it would give them.
/// </summary>
public sealed partial class DeviceShapeView
{
    /// <summary>The line being drawn to spread segments along (shown with the tiles they would get), or null.</summary>
    public static readonly StyledProperty<PathDraft?> PathDraftProperty =
        AvaloniaProperty.Register<DeviceShapeView, PathDraft?>(nameof(PathDraft));

    /// <summary>Small tiles get a number every so many segments: the smallest of these steps that keeps the tags apart.</summary>
    private static readonly int[] TagStrides = [1, 2, 5, 10, 20, 25, 50, 100];

    private const double TagFontSize = 10.0;

    private static readonly IBrush TagBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x15), 0.9);
    private static readonly IPen TagPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x4A, 0x51, 0x60)), 1.0);
    private static readonly IPen TagAccentPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 1.5);
    private static readonly IPen PartLinePen = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Colors.White, 0.22), 1.2);
    private static readonly IPen PathPen = new ImmutablePen(new ImmutableSolidColorBrush(PreviewDrawing.AccentColor), 2.0);
    private static readonly IPen PathPendingPen = new ImmutablePen(
        new ImmutableSolidColorBrush(PreviewDrawing.AccentColor, 0.8), 1.5, new ImmutableDashStyle([4, 3], 0));
    private static readonly IBrush PathPointBrush = new ImmutableSolidColorBrush(PreviewDrawing.AccentColor);
    private static readonly IPen PathTilePen = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Colors.White, 0.7), 1.0);
    private static readonly IBrush PathTileBrush = new ImmutableSolidColorBrush(Avalonia.Media.Colors.White, 0.14);

    private readonly List<int> _numberTags = [];
    private readonly List<Rect> _numberTagRects = [];
    private int? _hoverNode;
    private Point? _hoverPoint;

    public PathDraft? PathDraft
    {
        get => GetValue(PathDraftProperty);
        set => SetValue(PathDraftProperty, value);
    }

    /// <summary>The segments (visual indices) whose small tiles got a number tag when last drawn.</summary>
    internal IReadOnlyList<int> NumberTags => _numberTags;

    /// <summary>The rendered rectangles of the number tags placed when last drawn.</summary>
    internal IReadOnlyList<Rect> NumberTagRects => _numberTagRects;

    /// <summary>Follows the pointer: the number of the tile under it, and the end of a line being drawn.</summary>
    private void UpdateHover(Point pos)
    {
        if (!Interactive || Compact)
        {
            return;
        }

        var node = HitTestNode(pos);
        var drawing = PathDraft is not null && _hoverPoint != pos;
        _hoverPoint = pos;
        if (node == _hoverNode && !drawing)
        {
            return;
        }

        // Only tiles too small for their own number get a tag for being under the pointer.
        var retag = TooSmallForNumber(_hoverNode) || TooSmallForNumber(node);
        _hoverNode = node;
        if (retag || drawing)
        {
            InvalidateVisual();
        }
    }

    private bool TooSmallForNumber(int? visualIndex) =>
        visualIndex is int v && GetNodeRenderRect(v) is { } rect && (rect.Width < 14 || rect.Height < 12);

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverNode is not null || _hoverPoint is not null)
        {
            _hoverNode = null;
            _hoverPoint = null;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// A faint line through each part's segments in number order. Between the tiles it shows which way a long run
    /// counts, and a tile out of line stands out. Long jumps (a part split between two places) aren't drawn.
    /// </summary>
    private static void DrawPartLines(DrawingContext context, DevicePhysicalLayout layout, Rect canvas)
    {
        var links = new List<(Point From, Point To, double Length)>(layout.Nodes.Count);
        SegmentNode? previous = null;
        var previousCentre = default(Point);
        foreach (var node in layout.Nodes.OrderBy(n => n.VisualIndex))
        {
            var centre = MapNodeRect(node.Bounds, canvas).Center;
            if (previous is { } p && p.VisualIndex + 1 == node.VisualIndex && SamePart(p, node))
            {
                var d = centre - previousCentre;
                links.Add((previousCentre, centre, Math.Sqrt((d.X * d.X) + (d.Y * d.Y))));
            }

            previous = node;
            previousCentre = centre;
        }

        if (links.Count == 0)
        {
            return;
        }

        var lengths = links.Select(l => l.Length).Order().ToList();
        var longest = Math.Max(4 * lengths[lengths.Count / 2], 24);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var open = false;
            var end = default(Point);
            foreach (var (from, to, length) in links)
            {
                if (length > longest)
                {
                    continue;
                }

                if (!open || from != end)
                {
                    if (open)
                    {
                        ctx.EndFigure(false);
                    }

                    ctx.BeginFigure(from, false);
                    open = true;
                }

                ctx.LineTo(to);
                end = to;
            }

            if (open)
            {
                ctx.EndFigure(false);
            }
        }

        context.DrawGeometry(null, PartLinePen, geometry);
    }

    private static bool SamePart(SegmentNode a, SegmentNode b) =>
        a.PartIndex == b.PartIndex && string.Equals(a.PartLabel, b.PartLabel, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Numbers for tiles too small to hold their own (a light with many segments): tags on every so many (every 5th,
    /// 10th, … whichever keeps the tags apart), on the first and last segment of each part, on the picked ones when
    /// there are only a few, and always on the one under the pointer.
    /// </summary>
    private void DrawNumberTags(
        DrawingContext context,
        DevicePhysicalLayout layout,
        List<(SegmentNode Node, Rect Rect)> small,
        bool[]? selectedMask,
        int selectedCount,
        int maskCapacity,
        Rect viewport)
    {
        // How far apart neighbouring numbers sit on screen decides how many to skip.
        var centres = new Dictionary<int, Point>(small.Count);
        foreach (var (node, rect) in small)
        {
            centres[node.VisualIndex] = rect.Center;
        }

        var gaps = new List<double>(small.Count);
        foreach (var (node, rect) in small)
        {
            if (centres.TryGetValue(node.VisualIndex + 1, out var next))
            {
                var d = next - rect.Center;
                gaps.Add(Math.Sqrt((d.X * d.X) + (d.Y * d.Y)));
            }
        }

        gaps.Sort();
        var pitch = gaps.Count > 0 ? gaps[gaps.Count / 2] : double.MaxValue;
        var widest = TagRect(default, TextLayoutCache.Number(layout.Nodes.Count), default).Width;
        var stride = TagStrides.FirstOrDefault(s => s * pitch >= widest + 3, TagStrides[^1]);

        var nodes = new Dictionary<int, SegmentNode>(layout.Nodes.Count);
        foreach (var node in layout.Nodes)
        {
            nodes[node.VisualIndex] = node;
        }

        bool EndsPart(SegmentNode node) =>
            !nodes.TryGetValue(node.VisualIndex - 1, out var before) || !SamePart(before, node) ||
            !nodes.TryGetValue(node.VisualIndex + 1, out var after) || !SamePart(node, after);

        // The tile under the pointer is tagged first, so the others keep clear of it, and drawn last, on top.
        var placed = new List<Rect>();
        (Rect Tag, string Text)? hovered = null;
        foreach (var (node, rect) in small)
        {
            if (node.VisualIndex == _hoverNode && (!IsZoomed || rect.Intersects(viewport)))
            {
                var text = TextLayoutCache.Number(node.VisualIndex + 1);
                hovered = (TagRect(rect.Center, text, viewport), text);
                placed.Add(hovered.Value.Tag);
                _numberTags.Add(node.VisualIndex);
                _numberTagRects.Add(hovered.Value.Tag);
            }
        }

        var fewPicked = selectedMask is not null && selectedCount is > 0 and <= 3;
        for (var pass = 0; pass < 3; pass++)
        {
            foreach (var (node, rect) in small)
            {
                if (IsZoomed && !rect.Intersects(viewport))
                {
                    continue;
                }

                var v = node.VisualIndex;
                var wanted = v != _hoverNode && pass switch
                {
                    0 => fewPicked && (uint)v < (uint)maskCapacity && selectedMask![v],
                    1 => EndsPart(node),
                    _ => v == 0 || (v + 1) % stride == 0,
                };
                if (!wanted)
                {
                    continue;
                }

                var text = TextLayoutCache.Number(v + 1);
                var tag = TagRect(rect.Center, text, viewport);
                if (placed.Exists(p => p.Intersects(tag)))
                {
                    continue;
                }

                placed.Add(tag);
                _numberTags.Add(v);
                _numberTagRects.Add(tag);
                var isSelected = selectedMask is not null && (uint)v < (uint)maskCapacity && selectedMask[v];
                DrawTag(context, tag, text, isSelected ? TagAccentPen : TagPen);
            }
        }

        if (hovered is { } top)
        {
            DrawTag(context, top.Tag, top.Text, TagAccentPen);
        }
    }

    /// <summary>The tag for <paramref name="text"/> centred on <paramref name="centre"/>, clamped inside <paramref name="viewport"/> when it fits.</summary>
    private Rect TagRect(Point centre, string text, Rect viewport)
    {
        var ft = _text.Get(text, TagFontSize, LabelBrush);
        var w = ft.Width + 6;
        var h = ft.Height + 1;
        var x = centre.X - (w * 0.5);
        var y = centre.Y - (h * 0.5);
        if (viewport.Width >= w)
        {
            x = Math.Clamp(x, viewport.Left, viewport.Right - w);
        }
        else if (viewport.Width > 0)
        {
            x = viewport.Center.X - (w * 0.5);
        }

        if (viewport.Height >= h)
        {
            y = Math.Clamp(y, viewport.Top, viewport.Bottom - h);
        }
        else if (viewport.Height > 0)
        {
            y = viewport.Center.Y - (h * 0.5);
        }

        return new Rect(x, y, w, h);
    }

    private void DrawTag(DrawingContext context, Rect tag, string text, IPen pen)
    {
        context.DrawRectangle(TagBrush, pen, tag, 3, 3);
        context.DrawText(_text.Get(text, TagFontSize, LabelBrush), new Point(tag.X + 3, tag.Y + 0.5));
    }

    /// <summary>The line being drawn: its corners, the stretch on to the pointer, and the tiles the segments would get.</summary>
    private void DrawPathDraft(DrawingContext context, DevicePhysicalLayout layout, Rect canvas, PathDraft draft, Rect viewport)
    {
        var points = new List<(double X, double Y)>(draft.Points.Count + 1);
        foreach (var point in draft.Points)
        {
            points.Add((point.X, point.Y));
        }

        var pending = PathPointer(viewport, canvas);
        if (pending is { } next)
        {
            points.Add(next);
        }

        Point Map((double X, double Y) p) => new(canvas.X + (p.X * canvas.Width), canvas.Y + (p.Y * canvas.Height));

        if (points.Count >= 2)
        {
            var tiles = CustomSegmentLayout.SpreadAlongPath(points, draft.Count, draft.Thickness, layout.AspectRatio);
            foreach (var tile in tiles)
            {
                context.DrawRectangle(PathTileBrush, PathTilePen, MapNodeRect(tile, canvas), 2, 2);
            }

            if (tiles.Length > 1)
            {
                var first = TextLayoutCache.Number(draft.First);
                var last = TextLayoutCache.Number(draft.Last);
                var firstRect = MapNodeRect(tiles[0], canvas);
                var lastRect = MapNodeRect(tiles[^1], canvas);
                if (!IsZoomed || firstRect.Intersects(viewport))
                {
                    DrawTag(context, TagRect(firstRect.Center, first, viewport), first, TagAccentPen);
                }

                if (!IsZoomed || lastRect.Intersects(viewport))
                {
                    DrawTag(context, TagRect(lastRect.Center, last, viewport), last, TagAccentPen);
                }
            }
        }

        for (var i = 1; i < draft.Points.Count; i++)
        {
            context.DrawLine(PathPen, Map(points[i - 1]), Map(points[i]));
        }

        if (pending is { } end && draft.Points.Count > 0)
        {
            context.DrawLine(PathPendingPen, Map(points[draft.Points.Count - 1]), Map(end));
        }

        foreach (var point in draft.Points)
        {
            context.DrawEllipse(PathPointBrush, null, Map((point.X, point.Y)), 3.5, 3.5);
        }
    }

    /// <summary>Where a click would put the next corner: the pointer, on the middle of a grid cell when snapping.</summary>
    private (double X, double Y)? PathPointer(Rect viewport, Rect canvas)
    {
        if (_hoverPoint is not { } pos || canvas.Width <= 0 || canvas.Height <= 0 || !viewport.Inflate(6).Contains(pos))
        {
            return null;
        }

        var x = Math.Clamp((pos.X - canvas.X) / canvas.Width, 0, 1);
        var y = Math.Clamp((pos.Y - canvas.Y) / canvas.Height, 0, 1);
        return SnapToGrid && GridColumns > 0 && GridRows > 0 ? new ArrangeGrid(GridColumns, GridRows).SnapPoint(x, y) : (x, y);
    }
}

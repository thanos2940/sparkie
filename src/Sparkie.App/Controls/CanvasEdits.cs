using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

/// <summary>Segments dragged on a <see cref="DeviceShapeView"/> in arrange mode, by a distance in canvas units (0..1).</summary>
public sealed record NodeMove(IReadOnlyList<int> Nodes, double Dx, double Dy)
{
    /// <summary>The tile that was grabbed (it lands on the grid when snapping), or -1 for the selection as a whole.</summary>
    public int Anchor { get; init; } = -1;

    /// <summary>Moved with the arrow keys rather than dragged: never swaps with the tile it lands on.</summary>
    public bool Nudge { get; init; }

    /// <summary>A fine nudge (Shift+arrow): a quarter of a grid cell rather than a whole one.</summary>
    public bool Fine { get; init; }
}

/// <summary>A point clicked on a <see cref="DeviceShapeView"/>'s canvas, in canvas units (0..1).</summary>
public sealed record CanvasPoint(double X, double Y)
{
    /// <summary>1 for a click; 2 when it was the second click of a double-click.</summary>
    public int Clicks { get; init; } = 1;
}

/// <summary>
/// A line being drawn on the arrange canvas for segments <paramref name="First"/> to <paramref name="Last"/> (numbers
/// as shown, <paramref name="Count"/> of them) to be spread along: the corners clicked so far, in canvas units, and
/// how thick their tiles will be (in canvas heights). See <see cref="CustomSegmentLayout.SpreadAlongPath"/>.
/// </summary>
public sealed record PathDraft(IReadOnlyList<CanvasPoint> Points, int Count, double Thickness, int First, int Last);

/// <summary>
/// Screen areas moved or resized on a <see cref="ScreenPreview"/>: every listed segment's area is mapped from
/// <paramref name="From"/> (the selection's bounding box before) to <paramref name="To"/> (after), in normalized
/// screen coordinates. A move keeps the size; a resize scales every area inside the box.
/// </summary>
public sealed record ZoneEdit(IReadOnlyList<int> Segments, RectN From, RectN To)
{
    /// <summary>Where <paramref name="zone"/> ends up when <see cref="From"/> becomes <see cref="To"/>.</summary>
    public RectN Map(RectN zone)
    {
        var sx = From.W > 1e-9 ? To.W / From.W : 1.0;
        var sy = From.H > 1e-9 ? To.H / From.H : 1.0;
        return new RectN(
            To.X + ((zone.X - From.X) * sx),
            To.Y + ((zone.Y - From.Y) * sy),
            zone.W * sx,
            zone.H * sy);
    }
}

/// <summary>A segment of another light clicked on a <see cref="ScreenPreview"/> (to switch to that light).</summary>
public sealed record PreviewPick(string LayerId, int Segment);

/// <summary>A light's updated 2D room-space placement committed from <see cref="ScreenPreview"/> in Room Placement mode.</summary>
public sealed record RoomTransformEdit(string LayerId, RoomTransform Transform);

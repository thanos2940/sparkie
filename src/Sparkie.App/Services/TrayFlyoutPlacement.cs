using Avalonia;

namespace Sparkie.App.Services;

/// <summary>The screen, pointer position, and scaled margin captured when the tray flyout opens, so live size changes
/// can re-anchor the window against the same taskbar edge.</summary>
public readonly record struct TrayFlyoutAnchor(
    PixelRect Bounds,
    PixelRect WorkingArea,
    double Scaling,
    PixelPoint? Cursor,
    int MarginPx);

/// <summary>Where the tray flyout goes: next to the notification area, on whichever edge the taskbar is.</summary>
public static class TrayFlyoutPlacement
{
    private enum TaskbarEdge
    {
        Bottom,
        Top,
        Left,
        Right,
    }

    /// <summary>The flyout's designed size in DIPs, used to place it before its first layout pass has measured it.</summary>
    public static readonly Size DesignSize = new(380, 660);

    /// <summary>A click on the tray icon that arrives this soon after the flyout hid (it lost focus to that very click)
    /// means "close", not "open again".</summary>
    public const long ReopenDebounceMs = 300;

    /// <summary>Whether a tray click at <paramref name="nowTicks"/> may open the flyout that hid at
    /// <paramref name="hiddenAtTicks"/> (both Environment.TickCount64 milliseconds).</summary>
    public static bool ShouldReopen(long nowTicks, long hiddenAtTicks) => nowTicks - hiddenAtTicks >= ReopenDebounceMs;

    /// <summary>
    /// The flyout's best-known size in DIPs before it is shown: its last frame size once it has been open, otherwise
    /// <see cref="DesignSize"/>; never taller than <paramref name="maxHeight"/>. Placing the window with this before
    /// Show() keeps it from flashing at the OS default spot (or on the monitor it last opened on) before it moves.
    /// </summary>
    public static Size EstimateSize(Size? lastFrameSize, double maxHeight)
    {
        var size = lastFrameSize is { Width: > 0, Height: > 0 } known ? known : DesignSize;
        return maxHeight > 0 && size.Height > maxHeight ? new Size(size.Width, maxHeight) : size;
    }

    /// <summary>A DIP size in physical pixels at <paramref name="scaling"/>.</summary>
    public static PixelSize ToPixels(Size size, double scaling) =>
        new((int)Math.Ceiling(size.Width * scaling), (int)Math.Ceiling(size.Height * scaling));

    /// <summary>The flyout's top-left corner in physical pixels.</summary>
    /// <param name="bounds">The whole screen.</param>
    /// <param name="workingArea">The screen minus the taskbar.</param>
    /// <param name="flyoutPx">The flyout's size in physical pixels.</param>
    /// <param name="cursor">Where the tray icon was clicked, when known.</param>
    /// <param name="marginPx">The gap kept from the taskbar and the screen edges.</param>
    public static PixelPoint Compute(PixelRect bounds, PixelRect workingArea, PixelSize flyoutPx, PixelPoint? cursor, int marginPx)
    {
        var w = flyoutPx.Width;
        var h = flyoutPx.Height;
        var m = Math.Max(0, marginPx);
        var edge = FindTaskbar(bounds, workingArea, cursor);

        int x, y;
        switch (edge)
        {
            case TaskbarEdge.Top:
                x = workingArea.Right - w - m;
                y = workingArea.Y + m;
                break;
            case TaskbarEdge.Left:
                x = workingArea.X + m;
                y = workingArea.Bottom - h - m;
                break;
            case TaskbarEdge.Right:
                x = workingArea.Right - w - m;
                y = workingArea.Bottom - h - m;
                break;
            default:
                x = workingArea.Right - w - m;
                y = workingArea.Bottom - h - m;
                break;
        }

        // With the taskbar along the top or bottom, open above (or below) the icon that was clicked.
        if (cursor is { } c && edge is TaskbarEdge.Bottom or TaskbarEdge.Top && bounds.Contains(c))
        {
            x = c.X - (w / 2);
        }

        x = Clamp(x, workingArea.X + m, workingArea.Right - w - m);
        y = h + (2 * m) > workingArea.Height
            ? workingArea.Y + m
            : Clamp(y, workingArea.Y + m, workingArea.Bottom - h - m);
        return new PixelPoint(x, y);
    }

    private static TaskbarEdge FindTaskbar(PixelRect bounds, PixelRect workingArea, PixelPoint? cursor)
    {
        if (workingArea.Bottom < bounds.Bottom)
        {
            return TaskbarEdge.Bottom;
        }

        if (workingArea.Y > bounds.Y)
        {
            return TaskbarEdge.Top;
        }

        if (workingArea.X > bounds.X)
        {
            return TaskbarEdge.Left;
        }

        if (workingArea.Right < bounds.Right)
        {
            return TaskbarEdge.Right;
        }

        // An auto-hidden taskbar takes no room: go by the screen edge nearest the click.
        if (cursor is not { } c || !bounds.Contains(c))
        {
            return TaskbarEdge.Bottom;
        }

        var toBottom = bounds.Bottom - c.Y;
        var toTop = c.Y - bounds.Y;
        var toLeft = c.X - bounds.X;
        var toRight = bounds.Right - c.X;
        var nearest = Math.Min(Math.Min(toBottom, toTop), Math.Min(toLeft, toRight));
        return nearest == toBottom ? TaskbarEdge.Bottom
            : nearest == toTop ? TaskbarEdge.Top
            : nearest == toLeft ? TaskbarEdge.Left
            : TaskbarEdge.Right;
    }

    /// <summary>Clamps to [min, max], preferring min when the flyout is wider than the room.</summary>
    private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(value, max));
}

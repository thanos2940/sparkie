using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

/// <summary>Shared colour, label, and coordinate helpers for custom preview controls.</summary>
internal static class PreviewDrawing
{
    /// <summary>Shared amber accent colour used for selection, drags, and interactive guides.</summary>
    public static readonly Color AccentColor = Color.FromRgb(0xFF, 0xA9, 0x4D);

    /// <summary>Dark muted fill for turned-off (excluded) segments.</summary>
    public static readonly IBrush ExcludedFillBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x16, 0x19, 0x22));

    /// <summary>Muted cool-slate dashed outline for turned-off segments (distinct from amber unplaced outline).</summary>
    public static readonly IPen ExcludedOutlinePen = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromRgb(0x7B, 0x84, 0x99), 0.85),
        1.4,
        new ImmutableDashStyle([3, 2.5], 0));

    /// <summary>Subtle diagonal hatch pen drawn inside turned-off segments.</summary>
    public static readonly IPen ExcludedHatchPen = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromRgb(0x6E, 0x77, 0x8A), 0.45),
        1.0);

    /// <summary>Subtle muted pen for the small off indicator icon on turned-off segments.</summary>
    public static readonly IPen ExcludedIconPen = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromRgb(0x9A, 0xA3, 0xB5), 0.85),
        1.1);

    /// <summary>Draws 45-degree diagonal hatch lines clipped inside <paramref name="rect"/> (or its inscribed circle).</summary>
    public static void DrawExcludedHatch(DrawingContext context, Rect rect, bool isCircle)
    {
        var inner = rect.Deflate(1.2);
        if (inner.Width < 3 || inner.Height < 3)
        {
            return;
        }

        const double step = 5.0;
        if (isCircle)
        {
            var radius = Math.Min(inner.Width, inner.Height) * 0.5;
            if (radius < 2.0)
            {
                return;
            }

            var cx = inner.Center.X;
            var cy = inner.Center.Y;
            var maxD = radius * Math.Sqrt(2.0);
            for (var d = -maxD + (step * 0.5); d < maxD; d += step)
            {
                var disc = (2.0 * radius * radius) - (d * d);
                if (disc <= 0.25)
                {
                    continue;
                }

                var half = Math.Sqrt(disc) * 0.5;
                var u1 = (d * 0.5) - half;
                var u2 = (d * 0.5) + half;
                context.DrawLine(
                    ExcludedHatchPen,
                    new Point(cx + u1, cy + d - u1),
                    new Point(cx + u2, cy + d - u2));
            }

            return;
        }

        var left = inner.Left;
        var right = inner.Right;
        var top = inner.Top;
        var bottom = inner.Bottom;
        for (var s = left + top + (step * 0.5); s < right + bottom; s += step)
        {
            var x1 = Math.Max(left, s - bottom);
            var y1 = s - x1;
            var x2 = Math.Min(right, s - top);
            var y2 = s - x2;
            if (x2 - x1 > 0.5)
            {
                context.DrawLine(ExcludedHatchPen, new Point(x1, y1), new Point(x2, y2));
            }
        }
    }

    /// <summary>Draws a small muted circle-with-slash off icon in the top-right corner when the segment fits it.</summary>
    public static void DrawExcludedIcon(DrawingContext context, Rect rect, bool centered = false)
    {
        double cx;
        double cy;
        double radius;
        if (centered)
        {
            if (rect.Width < 10 || rect.Height < 10)
            {
                return;
            }

            radius = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.24, 2.5, 4.0);
            cx = rect.Center.X;
            cy = rect.Center.Y;
        }
        else
        {
            if (rect.Width < 24 || rect.Height < 14)
            {
                return;
            }

            radius = 2.3;
            cx = rect.Right - radius - 2.0;
            cy = rect.Top + radius + 2.0;
        }

        var center = new Point(cx, cy);
        context.DrawEllipse(null, ExcludedIconPen, center, radius, radius);
        var offset = radius * 0.7;
        context.DrawLine(
            ExcludedIconPen,
            new Point(cx - offset, cy + offset),
            new Point(cx + offset, cy - offset));
    }

    /// <summary>Draws <paramref name="text"/> centred in <paramref name="rect"/> with a 1px drop shadow.</summary>
    public static void DrawShadowedLabel(
        DrawingContext context,
        TextLayoutCache textCache,
        string text,
        double fontSize,
        Rect rect,
        IBrush foreground,
        IBrush shadow)
    {
        var label = textCache.Get(text, fontSize, foreground);
        var origin = new Point(rect.Center.X - (label.Width * 0.5), rect.Center.Y - (label.Height * 0.5));
        context.DrawText(textCache.Get(text, fontSize, shadow), origin + new Point(1, 1));
        context.DrawText(label, origin);
    }

    /// <summary>Maps normalized <paramref name="bounds"/> into <paramref name="target"/>, optionally clamping dimensions to <paramref name="minSize"/>.</summary>
    public static Rect MapRect(RectN bounds, Rect target, double minSize = 0) => new(
        target.X + (bounds.X * target.Width),
        target.Y + (bounds.Y * target.Height),
        minSize > 0 ? Math.Max(minSize, bounds.W * target.Width) : bounds.W * target.Width,
        minSize > 0 ? Math.Max(minSize, bounds.H * target.Height) : bounds.H * target.Height);

    /// <summary>A segment's rectangle inside the light's unrotated box, mirrored the way the light is flipped.</summary>
    public static Rect SegmentLocalRect(SegmentNode node, RoomTransform transform, Rect localRect, double minSize = 3.0)
    {
        var nx = transform.FlipX ? 1.0 - (node.Bounds.X + node.Bounds.W) : node.Bounds.X;
        var ny = transform.FlipY ? 1.0 - (node.Bounds.Y + node.Bounds.H) : node.Bounds.Y;
        return new Rect(
            localRect.X + (nx * localRect.Width),
            localRect.Y + (ny * localRect.Height),
            Math.Max(minSize, node.Bounds.W * localRect.Width),
            Math.Max(minSize, node.Bounds.H * localRect.Height));
    }
}

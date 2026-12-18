using Avalonia;
using Avalonia.Media;
using Sparkie.Core.Layout;

namespace Sparkie.App.Controls;

/// <summary>Shared colour, label, and coordinate helpers for custom preview controls.</summary>
internal static class PreviewDrawing
{
    /// <summary>Shared amber accent colour used for selection, drags, and interactive guides.</summary>
    public static readonly Color AccentColor = Color.FromRgb(0xFF, 0xA9, 0x4D);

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
}

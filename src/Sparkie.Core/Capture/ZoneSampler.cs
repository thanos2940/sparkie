using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.Core.Capture;

public static class ZoneSampler
{
    /// <summary>Average colour of the pixels whose centres fall inside <paramref name="zone"/> (always at least one pixel).</summary>
    public static Rgb Average(ScreenFrame frame, RectN zone)
    {
        var (x0, x1) = Span(zone.X, zone.Right, frame.Width);
        var (y0, y1) = Span(zone.Y, zone.Bottom, frame.Height);

        ulong r = 0, g = 0, b = 0;
        var pixels = frame.Bgra;
        var stride = frame.Stride;
        for (var y = y0; y <= y1; y++)
        {
            var i = (y * stride) + (x0 * 4);
            for (var x = x0; x <= x1; x++, i += 4)
            {
                b += pixels[i];
                g += pixels[i + 1];
                r += pixels[i + 2];
            }
        }

        var n = (ulong)((x1 - x0 + 1) * (y1 - y0 + 1));
        return new Rgb((byte)((r + (n / 2)) / n), (byte)((g + (n / 2)) / n), (byte)((b + (n / 2)) / n));
    }

    private static (int First, int Last) Span(double start, double end, int size)
    {
        var first = (int)Math.Round(Math.Clamp(start, 0, 1) * size);
        var last = (int)Math.Round(Math.Clamp(end, 0, 1) * size) - 1;
        first = Math.Clamp(first, 0, size - 1);
        last = Math.Clamp(last, first, size - 1);
        return (first, last);
    }
}

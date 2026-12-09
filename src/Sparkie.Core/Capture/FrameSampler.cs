using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.Core.Capture;

/// <summary>Light gathered from part of the screen: linear RGB summed over the area, and the area in pixels.</summary>
public readonly record struct LightSum(double R, double G, double B, double Area)
{
    public static LightSum operator +(LightSum a, LightSum b) => new(a.R + b.R, a.G + b.G, a.B + b.B, a.Area + b.Area);

    /// <summary>The average colour, encoded back to sRGB (black for an empty area).</summary>
    public Rgb Average => Area > 0
        ? new Rgb(Srgb.FromLinear(R / Area), Srgb.FromLinear(G / Area), Srgb.FromLinear(B / Area))
        : Rgb.Black;
}

/// <summary>
/// Measures screen areas the way light mixes. Pixels are averaged in linear light, and each pixel counts by how much
/// of it the area covers, so zones can start and end mid-pixel and narrow zones keep their true size instead of
/// snapping to whole pixels. <see cref="Load"/> builds a summed-area table once per frame; after that any zone,
/// however large, costs four lookups.
/// </summary>
public sealed class FrameSampler
{
    private double[] _table = [];
    private int _width;
    private int _height;

    /// <summary>The frame being measured, or null before the first <see cref="Load"/>.</summary>
    public ScreenFrame? Frame { get; private set; }

    /// <summary>Prepares <paramref name="frame"/> for measuring. Loading the frame that is already loaded does nothing.</summary>
    public void Load(ScreenFrame frame)
    {
        if (ReferenceEquals(frame, Frame))
        {
            return;
        }

        var width = frame.Width;
        var height = frame.Height;
        var rowLength = (width + 1) * 3;
        var size = rowLength * (height + 1);
        if (_table.Length < size)
        {
            _table = new double[size];
        }

        // table[(y * (width + 1)) + x] holds the light in the rectangle from (0, 0) to pixel corner (x, y), as R, G, B.
        var table = _table;
        var decode = Srgb.LinearTable;
        var pixels = frame.Bgra;
        if (pixels.Length < width * height * 4 || decode.Length < 256 || table.Length < size)
        {
            throw new ArgumentException("Frame or table buffer is smaller than expected.");
        }

        Array.Clear(table, 0, rowLength);
        ref var tableRef = ref MemoryMarshal.GetArrayDataReference(table);
        ref var decodeRef = ref MemoryMarshal.GetReference(decode);
        ref var pixelRef = ref MemoryMarshal.GetArrayDataReference(pixels);

        for (var y = 0; y < height; y++)
        {
            var above = y * rowLength;
            var row = above + rowLength;
            Unsafe.Add(ref tableRef, row) = 0;
            Unsafe.Add(ref tableRef, row + 1) = 0;
            Unsafe.Add(ref tableRef, row + 2) = 0;
            double r = 0, g = 0, b = 0;
            var p = y * width * 4;
            for (var x = 3; x < rowLength; x += 3, p += 4)
            {
                b += Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p));
                g += Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p + 1));
                r += Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p + 2));
                Unsafe.Add(ref tableRef, row + x) = Unsafe.Add(ref tableRef, above + x) + r;
                Unsafe.Add(ref tableRef, row + x + 1) = Unsafe.Add(ref tableRef, above + x + 1) + g;
                Unsafe.Add(ref tableRef, row + x + 2) = Unsafe.Add(ref tableRef, above + x + 2) + b;
            }
        }

        _width = width;
        _height = height;
        Frame = frame;
    }

    /// <summary>
    /// The light inside <paramref name="zone"/> (normalised frame coordinates, clamped to the frame). A zone smaller
    /// than a pixel in either direction is widened to one pixel around its centre, so it always sees something.
    /// </summary>
    public LightSum Sum(RectN zone)
    {
        if (Frame is null)
        {
            throw new InvalidOperationException("Load a frame before sampling it.");
        }

        var (x0, x1) = Extent(zone.X, zone.Right, _width);
        var (y0, y1) = Extent(zone.Y, zone.Bottom, _height);
        var a = IntegralAt(x1, y1);
        var b = IntegralAt(x0, y1);
        var c = IntegralAt(x1, y0);
        var d = IntegralAt(x0, y0);
        return new LightSum(a.R - b.R - c.R + d.R, a.G - b.G - c.G + d.G, a.B - b.B - c.B + d.B, (x1 - x0) * (y1 - y0));
    }

    /// <summary>The average colour inside <paramref name="zone"/>; see <see cref="Sum"/>.</summary>
    public Rgb Average(RectN zone) => Sum(zone).Average;

    /// <summary>Start and end of a zone along one axis, in pixels: clamped to the frame and at least one pixel long.</summary>
    private static (double Start, double End) Extent(double start, double end, int size)
    {
        var s = Unit(start) * size;
        var e = Unit(end) * size;
        if (e < s)
        {
            (s, e) = (e, s);
        }

        if (e - s < 1)
        {
            var centre = Math.Clamp((s + e) / 2, 0.5, size - 0.5);
            (s, e) = (centre - 0.5, centre + 0.5);
        }

        return (s, e);

        static double Unit(double v) => double.IsNaN(v) ? 0 : Math.Clamp(v, 0, 1);
    }

    /// <summary>
    /// Light in the rectangle from (0, 0) to (x, y), for any real x and y inside the frame. Pixels are flat squares,
    /// so bilinear interpolation between the four nearest table corners gives this exactly.
    /// </summary>
    private (double R, double G, double B) IntegralAt(double x, double y)
    {
        var ix = Math.Min((int)x, _width - 1);
        var iy = Math.Min((int)y, _height - 1);
        var fx = x - ix;
        var fy = y - iy;
        var w00 = (1 - fx) * (1 - fy);
        var w10 = fx * (1 - fy);
        var w01 = (1 - fx) * fy;
        var w11 = fx * fy;

        var rowLength = (_width + 1) * 3;
        var i00 = (iy * rowLength) + (ix * 3);
        var i01 = i00 + rowLength;
        ref var t = ref MemoryMarshal.GetArrayDataReference(_table);
        return (
            (Unsafe.Add(ref t, i00) * w00) + (Unsafe.Add(ref t, i00 + 3) * w10) + (Unsafe.Add(ref t, i01) * w01) + (Unsafe.Add(ref t, i01 + 3) * w11),
            (Unsafe.Add(ref t, i00 + 1) * w00) + (Unsafe.Add(ref t, i00 + 4) * w10) + (Unsafe.Add(ref t, i01 + 1) * w01) + (Unsafe.Add(ref t, i01 + 4) * w11),
            (Unsafe.Add(ref t, i00 + 2) * w00) + (Unsafe.Add(ref t, i00 + 5) * w10) + (Unsafe.Add(ref t, i01 + 2) * w01) + (Unsafe.Add(ref t, i01 + 5) * w11));
    }
}

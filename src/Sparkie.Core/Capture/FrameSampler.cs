using System.Numerics;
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

    /// <summary>The average colour in linear light (zero for an empty area).</summary>
    public Vector3 LinearAverage => Area > 0
        ? new Vector3((float)(R / Area), (float)(G / Area), (float)(B / Area))
        : Vector3.Zero;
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
    private double[] _weightedTable = [];
    private int _width;
    private int _height;
    private bool _weightedReady;

    /// <summary>The frame being measured, or null before the first <see cref="Load"/>.</summary>
    public ScreenFrame? Frame { get; private set; }

    /// <summary>Whether the chroma-weighted summed-area table has been built for the current frame.</summary>
    internal bool IsWeightedTableBuilt => _weightedReady;

    /// <summary>Current allocated length of the lazy chroma-weighted table buffer.</summary>
    internal int WeightedTableCapacity => _weightedTable.Length;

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
        // _weightedTable is built lazily in EnsureWeightedTable() only when SumLinear(..., chromaWeight > 0) is called.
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
                var pb = Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p));
                var pg = Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p + 1));
                var pr = Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p + 2));

                r += pr;
                g += pg;
                b += pb;
                Unsafe.Add(ref tableRef, row + x) = Unsafe.Add(ref tableRef, above + x) + r;
                Unsafe.Add(ref tableRef, row + x + 1) = Unsafe.Add(ref tableRef, above + x + 1) + g;
                Unsafe.Add(ref tableRef, row + x + 2) = Unsafe.Add(ref tableRef, above + x + 2) + b;
            }
        }

        _width = width;
        _height = height;
        _weightedReady = false;
        Frame = frame;
    }

    private void EnsureWeightedTable()
    {
        if (_weightedReady)
        {
            return;
        }

        var frame = Frame ?? throw new InvalidOperationException("Load a frame before sampling it.");
        var width = _width;
        var height = _height;
        var weightedRowLength = (width + 1) * 4;
        var weightedSize = weightedRowLength * (height + 1);
        if (_weightedTable.Length < weightedSize)
        {
            _weightedTable = new double[weightedSize];
        }

        // weightedTable holds (R*w, G*w, B*w, W) where w = 1 + 6 * sat and sat = (max - min) / (max + 0.05) in linear light.
        // Brightness-normalized saturation lets dim saturated accents stand out against bright pale pastels while
        // keeping neutral greys (sat == 0, w == 1) exact and damping near-black shadow noise via the 0.05 floor.
        var weightedTable = _weightedTable;
        var decode = Srgb.LinearTable;
        var pixels = frame.Bgra;
        if (pixels.Length < width * height * 4 || decode.Length < 256 || weightedTable.Length < weightedSize)
        {
            throw new ArgumentException("Frame or table buffer is smaller than expected.");
        }

        Array.Clear(weightedTable, 0, weightedRowLength);
        ref var weightedRef = ref MemoryMarshal.GetArrayDataReference(weightedTable);
        ref var decodeRef = ref MemoryMarshal.GetReference(decode);
        ref var pixelRef = ref MemoryMarshal.GetArrayDataReference(pixels);

        for (var y = 0; y < height; y++)
        {
            var wAbove = y * weightedRowLength;
            var wRow = wAbove + weightedRowLength;
            Unsafe.Add(ref weightedRef, wRow) = 0;
            Unsafe.Add(ref weightedRef, wRow + 1) = 0;
            Unsafe.Add(ref weightedRef, wRow + 2) = 0;
            Unsafe.Add(ref weightedRef, wRow + 3) = 0;

            double wr = 0, wg = 0, wb = 0, ww = 0;
            var p = y * width * 4;
            for (var wx = 4; wx < weightedRowLength; wx += 4, p += 4)
            {
                var pb = Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p));
                var pg = Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p + 1));
                var pr = Unsafe.Add(ref decodeRef, Unsafe.Add(ref pixelRef, p + 2));

                var max = Math.Max(pr, Math.Max(pg, pb));
                var min = Math.Min(pr, Math.Min(pg, pb));
                var sat = (max - min) / (max + 0.05);
                var w = 1.0 + (6.0 * sat);
                wr += pr * w;
                wg += pg * w;
                wb += pb * w;
                ww += w;
                Unsafe.Add(ref weightedRef, wRow + wx) = Unsafe.Add(ref weightedRef, wAbove + wx) + wr;
                Unsafe.Add(ref weightedRef, wRow + wx + 1) = Unsafe.Add(ref weightedRef, wAbove + wx + 1) + wg;
                Unsafe.Add(ref weightedRef, wRow + wx + 2) = Unsafe.Add(ref weightedRef, wAbove + wx + 2) + wb;
                Unsafe.Add(ref weightedRef, wRow + wx + 3) = Unsafe.Add(ref weightedRef, wAbove + wx + 3) + ww;
            }
        }

        _weightedReady = true;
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

    /// <summary>
    /// Linear-light average inside <paramref name="zone"/>, optionally blended toward a chroma-weighted average
    /// (<paramref name="chromaWeight"/> in 0..1) so saturated accents stand out without blowing up zone brightness.
    /// </summary>
    public Vector3 SumLinear(RectN zone, float chromaWeight = 0f)
    {
        var unweighted = Sum(zone).LinearAverage;
        var alpha = Math.Clamp(chromaWeight, 0f, 1f);
        if (alpha <= 0f)
        {
            return unweighted;
        }

        EnsureWeightedTable();

        var (x0, x1) = Extent(zone.X, zone.Right, _width);
        var (y0, y1) = Extent(zone.Y, zone.Bottom, _height);
        var wa = IntegralWeightedAt(x1, y1);
        var wb = IntegralWeightedAt(x0, y1);
        var wc = IntegralWeightedAt(x1, y0);
        var wd = IntegralWeightedAt(x0, y0);

        var ww = wa.W - wb.W - wc.W + wd.W;
        if (ww <= 0)
        {
            return unweighted;
        }

        var weighted = new Vector3(
            (float)((wa.R - wb.R - wc.R + wd.R) / ww),
            (float)((wa.G - wb.G - wc.G + wd.G) / ww),
            (float)((wa.B - wb.B - wc.B + wd.B) / ww));

        var unweightedLuma = (0.2126f * unweighted.X) + (0.7152f * unweighted.Y) + (0.0722f * unweighted.Z);
        var weightedLuma = (0.2126f * weighted.X) + (0.7152f * weighted.Y) + (0.0722f * weighted.Z);
        if (weightedLuma > 1e-6f)
        {
            var scale = unweightedLuma / weightedLuma;
            var weightedPeak = Math.Max(weighted.X, Math.Max(weighted.Y, weighted.Z));
            if (weightedPeak * scale > 1f)
            {
                scale = 1f / weightedPeak;
            }

            weighted *= scale;
        }
        else
        {
            weighted = unweighted;
        }

        return Vector3.Lerp(unweighted, weighted, alpha);
    }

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

    private (double R, double G, double B, double W) IntegralWeightedAt(double x, double y)
    {
        var ix = Math.Min((int)x, _width - 1);
        var iy = Math.Min((int)y, _height - 1);
        var fx = x - ix;
        var fy = y - iy;
        var w00 = (1 - fx) * (1 - fy);
        var w10 = fx * (1 - fy);
        var w01 = (1 - fx) * fy;
        var w11 = fx * fy;

        var rowLength = (_width + 1) * 4;
        var i00 = (iy * rowLength) + (ix * 4);
        var i01 = i00 + rowLength;
        ref var t = ref MemoryMarshal.GetArrayDataReference(_weightedTable);
        return (
            (Unsafe.Add(ref t, i00) * w00) + (Unsafe.Add(ref t, i00 + 4) * w10) + (Unsafe.Add(ref t, i01) * w01) + (Unsafe.Add(ref t, i01 + 4) * w11),
            (Unsafe.Add(ref t, i00 + 1) * w00) + (Unsafe.Add(ref t, i00 + 5) * w10) + (Unsafe.Add(ref t, i01 + 1) * w01) + (Unsafe.Add(ref t, i01 + 5) * w11),
            (Unsafe.Add(ref t, i00 + 2) * w00) + (Unsafe.Add(ref t, i00 + 6) * w10) + (Unsafe.Add(ref t, i01 + 2) * w01) + (Unsafe.Add(ref t, i01 + 6) * w11),
            (Unsafe.Add(ref t, i00 + 3) * w00) + (Unsafe.Add(ref t, i00 + 7) * w10) + (Unsafe.Add(ref t, i01 + 3) * w01) + (Unsafe.Add(ref t, i01 + 7) * w11));
    }
}

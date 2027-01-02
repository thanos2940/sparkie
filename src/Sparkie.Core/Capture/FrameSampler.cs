using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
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

/// <summary>Per-segment temporal hue-lock state (12 bytes) used by smart zone extraction to avoid 49/51 hue strobing.</summary>
public struct AccentLock
{
    /// <summary>Unit OKLab hue vector a-component; (0, 0) means unlocked.</summary>
    public float A { get; set; }

    /// <summary>Unit OKLab hue vector b-component.</summary>
    public float B { get; set; }

    /// <summary>Accumulated duration (seconds) that a rival hue cluster has led by more than the hysteresis ratio.</summary>
    public float Challenge { get; set; }
}

/// <summary>Per-frame timing context for <see cref="FrameSampler.SampleZone"/>.</summary>
public readonly record struct ZoneClock(float Dt, float Follow, bool Cut)
{
    private const float MaxZoneDtSeconds = 0.10f;
    private const float FollowTauSeconds = 0.25f;

    /// <summary>Builds a clamped clock so an idle wakeup frame cannot satisfy the 0.20 s hysteresis dwell in one tick.</summary>
    public static ZoneClock Create(double dtSeconds, bool isSceneCut)
    {
        var dt = (float)Math.Clamp(double.IsFinite(dtSeconds) ? dtSeconds : 0.0, 0.0, MaxZoneDtSeconds);
        var follow = dt > 0f ? 1f - MathF.Exp(-dt / FollowTauSeconds) : 1f;
        return new ZoneClock(dt, follow, isSceneCut);
    }
}

/// <summary>Controls how strongly smart zone extraction blends toward the locked dominant accent hue and drive.</summary>
public readonly record struct AccentTuning(float Strength, float Lift)
{
    public static AccentTuning Faithful => new(0f, 0f);
    public static AccentTuning Balanced => new(0.65f, 0.25f);
    public static AccentTuning Vivid => new(1f, 0.50f);

    public static AccentTuning ForMode(ColorExtractionMode mode) => mode switch
    {
        ColorExtractionMode.Balanced => Balanced,
        ColorExtractionMode.Vivid => Vivid,
        _ => Faithful,
    };
}

/// <summary>
/// Measures screen areas the way light mixes. Pixels are averaged in linear light, and each pixel counts by how much
/// of it the area covers, so zones can start and end mid-pixel and narrow zones keep their true size instead of
/// snapping to whole pixels. <see cref="Load"/> builds a summed-area table once per frame; after that any zone,
/// however large, costs four lookups. When smart colour extraction is active, a lazy resolution-capped 80x45-cell,
/// 8-sector OKLab hue integral image enables O(1) anti-muddy dominant/accent queries without per-frame allocations.
/// </summary>
public sealed class FrameSampler
{
    private const int TargetCells = 1800;
    private const int SectorCount = 8;
    private const int HueCornerStride = SectorCount * 4; // 8 W, 8 R, 8 G, 8 B = 32 uints (128 bytes) per grid corner
    private const float FixedPointScale = 1048576f;      // 2^20
    private const float InvFixedPointScale = 1f / FixedPointScale;
    private const float TakeoverFastRatio = 2.5f;
    private const float TakeoverHysteresisRatio = 1.3f;
    private const float TakeoverDwellSeconds = 0.20f;

    // Unit direction vectors for the 8 evenly spaced hue sectors (k * 45 degrees in OKLab a/b plane).
    private static readonly float[] SectorDirA =
    [
        1f,
        0.70710678f,
        0f,
        -0.70710678f,
        -1f,
        -0.70710678f,
        0f,
        0.70710678f,
    ];

    private static readonly float[] SectorDirB =
    [
        0f,
        0.70710678f,
        1f,
        0.70710678f,
        0f,
        -0.70710678f,
        -1f,
        -0.70710678f,
    ];

    private static readonly Vector256<float> VDirA = Vector256.Create(
        1f, 0.70710678f, 0f, -0.70710678f, -1f, -0.70710678f, 0f, 0.70710678f);

    private static readonly Vector256<float> VDirB = Vector256.Create(
        0f, 0.70710678f, 1f, 0.70710678f, 0f, -0.70710678f, -1f, -0.70710678f);

    private static readonly Vector256<int> VNextIdx = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 0);
    private static readonly Vector256<int> VPrevIdx = Vector256.Create(7, 0, 1, 2, 3, 4, 5, 6);
    private static readonly double[] InvMaxPlus005 = BuildInvMaxPlus005Table();

    private static double[] BuildInvMaxPlus005Table()
    {
        var decode = Srgb.LinearTable;
        var table = new double[256];
        for (var i = 0; i < 256; i++)
        {
            table[i] = 6.0 / (decode[i] + 0.05);
        }

        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FastCbrtScalar(float x)
    {
        if (x <= 0f)
        {
            return 0f;
        }

        var bits = BitConverter.SingleToUInt32Bits(x);
        var y = BitConverter.UInt32BitsToSingle((uint)((bits * 0x55555556UL) >> 32) + 709958130u);
        var y3 = y * y * y;
        return y * ((y3 + x + x) / (y3 + y3 + x));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 OkLabFromLinearFast(Vector3 rgb)
    {
        var l = FastCbrtScalar((0.4122214708f * rgb.X) + (0.5363325363f * rgb.Y) + (0.0514459929f * rgb.Z));
        var m = FastCbrtScalar((0.2119034982f * rgb.X) + (0.6806995451f * rgb.Y) + (0.1073969566f * rgb.Z));
        var s = FastCbrtScalar((0.0883024619f * rgb.X) + (0.2817188376f * rgb.Y) + (0.6299787005f * rgb.Z));
        return new Vector3(
            (0.2104542553f * l) + (0.7936177850f * m) - (0.0040720468f * s),
            (1.9779984951f * l) - (2.4285922050f * m) + (0.4505937099f * s),
            (0.0259040371f * l) + (0.7827717662f * m) - (0.8086757660f * s));
    }

    private double[] _table = [];
    private double[] _weightedTable = [];
    private Vector3[] _cellLinear = [];
    private Vector3[] _cellLab = [];
    private uint[] _hueTable = [];
    private int _width;
    private int _height;
    private int _cellSide;
    private int _cellCols;
    private int _cellRows;
    private bool _weightedReady;
    private bool _cellsReady;
    private bool _hueTableReady;

    /// <summary>The frame being measured, or null before the first <see cref="Load"/>.</summary>
    public ScreenFrame? Frame { get; private set; }

    /// <summary>Whether the chroma-weighted summed-area table has been built for the current frame.</summary>
    internal bool IsWeightedTableBuilt => _weightedReady;

    /// <summary>Current allocated length of the lazy chroma-weighted table buffer.</summary>
    internal int WeightedTableCapacity => _weightedTable.Length;

    /// <summary>Whether the lazy 8-sector hue integral image has been built for the current frame.</summary>
    internal bool IsHueTableBuilt => _hueTableReady;

    /// <summary>Current allocated length of the lazy 8-sector hue integral table buffer.</summary>
    internal int HueTableCapacity => _hueTable.Length;

    /// <summary>Prepares <paramref name="frame"/> for measuring. Loading the frame that is already loaded does nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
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
        // _weightedTable, _cellLab, and _hueTable are built lazily only when requested.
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
            ref var cur = ref Unsafe.Add(ref tableRef, row + 3);
            ref var prev = ref Unsafe.Add(ref tableRef, above + 3);
            ref var pix = ref Unsafe.Add(ref pixelRef, y * width * 4);
            for (var x = 0; x < width; x++)
            {
                var bgra = Unsafe.ReadUnaligned<uint>(ref pix);
                pix = ref Unsafe.Add(ref pix, 4);
                var pb = Unsafe.Add(ref decodeRef, (nuint)(bgra & 0xFFu));
                var pg = Unsafe.Add(ref decodeRef, (nuint)((bgra >> 8) & 0xFFu));
                var pr = Unsafe.Add(ref decodeRef, (nuint)((bgra >> 16) & 0xFFu));

                r += pr;
                g += pg;
                b += pb;
                cur = prev + r;
                Unsafe.Add(ref cur, 1) = Unsafe.Add(ref prev, 1) + g;
                Unsafe.Add(ref cur, 2) = Unsafe.Add(ref prev, 2) + b;
                cur = ref Unsafe.Add(ref cur, 3);
                prev = ref Unsafe.Add(ref prev, 3);
            }
        }

        _width = width;
        _height = height;
        _weightedReady = false;
        _cellsReady = false;
        _hueTableReady = false;
        Frame = frame;
    }

    /// <summary>
    /// Lazily computes the resolution-capped (~80x45) OKLab cell grid from the already-built linear SAT
    /// and returns it for scene analysis and hue-sector indexing.
    /// </summary>
    internal ReadOnlySpan<Vector3> GetCellLab(out int cols, out int rows)
    {
        EnsureCells();
        cols = _cellCols;
        rows = _cellRows;
        return _cellLab.AsSpan(0, cols * rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EnsureCells()
    {
        if (_cellsReady)
        {
            return;
        }

        if (Frame is null)
        {
            throw new InvalidOperationException("Load a frame before sampling it.");
        }

        var w = _width;
        var h = _height;
        var cellSide = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt((w * h) / (float)TargetCells)));
        var cols = (w + cellSide - 1) / cellSide;
        var rows = (h + cellSide - 1) / cellSide;
        var count = cols * rows;

        if (_cellLinear.Length < count)
        {
            _cellLinear = new Vector3[count];
            _cellLab = new Vector3[count];
        }

        var rowLength = (w + 1) * 3;
        ref var tRef = ref MemoryMarshal.GetArrayDataReference(_table);
        ref var linRef = ref MemoryMarshal.GetArrayDataReference(_cellLinear);

        var invFullCell = 1.0 / (cellSide * cellSide);
        var idx = 0;
        for (var cy = 0; cy < rows; cy++)
        {
            var py0 = cy * cellSide;
            var py1 = Math.Min(h, py0 + cellSide);
            var row0 = py0 * rowLength;
            var row1 = py1 * rowLength;
            var dy = py1 - py0;
            var invRowFull = dy == cellSide ? invFullCell : 1.0 / (cellSide * dy);

            for (var cx = 0; cx < cols; cx++, idx++)
            {
                var px0 = cx * cellSide;
                var px1 = Math.Min(w, px0 + cellSide);
                var c0 = px0 * 3;
                var c1 = px1 * 3;
                var dx = px1 - px0;
                var invArea = dx == cellSide ? invRowFull : 1.0 / (dx * dy);

                var i00 = row0 + c0;
                var i10 = row0 + c1;
                var i01 = row1 + c0;
                var i11 = row1 + c1;

                var r = (float)((Unsafe.Add(ref tRef, i11) - Unsafe.Add(ref tRef, i01) - Unsafe.Add(ref tRef, i10) + Unsafe.Add(ref tRef, i00)) * invArea);
                var g = (float)((Unsafe.Add(ref tRef, i11 + 1) - Unsafe.Add(ref tRef, i01 + 1) - Unsafe.Add(ref tRef, i10 + 1) + Unsafe.Add(ref tRef, i00 + 1)) * invArea);
                var b = (float)((Unsafe.Add(ref tRef, i11 + 2) - Unsafe.Add(ref tRef, i01 + 2) - Unsafe.Add(ref tRef, i10 + 2) + Unsafe.Add(ref tRef, i00 + 2)) * invArea);

                Unsafe.Add(ref linRef, idx) = new Vector3(
                    Math.Clamp(r, 0f, 1f),
                    Math.Clamp(g, 0f, 1f),
                    Math.Clamp(b, 0f, 1f));
            }
        }

        ConvertCellsToOkLab(_cellLinear, _cellLab, count);

        _cellSide = cellSide;
        _cellCols = cols;
        _cellRows = rows;
        _cellsReady = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertCellsToOkLab(Vector3[] linear, Vector3[] lab, int count)
    {
        var i = 0;
        if (Avx2.IsSupported && count >= 8)
        {
            var limit = count & ~7;
            ref var linRef = ref MemoryMarshal.GetArrayDataReference(linear);
            ref var labRef = ref MemoryMarshal.GetArrayDataReference(lab);

            for (; i < limit; i += 8)
            {
                var c0 = Unsafe.Add(ref linRef, i);
                var c1 = Unsafe.Add(ref linRef, i + 1);
                var c2 = Unsafe.Add(ref linRef, i + 2);
                var c3 = Unsafe.Add(ref linRef, i + 3);
                var c4 = Unsafe.Add(ref linRef, i + 4);
                var c5 = Unsafe.Add(ref linRef, i + 5);
                var c6 = Unsafe.Add(ref linRef, i + 6);
                var c7 = Unsafe.Add(ref linRef, i + 7);

                var r = Vector256.Create(c0.X, c1.X, c2.X, c3.X, c4.X, c5.X, c6.X, c7.X);
                var g = Vector256.Create(c0.Y, c1.Y, c2.Y, c3.Y, c4.Y, c5.Y, c6.Y, c7.Y);
                var b = Vector256.Create(c0.Z, c1.Z, c2.Z, c3.Z, c4.Z, c5.Z, c6.Z, c7.Z);

                var l = FastCbrtAvx2((Vector256.Create(0.4122214708f) * r) + (Vector256.Create(0.5363325363f) * g) + (Vector256.Create(0.0514459929f) * b));
                var m = FastCbrtAvx2((Vector256.Create(0.2119034982f) * r) + (Vector256.Create(0.6806995451f) * g) + (Vector256.Create(0.1073969566f) * b));
                var s = FastCbrtAvx2((Vector256.Create(0.0883024619f) * r) + (Vector256.Create(0.2817188376f) * g) + (Vector256.Create(0.6299787005f) * b));

                var L = (Vector256.Create(0.2104542553f) * l) + (Vector256.Create(0.7936177850f) * m) - (Vector256.Create(0.0040720468f) * s);
                var A = (Vector256.Create(1.9779984951f) * l) - (Vector256.Create(2.4285922050f) * m) + (Vector256.Create(0.4505937099f) * s);
                var B = (Vector256.Create(0.0259040371f) * l) + (Vector256.Create(0.7827717662f) * m) - (Vector256.Create(0.8086757660f) * s);

                Unsafe.Add(ref labRef, i)     = new Vector3(L.GetElement(0), A.GetElement(0), B.GetElement(0));
                Unsafe.Add(ref labRef, i + 1) = new Vector3(L.GetElement(1), A.GetElement(1), B.GetElement(1));
                Unsafe.Add(ref labRef, i + 2) = new Vector3(L.GetElement(2), A.GetElement(2), B.GetElement(2));
                Unsafe.Add(ref labRef, i + 3) = new Vector3(L.GetElement(3), A.GetElement(3), B.GetElement(3));
                Unsafe.Add(ref labRef, i + 4) = new Vector3(L.GetElement(4), A.GetElement(4), B.GetElement(4));
                Unsafe.Add(ref labRef, i + 5) = new Vector3(L.GetElement(5), A.GetElement(5), B.GetElement(5));
                Unsafe.Add(ref labRef, i + 6) = new Vector3(L.GetElement(6), A.GetElement(6), B.GetElement(6));
                Unsafe.Add(ref labRef, i + 7) = new Vector3(L.GetElement(7), A.GetElement(7), B.GetElement(7));
            }
        }

        for (; i < count; i++)
        {
            lab[i] = OkLab.FromLinear(linear[i]);
        }
    }

    /// <summary>
    /// Fast non-negative float32 cube root across 8 AVX2 lanes using integer bit-hack (bits / 3 + 709958130)
    /// followed by one Halley refinement iteration (max relative error &lt; 5e-6 on [0, 1], exact 0 at 0).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> FastCbrtAvx2(Vector256<float> x)
    {
        var posMask = Vector256.GreaterThan(x, Vector256<float>.Zero);
        var bits = x.AsUInt32();

        // Exact unsigned integer division by 3 for bits < 2^31: floor(bits * 0x55555556 / 2^32).
        var magic = Vector256.Create(0x55555556u);
        var evenProd = Avx2.Multiply(bits, magic);
        var oddProd = Avx2.Multiply(Avx2.ShiftRightLogical(bits.AsUInt64(), 32).AsUInt32(), magic);
        var evenDiv = Avx2.ShiftRightLogical(evenProd, 32).AsUInt32();
        var oddDiv = oddProd.AsUInt32();
        var div3 = Avx2.Blend(evenDiv, oddDiv, 0b10101010);

        var y = (div3 + Vector256.Create(709958130u)).AsSingle();
        var y3 = y * y * y;
        var twoX = x + x;
        var denom = y3 + y3 + x;
        var refined = y * ((y3 + twoX) / Vector256.ConditionalSelect(posMask, denom, Vector256<float>.One));
        return Vector256.ConditionalSelect(posMask, refined, Vector256<float>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EnsureHueTable()
    {
        if (_hueTableReady)
        {
            return;
        }

        EnsureCells();

        var cols = _cellCols;
        var rows = _cellRows;
        var rowStride = (cols + 1) * HueCornerStride;
        var totalUints = rowStride * (rows + 1);
        if (_hueTable.Length < totalUints)
        {
            _hueTable = new uint[totalUints];
        }

        var hueTable = _hueTable;
        Array.Clear(hueTable, 0, rowStride);

        ref var htRef = ref MemoryMarshal.GetArrayDataReference(hueTable);
        ref var linRef = ref MemoryMarshal.GetArrayDataReference(_cellLinear);
        ref var labRef = ref MemoryMarshal.GetArrayDataReference(_cellLab);
        Span<uint> runW = Avx2.IsSupported ? default : stackalloc uint[SectorCount];
        Span<uint> runR = Avx2.IsSupported ? default : stackalloc uint[SectorCount];
        Span<uint> runG = Avx2.IsSupported ? default : stackalloc uint[SectorCount];
        Span<uint> runB = Avx2.IsSupported ? default : stackalloc uint[SectorCount];

        var cellIdx = 0;
        for (var y = 0; y < rows; y++)
        {
            var aboveRow = y * rowStride;
            var curRow = aboveRow + rowStride;

            // Zero entire current row (~10 KiB, L1-resident) before scattering cell contributions.
            hueTable.AsSpan(curRow, rowStride).Clear();

            // Pass 1: scatter each cell's 2-sector splat using fast int32 truncation (avoids slow float->uint helper
            // and eliminates store-to-load forwarding stalls between scalar scatters and 256-bit prefix sums).
            for (var x = 0; x < cols; x++, cellIdx++)
            {
                var lab = Unsafe.Add(ref labRef, cellIdx);
                var a = lab.Y;
                var b = lab.Z;
                var cSq = (a * a) + (b * b);
                if (cSq <= 0.0016f) // c <= 0.04 -> SmoothStep(0.04, 0.12, c) == 0
                {
                    continue;
                }

                var c = MathF.Sqrt(cSq);
                var w = SmoothStep(0.04f, 0.12f, c) * c * lab.X;
                if (w <= 1e-7f)
                {
                    continue;
                }

                var lin = Unsafe.Add(ref linRef, cellIdx);
                var q = b / (MathF.Abs(a) + MathF.Abs(b) + 1e-12f);
                var t = 2f * (a < 0f ? 2f - q : b < 0f ? 4f + q : q);
                var k0 = (int)t & 7;
                var k1 = (k0 + 1) & 7;
                var frac = t - (int)t;

                var w0 = w * (1f - frac) * FixedPointScale;
                var w1 = w * frac * FixedPointScale;
                var dstOff = curRow + ((x + 1) * HueCornerStride);

                Unsafe.Add(ref htRef, dstOff + k0)      = (uint)(int)w0;
                Unsafe.Add(ref htRef, dstOff + 8 + k0)  = (uint)(int)(w0 * lin.X);
                Unsafe.Add(ref htRef, dstOff + 16 + k0) = (uint)(int)(w0 * lin.Y);
                Unsafe.Add(ref htRef, dstOff + 24 + k0) = (uint)(int)(w0 * lin.Z);

                Unsafe.Add(ref htRef, dstOff + k1)      = (uint)(int)w1;
                Unsafe.Add(ref htRef, dstOff + 8 + k1)  = (uint)(int)(w1 * lin.X);
                Unsafe.Add(ref htRef, dstOff + 16 + k1) = (uint)(int)(w1 * lin.Y);
                Unsafe.Add(ref htRef, dstOff + 24 + k1) = (uint)(int)(w1 * lin.Z);
            }

            // Pass 2: pure register-resident horizontal + vertical prefix sweep over the L1-hot row.
            if (Avx2.IsSupported)
            {
                var rw = Vector256<uint>.Zero;
                var rr = Vector256<uint>.Zero;
                var rg = Vector256<uint>.Zero;
                var rb = Vector256<uint>.Zero;

                for (var x = 1; x <= cols; x++)
                {
                    var colOff = x * HueCornerStride;
                    var dstOff = curRow + colOff;
                    var srcAbove = aboveRow + colOff;

                    rw += Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, dstOff));
                    rr += Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, dstOff + 8));
                    rg += Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, dstOff + 16));
                    rb += Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, dstOff + 24));

                    var aw = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, srcAbove));
                    var ar = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, srcAbove + 8));
                    var ag = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, srcAbove + 16));
                    var ab = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, srcAbove + 24));

                    Vector256.StoreUnsafe(aw + rw, ref Unsafe.Add(ref htRef, dstOff));
                    Vector256.StoreUnsafe(ar + rr, ref Unsafe.Add(ref htRef, dstOff + 8));
                    Vector256.StoreUnsafe(ag + rg, ref Unsafe.Add(ref htRef, dstOff + 16));
                    Vector256.StoreUnsafe(ab + rb, ref Unsafe.Add(ref htRef, dstOff + 24));
                }
            }
            else
            {
                runW.Clear();
                runR.Clear();
                runG.Clear();
                runB.Clear();
                for (var x = 1; x <= cols; x++)
                {
                    var colOff = x * HueCornerStride;
                    var dstOff = curRow + colOff;
                    var srcAbove = aboveRow + colOff;
                    for (var s = 0; s < SectorCount; s++)
                    {
                        runW[s] += Unsafe.Add(ref htRef, dstOff + s);
                        runR[s] += Unsafe.Add(ref htRef, dstOff + 8 + s);
                        runG[s] += Unsafe.Add(ref htRef, dstOff + 16 + s);
                        runB[s] += Unsafe.Add(ref htRef, dstOff + 24 + s);
                        Unsafe.Add(ref htRef, dstOff + s) = Unsafe.Add(ref htRef, srcAbove + s) + runW[s];
                        Unsafe.Add(ref htRef, dstOff + 8 + s) = Unsafe.Add(ref htRef, srcAbove + 8 + s) + runR[s];
                        Unsafe.Add(ref htRef, dstOff + 16 + s) = Unsafe.Add(ref htRef, srcAbove + 16 + s) + runG[s];
                        Unsafe.Add(ref htRef, dstOff + 24 + s) = Unsafe.Add(ref htRef, srcAbove + 24 + s) + runB[s];
                    }
                }
            }
        }

        _hueTableReady = true;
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
        ref var invRef = ref MemoryMarshal.GetArrayDataReference(InvMaxPlus005);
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
                var bb = Unsafe.Add(ref pixelRef, p);
                var bg = Unsafe.Add(ref pixelRef, p + 1);
                var br = Unsafe.Add(ref pixelRef, p + 2);
                var pb = Unsafe.Add(ref decodeRef, bb);
                var pg = Unsafe.Add(ref decodeRef, bg);
                var pr = Unsafe.Add(ref decodeRef, br);

                var maxByte = Math.Max(br, Math.Max(bg, bb));
                var minByte = Math.Min(br, Math.Min(bg, bb));
                var w = 1.0 + ((Unsafe.Add(ref decodeRef, maxByte) - Unsafe.Add(ref decodeRef, minByte)) * Unsafe.Add(ref invRef, maxByte));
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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    /// <summary>
    /// Smart zone colour extraction combining the base linear-light average (<see cref="SumLinear"/>)
    /// with an O(1) 8-sector OKLab hue cluster query stabilized by per-segment temporal lock <paramref name="lk"/>.
    /// Avoids muddy complementary cancellation (e.g. orange + blue) while staying flicker-free at 49/51 splits
    /// and preserving neutral greys, white pages, and tiny cursors.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Vector3 SampleZone(
        RectN zone,
        float chromaWeight,
        AccentTuning tune,
        in ZoneClock clk,
        ref AccentLock lk,
        Vector2 neighborLockDir = default)
    {
        var mean = SumLinear(zone, chromaWeight);
        var vMean = Max3(mean);
        if (tune.Strength <= 0f || vMean <= 0f)
        {
            return mean;
        }

        EnsureHueTable();
        ReadSectors(zone, out var w, out var r, out var g, out var b);

        // Circular [0.5, 1.0, 0.5] sector smoothing so clusters straddling a 45-degree boundary aren't penalized.
        Vector256<float> energy;
        if (Avx2.IsSupported)
        {
            var next = Avx2.PermuteVar8x32(w, VNextIdx);
            var prev = Avx2.PermuteVar8x32(w, VPrevIdx);
            energy = w + (Vector256.Create(0.5f) * (next + prev));
        }
        else
        {
            Span<float> wArr = stackalloc float[SectorCount];
            w.CopyTo(wArr);
            Span<float> eArr = stackalloc float[SectorCount];
            for (var s = 0; s < SectorCount; s++)
            {
                eArr[s] = wArr[s] + (0.5f * (wArr[(s + 1) & 7] + wArr[(s + 7) & 7]));
            }

            energy = Vector256.Create(eArr[0], eArr[1], eArr[2], eArr[3], eArr[4], eArr[5], eArr[6], eArr[7]);
        }

        var best = ArgMax8(energy, out var eBest);
        if (eBest < 1e-5f)
        {
            // Nothing chromatic in zone: exact neutral / greyscale preservation.
            return mean;
        }

        var lockLenSq = (lk.A * lk.A) + (lk.B * lk.B);
        var hasLock = lockLenSq > 0.25f;
        var k = hasLock ? ComputeSectorKernel(lk.A, lk.B) : Vector256<float>.Zero;
        var rawELock = hasLock ? Vector256.Dot(k, w) : 0f;
        var eLock = rawELock;

        // Gentle neighbor coherence tie-breaker (multiplies eLock up to 1.15x without beating 1.3x hysteresis).
        if (hasLock && neighborLockDir.LengthSquared() > 0.5f)
        {
            var align = MathF.Max(0f, (lk.A * neighborLockDir.X) + (lk.B * neighborLockDir.Y));
            eLock *= 1f + (0.15f * align * align);
        }

        var take = clk.Cut || !hasLock || eLock <= 1e-7f || eBest > TakeoverFastRatio * eLock;
        if (!take)
        {
            if (eBest > TakeoverHysteresisRatio * eLock)
            {
                lk.Challenge += clk.Dt;
            }
            else
            {
                lk.Challenge = MathF.Max(0f, lk.Challenge - (2f * clk.Dt));
            }

            take = lk.Challenge >= TakeoverDwellSeconds;
        }

        float mass;
        if (take)
        {
            lk = new AccentLock { A = SectorDirA[best], B = SectorDirB[best], Challenge = 0f };
            k = ComputeSectorKernel(lk.A, lk.B);
            mass = Vector256.Dot(k, w);
        }
        else
        {
            mass = rawELock;
        }
        if (mass <= 1e-7f)
        {
            return mean;
        }

        var invMass = 1f / mass;
        var acc = new Vector3(
            Vector256.Dot(k, r) * invMass,
            Vector256.Dot(k, g) * invMass,
            Vector256.Dot(k, b) * invMass);
        acc = Vector3.Clamp(acc, Vector3.Zero, Vector3.One);

        var accLab = OkLabFromLinearFast(acc);
        var c = MathF.Sqrt((accLab.Y * accLab.Y) + (accLab.Z * accLab.Z));
        if (c > 1e-4f)
        {
            var targetDir = new Vector2(accLab.Y / c, accLab.Z / c);
            var curDir = new Vector2(lk.A, lk.B);
            var blendedDir = Vector2.Lerp(curDir, targetDir, clk.Follow);
            var lenSq = blendedDir.LengthSquared();
            if (lenSq > 1e-8f)
            {
                var invLen = 1f / MathF.Sqrt(lenSq);
                lk.A = blendedDir.X * invLen;
                lk.B = blendedDir.Y * invLen;
            }
        }

        var vAcc = Max3(acc);
        if (vAcc <= 1e-6f)
        {
            return mean;
        }

        // Coverage and LED-drive gates prevent 2-px cursors or small icons on white pages from hijacking the zone.
        var cellSalience = MathF.Max(SmoothStep(0.04f, 0.12f, c) * c * accLab.X, 1e-4f);
        var area = MathF.Min(1f, mass / cellSalience);
        var light = MathF.Min(1f, area * vAcc / vMean);
        var gate = SmoothStep(0.02f, 0.15f, area) * SmoothStep(0.10f, 0.60f, light);
        if (gate <= 0f)
        {
            return mean;
        }

        var mix = Vector3.Lerp(mean / vMean, acc / vAcc, tune.Strength * gate);
        var mixPeak = Max3(mix);
        if (mixPeak <= 1e-6f)
        {
            return mean;
        }

        var v = MathF.Abs(vAcc - vMean) <= 1e-6f ? vMean : vMean * MathF.Pow(vAcc / vMean, tune.Lift * gate);
        return Vector3.Clamp(mix * (v / mixPeak), Vector3.Zero, Vector3.One);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReadSectors(
        RectN zone,
        out Vector256<float> w,
        out Vector256<float> r,
        out Vector256<float> g,
        out Vector256<float> b)
    {
        var (cx0, cx1) = CellExtent(zone.X, zone.Right, _cellCols);
        var (cy0, cy1) = CellExtent(zone.Y, zone.Bottom, _cellRows);

        var rowStride = (_cellCols + 1) * HueCornerStride;
        var i00 = (cy0 * rowStride) + (cx0 * HueCornerStride);
        var i10 = (cy0 * rowStride) + (cx1 * HueCornerStride);
        var i01 = (cy1 * rowStride) + (cx0 * HueCornerStride);
        var i11 = (cy1 * rowStride) + (cx1 * HueCornerStride);

        var scale = Vector256.Create(InvFixedPointScale / ((cx1 - cx0) * (cy1 - cy0)));
        ref var htRef = ref MemoryMarshal.GetArrayDataReference(_hueTable);

        w = ReadSectorVec(ref htRef, i11, i01, i10, i00, 0) * scale;
        r = ReadSectorVec(ref htRef, i11, i01, i10, i00, 8) * scale;
        g = ReadSectorVec(ref htRef, i11, i01, i10, i00, 16) * scale;
        b = ReadSectorVec(ref htRef, i11, i01, i10, i00, 24) * scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> ReadSectorVec(ref uint htRef, int i11, int i01, int i10, int i00, int offset)
    {
        var a = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, i11 + offset));
        var b = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, i01 + offset));
        var c = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, i10 + offset));
        var d = Vector256.LoadUnsafe(ref Unsafe.Add(ref htRef, i00 + offset));
        // Subtract as uint modulo 2^32 before converting to float (exact wraparound, zero drift).
        return Vector256.ConvertToSingle(a - b - c + d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> ComputeSectorKernel(float a, float b)
    {
        var cos = (Vector256.Create(a) * VDirA) + (Vector256.Create(b) * VDirB);
        var pos = Vector256.Max(Vector256<float>.Zero, cos);
        return pos * pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ArgMax8(Vector256<float> v, out float maxVal)
    {
        if (Avx2.IsSupported)
        {
            var lo = v.GetLower();
            var hi = v.GetUpper();
            var m4 = Vector128.Max(lo, hi);
            var m2 = Vector128.Max(m4, Sse.Shuffle(m4, m4, 0b01_00_11_10));
            var m1 = Vector128.Max(m2, Sse.Shuffle(m2, m2, 0b10_11_00_01));
            var vMax = Vector256.Create(m1, m1);
            maxVal = m1.ToScalar();
            var mask = Avx.MoveMask(Vector256.Equals(v, vMax));
            return mask != 0 ? BitOperations.TrailingZeroCount((uint)mask) : 0;
        }

        var best = 0;
        var bestVal = v.GetElement(0);
        for (var i = 1; i < SectorCount; i++)
        {
            var val = v.GetElement(i);
            if (val > bestVal)
            {
                bestVal = val;
                best = i;
            }
        }

        maxVal = bestVal;
        return best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Start, int End) CellExtent(double start, double end, int size)
    {
        var s = (double.IsNaN(start) ? 0.0 : Math.Clamp(start, 0.0, 1.0)) * size;
        var e = (double.IsNaN(end) ? 0.0 : Math.Clamp(end, 0.0, 1.0)) * size;
        if (e < s)
        {
            (s, e) = (e, s);
        }

        var i0 = (int)Math.Floor(s);
        var i1 = (int)Math.Ceiling(e);
        if (i1 <= i0)
        {
            var center = Math.Clamp((int)Math.Floor((s + e) * 0.5), 0, size - 1);
            return (center, center + 1);
        }

        i0 = Math.Clamp(i0, 0, size - 1);
        i1 = Math.Clamp(i1, i0 + 1, size);
        return (i0, i1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Max3(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    /// <summary>Start and end of a zone along one axis, in pixels: clamped to the frame and at least one pixel long.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (double R, double G, double B) IntegralAt(double x, double y)
    {
        var rowLength = (_width + 1) * 3;
        ref var t = ref MemoryMarshal.GetArrayDataReference(_table);
        var ix = (int)x;
        var iy = (int)y;
        var fx = x - ix;
        var fy = y - iy;
        if (fx == 0.0 && fy == 0.0)
        {
            var idx = (iy * rowLength) + (ix * 3);
            return (Unsafe.Add(ref t, idx), Unsafe.Add(ref t, idx + 1), Unsafe.Add(ref t, idx + 2));
        }

        if (ix >= _width)
        {
            ix = _width - 1;
            fx = x - ix;
        }

        if (iy >= _height)
        {
            iy = _height - 1;
            fy = y - iy;
        }

        var w00 = (1 - fx) * (1 - fy);
        var w10 = fx * (1 - fy);
        var w01 = (1 - fx) * fy;
        var w11 = fx * fy;

        var i00 = (iy * rowLength) + (ix * 3);
        var i01 = i00 + rowLength;
        return (
            (Unsafe.Add(ref t, i00) * w00) + (Unsafe.Add(ref t, i00 + 3) * w10) + (Unsafe.Add(ref t, i01) * w01) + (Unsafe.Add(ref t, i01 + 3) * w11),
            (Unsafe.Add(ref t, i00 + 1) * w00) + (Unsafe.Add(ref t, i00 + 4) * w10) + (Unsafe.Add(ref t, i01 + 1) * w01) + (Unsafe.Add(ref t, i01 + 4) * w11),
            (Unsafe.Add(ref t, i00 + 2) * w00) + (Unsafe.Add(ref t, i00 + 5) * w10) + (Unsafe.Add(ref t, i01 + 2) * w01) + (Unsafe.Add(ref t, i01 + 5) * w11));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (double R, double G, double B, double W) IntegralWeightedAt(double x, double y)
    {
        var rowLength = (_width + 1) * 4;
        ref var t = ref MemoryMarshal.GetArrayDataReference(_weightedTable);
        var ix = (int)x;
        var iy = (int)y;
        var fx = x - ix;
        var fy = y - iy;
        if (fx == 0.0 && fy == 0.0)
        {
            var idx = (iy * rowLength) + (ix * 4);
            return (Unsafe.Add(ref t, idx), Unsafe.Add(ref t, idx + 1), Unsafe.Add(ref t, idx + 2), Unsafe.Add(ref t, idx + 3));
        }

        if (ix >= _width)
        {
            ix = _width - 1;
            fx = x - ix;
        }

        if (iy >= _height)
        {
            iy = _height - 1;
            fy = y - iy;
        }

        var w00 = (1 - fx) * (1 - fy);
        var w10 = fx * (1 - fy);
        var w01 = (1 - fx) * fy;
        var w11 = fx * fy;

        var i00 = (iy * rowLength) + (ix * 4);
        var i01 = i00 + rowLength;
        return (
            (Unsafe.Add(ref t, i00) * w00) + (Unsafe.Add(ref t, i00 + 4) * w10) + (Unsafe.Add(ref t, i01) * w01) + (Unsafe.Add(ref t, i01 + 4) * w11),
            (Unsafe.Add(ref t, i00 + 1) * w00) + (Unsafe.Add(ref t, i00 + 5) * w10) + (Unsafe.Add(ref t, i01 + 1) * w01) + (Unsafe.Add(ref t, i01 + 5) * w11),
            (Unsafe.Add(ref t, i00 + 2) * w00) + (Unsafe.Add(ref t, i00 + 6) * w10) + (Unsafe.Add(ref t, i01 + 2) * w01) + (Unsafe.Add(ref t, i01 + 6) * w11),
            (Unsafe.Add(ref t, i00 + 3) * w00) + (Unsafe.Add(ref t, i00 + 7) * w10) + (Unsafe.Add(ref t, i01 + 3) * w01) + (Unsafe.Add(ref t, i01 + 7) * w11));
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sparkie.Core.Color;

/// <summary>
/// The sRGB transfer curve. Screens store colours gamma-encoded, but light adds up linearly, so averages are taken
/// in linear light and encoded back afterwards: half black and half white mixes to 188, not 128.
/// </summary>
public static class Srgb
{
    private const int EncodeTableSize = 16384;
    private const int UnitLutSize = 1025;
    private const int UnitLutLast = UnitLutSize - 1;
    private const float ToLinearMin = 0.04045f;
    private const float ToLinearScale = UnitLutLast / (1f - ToLinearMin);
    private const float FromLinearMin = 0.0031308f;
    private static readonly float FromLinearMinSqrt = MathF.Sqrt(FromLinearMin);
    private static readonly float FromLinearSqrtScale = UnitLutLast / (1f - FromLinearMinSqrt);
    private static readonly double[] DecodeTable = BuildDecodeTable();
    private static readonly byte[] EncodeTable = BuildEncodeTable();
    private static readonly float[] ToLinearUnitLut = BuildToLinearUnitLut();
    private static readonly float[] FromLinearUnitLut = BuildFromLinearUnitLut();

    /// <summary>Linear light (0 to 1) for each 8-bit sRGB value.</summary>
    public static ReadOnlySpan<double> LinearTable => DecodeTable;

    public static double ToLinear(byte value) => DecodeTable[value];

    /// <summary>Converts a unit sRGB value (0..1, or above 1 for >1 gain) to linear light.</summary>
    public static double ToLinearUnit(double srgb)
    {
        if (!(srgb > 0))
        {
            return 0;
        }

        return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
    }

    /// <summary>Converts a unit sRGB float value (0..1, or above 1 for >1 gain) to linear light.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ToLinearUnit(float srgb)
    {
        if (!(srgb > 0f))
        {
            return 0f;
        }

        if (srgb <= ToLinearMin)
        {
            return srgb * (1f / 12.92f);
        }

        if (srgb >= 1f)
        {
            return srgb == 1f ? 1f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
        }

        var pos = (srgb - ToLinearMin) * ToLinearScale;
        var idx = (int)pos;
        if (idx >= UnitLutLast)
        {
            return 1f;
        }

        ref var lutRef = ref MemoryMarshal.GetArrayDataReference(ToLinearUnitLut);
        var lo = Unsafe.Add(ref lutRef, idx);
        return lo + ((Unsafe.Add(ref lutRef, idx + 1) - lo) * (pos - idx));
    }

    /// <summary>Converts a linear-light value (clamped to 0..1) to a unit sRGB value (0..1).</summary>
    public static double FromLinearUnit(double linear)
    {
        if (!(linear > 0))
        {
            return 0;
        }

        if (linear >= 1)
        {
            return 1;
        }

        return linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
    }

    /// <summary>Converts a linear-light float value (clamped to 0..1) to a unit sRGB value (0..1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FromLinearUnit(float linear)
    {
        if (!(linear > 0f))
        {
            return 0f;
        }

        if (linear >= 1f)
        {
            return 1f;
        }

        if (linear <= FromLinearMin)
        {
            return 12.92f * linear;
        }

        // Indexing by sqrt(linear) flattens the x^(1/2.4) curvature near the linear toe so a 1025-entry
        // L1-resident LUT achieves < 5e-7 max error across [0, 1] without calling MathF.Pow.
        var pos = (MathF.Sqrt(linear) - FromLinearMinSqrt) * FromLinearSqrtScale;
        if (pos <= 0f)
        {
            return FromLinearUnitLut[0];
        }

        var idx = (int)pos;
        if (idx >= UnitLutLast)
        {
            return 1f;
        }

        ref var lutRef = ref MemoryMarshal.GetArrayDataReference(FromLinearUnitLut);
        var lo = Unsafe.Add(ref lutRef, idx);
        return lo + ((Unsafe.Add(ref lutRef, idx + 1) - lo) * (pos - idx));
    }

    /// <summary>Encodes linear light (clamped to 0..1) as an 8-bit sRGB value.</summary>
    public static byte FromLinear(double linear)
    {
        var encoded = FromLinearUnit(linear);
        return (byte)Math.Round(encoded * 255, MidpointRounding.AwayFromZero);
    }

    /// <summary>Table-based <see cref="FromLinear"/> for per-pixel work; never more than one step away from it.</summary>
    public static byte FromLinearFast(float linear)
    {
        if (!(linear > 0f))
        {
            return 0;
        }

        return linear >= 1f ? (byte)255 : EncodeTable[(int)((linear * (EncodeTableSize - 1)) + 0.5f)];
    }

    private static double[] BuildDecodeTable()
    {
        var table = new double[256];
        for (var i = 0; i < table.Length; i++)
        {
            var v = i / 255.0;
            table[i] = v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return table;
    }

    private static byte[] BuildEncodeTable()
    {
        var table = new byte[EncodeTableSize];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = FromLinear(i / (double)(EncodeTableSize - 1));
        }

        return table;
    }

    private static float[] BuildToLinearUnitLut()
    {
        // Chebyshev/Remez minimax shift (-h^2/16 * g''(s)) removes the one-sided chord bias of the convex
        // sRGB->linear curve and halves peak linear-interpolation error to < 2e-7 while keeping exact endpoints.
        var table = new float[UnitLutSize];
        double min = ToLinearMin;
        var step = (1.0 - min) / UnitLutLast;
        var halfStepSqDiv8 = step * step / 16.0;
        const double secondDerivFactor = 2.4 * 1.4 / (1.055 * 1.055);
        for (var i = 0; i < UnitLutLast; i++)
        {
            var s = min + (step * i);
            var t = (s + 0.055) / 1.055;
            var exact = Math.Pow(t, 2.4);
            var secondDeriv = secondDerivFactor * Math.Pow(t, 0.4);
            table[i] = (float)(exact - (halfStepSqDiv8 * secondDeriv));
        }

        table[UnitLutLast] = 1f;
        return table;
    }

    private static float[] BuildFromLinearUnitLut()
    {
        // Minimax shift (-h^2/16 * h''(u), positive since h'' < 0 for the concave linear->sRGB curve in sqrt space)
        // removes one-sided negative chord bias so exact sRGB byte round-trips (e.g. 30/255 * 0.05 == 1.5) don't
        // systematically under-round, and halves peak error to < 2.5e-7.
        var table = new float[UnitLutSize];
        double minU = FromLinearMinSqrt;
        var step = (1.0 - minU) / UnitLutLast;
        var halfStepSqDiv8 = step * step / 16.0;
        const double negSecondDerivFactor = 1.055 * (5.0 / 6.0) * (1.0 / 6.0);
        for (var i = 0; i < UnitLutLast; i++)
        {
            var u = minU + (step * i);
            var exact = (1.055 * Math.Pow(u * u, 1.0 / 2.4)) - 0.055;
            var negSecondDeriv = negSecondDerivFactor * Math.Pow(u, -7.0 / 6.0);
            table[i] = (float)(exact + (halfStepSqDiv8 * negSecondDeriv));
        }

        table[UnitLutLast] = 1f;
        return table;
    }
}

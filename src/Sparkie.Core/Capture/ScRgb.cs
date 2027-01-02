using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Sparkie.Core.Color;

namespace Sparkie.Core.Capture;

/// <summary>
/// Converts an HDR desktop to the 8-bit sRGB the rest of Sparkie works in. With HDR on, Windows composes the desktop
/// in scRGB: linear light in 16-bit floats, where 1.0 is 80 nits and SDR content is shown at the "SDR content
/// brightness" level. Dividing by that level maps SDR white near full brightness, wide-gamut negative channels are
/// peak-preservingly shifted into sRGB to hold hue without dimming LEDs, and HDR highlights above the C1 knee
/// (0.88) roll off smoothly with perceptual specular white-mixing above 3x SDR white.
/// </summary>
public static class ScRgb
{
    /// <summary>The scRGB value of SDR white when Windows can't say: 200 nits, inside Windows' 80 to 480 range.</summary>
    public const float DefaultSdrWhite = 2.5f;

    /// <summary>C1 highlight-shoulder knee in SDR-normalized linear units (exact 1:1 SDR identity at or below this).</summary>
    public const float ShoulderKnee = 0.88f;

    private const float ShoulderSpan = 1f - ShoulderKnee;
    private const float ShoulderSpanSq = ShoulderSpan * ShoulderSpan;
    private const float MaxFiniteScRgb = 125f; // 125 * 80 = 10,000 nits

    /// <summary>
    /// Converts RGBA half-float pixels to BGRA bytes using AVX2 SIMD when supported (8 pixels/iteration) with scalar
    /// fallback. <paramref name="sdrWhite"/> is SDR white in scRGB units (nits / 80).
    /// </summary>
    public static void ToBgra(ReadOnlySpan<Half> rgba, Span<byte> bgra, float sdrWhite)
    {
        var invWhite = 1f / Math.Max(sdrWhite, 0.01f);
        var pixels = Math.Min(rgba.Length, bgra.Length) / 4;
        if (pixels <= 0)
        {
            return;
        }

        var processed = 0;
        if (Avx2.IsSupported && pixels >= 8)
        {
            processed = ToBgraAvx2(rgba, bgra, pixels, invWhite);
        }

        if (processed < pixels)
        {
            ToBgraScalarCore(rgba.Slice(processed * 4), bgra.Slice(processed * 4), pixels - processed, invWhite);
        }
    }

    internal static void ToBgraScalar(ReadOnlySpan<Half> rgba, Span<byte> bgra, float sdrWhite)
    {
        var invWhite = 1f / Math.Max(sdrWhite, 0.01f);
        var pixels = Math.Min(rgba.Length, bgra.Length) / 4;
        if (pixels > 0)
        {
            ToBgraScalarCore(rgba, bgra, pixels, invWhite);
        }
    }

    private static void ToBgraScalarCore(ReadOnlySpan<Half> rgba, Span<byte> bgra, int pixels, float invWhite)
    {
        for (var i = 0; i < pixels; i++)
        {
            var s = i * 4;
            var r = SanitizeChannel(rgba[s]) * invWhite;
            var g = SanitizeChannel(rgba[s + 1]) * invWhite;
            var b = SanitizeChannel(rgba[s + 2]) * invWhite;

            var mapped = MapNormalizedScalar(r, g, b);
            bgra[s] = Srgb.FromLinearFast(mapped.Z);
            bgra[s + 1] = Srgb.FromLinearFast(mapped.Y);
            bgra[s + 2] = Srgb.FromLinearFast(mapped.X);
            bgra[s + 3] = 255;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector3 MapNormalizedScalar(float r, float g, float b)
    {
        var p = MathF.Max(r, MathF.Max(g, b));
        if (p <= 0f)
        {
            return Vector3.Zero;
        }

        // Peak-preserving wide-gamut min-shift: preserves hue on P3/Rec.2020 negative channels without dimming LEDs.
        var m = MathF.Min(0f, MathF.Min(r, MathF.Min(g, b)));
        var kGamut = p / (p - m);
        var nr = (r - m) * kGamut;
        var ng = (g - m) * kGamut;
        var nb = (b - m) * kGamut;

        if (p <= ShoulderKnee)
        {
            return new Vector3(nr, ng, nb);
        }

        // C1-continuous rational highlight shoulder: f(K) = K, f'(K) = 1, lim_{p->inf} f(p) = 1.
        var f = 1f - (ShoulderSpanSq / (p - ShoulderKnee + ShoulderSpan));

        // Smooth perceptual specular desaturation above 3x SDR white (keeps 1-5x HDR colours vivid, 10-20x glowing).
        var q = MathF.Max(0f, p - 3f) * (1f / 18f);
        var q2 = q * q;
        var white = q2 / (1f + q2);

        var scale = f * (1f - white) / p;
        var lift = f * white;
        return new Vector3((nr * scale) + lift, (ng * scale) + lift, (nb * scale) + lift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeChannel(Half h)
    {
        var bits = BitConverter.HalfToUInt16Bits(h);
        var abs = bits & 0x7FFF;
        if (abs <= 0x03FF || abs > 0x7C00 || bits == 0xFC00)
        {
            // Flush subnormals (< 0.005 nit), NaN, and -Infinity to 0.
            return 0f;
        }

        if (bits == 0x7C00)
        {
            return MaxFiniteScRgb;
        }

        var v = (float)h;
        return Math.Clamp(v, -MaxFiniteScRgb, MaxFiniteScRgb);
    }

    private static int ToBgraAvx2(ReadOnlySpan<Half> rgba, Span<byte> bgra, int pixels, float invWhite)
    {
        var count8 = pixels & ~7;
        var vInvWhite = Vector256.Create(invWhite);
        var vZero = Vector256<float>.Zero;
        var vOne = Vector256.Create(1f);
        var vKnee = Vector256.Create(ShoulderKnee);
        var vSpan = Vector256.Create(ShoulderSpan);
        var vSpanSq = Vector256.Create(ShoulderSpanSq);
        var vThree = Vector256.Create(3f);
        var vInv18 = Vector256.Create(1f / 18f);
        var v255 = Vector256.Create(255f);
        var vHalf = Vector256.Create(0.5f);
        var vAlphaMask = Vector256.Create(0xFF000000u);
        var vMask16 = Vector256.Create(0xFFFFUL);

        ref var srcBytes = ref Unsafe.As<Half, byte>(ref MemoryMarshal.GetReference(rgba));
        ref var dstBytes = ref MemoryMarshal.GetReference(bgra);

        for (var i = 0; i < count8; i += 8)
        {
            // Load 8 RGBA16F pixels (64 bytes) as two 4-pixel Vector256<ulong> vectors.
            var p0 = Unsafe.ReadUnaligned<Vector256<ulong>>(ref Unsafe.Add(ref srcBytes, i * 8));
            var p1 = Unsafe.ReadUnaligned<Vector256<ulong>>(ref Unsafe.Add(ref srcBytes, (i + 4) * 8));

            var hR = Vector256.Narrow(p0 & vMask16, p1 & vMask16);
            var hG = Vector256.Narrow((p0 >>> 16) & vMask16, (p1 >>> 16) & vMask16);
            var hB = Vector256.Narrow((p0 >>> 32) & vMask16, (p1 >>> 32) & vMask16);

            var r = HalfToFloatAvx2(hR) * vInvWhite;
            var g = HalfToFloatAvx2(hG) * vInvWhite;
            var b = HalfToFloatAvx2(hB) * vInvWhite;

            var p = Vector256.Max(r, Vector256.Max(g, b));
            var posMask = Vector256.GreaterThan(p, vZero);

            // Peak-preserving wide-gamut min-shift.
            var m = Vector256.Min(vZero, Vector256.Min(r, Vector256.Min(g, b)));
            var denomGamut = Vector256.ConditionalSelect(posMask, p - m, vOne);
            var kGamut = Vector256.ConditionalSelect(posMask, p / denomGamut, vZero);
            var nr = (r - m) * kGamut;
            var ng = (g - m) * kGamut;
            var nb = (b - m) * kGamut;

            // C1 shoulder + specular white mix for lanes where p > ShoulderKnee.
            var hiMask = Vector256.GreaterThan(p, vKnee);
            var safeP = Vector256.Max(p, vKnee);
            var f = vOne - (vSpanSq / (safeP - vKnee + vSpan));
            var q = Vector256.Max(vZero, safeP - vThree) * vInv18;
            var q2 = q * q;
            var white = q2 / (vOne + q2);
            var scale = f * (vOne - white) / safeP;
            var lift = f * white;

            var outR = Vector256.ConditionalSelect(hiMask, (nr * scale) + lift, nr);
            var outG = Vector256.ConditionalSelect(hiMask, (ng * scale) + lift, ng);
            var outB = Vector256.ConditionalSelect(hiMask, (nb * scale) + lift, nb);

            var sR = LinearToSrgbByteAvx2(outR, vZero, vOne, v255, vHalf);
            var sG = LinearToSrgbByteAvx2(outG, vZero, vOne, v255, vHalf);
            var sB = LinearToSrgbByteAvx2(outB, vZero, vOne, v255, vHalf);

            var packed = sB | (sG << 8) | (sR << 16) | vAlphaMask;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBytes, i * 4), packed);
        }

        return count8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> HalfToFloatAvx2(Vector256<uint> h)
    {
        var abs = h & Vector256.Create(0x7FFFu);
        // Flush subnormals (< 0.005 nit) to 0.
        abs &= Vector256.GreaterThan(abs, Vector256.Create(0x03FFu));
        // Exponent bias shift (+112) decodes normals exactly, +Inf -> 65536f, NaN -> >65536f.
        var f = (abs << 13).AsSingle() * Vector256.Create(0x77800000u).AsSingle();
        // Zero out NaN (> 65536f).
        f &= Vector256.LessThanOrEqual(f, Vector256.Create(65536f));
        // Clamp magnitude (including +Inf at 65536f) to MaxFiniteScRgb (125f = 10,000 nits).
        f = Vector256.Min(f, Vector256.Create(MaxFiniteScRgb));
        // Zero out -Infinity (0xFC00) so sentinel -Inf maps to 0 just like NaN.
        var negInfMask = Vector256.Equals(h, Vector256.Create(0xFC00u)).AsSingle();
        f = Vector256.AndNot(f, negInfMask);
        // Reapply sign bit for valid finite negative wide-gamut scRGB channels.
        return (f.AsUInt32() | ((h & Vector256.Create(0x8000u)) << 16)).AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> LinearToSrgbByteAvx2(
        Vector256<float> linear,
        Vector256<float> vZero,
        Vector256<float> vOne,
        Vector256<float> v255,
        Vector256<float> vHalf)
    {
        var x = Vector256.Clamp(linear, vZero, vOne);
        var s1 = Vector256.Sqrt(x);
        var s2 = Vector256.Sqrt(s1);
        var s3 = Vector256.Sqrt(s2);
        var hi = (Vector256.Create(0.585122381f) * s1)
               + (Vector256.Create(0.783140355f) * s2)
               - (Vector256.Create(0.368262736f) * s3);
        var lo = Vector256.Create(12.92f) * x;
        var srgb = Vector256.ConditionalSelect(
            Vector256.LessThanOrEqual(x, Vector256.Create(0.0031308f)),
            lo,
            hi);
        srgb = Vector256.Clamp(srgb, vZero, vOne);
        return Vector256.ConvertToInt32((srgb * v255) + vHalf).AsUInt32();
    }
}

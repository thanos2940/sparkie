using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sparkie.Core.Color;

/// <summary>
/// The OKLab perceptual colour space (Björn Ottosson, 2020): L is perceived lightness (0..1), a/b the green–red and
/// blue–yellow axes. Equal distances look about equally different (≈0.02 is just noticeable), and a straight line
/// between two colours keeps lightness even, so blends don't dip through the dull, dark midpoints RGB blending gives
/// (red → green through olive). From black, a straight line only scales brightness and keeps the colour's hue.
/// </summary>
public static class OkLab
{
    /// <summary>OKLab (L, a, b) for an sRGB-encoded colour with channels in 0..1.</summary>
    public static Vector3 FromSrgb(Vector3 srgb) => FromLinear(new Vector3(
        Srgb.ToLinearUnit(Math.Clamp(srgb.X, 0f, 1f)),
        Srgb.ToLinearUnit(Math.Clamp(srgb.Y, 0f, 1f)),
        Srgb.ToLinearUnit(Math.Clamp(srgb.Z, 0f, 1f))));

    /// <summary>sRGB-encoded colour (0..1, gamut-projected at constant L and hue) for an OKLab (L, a, b).</summary>
    public static Vector3 ToSrgb(Vector3 lab)
    {
        var linear = ToLinearGamut(lab);
        return new Vector3(
            Srgb.FromLinearUnit(linear.X),
            Srgb.FromLinearUnit(linear.Y),
            Srgb.FromLinearUnit(linear.Z));
    }

    private const float GamutEpsilon = 1e-5f;

    /// <summary>
    /// Converts OKLab (L, a, b) to linear sRGB [0, 1], performing analytical constant-L, constant-hue gamut
    /// projection using Björn Ottosson's sRGB cusp computation and Halley's method if any linear channel
    /// falls outside [0, 1].
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Vector3 ToLinearGamut(Vector3 lab)
    {
        if (lab.X <= 0f)
        {
            return Vector3.Zero;
        }

        if (lab.X >= 1f)
        {
            return Vector3.One;
        }

        var linear = ToLinear(lab);
        if (IsInUnitGamut(linear))
        {
            return Vector3.Clamp(linear, Vector3.Zero, Vector3.One);
        }

        var chromaSq = (lab.Y * lab.Y) + (lab.Z * lab.Z);
        if (chromaSq <= 1e-12f)
        {
            var l3 = lab.X * lab.X * lab.X;
            return new Vector3(l3, l3, l3);
        }

        var chroma = MathF.Sqrt(chromaSq);
        var a_ = lab.Y / chroma;
        var b_ = lab.Z / chroma;

        var cMax = FindMaxChroma(lab.X, a_, b_);
        if (chroma <= cMax)
        {
            return Vector3.Clamp(linear, Vector3.Zero, Vector3.One);
        }

        var projected = ToLinear(new Vector3(lab.X, a_ * cMax, b_ * cMax));
        return Vector3.Clamp(projected, Vector3.Zero, Vector3.One);
    }

    private static bool IsInUnitGamut(Vector3 linear) =>
        linear.X >= -GamutEpsilon && linear.X <= 1f + GamutEpsilon &&
        linear.Y >= -GamutEpsilon && linear.Y <= 1f + GamutEpsilon &&
        linear.Z >= -GamutEpsilon && linear.Z <= 1f + GamutEpsilon;

    /// <summary>
    /// Computes the maximum saturation S = C / L for normalized hue direction (a, b) such that all linear sRGB
    /// components remain non-negative, using Björn Ottosson's polynomial approximation and one Halley refinement step.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float ComputeMaxSaturation(float a, float b)
    {
        float k0, k1, k2, k3, k4, wl, wm, ws;

        // Separating planes for the R=0, G=0, and B=0 faces of the sRGB cube.
        if ((-1.88170328f * a) - (0.80936493f * b) > 1f)
        {
            // Red component
            k0 = +1.19086277f;
            k1 = +1.76576728f;
            k2 = +0.59662641f;
            k3 = +0.75515197f;
            k4 = +0.56771245f;
            wl = +4.0767416621f;
            wm = -3.3077115913f;
            ws = +0.2309699292f;
        }
        else if ((1.81444104f * a) - (1.19445276f * b) > 1f)
        {
            // Green component
            k0 = +0.73956515f;
            k1 = -0.45954404f;
            k2 = +0.08285427f;
            k3 = +0.12541070f;
            k4 = +0.14503204f;
            wl = -1.2684380046f;
            wm = +2.6097574011f;
            ws = -0.3413193965f;
        }
        else
        {
            // Blue component
            k0 = +1.35733652f;
            k1 = -0.00915799f;
            k2 = -1.15130210f;
            k3 = -0.50559606f;
            k4 = +0.00692167f;
            wl = -0.0041960863f;
            wm = -0.7034186147f;
            ws = +1.7076147010f;
        }

        // Approximate max saturation using a polynomial
        var sat = k0 + (k1 * a) + (k2 * b) + (k3 * a * a) + (k4 * a * b);

        // One step of Halley's method to get full float32 precision
        var k_l = (+0.3963377774f * a) + (0.2158037573f * b);
        var k_m = (-0.1055613458f * a) - (0.0638541728f * b);
        var k_s = (-0.0894841775f * a) - (1.2914855480f * b);

        var l_ = 1f + (sat * k_l);
        var m_ = 1f + (sat * k_m);
        var s_ = 1f + (sat * k_s);

        var l = l_ * l_ * l_;
        var m = m_ * m_ * m_;
        var s = s_ * s_ * s_;

        var l_dS = 3f * k_l * l_ * l_;
        var m_dS = 3f * k_m * m_ * m_;
        var s_dS = 3f * k_s * s_ * s_;

        var l_dS2 = 6f * k_l * k_l * l_;
        var m_dS2 = 6f * k_m * k_m * m_;
        var s_dS2 = 6f * k_s * k_s * s_;

        var f = (wl * l) + (wm * m) + (ws * s);
        var f1 = (wl * l_dS) + (wm * m_dS) + (ws * s_dS);
        var f2 = (wl * l_dS2) + (wm * m_dS2) + (ws * s_dS2);

        var denom = (f1 * f1) - (0.5f * f * f2);
        if (MathF.Abs(denom) > 1e-12f)
        {
            sat -= (f * f1) / denom;
        }

        return sat;
    }

    /// <summary>
    /// Finds the sRGB gamut cusp (L_cusp, C_cusp) for normalized hue direction (a, b).
    /// </summary>
    private static (float L, float C) FindCusp(float a, float b)
    {
        var sCusp = ComputeMaxSaturation(a, b);
        var rgbAtMax = ToLinear(new Vector3(1f, sCusp * a, sCusp * b));
        var lCusp = FastCbrt(1f / MathF.Max(MathF.Max(rgbAtMax.X, rgbAtMax.Y), rgbAtMax.Z));
        var cCusp = lCusp * sCusp;
        return (lCusp, cCusp);
    }

    /// <summary>
    /// Computes the exact constant-lightness, constant-hue sRGB gamut boundary chroma C_max for lightness
    /// <paramref name="l"/> in (0, 1) and normalized hue direction (<paramref name="a"/>, <paramref name="b"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static float FindMaxChroma(float l, float a, float b)
    {
        var (lCusp, cCusp) = FindCusp(a, b);

        // Lower boundary (min(R, G, B) = 0) is an exact straight line from (0, 0) through the cusp.
        if (l <= lCusp)
        {
            return cCusp * (l / lCusp);
        }

        // Upper boundary (max(R, G, B) = 1): start from the triangular approximation and apply one Halley step.
        var t = cCusp * (1f - l) / (1f - lCusp);

        var k_l = (+0.3963377774f * a) + (0.2158037573f * b);
        var k_m = (-0.1055613458f * a) - (0.0638541728f * b);
        var k_s = (-0.0894841775f * a) - (1.2914855480f * b);

        var l_ = l + (t * k_l);
        var m_ = l + (t * k_m);
        var s_ = l + (t * k_s);

        var l3 = l_ * l_ * l_;
        var m3 = m_ * m_ * m_;
        var s3 = s_ * s_ * s_;

        var ldt = 3f * k_l * l_ * l_;
        var mdt = 3f * k_m * m_ * m_;
        var sdt = 3f * k_s * s_ * s_;

        var ldt2 = 6f * k_l * k_l * l_;
        var mdt2 = 6f * k_m * k_m * m_;
        var sdt2 = 6f * k_s * k_s * s_;

        var r = (4.0767416621f * l3) - (3.3077115913f * m3) + (0.2309699292f * s3) - 1f;
        var r1 = (4.0767416621f * ldt) - (3.3077115913f * mdt) + (0.2309699292f * sdt);
        var r2 = (4.0767416621f * ldt2) - (3.3077115913f * mdt2) + (0.2309699292f * sdt2);
        var u_r = r1 / ((r1 * r1) - (0.5f * r * r2));
        var t_r = -r * u_r;

        var g = (-1.2684380046f * l3) + (2.6097574011f * m3) - (0.3413193965f * s3) - 1f;
        var g1 = (-1.2684380046f * ldt) + (2.6097574011f * mdt) - (0.3413193965f * sdt);
        var g2 = (-1.2684380046f * ldt2) + (2.6097574011f * mdt2) - (0.3413193965f * sdt2);
        var u_g = g1 / ((g1 * g1) - (0.5f * g * g2));
        var t_g = -g * u_g;

        var bl = (-0.0041960863f * l3) - (0.7034186147f * m3) + (1.7076147010f * s3) - 1f;
        var b1 = (-0.0041960863f * ldt) - (0.7034186147f * mdt) + (1.7076147010f * sdt);
        var b2 = (-0.0041960863f * ldt2) - (0.7034186147f * mdt2) + (1.7076147010f * sdt2);
        var u_b = b1 / ((b1 * b1) - (0.5f * bl * b2));
        var t_b = -bl * u_b;

        t_r = u_r >= 0f && float.IsFinite(t_r) ? t_r : float.MaxValue;
        t_g = u_g >= 0f && float.IsFinite(t_g) ? t_g : float.MaxValue;
        t_b = u_b >= 0f && float.IsFinite(t_b) ? t_b : float.MaxValue;

        var dt = MathF.Min(t_r, MathF.Min(t_g, t_b));
        if (dt < float.MaxValue)
        {
            t += dt;
        }

        return MathF.Max(t, 0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float FastCbrt(float x)
    {
        if (x == 0f)
        {
            return 0f;
        }

        var bits = BitConverter.SingleToUInt32Bits(x);
        var sign = bits & 0x80000000u;
        var absBits = bits & 0x7FFFFFFFu;
        var ax = BitConverter.UInt32BitsToSingle(absBits);
        var y = BitConverter.UInt32BitsToSingle((uint)((absBits * 0x55555556UL) >> 32) + 709958130u);
        var y3 = y * y * y;
        y *= (y3 + ax + ax) / (y3 + y3 + ax);
        y3 = y * y * y;
        y *= (y3 + ax + ax) / (y3 + y3 + ax);
        return BitConverter.UInt32BitsToSingle(BitConverter.SingleToUInt32Bits(y) | sign);
    }

    public static Vector3 FromLinear(Vector3 rgb)
    {
        var l = FastCbrt((0.4122214708f * rgb.X) + (0.5363325363f * rgb.Y) + (0.0514459929f * rgb.Z));
        var m = FastCbrt((0.2119034982f * rgb.X) + (0.6806995451f * rgb.Y) + (0.1073969566f * rgb.Z));
        var s = FastCbrt((0.0883024619f * rgb.X) + (0.2817188376f * rgb.Y) + (0.6299787005f * rgb.Z));
        return new Vector3(
            (0.2104542553f * l) + (0.7936177850f * m) - (0.0040720468f * s),
            (1.9779984951f * l) - (2.4285922050f * m) + (0.4505937099f * s),
            (0.0259040371f * l) + (0.7827717662f * m) - (0.8086757660f * s));
    }

    public static Vector3 ToLinear(Vector3 lab)
    {
        var l = lab.X + (0.3963377774f * lab.Y) + (0.2158037573f * lab.Z);
        var m = lab.X - (0.1055613458f * lab.Y) - (0.0638541728f * lab.Z);
        var s = lab.X - (0.0894841775f * lab.Y) - (1.2914855480f * lab.Z);
        l = l * l * l;
        m = m * m * m;
        s = s * s * s;
        return new Vector3(
            (4.0767416621f * l) - (3.3077115913f * m) + (0.2309699292f * s),
            (-1.2684380046f * l) + (2.6097574011f * m) - (0.3413193965f * s),
            (-0.0041960863f * l) - (0.7034186147f * m) + (1.7076147010f * s));
    }

    /// <summary>Perceptual difference between two OKLab colours (Euclidean ΔE).</summary>
    public static float Distance(Vector3 a, Vector3 b) => Vector3.Distance(a, b);
}

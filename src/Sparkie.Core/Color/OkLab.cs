using System.Numerics;

namespace Sparkie.Core.Color;

/// <summary>
/// The OKLab perceptual colour space (Björn Ottosson, 2020): L is perceived lightness (0..1), a/b the green–red and
/// blue–yellow axes. Equal distances look about equally different (≈0.02 is just noticeable), and a straight line
/// between two colours keeps lightness even, so blends don't dip through the dull, dark midpoints RGB blending gives
/// (red → green through olive). From black, a straight line only scales brightness and keeps the colour's hue.
/// </summary>
public static class OkLab
{
    /// <summary>A just noticeable difference in OKLab units.</summary>
    public const float JustNoticeable = 0.02f;

    /// <summary>OKLab (L, a, b) for an sRGB-encoded colour with channels in 0..1.</summary>
    public static Vector3 FromSrgb(Vector3 srgb) => FromLinear(new Vector3(
        (float)Srgb.ToLinearUnit(Math.Clamp(srgb.X, 0f, 1f)),
        (float)Srgb.ToLinearUnit(Math.Clamp(srgb.Y, 0f, 1f)),
        (float)Srgb.ToLinearUnit(Math.Clamp(srgb.Z, 0f, 1f))));

    /// <summary>sRGB-encoded colour (0..1, gamut-projected at constant L and hue) for an OKLab (L, a, b).</summary>
    public static Vector3 ToSrgb(Vector3 lab)
    {
        var linear = ToLinearGamut(lab);
        return new Vector3(
            (float)Srgb.FromLinearUnit(linear.X),
            (float)Srgb.FromLinearUnit(linear.Y),
            (float)Srgb.FromLinearUnit(linear.Z));
    }

    /// <summary>
    /// Converts OKLab (L, a, b) to linear sRGB [0, 1], performing constant-L, constant-hue gamut projection
    /// (binary search on chroma toward neutral (L, 0, 0)) if any linear channel falls outside [0, 1].
    /// </summary>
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
            return linear;
        }

        var lo = 0f;
        var hi = 1f;
        var l3 = lab.X * lab.X * lab.X;
        var best = new Vector3(l3, l3, l3);

        for (var iter = 0; iter < 16; iter++)
        {
            var mid = 0.5f * (lo + hi);
            var candidate = ToLinear(new Vector3(lab.X, lab.Y * mid, lab.Z * mid));
            if (IsInUnitGamut(candidate))
            {
                lo = mid;
                best = candidate;
            }
            else
            {
                hi = mid;
            }
        }

        return Vector3.Clamp(best, Vector3.Zero, Vector3.One);
    }

    private static bool IsInUnitGamut(Vector3 linear) =>
        linear.X >= 0f && linear.X <= 1f &&
        linear.Y >= 0f && linear.Y <= 1f &&
        linear.Z >= 0f && linear.Z <= 1f;

    public static Vector3 FromLinear(Vector3 rgb)
    {
        var l = MathF.Cbrt((0.4122214708f * rgb.X) + (0.5363325363f * rgb.Y) + (0.0514459929f * rgb.Z));
        var m = MathF.Cbrt((0.2119034982f * rgb.X) + (0.6806995451f * rgb.Y) + (0.1073969566f * rgb.Z));
        var s = MathF.Cbrt((0.0883024619f * rgb.X) + (0.2817188376f * rgb.Y) + (0.6299787005f * rgb.Z));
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

using System.Numerics;

namespace Sparkie.Core.Color;

/// <summary>
/// Converts a correlated colour temperature in Kelvin (2000..10000K) to normalized RGB white-balance gains
/// using Tanner Helland's piecewise Planckian fit, normalized so <see cref="NeutralKelvin"/> (6500K / D65)
/// yields exact (1, 1, 1) gains.
/// </summary>
public static class ColorTemperature
{
    public const int MinKelvin = 2000;
    public const int MaxKelvin = 10000;
    public const int NeutralKelvin = 6500;

    private static readonly Vector3 NeutralRef = RawTannerHelland(NeutralKelvin);

    /// <summary>
    /// Returns sRGB-domain white-balance gains in (0, 1] for the given colour temperature.
    /// Values outside [<see cref="MinKelvin"/>, <see cref="MaxKelvin"/>] are clamped;
    /// <see cref="NeutralKelvin"/> returns <see cref="Vector3.One"/>.
    /// </summary>
    public static Vector3 ToRgbGains(int kelvin)
    {
        var clamped = Math.Clamp(kelvin, MinKelvin, MaxKelvin);
        if (clamped == NeutralKelvin)
        {
            return Vector3.One;
        }

        var raw = RawTannerHelland(clamped);
        var normalized = new Vector3(
            raw.X / NeutralRef.X,
            raw.Y / NeutralRef.Y,
            raw.Z / NeutralRef.Z);

        var max = MathF.Max(normalized.X, MathF.Max(normalized.Y, normalized.Z));
        if (max <= 0f)
        {
            return Vector3.One;
        }

        return Vector3.Clamp(normalized / max, Vector3.Zero, Vector3.One);
    }

    /// <summary>
    /// Returns linear-light white-balance gains in (0, 1] for the given colour temperature.
    /// </summary>
    public static Vector3 ToLinearGains(int kelvin)
    {
        var rgb = ToRgbGains(kelvin);
        return new Vector3(
            (float)Srgb.ToLinearUnit(rgb.X),
            (float)Srgb.ToLinearUnit(rgb.Y),
            (float)Srgb.ToLinearUnit(rgb.Z));
    }

    private static Vector3 RawTannerHelland(int kelvin)
    {
        var temp = kelvin / 100.0;

        double r;
        double g;
        double b;

        if (temp <= 66.0)
        {
            r = 255.0;
            g = (99.4708025861 * Math.Log(temp)) - 161.1195681661;
        }
        else
        {
            r = 329.698727446 * Math.Pow(temp - 60.0, -0.1332047592);
            g = 288.1221695283 * Math.Pow(temp - 60.0, -0.0755148492);
        }

        if (temp >= 66.0)
        {
            b = 255.0;
        }
        else if (temp <= 19.0)
        {
            b = 0.0;
        }
        else
        {
            b = (138.5177312231 * Math.Log(temp - 10.0)) - 305.0447927307;
        }

        return new Vector3(
            (float)(Math.Clamp(r, 0.0, 255.0) / 255.0),
            (float)(Math.Clamp(g, 0.0, 255.0) / 255.0),
            (float)(Math.Clamp(b, 0.0, 255.0) / 255.0));
    }
}

using System.Numerics;
using Sparkie.Core.Color;

namespace Sparkie.Core.Lighting;

public sealed record LightingSwatch(string Name, Rgb Color, string? Subtitle = null, int? Kelvin = null);

public sealed record LightingScene(
    string Id,
    string Name,
    string Category,
    string Description,
    Rgb[] PreviewColors,
    Action<Span<Vector3>, double> RenderLinear,
    Action<Span<Vector3>, ReadOnlySpan<Vector2>, double, float> RenderSpatial);

/// <summary>
/// Curated white-temperature swatches, colour swatches, and 10 procedural OKLab-interpolated ambient scenes.
/// All scene renderers output linear RGB in [0, 1] and scale cleanly from 1-segment bulbs to high-density strips.
/// </summary>
public static class LightingScenes
{
    public static IReadOnlyList<LightingSwatch> WhiteSwatches { get; } =
    [
        KelvinSwatch("Candlelight", 2200),
        KelvinSwatch("Warm White", 2700),
        KelvinSwatch("Soft White", 3500),
        KelvinSwatch("Neutral", 4500),
        KelvinSwatch("Daylight", 6500),
        KelvinSwatch("Cool Ice", 8500),
    ];

    public static IReadOnlyList<LightingSwatch> ColorSwatches { get; } =
    [
        new("Coral", new Rgb(255, 118, 92)),
        new("Sunset", new Rgb(255, 158, 68)),
        new("Amber", new Rgb(255, 196, 64)),
        new("Mint", new Rgb(88, 232, 176)),
        new("Emerald", new Rgb(42, 208, 128)),
        new("Ocean", new Rgb(42, 168, 248)),
        new("Indigo", new Rgb(92, 108, 255)),
        new("Violet", new Rgb(172, 92, 255)),
        new("Rose", new Rgb(255, 88, 164)),
        new("Crimson", new Rgb(232, 48, 68)),
    ];

    private static readonly Rgb[] AuroraPalette = [new(18, 214, 148), new(32, 196, 224), new(104, 98, 244), new(46, 232, 168)];
    private static readonly Rgb[] SunsetPalette = [new(255, 194, 92), new(255, 112, 86), new(224, 68, 138), new(96, 72, 186)];
    private static readonly Rgb[] FireplacePalette = [new(255, 136, 36), new(242, 74, 18), new(184, 34, 12), new(255, 168, 58)];
    private static readonly Rgb[] OceanPalette = [new(18, 66, 176), new(24, 144, 232), new(68, 214, 212), new(22, 96, 204)];
    private static readonly Rgb[] CyberpunkPalette = [new(255, 42, 168), new(142, 44, 255), new(32, 224, 255), new(255, 64, 132)];
    private static readonly Rgb[] ForestPalette = [new(46, 168, 72), new(98, 204, 84), new(186, 212, 76), new(28, 124, 68)];
    private static readonly Rgb[] CandlePalette = [new(255, 152, 62), new(255, 174, 88), new(244, 132, 46), new(255, 164, 76)];
    private static readonly Rgb[] LavenderPalette = [new(146, 152, 255), new(196, 138, 255), new(244, 152, 214), new(126, 172, 248)];
    private static readonly Rgb[] EmberPalette = [new(212, 32, 24), new(255, 92, 28), new(255, 166, 48), new(148, 24, 28)];
    private static readonly Rgb[] RainbowPalette = [new(255, 72, 84), new(255, 186, 62), new(68, 224, 132), new(56, 168, 255), new(186, 86, 255)];

    private static readonly Vector3[] AuroraLab = ToLab(AuroraPalette);
    private static readonly Vector3[] SunsetLab = ToLab(SunsetPalette);
    private static readonly Vector3[] OceanLab = ToLab(OceanPalette);
    private static readonly Vector3[] CyberpunkLab = ToLab(CyberpunkPalette);
    private static readonly Vector3[] ForestLab = ToLab(ForestPalette);
    private static readonly Vector3[] LavenderLab = ToLab(LavenderPalette);
    private static readonly Vector3[] EmberLab = ToLab(EmberPalette);
    private static readonly Vector3[] RainbowLab = ToLab(RainbowPalette);

    private static readonly Vector3 HearthLowLab = OkLab.FromSrgb(ToUnit(new Rgb(164, 34, 10)));
    private static readonly Vector3 HearthMidLab = OkLab.FromSrgb(ToUnit(new Rgb(246, 88, 22)));
    private static readonly Vector3 HearthPeakLab = OkLab.FromSrgb(ToUnit(new Rgb(255, 176, 66)));

    private static readonly Vector3 CandleDimLab = OkLab.FromSrgb(ToUnit(new Rgb(232, 126, 42)));
    private static readonly Vector3 CandleBrightLab = OkLab.FromSrgb(ToUnit(new Rgb(255, 178, 92)));

    public static IReadOnlyList<LightingScene> All { get; } =
    [
        new("aurora", "Aurora", "Nature", "Flowing emerald, teal, cyan, and deep violet ribbons.", AuroraPalette,
            (dst, t) => RenderPaletteWave(dst, AuroraLab, t * 0.12, spatialCycles: 1.15),
            (dst, coords, t, angle) => RenderPaletteWaveSpatial(dst, coords, AuroraLab, t * 0.12, spatialCycles: 1.15, angle)),

        new("sunset", "Sunset", "Calm", "Warm peach melting into coral, rose, and indigo.", SunsetPalette,
            (dst, t) => RenderPaletteWave(dst, SunsetLab, t * 0.08, spatialCycles: 0.85),
            (dst, coords, t, angle) => RenderPaletteWaveSpatial(dst, coords, SunsetLab, t * 0.08, spatialCycles: 0.85, angle)),

        new("fireplace", "Fireplace", "Cozy", "Organic hearth embers with gentle warm amber flickers.", FireplacePalette,
            RenderFireplace,
            RenderFireplaceSpatial),

        new("ocean", "Ocean", "Nature", "Deep sapphire swells and rolling seafoam crests.", OceanPalette,
            (dst, t) => RenderOcean(dst, t),
            RenderOceanSpatial),

        new("cyberpunk", "Cyberpunk", "Vibrant", "Neon magenta, ultraviolet, and crisp electric cyan.", CyberpunkPalette,
            (dst, t) => RenderPaletteWave(dst, CyberpunkLab, t * 0.18, spatialCycles: 1.35),
            (dst, coords, t, angle) => RenderPaletteWaveSpatial(dst, coords, CyberpunkLab, t * 0.18, spatialCycles: 1.35, angle)),

        new("forest", "Forest", "Nature", "Sunlit canopy greens drifting over warm moss.", ForestPalette,
            (dst, t) => RenderPaletteWave(dst, ForestLab, t * 0.09, spatialCycles: 1.0),
            (dst, coords, t, angle) => RenderPaletteWaveSpatial(dst, coords, ForestLab, t * 0.09, spatialCycles: 1.0, angle)),

        new("candlelight", "Candlelight", "Cozy", "Soft, steady 2200K–2700K candlelight shimmer.", CandlePalette,
            RenderCandlelight,
            RenderCandlelightSpatial),

        new("lavender", "Lavender Dreams", "Calm", "Pastel periwinkle, lilac, and soft rose mist.", LavenderPalette,
            (dst, t) => RenderPaletteWave(dst, LavenderLab, t * 0.08, spatialCycles: 0.9),
            (dst, coords, t, angle) => RenderPaletteWaveSpatial(dst, coords, LavenderLab, t * 0.08, spatialCycles: 0.9, angle)),

        new("ember", "Northern Ember", "Vibrant", "Slow volcanic red, molten orange, and warm gold pulse.", EmberPalette,
            RenderEmber,
            RenderEmberSpatial),

        new("rainbow", "Rainbow Flow", "Vibrant", "Smooth spectrum wave gliding across all lights.", RainbowPalette,
            (dst, t) => RenderPaletteWave(dst, RainbowLab, t * 0.14, spatialCycles: 1.0),
            (dst, coords, t, angle) => RenderPaletteWaveSpatial(dst, coords, RainbowLab, t * 0.14, spatialCycles: 1.0, angle)),
    ];

    public static LightingScene Find(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var scene in All)
            {
                if (string.Equals(scene.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return scene;
                }
            }
        }

        return All[0];
    }

    private static LightingSwatch KelvinSwatch(string name, int kelvin)
    {
        var gains = ColorTemperature.ToRgbGains(kelvin);
        return new LightingSwatch(name, Rgb.FromUnit(gains.X, gains.Y, gains.Z), $"{kelvin}K", kelvin);
    }

    private static Vector3[] ToLab(Rgb[] palette)
    {
        var lab = new Vector3[palette.Length];
        for (var i = 0; i < palette.Length; i++)
        {
            lab[i] = OkLab.FromSrgb(ToUnit(palette[i]));
        }

        return lab;
    }

    private static Vector3 ToUnit(Rgb c) => new(c.R / 255f, c.G / 255f, c.B / 255f);

    private static void RenderPaletteWave(Span<Vector3> dst, Vector3[] labPalette, double phase, double spatialCycles)
    {
        var n = dst.Length;
        if (n == 0)
        {
            return;
        }

        var count = labPalette.Length;
        var denom = Math.Max(1, n);
        for (var i = 0; i < n; i++)
        {
            var u = n == 1 ? 0.0 : (double)i / denom * spatialCycles;
            var pos = (u + phase) % 1.0;
            if (pos < 0)
            {
                pos += 1.0;
            }

            var scaled = pos * count;
            var idx0 = (int)scaled % count;
            var idx1 = (idx0 + 1) % count;
            var frac = (float)(scaled - Math.Floor(scaled));
            // Smoothstep for silky transitions between palette stops.
            var blend = frac * frac * (3f - (2f * frac));
            var lab = Vector3.Lerp(labPalette[idx0], labPalette[idx1], blend);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderOcean(Span<Vector3> dst, double t)
    {
        var n = dst.Length;
        for (var i = 0; i < n; i++)
        {
            var x = n == 1 ? 0.0 : (double)i / n;
            var wave1 = 0.5 + (0.5 * Math.Sin((x * Math.Tau * 1.2) - (t * 0.85)));
            var wave2 = 0.5 + (0.5 * Math.Sin((x * Math.Tau * 2.1) + (t * 0.55) + 1.1));
            var mix = (0.65 * wave1) + (0.35 * wave2);
            var scaled = mix * (OceanLab.Length - 1);
            var idx = Math.Clamp((int)scaled, 0, OceanLab.Length - 2);
            var frac = (float)(scaled - idx);
            var lab = Vector3.Lerp(OceanLab[idx], OceanLab[idx + 1], frac);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderFireplace(Span<Vector3> dst, double t)
    {
        var n = dst.Length;
        for (var i = 0; i < n; i++)
        {
            var x = i * 1.37;
            // Multi-sine organic ember glow (calm, never harsh strobing).
            var flicker = 0.50
                + (0.24 * Math.Sin((t * 2.3) + x))
                + (0.16 * Math.Sin((t * 4.1) + (x * 1.9) + 0.7))
                + (0.10 * Math.Cos((t * 6.7) - (x * 0.8) + 2.1));
            var level = (float)Math.Clamp(flicker, 0.0, 1.0);
            var lab = level < 0.55f
                ? Vector3.Lerp(HearthLowLab, HearthMidLab, level / 0.55f)
                : Vector3.Lerp(HearthMidLab, HearthPeakLab, (level - 0.55f) / 0.45f);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderCandlelight(Span<Vector3> dst, double t)
    {
        var n = dst.Length;
        for (var i = 0; i < n; i++)
        {
            var x = i * 0.65;
            var shimmer = 0.55
                + (0.25 * Math.Sin((t * 1.6) + x))
                + (0.12 * Math.Sin((t * 3.1) + (x * 1.4) + 1.3))
                + (0.08 * Math.Cos((t * 4.9) + (x * 0.5)));
            var level = (float)Math.Clamp(shimmer, 0.0, 1.0);
            var lab = Vector3.Lerp(CandleDimLab, CandleBrightLab, level);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderEmber(Span<Vector3> dst, double t)
    {
        var n = dst.Length;
        for (var i = 0; i < n; i++)
        {
            var x = n == 1 ? 0.0 : (double)i / n;
            var breath = 0.5 + (0.5 * Math.Sin((t * 0.7) + (x * Math.Tau * 0.75)));
            var ripple = 0.5 + (0.5 * Math.Sin((t * 1.3) - (x * Math.Tau * 1.5)));
            var pos = (0.7 * breath) + (0.3 * ripple);
            var scaled = pos * (EmberLab.Length - 1);
            var idx = Math.Clamp((int)scaled, 0, EmberLab.Length - 2);
            var frac = (float)(scaled - idx);
            var lab = Vector3.Lerp(EmberLab[idx], EmberLab[idx + 1], frac);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static (double DirX, double DirY) FlowVector(float angleRadians)
    {
        var angle = float.IsFinite(angleRadians) ? (double)angleRadians : 0.0;
        return (Math.Cos(angle), Math.Sin(angle));
    }

    private static (double X, double Y) SafeCoord(ReadOnlySpan<Vector2> coords, int index, int count)
    {
        if (index < coords.Length)
        {
            var c = coords[index];
            var x = float.IsFinite(c.X) ? (double)c.X : 0.5;
            var y = float.IsFinite(c.Y) ? (double)c.Y : 0.5;
            return (x, y);
        }

        return (count <= 1 ? 0.5 : (index + 0.5) / count, 0.5);
    }

    private static void RenderPaletteWaveSpatial(
        Span<Vector3> dst,
        ReadOnlySpan<Vector2> coords,
        Vector3[] labPalette,
        double phase,
        double spatialCycles,
        float angleRadians)
    {
        var n = dst.Length;
        if (n == 0)
        {
            return;
        }

        var count = labPalette.Length;
        var (dirX, dirY) = FlowVector(angleRadians);
        for (var i = 0; i < n; i++)
        {
            var (cx, cy) = SafeCoord(coords, i, n);
            var proj = (cx * dirX) + (cy * dirY);
            var u = proj * spatialCycles;
            var pos = (u - phase) % 1.0;
            if (pos < 0)
            {
                pos += 1.0;
            }

            var scaled = pos * count;
            var idx0 = (int)scaled % count;
            var idx1 = (idx0 + 1) % count;
            var frac = (float)(scaled - Math.Floor(scaled));
            var blend = frac * frac * (3f - (2f * frac));
            var lab = Vector3.Lerp(labPalette[idx0], labPalette[idx1], blend);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderOceanSpatial(Span<Vector3> dst, ReadOnlySpan<Vector2> coords, double t, float angleRadians)
    {
        var n = dst.Length;
        var (dirX, dirY) = FlowVector(angleRadians);
        for (var i = 0; i < n; i++)
        {
            var (cx, cy) = SafeCoord(coords, i, n);
            var proj = (cx * dirX) + (cy * dirY);
            var wave1 = 0.5 + (0.5 * Math.Sin((proj * Math.Tau * 1.2) - (t * 0.85)));
            var wave2 = 0.5 + (0.5 * Math.Sin((proj * Math.Tau * 2.1) + (t * 0.55) + 1.1));
            var mix = (0.65 * wave1) + (0.35 * wave2);
            var scaled = mix * (OceanLab.Length - 1);
            var idx = Math.Clamp((int)scaled, 0, OceanLab.Length - 2);
            var frac = (float)(scaled - idx);
            var lab = Vector3.Lerp(OceanLab[idx], OceanLab[idx + 1], frac);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderFireplaceSpatial(Span<Vector3> dst, ReadOnlySpan<Vector2> coords, double t, float angleRadians)
    {
        var n = dst.Length;
        var (dirX, dirY) = FlowVector(angleRadians);
        for (var i = 0; i < n; i++)
        {
            var (cx, cy) = SafeCoord(coords, i, n);
            var u = (cx * dirX) + (cy * dirY);
            var v = (-cx * dirY) + (cy * dirX);
            var h1 = (u * 5.37) + (v * 3.19);
            var h2 = (u * 9.13) - (v * 6.41) + 0.7;
            var h3 = (u * 4.21) + (v * 8.73) + 2.1;
            var flicker = 0.50
                + (0.24 * Math.Sin((t * 2.3) - h1))
                + (0.16 * Math.Sin((t * 4.1) - h2))
                + (0.10 * Math.Cos((t * 6.7) + h3));
            var level = (float)Math.Clamp(flicker, 0.0, 1.0);
            var lab = level < 0.55f
                ? Vector3.Lerp(HearthLowLab, HearthMidLab, level / 0.55f)
                : Vector3.Lerp(HearthMidLab, HearthPeakLab, (level - 0.55f) / 0.45f);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderCandlelightSpatial(Span<Vector3> dst, ReadOnlySpan<Vector2> coords, double t, float angleRadians)
    {
        var n = dst.Length;
        var (dirX, dirY) = FlowVector(angleRadians);
        for (var i = 0; i < n; i++)
        {
            var (cx, cy) = SafeCoord(coords, i, n);
            var u = (cx * dirX) + (cy * dirY);
            var v = (-cx * dirY) + (cy * dirX);
            var h1 = (u * 4.15) + (v * 2.83);
            var h2 = (u * 6.71) - (v * 4.97) + 1.3;
            var h3 = (u * 3.29) + (v * 5.61);
            var shimmer = 0.55
                + (0.25 * Math.Sin((t * 1.6) - h1))
                + (0.12 * Math.Sin((t * 3.1) - h2))
                + (0.08 * Math.Cos((t * 4.9) + h3));
            var level = (float)Math.Clamp(shimmer, 0.0, 1.0);
            var lab = Vector3.Lerp(CandleDimLab, CandleBrightLab, level);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }

    private static void RenderEmberSpatial(Span<Vector3> dst, ReadOnlySpan<Vector2> coords, double t, float angleRadians)
    {
        var n = dst.Length;
        var (dirX, dirY) = FlowVector(angleRadians);
        for (var i = 0; i < n; i++)
        {
            var (cx, cy) = SafeCoord(coords, i, n);
            var u = (cx * dirX) + (cy * dirY);
            var v = (-cx * dirY) + (cy * dirX);
            var h1 = (u * Math.Tau * 0.75) + (v * Math.Tau * 0.43);
            var h2 = (u * Math.Tau * 1.5) - (v * Math.Tau * 0.87) + 0.5;
            var breath = 0.5 + (0.5 * Math.Sin((t * 0.7) - h1));
            var ripple = 0.5 + (0.5 * Math.Sin((t * 1.3) + h2));
            var pos = (0.7 * breath) + (0.3 * ripple);
            var scaled = pos * (EmberLab.Length - 1);
            var idx = Math.Clamp((int)scaled, 0, EmberLab.Length - 2);
            var frac = (float)(scaled - idx);
            var lab = Vector3.Lerp(EmberLab[idx], EmberLab[idx + 1], frac);
            dst[i] = OkLab.ToLinearGamut(lab);
        }
    }
}

using System.Numerics;
using Sparkie.Core.Color;

namespace Sparkie.Core.Lighting;

public sealed record LightingGradientPreset(string Id, string Name, GradientStop[] Stops);

/// <summary>
/// Curated static gradient presets and zero-allocation OKLab multi-stop gradient renderers.
/// Outputs linear RGB in [0, 1] for both per-device linear strips and 2D room-wide spatial projections.
/// </summary>
public static class LightingGradients
{
    public static IReadOnlyList<LightingGradientPreset> Presets { get; } =
    [
        new("sunset-glow", "Sunset Glow",
        [
            new(0.0, new Rgb(255, 107, 74)),
            new(0.5, new Rgb(224, 68, 138)),
            new(1.0, new Rgb(49, 46, 129)),
        ]),
        new("aurora-mist", "Aurora Mist",
        [
            new(0.0, new Rgb(16, 185, 129)),
            new(0.5, new Rgb(6, 182, 212)),
            new(1.0, new Rgb(99, 102, 241)),
        ]),
        new("cyber-neon", "Cyber Neon",
        [
            new(0.0, new Rgb(236, 72, 153)),
            new(0.5, new Rgb(139, 92, 246)),
            new(1.0, new Rgb(6, 182, 212)),
        ]),
        new("warm-dusk", "Warm Dusk",
        [
            new(0.0, new Rgb(245, 158, 11)),
            new(0.5, new Rgb(234, 88, 12)),
            new(1.0, new Rgb(124, 45, 18)),
        ]),
        new("ocean-depth", "Ocean Depth",
        [
            new(0.0, new Rgb(56, 189, 248)),
            new(0.5, new Rgb(2, 132, 199)),
            new(1.0, new Rgb(30, 58, 138)),
        ]),
        new("forest-canopy", "Forest Canopy",
        [
            new(0.0, new Rgb(132, 204, 22)),
            new(0.5, new Rgb(22, 163, 74)),
            new(1.0, new Rgb(6, 78, 59)),
        ]),
    ];

    /// <summary>
    /// Renders a static gradient linearly across <paramref name="dst"/> segments (0..1).
    /// Single-segment devices sample the midpoint (0.5).
    /// </summary>
    public static void RenderLinear(Span<Vector3> dst, ReadOnlySpan<GradientStop> stops)
    {
        var n = dst.Length;
        if (n == 0)
        {
            return;
        }

        Span<double> positions = stackalloc double[LightingSettings.MaxGradientStops];
        Span<Vector3> labStops = stackalloc Vector3[LightingSettings.MaxGradientStops];
        var count = PrepareStops(stops, positions, labStops);

        if (n == 1)
        {
            dst[0] = SampleLinear(positions[..count], labStops[..count], 0.5);
            return;
        }

        var denom = n - 1.0;
        for (var i = 0; i < n; i++)
        {
            dst[i] = SampleLinear(positions[..count], labStops[..count], i / denom);
        }
    }

    /// <summary>
    /// Projects a static gradient across 2D room-layout coordinates along <paramref name="angleRadians"/>.
    /// </summary>
    public static void RenderSpatial(
        Span<Vector3> dst,
        ReadOnlySpan<Vector2> coords,
        ReadOnlySpan<GradientStop> stops,
        float angleRadians)
    {
        var n = dst.Length;
        if (n == 0)
        {
            return;
        }

        Span<double> positions = stackalloc double[LightingSettings.MaxGradientStops];
        Span<Vector3> labStops = stackalloc Vector3[LightingSettings.MaxGradientStops];
        var count = PrepareStops(stops, positions, labStops);

        var angle = float.IsFinite(angleRadians) ? (double)angleRadians : 0.0;
        var dirX = Math.Cos(angle);
        var dirY = Math.Sin(angle);
        var span = Math.Abs(dirX) + Math.Abs(dirY);
        var invSpan = span > 1e-9 ? 1.0 / span : 1.0;
        var flow = new SpatialFlow(coords, n, angleRadians);

        for (var i = 0; i < n; i++)
        {
            var (cx, cy) = flow.SafeCoord(i);
            var proj = ((cx - 0.5) * dirX) + ((cy - 0.5) * dirY);
            var t = Math.Clamp(0.5 + (proj * invSpan), 0.0, 1.0);
            dst[i] = SampleLinear(positions[..count], labStops[..count], t);
        }
    }

    /// <summary>Samples the OKLab-interpolated linear RGB colour in [0, 1] at normalized <paramref name="position"/> in [0, 1].</summary>
    public static Vector3 SampleLinearRgb(ReadOnlySpan<GradientStop> stops, double position)
    {
        Span<double> positions = stackalloc double[LightingSettings.MaxGradientStops];
        Span<Vector3> labStops = stackalloc Vector3[LightingSettings.MaxGradientStops];
        var count = PrepareStops(stops, positions, labStops);
        return SampleLinear(positions[..count], labStops[..count], position);
    }

    /// <summary>Samples the OKLab-interpolated sRGB colour at normalized <paramref name="position"/> in [0, 1].</summary>
    public static Rgb SampleSrgb(ReadOnlySpan<GradientStop> stops, double position) =>
        LinearToSrgb(SampleLinearRgb(stops, position));
    }

    /// <summary>
    /// Samples OKLab-interpolated sRGB colours uniformly across [0, 1] into <paramref name="dst"/>,
    /// preparing the OKLab stop table once for the entire batch.
    /// Single-element destinations sample the midpoint (0.5).
    /// </summary>
    public static void SampleSrgb(ReadOnlySpan<GradientStop> stops, Span<Rgb> dst)
    {
        var n = dst.Length;
        if (n == 0)
        {
            return;
        }

        Span<double> positions = stackalloc double[LightingSettings.MaxGradientStops];
        Span<Vector3> labStops = stackalloc Vector3[LightingSettings.MaxGradientStops];
        var count = PrepareStops(stops, positions, labStops);
        var posSlice = positions[..count];
        var labSlice = labStops[..count];

        if (n == 1)
        {
            dst[0] = LinearToSrgb(SampleLinear(posSlice, labSlice, 0.5));
            return;
        }

        var denom = (double)(n - 1);
        for (var i = 0; i < n; i++)
        {
            dst[i] = LinearToSrgb(SampleLinear(posSlice, labSlice, i / denom));
        }
    }

    private static Rgb LinearToSrgb(Vector3 linear) => Rgb.FromUnit(
        Srgb.FromLinearUnit(linear.X),
        Srgb.FromLinearUnit(linear.Y),
        Srgb.FromLinearUnit(linear.Z));

    private static int PrepareStops(ReadOnlySpan<GradientStop> raw, Span<double> positions, Span<Vector3> labStops)
    {
        if (raw.IsEmpty)
        {
            positions[0] = 0.0;
            labStops[0] = ToLab(new Rgb(255, 107, 74));
            positions[1] = 1.0;
            labStops[1] = ToLab(new Rgb(49, 46, 129));
            return 2;
        }

        if (raw.Length == 1)
        {
            var lab = ToLab(raw[0].Color);
            positions[0] = 0.0;
            labStops[0] = lab;
            positions[1] = 1.0;
            labStops[1] = lab;
            return 2;
        }

        var count = Math.Min(raw.Length, LightingSettings.MaxGradientStops);
        for (var i = 0; i < count; i++)
        {
            var fallbackPos = (double)i / (count - 1);
            var pos = double.IsFinite(raw[i].Position) ? Math.Clamp(raw[i].Position, 0.0, 1.0) : fallbackPos;
            var lab = ToLab(raw[i].Color);

            // Insertion sort into stackalloc buffers (count <= 8).
            var insertAt = i;
            while (insertAt > 0 && positions[insertAt - 1] > pos)
            {
                positions[insertAt] = positions[insertAt - 1];
                labStops[insertAt] = labStops[insertAt - 1];
                insertAt--;
            }

            positions[insertAt] = pos;
            labStops[insertAt] = lab;
        }

        return count;
    }

    private static Vector3 SampleLinear(ReadOnlySpan<double> positions, ReadOnlySpan<Vector3> labStops, double position)
    {
        var t = double.IsFinite(position) ? Math.Clamp(position, 0.0, 1.0) : 0.5;
        if (t <= positions[0])
        {
            return OkLab.ToLinearGamut(labStops[0]);
        }

        var last = positions.Length - 1;
        if (t >= positions[last])
        {
            return OkLab.ToLinearGamut(labStops[last]);
        }

        for (var i = 0; i < last; i++)
        {
            var p0 = positions[i];
            var p1 = positions[i + 1];
            if (t <= p1)
            {
                var span = p1 - p0;
                var frac = span > 1e-9 ? (float)((t - p0) / span) : 0f;
                var lab = Vector3.Lerp(labStops[i], labStops[i + 1], frac);
                return OkLab.ToLinearGamut(lab);
            }
        }

        return OkLab.ToLinearGamut(labStops[last]);
    }

    private static Vector3 ToLab(Rgb c) => OkLab.FromSrgb(new Vector3(c.R / 255f, c.G / 255f, c.B / 255f));
}

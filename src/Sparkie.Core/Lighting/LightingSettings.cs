using Sparkie.Core.Color;

namespace Sparkie.Core.Lighting;

public enum LightingMode
{
    /// <summary>Follows the live screen (default).</summary>
    ScreenSync,

    /// <summary>Sets every enabled light to one steady colour and brightness.</summary>
    SolidColor,

    /// <summary>Renders a static multi-stop OKLab gradient across each light or room.</summary>
    Gradient,

    /// <summary>Runs an animated preset scene with smooth OKLab effects.</summary>
    Scene,
}

/// <summary>A positioned colour stop along a static ambient gradient (position in 0..1).</summary>
public readonly record struct GradientStop(double Position, Rgb Color);

/// <summary>Generic ambient lighting settings (solid colour, white temperature, static gradients, brightness, and animated scenes).</summary>
public sealed class LightingSettings
{
    public const double MinBrightness = 0.05;
    public const double MaxBrightness = 1.0;
    public const double MinSceneSpeed = 0.25;
    public const double MaxSceneSpeed = 2.5;
    public const int MinKelvin = 2000;
    public const int MaxKelvin = 9000;
    public const int MinGradientStops = 2;
    public const int MaxGradientStops = 8;

    public LightingMode Mode { get; set; } = LightingMode.ScreenSync;

    public Rgb SolidColor { get; set; } = new(255, 168, 92);

    /// <summary>Optional white colour temperature in Kelvin (2000..9000) when SolidColor represents a white temperature; null for RGB colours.</summary>
    public int? SolidKelvin { get; set; }

    /// <summary>Master brightness for generic lighting, 0.05..1.0.</summary>
    public double Brightness { get; set; } = 0.85;

    /// <summary>Ordered colour stops (2..8) for <see cref="LightingMode.Gradient"/>.</summary>
    public List<GradientStop> GradientStops { get; set; } = CreateDefaultGradientStops();

    /// <summary>When true, static gradients project across each light's 2D room layout instead of stretching along each device.</summary>
    public bool GradientSpatial { get; set; } = true;

    /// <summary>Spatial gradient direction in degrees (0..360, where 0 is left-to-right).</summary>
    public double GradientAngleDegrees { get; set; }

    public string SceneId { get; set; } = "aurora";

    /// <summary>Animation speed multiplier for scenes, 0.25..2.5.</summary>
    public double SceneSpeed { get; set; } = 1.0;

    /// <summary>When true, animated scenes project across each light's 2D screen-region layout.</summary>
    public bool SpatialScenes { get; set; } = true;

    /// <summary>Wave flow direction in degrees (0..360, where 0 is left-to-right).</summary>
    public double SceneDirectionDegrees { get; set; }

    public static List<GradientStop> CreateDefaultGradientStops() =>
    [
        new(0.0, new Rgb(255, 107, 74)),
        new(1.0, new Rgb(49, 46, 129)),
    ];

    /// <summary>
    /// Returns a normalized copy of <paramref name="stops"/> clamped to 2..8 stops with finite positions in [0, 1] sorted ascending.
    /// </summary>
    public static List<GradientStop> NormalizeGradientStops(List<GradientStop>? stops)
    {
        if (stops is null || stops.Count == 0)
        {
            return CreateDefaultGradientStops();
        }

        if (stops.Count == 1)
        {
            var only = stops[0].Color;
            return [new(0.0, only), new(1.0, only)];
        }

        var count = Math.Min(stops.Count, MaxGradientStops);
        var normalized = new List<GradientStop>(count);
        for (var i = 0; i < count; i++)
        {
            var stop = stops[i];
            var fallbackPos = count > 1 ? (double)i / (count - 1) : 0.0;
            var pos = double.IsFinite(stop.Position) ? Math.Clamp(stop.Position, 0.0, 1.0) : fallbackPos;
            normalized.Add(new GradientStop(pos, stop.Color));
        }

        normalized.Sort(static (a, b) => a.Position.CompareTo(b.Position));
        return normalized;
    }

    public LightingSettings Clone()
    {
        var copy = (LightingSettings)MemberwiseClone();
        copy.GradientStops = GradientStops is { Count: > 0 }
            ? [.. GradientStops]
            : CreateDefaultGradientStops();
        return copy;
    }

    /// <summary>
    /// Returns true when <paramref name="other"/> has the same lighting mode and identical settings for that mode.
    /// </summary>
    public bool MatchesForActiveMode(LightingSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Mode != other.Mode)
        {
            return false;
        }

        return Mode switch
        {
            LightingMode.ScreenSync => true,
            LightingMode.SolidColor =>
                SolidColor == other.SolidColor &&
                SolidKelvin == other.SolidKelvin &&
                Math.Abs(Brightness - other.Brightness) <= 1e-6,
            LightingMode.Gradient =>
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                GradientSpatial == other.GradientSpatial &&
                (!GradientSpatial || Math.Abs(GradientAngleDegrees - other.GradientAngleDegrees) <= 1e-6) &&
                GradientStopsMatch(GradientStops, other.GradientStops),
            LightingMode.Scene =>
                string.Equals(LightingScenes.Find(SceneId).Id, LightingScenes.Find(other.SceneId).Id, StringComparison.Ordinal) &&
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                Math.Abs(SceneSpeed - other.SceneSpeed) <= 1e-6 &&
                SpatialScenes == other.SpatialScenes &&
                (!SpatialScenes || Math.Abs(SceneDirectionDegrees - other.SceneDirectionDegrees) <= 1e-6),
            _ => true,
        };
    }

    /// <summary>
    /// Returns true when <paramref name="a"/> and <paramref name="b"/> normalize to identical gradient stop colours and positions.
    /// </summary>
    public static bool GradientStopsMatch(List<GradientStop>? a, List<GradientStop>? b)
    {
        var left = NormalizeGradientStops(a);
        var right = NormalizeGradientStops(b);
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Color != right[i].Color || Math.Abs(left[i].Position - right[i].Position) > 1e-6)
            {
                return false;
            }
        }

        return true;
    }
}

using Sparkie.Core.Color;

namespace Sparkie.Core.Lighting;

public enum LightingMode
{
    /// <summary>Follows the live screen (default).</summary>
    ScreenSync,

    /// <summary>Sets every enabled light to one steady colour and brightness.</summary>
    SolidColor,

    /// <summary>Runs an animated preset scene with smooth OKLab effects.</summary>
    Scene,
}

/// <summary>Generic ambient lighting settings (solid colour, white temperature, brightness, and animated scenes).</summary>
public sealed class LightingSettings
{
    public const double MinBrightness = 0.05;
    public const double MaxBrightness = 1.0;
    public const double MinSceneSpeed = 0.25;
    public const double MaxSceneSpeed = 2.5;
    public const int MinKelvin = 2000;
    public const int MaxKelvin = 9000;

    public LightingMode Mode { get; set; } = LightingMode.ScreenSync;

    public Rgb SolidColor { get; set; } = new(255, 168, 92);

    /// <summary>Optional white colour temperature in Kelvin (2000..9000) when SolidColor represents a white temperature; null for RGB colours.</summary>
    public int? SolidKelvin { get; set; }

    /// <summary>Master brightness for generic lighting, 0.05..1.0.</summary>
    public double Brightness { get; set; } = 0.85;

    public string SceneId { get; set; } = "aurora";

    /// <summary>Animation speed multiplier for scenes, 0.25..2.5.</summary>
    public double SceneSpeed { get; set; } = 1.0;

    /// <summary>When true, animated scenes project across each light's 2D screen-region layout.</summary>
    public bool SpatialScenes { get; set; } = true;

    /// <summary>Wave flow direction in degrees (0..360, where 0 is left-to-right).</summary>
    public double SceneDirectionDegrees { get; set; }

    public LightingSettings Clone() => (LightingSettings)MemberwiseClone();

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
            LightingMode.Scene =>
                string.Equals(LightingScenes.Find(SceneId).Id, LightingScenes.Find(other.SceneId).Id, StringComparison.Ordinal) &&
                Math.Abs(Brightness - other.Brightness) <= 1e-6 &&
                Math.Abs(SceneSpeed - other.SceneSpeed) <= 1e-6 &&
                SpatialScenes == other.SpatialScenes &&
                (!SpatialScenes || Math.Abs(SceneDirectionDegrees - other.SceneDirectionDegrees) <= 1e-6),
            _ => true,
        };
    }
}

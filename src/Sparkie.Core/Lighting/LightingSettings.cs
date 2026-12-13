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

    public LightingMode Mode { get; set; } = LightingMode.ScreenSync;

    public Rgb SolidColor { get; set; } = new(255, 168, 92);

    /// <summary>Master brightness for generic lighting, 0.05..1.0.</summary>
    public double Brightness { get; set; } = 0.85;

    public string SceneId { get; set; } = "aurora";

    /// <summary>Animation speed multiplier for scenes, 0.25..2.5.</summary>
    public double SceneSpeed { get; set; } = 1.0;

    public LightingSettings Clone() => (LightingSettings)MemberwiseClone();
}

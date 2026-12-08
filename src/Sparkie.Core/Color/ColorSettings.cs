namespace Sparkie.Core.Color;

/// <summary>Global colour correction applied to every zone before it is sent to a light.</summary>
public sealed class ColorSettings
{
    /// <summary>Saturation multiplier. LEDs look washed out next to a monitor, so a mild boost helps.</summary>
    public double Saturation { get; set; } = 1.25;

    /// <summary>Output gamma: out = in^Gamma. Values above 1 deepen colours and darken dim areas.</summary>
    public double Gamma { get; set; } = 1.2;

    /// <summary>Global brightness multiplier, 0..1.</summary>
    public double Brightness { get; set; } = 1.0;

    /// <summary>Zones whose brightest channel is below this (0..255) are treated as black, with a soft-knee ramp above it.</summary>
    public int BlackThreshold { get; set; } = 10;

    /// <summary>Optional minimum ambient backlight floor (0.0..0.25); 0 turns black zones completely off.</summary>
    public float MinBrightness { get; set; } = 0.0f;

    /// <summary>
    /// Govee-style relative brightness boost (0.0..1.0): lifts dim and midtone screen colours toward vivid output
    /// while preserving hue and keeping pure black off. 0.0 is faithful to screen brightness.
    /// </summary>
    public float RelativeBrightness { get; set; } = 0.0f;

    /// <summary>Smoothing time constant in milliseconds; 0 disables smoothing.</summary>
    public double SmoothingMs { get; set; } = 90;

    /// <summary>When true, uses a vector-coupled One-Euro adaptive filter; when false, uses fixed-tau EMA.</summary>
    public bool AdaptiveSmoothing { get; set; } = true;

    /// <summary>Changes larger than this (0..255, max channel) skip smoothing so cuts and flashes stay snappy.</summary>
    public int FastChangeThreshold { get; set; } = 110;

    public ColorSettings Clone() => (ColorSettings)MemberwiseClone();
}

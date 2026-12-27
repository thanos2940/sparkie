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
    public float MinBrightness { get; set; }

    /// <summary>
    /// Govee-style relative brightness boost (0.0..1.0): lifts dim and midtone screen colours toward vivid output
    /// while preserving hue and keeping pure black off. 0.0 is faithful to screen brightness.
    /// </summary>
    public float RelativeBrightness { get; set; }

    /// <summary>Smoothing time constant in milliseconds; 0 disables smoothing.</summary>
    public double SmoothingMs { get; set; } = 90;

    /// <summary>When true, uses a vector-coupled One-Euro adaptive filter; when false, uses fixed-tau EMA.</summary>
    public bool AdaptiveSmoothing { get; set; } = true;

    /// <summary>Changes larger than this (0..255, max channel) skip smoothing so cuts and flashes stay snappy.</summary>
    public int FastChangeThreshold { get; set; } = 110;

    /// <summary>
    /// <see cref="TransitionStyle.Responsive"/> follows the screen closely (adaptive smoothing, instant scene cuts);
    /// <see cref="TransitionStyle.Blend"/> fades every change smoothly over <see cref="SmoothingMs"/>, like Govee.
    /// </summary>
    public TransitionStyle Transition { get; set; } = TransitionStyle.Responsive;

    /// <summary>
    /// With <see cref="TransitionStyle.Blend"/>: screen colour changes smaller than this perceptual distance (OKLab ΔE,
    /// 0..<see cref="MaxBlendDeadband"/>; 0.02 is just noticeable) don't start a new fade, so video noise and small
    /// motion don't keep the lights wobbling. 0 follows every change.
    /// </summary>
    public float BlendDeadband { get; set; } = DefaultBlendDeadband;

    public const float DefaultBlendDeadband = 0.02f;

    public const float MaxBlendDeadband = 0.15f;

    /// <summary>Canonical default strength used when turning on Adapt to the scene from off.</summary>
    public const float DefaultSceneAdaptation = 0.5f;

    /// <summary>How each screen zone selects its colour (Faithful / Balanced / Vivid).</summary>
    public ColorExtractionMode ExtractionMode { get; set; } = ColorExtractionMode.Faithful;

    /// <summary>
    /// Scene-adaptive dark-scene lift and bright-desktop attenuation strength (0..1).
    /// 0 disables scene adaptation (legacy behaviour).
    /// </summary>
    public float SceneAdaptation { get; set; }

    /// <summary>
    /// Cusp-aware LED vibrance boost (0..1): enriches dull/pastel colours without clipping vivid primaries.
    /// </summary>
    public float Vibrance { get; set; }

    /// <summary>
    /// Temporary blend-speed boost on detected full-frame scene cuts (0..1, active in Blend transition style).
    /// </summary>
    public float SceneCutBoost { get; set; }

    /// <summary>Weight given to saturated/chromatic pixels when sampling screen zones (0..1).</summary>
    public float ChromaWeight { get; set; } = 0.35f;

    /// <summary>Spatial smoothing strength across adjacent segments in OKLab (0..1).</summary>
    public float SpatialBlend { get; set; } = 0.25f;

    /// <summary>Fraction of screen edge inset to avoid black letterbox/bezel borders (0..0.10).</summary>
    public float EdgeInset { get; set; } = 0.02f;

    /// <summary>When true, Blend mode decouples OKLab lightness and chroma damping to soften sudden brightness spikes.</summary>
    public bool EyeComfortDamping { get; set; } = true;

    /// <summary>
    /// <see cref="SyncMode.Part"/>: each segment follows the screen area mapped to it. <see cref="SyncMode.All"/>: every
    /// segment of every light shows the average colour of the whole screen.
    /// </summary>
    public SyncMode SyncMode { get; set; } = SyncMode.Part;

    /// <summary>Restores default values for the advanced colour tuning fields while keeping Live sync settings unchanged.</summary>
    public void ResetAdvancedDefaults()
    {
        var defaults = new ColorSettings();
        Gamma = defaults.Gamma;
        BlackThreshold = defaults.BlackThreshold;
        MinBrightness = defaults.MinBrightness;
        FastChangeThreshold = defaults.FastChangeThreshold;
        ChromaWeight = defaults.ChromaWeight;
        SpatialBlend = defaults.SpatialBlend;
        EdgeInset = defaults.EdgeInset;
        AdaptiveSmoothing = defaults.AdaptiveSmoothing;
        EyeComfortDamping = defaults.EyeComfortDamping;
        Vibrance = defaults.Vibrance;
        SceneCutBoost = defaults.SceneCutBoost;
    }

    public ColorSettings Clone() => (ColorSettings)MemberwiseClone();
}

namespace Sparkie.Core.Color;

public enum SyncPresetKind
{
    Custom,
    Movie,
    Game,
    Relax,
    Accurate,
}

public sealed record SyncPreset(
    SyncPresetKind Kind,
    string Name,
    string Description,
    Action<ColorSettings> Apply);

public static class SyncPresets
{
    public static IReadOnlyList<SyncPreset> All { get; } =
    [
        new SyncPreset(
            SyncPresetKind.Movie,
            "Movie",
            "Smooth cinema transitions with scene-adaptive dark lift, balanced colour extraction, and gentle spatial blending.",
            s =>
            {
                s.ExtractionMode = ColorExtractionMode.Balanced;
                s.SceneAdaptation = 0.60f;
                s.Vibrance = 0.25f;
                s.SceneCutBoost = 0.50f;
                s.Transition = TransitionStyle.Blend;
                s.SmoothingMs = 200;
                s.BlendDeadband = 0.025f;
                s.EyeComfortDamping = true;
                s.Saturation = 1.25;
                s.Gamma = 1.2;
                s.RelativeBrightness = 0.35f;
                s.ChromaWeight = 0.0f;
                s.SpatialBlend = 0.35f;
                s.EdgeInset = 0.02f;
                s.MinBrightness = 0.02f;
                s.BlackThreshold = 10;
            }),
        new SyncPreset(
            SyncPresetKind.Game,
            "Game",
            "Fast, punchy colour response with vivid accent extraction, high LED vibrance, and crisp zone separation.",
            s =>
            {
                s.ExtractionMode = ColorExtractionMode.Vivid;
                s.SceneAdaptation = 0.25f;
                s.Vibrance = 0.50f;
                s.SceneCutBoost = 0.0f;
                s.Transition = TransitionStyle.Responsive;
                s.SmoothingMs = 90;
                s.BlendDeadband = 0.015f;
                s.EyeComfortDamping = false;
                s.Saturation = 1.35;
                s.Gamma = 1.15;
                s.RelativeBrightness = 0.25f;
                s.ChromaWeight = 0.0f;
                s.SpatialBlend = 0.20f;
                s.EdgeInset = 0.02f;
                s.MinBrightness = 0.0f;
                s.BlackThreshold = 8;
            }),
        new SyncPreset(
            SyncPresetKind.Relax,
            "Relax",
            "Calm, ambient washes with balanced colours, gentle scene adaptation, and soft eye-comfort damping.",
            s =>
            {
                s.ExtractionMode = ColorExtractionMode.Balanced;
                s.SceneAdaptation = 0.40f;
                s.Vibrance = 0.15f;
                s.SceneCutBoost = 0.0f;
                s.Transition = TransitionStyle.Blend;
                s.SmoothingMs = 380;
                s.BlendDeadband = 0.04f;
                s.EyeComfortDamping = true;
                s.Saturation = 1.15;
                s.Gamma = 1.2;
                s.RelativeBrightness = 0.30f;
                s.ChromaWeight = 0.0f;
                s.SpatialBlend = 0.50f;
                s.EdgeInset = 0.03f;
                s.MinBrightness = 0.04f;
                s.BlackThreshold = 10;
            }),
        new SyncPreset(
            SyncPresetKind.Accurate,
            "Accurate",
            "Reference-faithful colours with neutral tone curve and minimal processing.",
            s =>
            {
                s.ExtractionMode = ColorExtractionMode.Faithful;
                s.SceneAdaptation = 0.0f;
                s.Vibrance = 0.0f;
                s.SceneCutBoost = 0.0f;
                s.Transition = TransitionStyle.Blend;
                s.SmoothingMs = 120;
                s.BlendDeadband = 0.01f;
                s.EyeComfortDamping = false;
                s.Saturation = 1.0;
                s.Gamma = 1.0;
                s.RelativeBrightness = 0.0f;
                s.ChromaWeight = 0.0f;
                s.SpatialBlend = 0.0f;
                s.EdgeInset = 0.0f;
                s.MinBrightness = 0.0f;
                s.BlackThreshold = 6;
            }),
    ];

    private static readonly (SyncPresetKind Kind, ColorSettings Settings)[] PresetSnapshots = BuildSnapshots();

    private static readonly (SyncPresetKind Kind, ColorSettings Settings)[] LegacyV050Snapshots = BuildLegacyV050Snapshots();

    public static void Apply(ColorSettings settings, SyncPresetKind kind)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (kind == SyncPresetKind.Custom)
        {
            return;
        }

        foreach (var preset in All)
        {
            if (preset.Kind == kind)
            {
                preset.Apply(settings);
                return;
            }
        }
    }

    public static SyncPresetKind Detect(ColorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        foreach (var (kind, snapshot) in PresetSnapshots)
        {
            if (Matches(settings, snapshot))
            {
                return kind;
            }
        }

        return SyncPresetKind.Custom;
    }

    /// <summary>
    /// Upgrades an untouched v0.5.0 preset snapshot (whose new Pillar 2 fields defaulted to zero on JSON load)
    /// to the corresponding updated preset so existing users do not silently drift into <see cref="SyncPresetKind.Custom"/>.
    /// </summary>
    internal static bool TryMigrateLegacyPreset(ColorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.ExtractionMode != ColorExtractionMode.Faithful ||
            settings.SceneAdaptation != 0f ||
            settings.Vibrance != 0f ||
            settings.SceneCutBoost != 0f)
        {
            return false;
        }

        foreach (var (kind, legacy) in LegacyV050Snapshots)
        {
            if (MatchesLegacyFields(settings, legacy))
            {
                Apply(settings, kind);
                return true;
            }
        }

        return false;
    }

    private static (SyncPresetKind Kind, ColorSettings Settings)[] BuildSnapshots()
    {
        var snapshots = new (SyncPresetKind Kind, ColorSettings Settings)[All.Count];
        for (var i = 0; i < All.Count; i++)
        {
            var settings = new ColorSettings();
            All[i].Apply(settings);
            snapshots[i] = (All[i].Kind, settings);
        }

        return snapshots;
    }

    private static (SyncPresetKind Kind, ColorSettings Settings)[] BuildLegacyV050Snapshots() =>
    [
        (SyncPresetKind.Movie, new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 200,
            BlendDeadband = 0.025f,
            EyeComfortDamping = true,
            Saturation = 1.25,
            Gamma = 1.2,
            RelativeBrightness = 0.35f,
            ChromaWeight = 0.40f,
            SpatialBlend = 0.35f,
            EdgeInset = 0.02f,
            MinBrightness = 0.02f,
            BlackThreshold = 10,
        }),
        (SyncPresetKind.Game, new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 90,
            BlendDeadband = 0.015f,
            EyeComfortDamping = true,
            Saturation = 1.35,
            Gamma = 1.15,
            RelativeBrightness = 0.25f,
            ChromaWeight = 0.45f,
            SpatialBlend = 0.20f,
            EdgeInset = 0.02f,
            MinBrightness = 0.0f,
            BlackThreshold = 8,
        }),
        (SyncPresetKind.Relax, new ColorSettings
        {
            Transition = TransitionStyle.Blend,
            SmoothingMs = 380,
            BlendDeadband = 0.04f,
            EyeComfortDamping = true,
            Saturation = 1.15,
            Gamma = 1.2,
            RelativeBrightness = 0.30f,
            ChromaWeight = 0.35f,
            SpatialBlend = 0.50f,
            EdgeInset = 0.03f,
            MinBrightness = 0.04f,
            BlackThreshold = 10,
        }),
    ];

    private static bool Matches(ColorSettings a, ColorSettings b) =>
        a.ExtractionMode == b.ExtractionMode &&
        MathF.Abs(a.SceneAdaptation - b.SceneAdaptation) < 1e-4f &&
        MathF.Abs(a.Vibrance - b.Vibrance) < 1e-4f &&
        MathF.Abs(a.SceneCutBoost - b.SceneCutBoost) < 1e-4f &&
        MatchesLegacyFields(a, b);

    private static bool MatchesLegacyFields(ColorSettings a, ColorSettings b) =>
        a.Transition == b.Transition &&
        Math.Abs(a.SmoothingMs - b.SmoothingMs) < 1e-4 &&
        MathF.Abs(a.BlendDeadband - b.BlendDeadband) < 1e-4f &&
        a.EyeComfortDamping == b.EyeComfortDamping &&
        Math.Abs(a.Saturation - b.Saturation) < 1e-4 &&
        Math.Abs(a.Gamma - b.Gamma) < 1e-4 &&
        MathF.Abs(a.RelativeBrightness - b.RelativeBrightness) < 1e-4f &&
        MathF.Abs(a.ChromaWeight - b.ChromaWeight) < 1e-4f &&
        MathF.Abs(a.SpatialBlend - b.SpatialBlend) < 1e-4f &&
        MathF.Abs(a.EdgeInset - b.EdgeInset) < 1e-4f &&
        MathF.Abs(a.MinBrightness - b.MinBrightness) < 1e-4f &&
        a.BlackThreshold == b.BlackThreshold;
}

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
            "Smooth cinema transitions with rich shadow lift and gentle spatial blending.",
            s =>
            {
                s.Transition = TransitionStyle.Blend;
                s.SmoothingMs = 200;
                s.BlendDeadband = 0.025f;
                s.EyeComfortDamping = true;
                s.Saturation = 1.25;
                s.Gamma = 1.2;
                s.RelativeBrightness = 0.35f;
                s.ChromaWeight = 0.40f;
                s.SpatialBlend = 0.35f;
                s.EdgeInset = 0.02f;
                s.MinBrightness = 0.02f;
                s.BlackThreshold = 10;
            }),
        new SyncPreset(
            SyncPresetKind.Game,
            "Game",
            "Fast, punchy colour response with vivid saturation and crisp zone separation.",
            s =>
            {
                s.Transition = TransitionStyle.Blend;
                s.SmoothingMs = 90;
                s.BlendDeadband = 0.015f;
                s.EyeComfortDamping = true;
                s.Saturation = 1.35;
                s.Gamma = 1.15;
                s.RelativeBrightness = 0.25f;
                s.ChromaWeight = 0.45f;
                s.SpatialBlend = 0.20f;
                s.EdgeInset = 0.02f;
                s.MinBrightness = 0.0f;
                s.BlackThreshold = 8;
            }),
        new SyncPreset(
            SyncPresetKind.Relax,
            "Relax",
            "Calm, ambient washes with heavy spatial blending and soft eye-comfort damping.",
            s =>
            {
                s.Transition = TransitionStyle.Blend;
                s.SmoothingMs = 380;
                s.BlendDeadband = 0.04f;
                s.EyeComfortDamping = true;
                s.Saturation = 1.15;
                s.Gamma = 1.2;
                s.RelativeBrightness = 0.30f;
                s.ChromaWeight = 0.35f;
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

    private static bool Matches(ColorSettings a, ColorSettings b) =>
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

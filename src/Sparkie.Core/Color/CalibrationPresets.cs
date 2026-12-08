namespace Sparkie.Core.Color;

/// <summary>One reference colour patch shown on screen and sent to a light during guided calibration.</summary>
public sealed record CalibrationSwatch(string Label, Rgb Color);

/// <summary>One step in the 5-step guided per-light colour calibration flow.</summary>
public sealed record CalibrationStep(
    int StepNumber,
    string Id,
    string Title,
    string Guidance,
    string TargetControlHint,
    IReadOnlyList<CalibrationSwatch> Swatches)
{
    /// <summary>Primary swatch colour for single-patch steps or initial preview.</summary>
    public Rgb PrimaryColor => Swatches[0].Color;
}

/// <summary>Built-in 5-step guided calibration reference presets ready for UI binding.</summary>
public static class CalibrationPresets
{
    public static IReadOnlyList<CalibrationStep> Steps { get; } =
    [
        new CalibrationStep(
            StepNumber: 1,
            Id: "white-balance",
            Title: "White Balance",
            Guidance: "Match the light on the wall to pure screen white. Adjust Colour Temperature first, then pull down any dominant R/G/B channel gain.",
            TargetControlHint: "Colour Temperature (K), Red/Green/Blue Gains",
            Swatches:
            [
                new CalibrationSwatch("100% White (D65)", Rgb.White),
            ]),
        new CalibrationStep(
            StepNumber: 2,
            Id: "mid-grey-gamma",
            Title: "Mid-Grey & Gamma",
            Guidance: "Compare mid-grey on the wall against the screen. Raise Gamma if mid-tones look too bright or washed out; lower it if they look too dim.",
            TargetControlHint: "Per-Light Gamma",
            Swatches:
            [
                new CalibrationSwatch("50% Mid-Grey", new Rgb(128, 128, 128)),
                new CalibrationSwatch("25% Dark Grey", new Rgb(64, 64, 64)),
            ]),
        new CalibrationStep(
            StepNumber: 3,
            Id: "dark-scene-black",
            Title: "Dark Scene & Black Level",
            Guidance: "Check near-black scenes. Adjust Black Threshold so dark shadows don't flicker, or raise Minimum Brightness for a gentle ambient floor.",
            TargetControlHint: "Black Threshold, Minimum Brightness",
            Swatches:
            [
                new CalibrationSwatch("5% Near-Black", new Rgb(13, 13, 13)),
                new CalibrationSwatch("0% Pure Black", Rgb.Black),
            ]),
        new CalibrationStep(
            StepNumber: 4,
            Id: "primaries-saturation",
            Title: "Primaries & Saturation",
            Guidance: "Cycle through Red, Green, Blue, and Yellow. Lower Saturation if primaries look neon-clipped or yellow shifts greenish.",
            TargetControlHint: "Saturation, Red/Green/Blue Gains",
            Swatches:
            [
                new CalibrationSwatch("Pure Red", new Rgb(255, 0, 0)),
                new CalibrationSwatch("Pure Green", new Rgb(0, 255, 0)),
                new CalibrationSwatch("Pure Blue", new Rgb(0, 0, 255)),
                new CalibrationSwatch("Pure Yellow", new Rgb(255, 255, 0)),
            ]),
        new CalibrationStep(
            StepNumber: 5,
            Id: "skin-tones-warm",
            Title: "Skin Tones & Warm Scene",
            Guidance: "Verify that warm scenes and skin tones look natural on the wall without harsh orange or green casts before saving.",
            TargetControlHint: "Final check (Colour Temperature & Saturation)",
            Swatches:
            [
                new CalibrationSwatch("Warm Skin Tone", new Rgb(214, 162, 131)),
                new CalibrationSwatch("Deep Skin Tone", new Rgb(141, 85, 36)),
                new CalibrationSwatch("Warm Sunset", new Rgb(244, 164, 96)),
            ]),
    ];

    public static CalibrationStep? FindById(string id)
    {
        foreach (var step in Steps)
        {
            if (string.Equals(step.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return step;
            }
        }

        return null;
    }
}

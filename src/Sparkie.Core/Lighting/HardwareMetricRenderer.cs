using System.Numerics;
using System.Runtime.InteropServices;
using Sparkie.Core.Color;

namespace Sparkie.Core.Lighting;

/// <summary>
/// Curated thermal/telemetry colour ramp presets and zero-allocation OKLab renderers
/// for <see cref="LightingMode.HardwareMetric"/>.
/// </summary>
public static class HardwareMetricRenderer
{
    /// <summary>Frequency in Hz for optional critical-threshold brightness pulse.</summary>
    public const double CriticalPulseHz = 1.25;

    /// <summary>Minimum linear brightness factor during a critical pulse trough.</summary>
    public const float CriticalPulseMinScale = 0.40f;

    public static IReadOnlyList<LightingGradientPreset> RampPresets { get; } =
    [
        new("thermal", "Thermal",
        [
            new(0.0, new Rgb(26, 189, 255)),
            new(0.35, new Rgb(16, 185, 129)),
            new(0.70, new Rgb(245, 158, 11)),
            new(1.0, new Rgb(239, 68, 68)),
        ]),
        new("coolant", "Coolant",
        [
            new(0.0, new Rgb(56, 189, 248)),
            new(0.45, new Rgb(99, 102, 241)),
            new(0.80, new Rgb(192, 132, 252)),
            new(1.0, new Rgb(244, 63, 94)),
        ]),
        new("stealth", "Stealth",
        [
            new(0.0, new Rgb(30, 41, 59)),
            new(0.50, new Rgb(148, 163, 184)),
            new(0.82, new Rgb(245, 158, 11)),
            new(1.0, new Rgb(239, 68, 68)),
        ]),
    ];

    /// <summary>
    /// Normalizes <paramref name="reading"/> into [0, 1] against [<paramref name="lowThreshold"/>, <paramref name="highThreshold"/>].
    /// Non-finite readings clamp to 0.0.
    /// </summary>
    public static double NormalizeReading(double reading, double lowThreshold, double highThreshold)
    {
        if (!double.IsFinite(reading))
        {
            return 0.0;
        }

        var span = highThreshold - lowThreshold;
        if (!double.IsFinite(span) || span <= 1e-6)
        {
            return reading >= highThreshold ? 1.0 : 0.0;
        }

        return Math.Clamp((reading - lowThreshold) / span, 0.0, 1.0);
    }

    /// <summary>
    /// Computes the linear-RGB brightness multiplier for critical pulse modulation.
    /// Returns 1.0 when critical pulse is disabled or <paramref name="reading"/> is below <paramref name="highThreshold"/>.
    /// </summary>
    public static float ComputePulseScale(bool criticalPulse, double reading, double highThreshold, double elapsedSeconds)
    {
        if (!criticalPulse || !double.IsFinite(reading) || reading < highThreshold)
        {
            return 1.0f;
        }

        var t = double.IsFinite(elapsedSeconds) ? elapsedSeconds : 0.0;
        var wave = 0.5 * (1.0 + Math.Sin(2.0 * Math.PI * CriticalPulseHz * t));
        return CriticalPulseMinScale + ((1.0f - CriticalPulseMinScale) * (float)wave);
    }

    /// <summary>
    /// Renders a hardware telemetry reading into linear RGB segment buffers using OKLab colour ramp interpolation.
    /// </summary>
    public static void Render(
        Span<Vector3> dst,
        HardwareMetricSettings settings,
        double reading,
        double elapsedSeconds)
    {
        var n = dst.Length;
        if (n == 0)
        {
            return;
        }

        var stops = settings.ColorRamp is { Count: > 0 } list
            ? CollectionsMarshal.AsSpan(list)
            : ReadOnlySpan<GradientStop>.Empty;

        var normalized = NormalizeReading(reading, settings.LowThreshold, settings.HighThreshold);
        var pulse = ComputePulseScale(settings.CriticalPulse, reading, settings.HighThreshold, elapsedSeconds);

        if (settings.DisplayStyle == HardwareDisplayStyle.WholeLight || n == 1)
        {
            var color = LightingGradients.SampleLinearRgb(stops, normalized) * pulse;
            dst.Fill(color);
            return;
        }

        // Level gauge on multi-segment strips: light segments proportionally from 0 to normalized * n,
        // colouring each lit segment according to its position along the ramp and smoothing the tip segment.
        var fillSegments = normalized * n;
        if (fillSegments <= 0.0)
        {
            dst.Clear();
            return;
        }

        Span<double> positions = stackalloc double[LightingSettings.MaxGradientStops];
        Span<Vector3> labStops = stackalloc Vector3[LightingSettings.MaxGradientStops];
        var count = LightingGradients.PrepareStops(stops, positions, labStops);
        var posSlice = positions[..count];
        var labSlice = labStops[..count];

        var denom = n - 1.0;
        for (var i = 0; i < n; i++)
        {
            var segmentFill = (float)Math.Clamp(fillSegments - i, 0.0, 1.0);
            if (segmentFill <= 0f)
            {
                dst[i] = Vector3.Zero;
                continue;
            }

            var stopPos = i / denom;
            var baseColor = LightingGradients.SampleLinear(posSlice, labSlice, stopPos);
            dst[i] = baseColor * (segmentFill * pulse);
        }
    }
}

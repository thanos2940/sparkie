using System.Numerics;

namespace Sparkie.Core.Color;

/// <summary>
/// Vector-coupled One-Euro low-pass filter (Casiez et al., CHI 2012) for RGB colours.
/// Computes per-channel velocity, couples all three channels to the maximum channel speed so
/// R/G/B stay phase-aligned (no hue shift during transitions), and adapts the cutoff frequency
/// continuously: smooth on slow gradients and flicker, near-zero lag on fast pans.
/// </summary>
public static class OneEuroFilter
{
    /// <summary>Default derivative low-pass cutoff frequency in Hz.</summary>
    public const float DefaultDerivativeCutoffHz = 1.0f;

    /// <summary>Default speed coefficient controlling how aggressively cutoff rises with velocity.</summary>
    public const float DefaultBeta = 0.65f;

    /// <summary>Default perceptual OKLab speed coefficient (Hz per OKLab unit/s).</summary>
    public const float DefaultOkLabBeta = 1.8f;

    /// <summary>
    /// Advances a single vector-coupled OKLab filter state by one frame using Euclidean OKLab speed
    /// so lightness and chromaticity stay phase-aligned across all hue directions.
    /// </summary>
    public static Vector3 StepOkLab(
        ref Vector3 labState,
        ref Vector3 derivativeState,
        Vector3 targetLab,
        float dtSeconds,
        float minCutoffHz,
        float beta = DefaultOkLabBeta,
        float derivativeCutoffHz = DefaultDerivativeCutoffHz)
    {
        if (dtSeconds <= 0f || !float.IsFinite(minCutoffHz) || minCutoffHz <= 0f)
        {
            labState = targetLab;
            derivativeState = Vector3.Zero;
            return labState;
        }

        var dx = (targetLab - labState) / dtSeconds;
        var alphaD = Alpha(derivativeCutoffHz, dtSeconds);
        derivativeState += (dx - derivativeState) * alphaD;

        var speed = derivativeState.Length();
        var cutoff = minCutoffHz + (beta * speed);
        var alpha = Alpha(cutoff, dtSeconds);
        labState += (targetLab - labState) * alpha;
        return labState;
    }

    /// <summary>
    /// Maps a smoothing time constant (seconds) to the baseline minimum cutoff frequency (Hz).
    /// </summary>
    public static float MinCutoffFromTau(float tauSeconds)
    {
        if (tauSeconds <= 0f || !float.IsFinite(tauSeconds))
        {
            return float.PositiveInfinity;
        }

        return 0.75f / (2f * MathF.PI * tauSeconds);
    }

    /// <summary>
    /// Computes the first-order low-pass smoothing factor alpha in (0, 1] for <paramref name="cutoffHz"/>.
    /// </summary>
    public static float Alpha(float cutoffHz, float dtSeconds)
    {
        if (dtSeconds <= 0f || !float.IsFinite(cutoffHz) || cutoffHz <= 0f)
        {
            return 1f;
        }

        var tau = 1f / (2f * MathF.PI * cutoffHz);
        return 1f / (1f + (tau / dtSeconds));
    }

    /// <summary>
    /// Advances a single vector-coupled RGB filter state by one frame.
    /// </summary>
    /// <param name="state">Smoothed RGB value (updated in place).</param>
    /// <param name="derivativeState">Low-pass filtered per-channel derivative (updated in place).</param>
    /// <param name="target">New target RGB value in [0, 1].</param>
    /// <param name="dtSeconds">Frame delta time in seconds.</param>
    /// <param name="minCutoffHz">Minimum cutoff frequency at zero velocity (Hz).</param>
    /// <param name="beta">Speed coefficient.</param>
    /// <param name="derivativeCutoffHz">Cutoff frequency for derivative smoothing (Hz).</param>
    /// <param name="velocityScale">Optional normalization factor (e.g. 1 / brightness) so low brightness preserves responsiveness.</param>
    public static Vector3 Step(
        ref Vector3 state,
        ref Vector3 derivativeState,
        Vector3 target,
        float dtSeconds,
        float minCutoffHz,
        float beta = DefaultBeta,
        float derivativeCutoffHz = DefaultDerivativeCutoffHz,
        float velocityScale = 1f)
    {
        if (dtSeconds <= 0f || !float.IsFinite(minCutoffHz) || minCutoffHz <= 0f)
        {
            state = target;
            derivativeState = Vector3.Zero;
            return state;
        }

        var dx = (target - state) / dtSeconds;
        var alphaD = Alpha(derivativeCutoffHz, dtSeconds);
        derivativeState += (dx - derivativeState) * alphaD;

        // Couple R/G/B to the maximum channel speed so all three channels share one alpha
        // and stay phase-aligned (preventing hue shifts during transitions).
        var speed = MathF.Max(
            MathF.Abs(derivativeState.X),
            MathF.Max(MathF.Abs(derivativeState.Y), MathF.Abs(derivativeState.Z))) * velocityScale;

        var cutoff = minCutoffHz + (beta * speed);
        var alpha = Alpha(cutoff, dtSeconds);
        state += (target - state) * alpha;
        return state;
    }
}

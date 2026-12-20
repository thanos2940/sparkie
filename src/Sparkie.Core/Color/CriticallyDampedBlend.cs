using System.Numerics;

namespace Sparkie.Core.Color;

/// <summary>
/// A critically damped second-order filter for colour blends: it starts gently, moves fastest in the middle and settles
/// without overshoot, so a change reads as one smooth fade instead of a jump followed by a long tail (an exponential
/// filter moves fastest at the very first frame). All three channels share the motion, so hue stays on the straight
/// line between the old and new colour. Each step is the exact solution for a constant target, so it is stable at
/// any frame rate.
/// </summary>
public static class CriticallyDampedBlend
{
    /// <summary>
    /// ω·τ: chosen so a change is 95 % complete after 3τ, the same time an exponential filter with time constant τ
    /// takes, so the Reaction speed slider means the same overall duration in either style.
    /// </summary>
    public const float OmegaTimesTau = 1.58f;

    /// <summary>Natural frequency (1/s) for a smoothing time constant <paramref name="tauSeconds"/>.</summary>
    public static float OmegaFromTau(float tauSeconds) =>
        tauSeconds > 0f && float.IsFinite(tauSeconds) ? OmegaTimesTau / tauSeconds : float.PositiveInfinity;

    /// <summary>Advances <paramref name="state"/> (and its <paramref name="velocity"/>) towards <paramref name="target"/> by <paramref name="dtSeconds"/>.</summary>
    /// <param name="clampToUnit">Keep the state in 0..1 (RGB); off for spaces with negative axes such as OKLab.</param>
    public static void Step(ref Vector3 state, ref Vector3 velocity, Vector3 target, float dtSeconds, float omega, bool clampToUnit = true)
    {
        if (!(dtSeconds > 0f) || !float.IsFinite(omega) || omega <= 0f)
        {
            state = target;
            velocity = Vector3.Zero;
            return;
        }

        var offset = state - target;
        var drive = (velocity + (offset * omega)) * dtSeconds;
        var decay = MathF.Exp(-omega * dtSeconds);
        state = target + ((offset + drive) * decay);
        velocity = (velocity - (drive * omega)) * decay;

        if (!clampToUnit)
        {
            return;
        }

        // A target that keeps moving can carry the motion slightly past [0, 1]; light can't.
        var clamped = Vector3.Clamp(state, Vector3.Zero, Vector3.One);
        if (clamped != state)
        {
            state = clamped;
            velocity = Vector3.Zero;
        }
    }

    /// <summary>
    /// Advances <paramref name="state"/> (and its <paramref name="velocity"/>) towards <paramref name="target"/>
    /// by <paramref name="dtSeconds"/> using per-axis natural frequencies <paramref name="omega"/>.
    /// </summary>
    public static void Step(ref Vector3 state, ref Vector3 velocity, Vector3 target, float dtSeconds, Vector3 omega, bool clampToUnit = true)
    {
        if (!(dtSeconds > 0f))
        {
            state = target;
            velocity = Vector3.Zero;
            return;
        }

        StepAxis(ref state.X, ref velocity.X, target.X, dtSeconds, omega.X);
        if (omega.Y == omega.Z)
        {
            StepAxisPair(ref state.Y, ref velocity.Y, target.Y, ref state.Z, ref velocity.Z, target.Z, dtSeconds, omega.Y);
        }
        else
        {
            StepAxis(ref state.Y, ref velocity.Y, target.Y, dtSeconds, omega.Y);
            StepAxis(ref state.Z, ref velocity.Z, target.Z, dtSeconds, omega.Z);
        }

        if (!clampToUnit)
        {
            return;
        }

        var clamped = Vector3.Clamp(state, Vector3.Zero, Vector3.One);
        if (clamped != state)
        {
            if (clamped.X != state.X) velocity.X = 0f;
            if (clamped.Y != state.Y) velocity.Y = 0f;
            if (clamped.Z != state.Z) velocity.Z = 0f;
            state = clamped;
        }
    }

    private static void StepAxis(ref float state, ref float velocity, float target, float dtSeconds, float omega)
    {
        if (!float.IsFinite(omega) || omega <= 0f)
        {
            state = target;
            velocity = 0f;
            return;
        }

        var offset = state - target;
        var drive = (velocity + (offset * omega)) * dtSeconds;
        var decay = MathF.Exp(-omega * dtSeconds);
        state = target + ((offset + drive) * decay);
        velocity = (velocity - (drive * omega)) * decay;
    }

    private static void StepAxisPair(
        ref float stateA,
        ref float velocityA,
        float targetA,
        ref float stateB,
        ref float velocityB,
        float targetB,
        float dtSeconds,
        float omega)
    {
        if (!float.IsFinite(omega) || omega <= 0f)
        {
            stateA = targetA;
            velocityA = 0f;
            stateB = targetB;
            velocityB = 0f;
            return;
        }

        var decay = MathF.Exp(-omega * dtSeconds);

        var offsetA = stateA - targetA;
        var driveA = (velocityA + (offsetA * omega)) * dtSeconds;
        stateA = targetA + ((offsetA + driveA) * decay);
        velocityA = (velocityA - (driveA * omega)) * decay;

        var offsetB = stateB - targetB;
        var driveB = (velocityB + (offsetB * omega)) * dtSeconds;
        stateB = targetB + ((offsetB + driveB) * decay);
        velocityB = (velocityB - (driveB * omega)) * decay;
    }
}

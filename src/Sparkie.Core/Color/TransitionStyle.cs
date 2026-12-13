namespace Sparkie.Core.Color;

/// <summary>How the lights move from one colour to the next (see <see cref="ColorSettings.Transition"/>).</summary>
public enum TransitionStyle
{
    /// <summary>
    /// Follows the screen closely: adaptive (One-Euro) smoothing that speeds up on fast motion, and scene cuts
    /// (changes above <see cref="ColorSettings.FastChangeThreshold"/>) shown at once.
    /// </summary>
    Responsive,

    /// <summary>
    /// Every change, scene cuts included, fades over the smoothing time with an eased start and finish (a
    /// critically damped filter), the way Govee's own sync blends colours. Snap and adaptive smoothing don't apply.
    /// </summary>
    Blend,
}

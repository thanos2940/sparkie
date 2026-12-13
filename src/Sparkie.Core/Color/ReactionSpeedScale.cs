namespace Sparkie.Core.Color;

/// <summary>
/// Maps the friendly "Reaction speed" slider (0 = smooth, 100 = instant) onto <see cref="ColorSettings.SmoothingMs"/>.
/// The curve is quadratic so the fast end, where differences are easiest to feel, gets most of the slider.
/// </summary>
public static class ReactionSpeedScale
{
    /// <summary>The smoothing time at reaction speed 0.</summary>
    public const double MaxSmoothingMs = 500;

    /// <summary>Smoothing time in milliseconds (rounded to 0.1 ms) for a reaction speed of 0..100.</summary>
    public static double ToSmoothingMs(double speed)
    {
        if (double.IsNaN(speed))
        {
            return 0;
        }

        var s = Math.Clamp(speed, 0, 100);
        if (s >= 100)
        {
            return 0;
        }

        var remaining = 1 - (s / 100);
        return Math.Round(MaxSmoothingMs * remaining * remaining, 1, MidpointRounding.AwayFromZero);
    }

    /// <summary>Reaction speed (0..100) for a smoothing time; anything at or above 500 ms reads 0.</summary>
    public static double FromSmoothingMs(double ms)
    {
        if (double.IsNaN(ms) || ms < 0)
        {
            return 100;
        }

        var clamped = Math.Clamp(ms, 0, MaxSmoothingMs);
        return 100 * (1 - Math.Sqrt(clamped / MaxSmoothingMs));
    }

    /// <summary>A word for the reaction speed: Calm, Balanced, Fast or Instant.</summary>
    public static string Describe(double speed) => speed switch
    {
        < 30 => "Calm",
        < 65 => "Balanced",
        < 90 => "Fast",
        _ => "Instant",
    };
}

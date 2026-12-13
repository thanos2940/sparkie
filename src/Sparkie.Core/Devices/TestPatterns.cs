using Sparkie.Core.Color;

namespace Sparkie.Core.Devices;

public enum TestPattern
{
    Off,
    Red,
    Green,
    Blue,
    White,

    /// <summary>Moving rainbow across the segments.</summary>
    Rainbow,

    /// <summary>One white segment stepping from the first to the last, twice per second, to count segments and see their order.</summary>
    SegmentWalk,

    /// <summary>Blinks the whole light white twice per second so you can find it. Keep this member last.</summary>
    Identify,
}

public static class TestPatterns
{
    public const double WalkStepsPerSecond = 2.0;

    /// <summary>On/off changes per second for <see cref="TestPattern.Identify"/>: four changes are two blinks a second.</summary>
    public const double IdentifyTogglesPerSecond = 4.0;

    public static void Fill(TestPattern pattern, Span<Rgb> segments, double seconds)
    {
        switch (pattern)
        {
            case TestPattern.Red:
                segments.Fill(new Rgb(255, 0, 0));
                break;
            case TestPattern.Green:
                segments.Fill(new Rgb(0, 255, 0));
                break;
            case TestPattern.Blue:
                segments.Fill(new Rgb(0, 0, 255));
                break;
            case TestPattern.White:
                segments.Fill(Rgb.White);
                break;
            case TestPattern.Rainbow:
                for (var i = 0; i < segments.Length; i++)
                {
                    segments[i] = Rgb.FromHsv((i / (double)segments.Length) + (seconds * 0.25), 1, 1);
                }

                break;
            case TestPattern.SegmentWalk:
                segments.Clear();
                if (segments.Length > 0)
                {
                    var lit = WalkIndex(seconds, segments.Length);
                    segments[lit] = lit == 0 ? new Rgb(255, 0, 0) : Rgb.White;
                }

                break;
            case TestPattern.Identify:
                segments.Fill(((long)Math.Floor(seconds * IdentifyTogglesPerSecond)) % 2 == 0 ? Rgb.White : Rgb.Black);
                break;
            default:
                segments.Clear();
                break;
        }
    }

    /// <summary>The segment lit by <see cref="TestPattern.SegmentWalk"/> at the given time (segment 0 is shown red).</summary>
    public static int WalkIndex(double seconds, int count) => count <= 0 ? 0 : (int)(seconds * WalkStepsPerSecond) % count;
}

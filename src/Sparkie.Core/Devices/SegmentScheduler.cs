using System.Numerics;
using Sparkie.Core.Color;

namespace Sparkie.Core.Devices;

/// <summary>
/// Decides which masked segment-colour packets to send when the link can't carry a full update every frame
/// (Bluetooth manages a few dozen writes per second). Each packet sets one colour on any set of segments, so
/// every packet is planned to remove as much visible error as it can: the colour and the set of segments that
/// together bring the most segments closest to their targets. After a scene change the first packet or two
/// repaint the whole light roughly right and the following ones sharpen it, instead of fixing one segment
/// at a time while the rest still show the old scene. Segments that have waited longer count for more, so
/// none is starved, and unchanged segments are re-sent now and then because write-without-response packets
/// can be dropped.
/// </summary>
public sealed class SegmentScheduler
{
    /// <summary>Error of a segment whose colour on the light isn't known: more than any real difference (255).</summary>
    private const int UnknownError = 512;

    /// <summary>
    /// A segment's error counts double once it has waited this long for a packet, triple after twice that, so even
    /// a small difference gets its turn while bigger ones keep changing elsewhere.
    /// </summary>
    private const double AgeWeightSeconds = 0.5;

    /// <summary>Waiting stops raising a segment's priority after this long (keeps the numbers sensible).</summary>
    private const double MaxAgeSeconds = 30;

    private readonly Rgb[] _shown;
    private readonly bool[] _known;
    private readonly double[] _lastSent;
    private readonly int[] _error;
    private readonly double[] _weight;

    public SegmentScheduler(int segmentCount)
    {
        if (segmentCount is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentCount), "Masks address 1 to 32 segments.");
        }

        SegmentCount = segmentCount;
        _shown = new Rgb[segmentCount];
        _known = new bool[segmentCount];
        _lastSent = new double[segmentCount];
        _error = new int[segmentCount];
        _weight = new double[segmentCount];
    }

    public int SegmentCount { get; }

    /// <summary>Differences at or below this (largest channel difference) are invisible and not worth a packet.</summary>
    public int ChangeThreshold { get; set; } = 3;

    /// <summary>A segment whose target is within this of a packet's colour is close enough to take it.</summary>
    public int GroupTolerance { get; set; } = 6;

    /// <summary>Seconds after which an unchanged segment is sent again anyway.</summary>
    public double RefreshSeconds { get; set; } = 2.0;

    /// <summary>When true, uses brightness-weighted perceptual distance so dark steps count more.</summary>
    public bool UsePerceptualDistance { get; set; }

    /// <summary>When true, computes group candidate colours in linear light instead of sRGB byte averaging.</summary>
    public bool UseLinearMean { get; set; }

    /// <summary>Forget what the light is showing (after a reconnect), so everything is re-sent.</summary>
    public void Reset() => Array.Clear(_known);

    /// <summary>
    /// Plans at most <paramref name="budget"/> packets towards <paramref name="targets"/>, assuming they are sent
    /// right away and in order. Returns how many entries of <paramref name="output"/> were filled.
    /// </summary>
    public int Plan(ReadOnlySpan<Rgb> targets, int budget, double nowSeconds, Span<SegmentUpdate> output)
    {
        if (targets.Length != SegmentCount)
        {
            throw new ArgumentException($"Expected {SegmentCount} targets.", nameof(targets));
        }

        budget = Math.Min(budget, output.Length);
        Span<Rgb> seenColors = stackalloc Rgb[SegmentCount];
        var planned = 0;
        while (planned < budget)
        {
            for (var i = 0; i < SegmentCount; i++)
            {
                _error[i] = _known[i] ? Distance(targets[i], _shown[i]) : UnknownError;
                _weight[i] = 1 + (Math.Clamp(nowSeconds - _lastSent[i], 0, MaxAgeSeconds) / AgeWeightSeconds);
            }

            // Every segment that is visibly off proposes its own target; the members' average is tried as well,
            // since it can suit a group better than any one member's colour. Identical target colours are skipped
            // because Evaluate + Mean depend only on the colour value and the current _error/_weight snapshot.
            var bestGain = 0.0;
            var bestColor = default(Rgb);
            uint bestMask = 0;
            var seenCount = 0;
            for (var j = 0; j < SegmentCount; j++)
            {
                if (_error[j] <= ChangeThreshold)
                {
                    continue;
                }

                var color = targets[j];
                if (seenColors[..seenCount].Contains(color))
                {
                    continue;
                }

                seenColors[seenCount++] = color;
                var (mask, gain) = Evaluate(targets, color);
                var mean = UseLinearMean ? LinearMean(targets, mask) : Mean(targets, mask);
                if (mean != color)
                {
                    var (meanMask, meanGain) = Evaluate(targets, mean);
                    if (Better(meanGain, gain))
                    {
                        (color, mask, gain) = (mean, meanMask, meanGain);
                    }
                }

                if (Better(gain, bestGain))
                {
                    (bestGain, bestColor, bestMask) = (gain, color, mask);
                }
            }

            if (bestMask == 0)
            {
                // Nothing is visibly off. Re-send what has gone longest without a packet, in case one was lost.
                (bestColor, bestMask) = PlanRefresh(targets, nowSeconds);
                if (bestMask == 0)
                {
                    break;
                }
            }

            var updated = bestMask;
            while (updated != 0)
            {
                var i = BitOperations.TrailingZeroCount(updated);
                updated &= updated - 1;
                _shown[i] = bestColor;
                _known[i] = true;
                _lastSent[i] = nowSeconds;
            }

            output[planned++] = new SegmentUpdate(bestColor, bestMask);
        }

        return planned;
    }

    /// <summary>
    /// The segments that <paramref name="color"/> helps, and how much visible error it removes from them (weighted
    /// by how long each has waited). A segment takes the colour when it ends up close to its target, or at least
    /// twice as close as before; one that is already right joins when it stays right, which refreshes it for free.
    /// </summary>
    private (uint Mask, double Gain) Evaluate(ReadOnlySpan<Rgb> targets, Rgb color)
    {
        uint mask = 0;
        var gain = 0.0;
        for (var i = 0; i < SegmentCount; i++)
        {
            var before = _error[i];
            var after = Distance(targets[i], color);
            var helps = after < before
                ? after <= GroupTolerance || after * 2 <= before
                : after <= ChangeThreshold;
            if (!helps)
            {
                continue;
            }

            mask |= 1u << i;
            gain += _weight[i] * (Visible(before) - Visible(after));
        }

        return (mask, gain);
    }

    private (Rgb Color, uint Mask) PlanRefresh(ReadOnlySpan<Rgb> targets, double now)
    {
        var stalest = -1;
        for (var i = 0; i < SegmentCount; i++)
        {
            if (now - _lastSent[i] >= RefreshSeconds && (stalest < 0 || _lastSent[i] < _lastSent[stalest]))
            {
                stalest = i;
            }
        }

        if (stalest < 0)
        {
            return (default, 0);
        }

        var color = targets[stalest];
        uint mask = 0;
        for (var i = 0; i < SegmentCount; i++)
        {
            if (Distance(targets[i], color) <= ChangeThreshold)
            {
                mask |= 1u << i;
            }
        }

        return (color, mask);
    }

    private int Visible(int error) => error > ChangeThreshold ? error : 0;

    /// <summary>
    /// Whether <paramref name="gain"/> clearly beats <paramref name="than"/>. Gains are sums of floating-point terms, so
    /// two equally good choices can differ in the last bit, one way or the other depending on the clock; only a real
    /// difference counts, so ties always go to the first segment's colour.
    /// </summary>
    private static bool Better(double gain, double than) => gain > than + (Math.Abs(than) * 1e-9) + 1e-9;

    private int Distance(Rgb a, Rgb b) => UsePerceptualDistance ? PerceptualDistance(a, b) : a.DistanceTo(b);

    /// <summary>
    /// Brightness-weighted perceptual colour distance: dark steps count more than bright micro-steps, while
    /// midtones and brights keep standard sRGB channel-delta scale so <see cref="ChangeThreshold"/> and
    /// <see cref="GroupTolerance"/> semantics remain consistent.
    /// </summary>
    internal static int PerceptualDistance(Rgb a, Rgb b)
    {
        var raw = a.DistanceTo(b);
        if (raw == 0)
        {
            return 0;
        }

        var peak = Math.Max(a.Max, b.Max);
        if (peak >= 48)
        {
            return raw;
        }

        var boost = 1.0 + (2.0 * (48 - peak) / 48.0);
        return (int)Math.Round(raw * boost, MidpointRounding.AwayFromZero);
    }

    internal static Rgb LinearMean(ReadOnlySpan<Rgb> targets, uint mask)
    {
        double r = 0, g = 0, b = 0;
        var n = 0;
        var m = mask;
        while (m != 0)
        {
            var i = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var c = targets[i];
            r += Srgb.ToLinear(c.R);
            g += Srgb.ToLinear(c.G);
            b += Srgb.ToLinear(c.B);
            n++;
        }

        return n == 0
            ? default
            : new Rgb(Srgb.FromLinear(r / n), Srgb.FromLinear(g / n), Srgb.FromLinear(b / n));
    }

    private static Rgb Mean(ReadOnlySpan<Rgb> targets, uint mask)
    {
        int r = 0, g = 0, b = 0, n = 0;
        var m = mask;
        while (m != 0)
        {
            var i = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var c = targets[i];
            r += c.R;
            g += c.G;
            b += c.B;
            n++;
        }

        return n == 0 ? default : new Rgb((byte)((r + (n / 2)) / n), (byte)((g + (n / 2)) / n), (byte)((b + (n / 2)) / n));
    }
}

public readonly record struct SegmentUpdate(Rgb Color, uint Mask);

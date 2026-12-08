using Sparkie.Core.Color;

namespace Sparkie.Core.Devices;

/// <summary>
/// Decides which masked segment-colour packets to send when the link can't carry a full update every
/// frame (Bluetooth manages a few dozen writes per second). Each packet sets one colour on any set of
/// segments, so the scheduler sends the most out-of-date segment first and folds every other segment
/// that wants a similar colour into the same packet. Segments are re-sent periodically because
/// write-without-response packets can be dropped.
/// </summary>
public sealed class SegmentScheduler
{
    private readonly Rgb[] _shown;
    private readonly bool[] _known;
    private readonly double[] _lastSent;
    private readonly bool[] _taken;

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
        _taken = new bool[segmentCount];
    }

    public int SegmentCount { get; }

    /// <summary>Changes at or below this (max channel difference) are not worth a packet.</summary>
    public int ChangeThreshold { get; set; } = 3;

    /// <summary>Segments whose targets are within this distance share a packet.</summary>
    public int GroupTolerance { get; set; } = 6;

    /// <summary>Seconds after which an unchanged segment is sent again anyway.</summary>
    public double RefreshSeconds { get; set; } = 2.0;

    /// <summary>Forget what the light is showing (after a reconnect), so everything is re-sent.</summary>
    public void Reset() => Array.Clear(_known);

    /// <summary>
    /// Plans at most <paramref name="budget"/> packets towards <paramref name="targets"/>, assuming they
    /// are sent right away. Returns how many entries of <paramref name="output"/> were filled.
    /// </summary>
    public int Plan(ReadOnlySpan<Rgb> targets, int budget, double nowSeconds, Span<SegmentUpdate> output)
    {
        if (targets.Length != SegmentCount)
        {
            throw new ArgumentException($"Expected {SegmentCount} targets.", nameof(targets));
        }

        budget = Math.Min(budget, output.Length);
        Array.Clear(_taken);
        var planned = 0;
        while (planned < budget)
        {
            var best = -1;
            var bestPriority = 0.0;
            for (var i = 0; i < SegmentCount; i++)
            {
                if (_taken[i])
                {
                    continue;
                }

                var priority = Priority(i, targets[i], nowSeconds);
                if (priority > bestPriority)
                {
                    bestPriority = priority;
                    best = i;
                }
            }

            if (best < 0)
            {
                break;
            }

            var color = targets[best];
            uint mask = 0;
            for (var i = 0; i < SegmentCount; i++)
            {
                if (_taken[i] || targets[i].DistanceTo(color) > GroupTolerance)
                {
                    continue;
                }

                // Only fold in segments that benefit: unknown, stale, or visibly different from the target.
                if (i != best && Priority(i, targets[i], nowSeconds) <= 0)
                {
                    continue;
                }

                mask |= 1u << i;
                _taken[i] = true;
                _shown[i] = color;
                _known[i] = true;
                _lastSent[i] = nowSeconds;
            }

            output[planned++] = new SegmentUpdate(color, mask);
        }

        return planned;
    }

    private double Priority(int i, Rgb target, double now)
    {
        if (!_known[i])
        {
            return 1000;
        }

        var distance = target.DistanceTo(_shown[i]);
        if (distance > ChangeThreshold)
        {
            return distance;
        }

        // Low-priority refresh for segments that haven't been sent for a while.
        var age = now - _lastSent[i];
        return age >= RefreshSeconds ? 0.5 + Math.Min(age, 60) / 1000 : 0;
    }
}

public readonly record struct SegmentUpdate(Rgb Color, uint Mask);

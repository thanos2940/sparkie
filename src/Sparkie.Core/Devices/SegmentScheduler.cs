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

    private const int DarkPeakLimit = 48;
    private static readonly byte[] DarkPerceptualTable = BuildDarkPerceptualTable();

    private readonly Rgb[] _shown;
    private readonly bool[] _known;
    private readonly double[] _lastSent;
    private readonly int[] _error;
    private readonly double[] _weight;
    private readonly int[] _uniqueDist;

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
        _uniqueDist = new int[segmentCount * segmentCount];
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
    /// Whether any segment is still unknown or farther from its target than <see cref="ChangeThreshold"/>,
    /// ignoring periodic <see cref="RefreshSeconds"/> refreshes.
    /// </summary>
    public bool HasDirtySegments(ReadOnlySpan<Rgb> targets)
    {
        if (targets.Length != SegmentCount)
        {
            throw new ArgumentException($"Expected {SegmentCount} targets.", nameof(targets));
        }

        var changeThreshold = ChangeThreshold;
        for (var i = 0; i < SegmentCount; i++)
        {
            if (!_known[i] || Distance(targets[i], _shown[i]) > changeThreshold)
            {
                return true;
            }
        }

        return false;
    }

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
        if (budget <= 0)
        {
            return 0;
        }

        var segmentCount = SegmentCount;
        var changeThreshold = ChangeThreshold;
        var groupTolerance = GroupTolerance;
        var useLinearMean = UseLinearMean;
        var canCache = budget > 1 && groupTolerance >= changeThreshold;

        Span<Rgb> uniqueColors = stackalloc Rgb[segmentCount];
        Span<uint> uniqueGroupMask = stackalloc uint[segmentCount];
        Span<byte> segToUnique = stackalloc byte[segmentCount];
        Span<double> linR = useLinearMean ? stackalloc double[segmentCount] : default;
        Span<double> linG = useLinearMean ? stackalloc double[segmentCount] : default;
        Span<double> linB = useLinearMean ? stackalloc double[segmentCount] : default;

        Span<Rgb> cacheColor = canCache ? stackalloc Rgb[segmentCount] : default;
        Span<uint> cacheMask = canCache ? stackalloc uint[segmentCount] : default;
        Span<double> cacheGain = canCache ? stackalloc double[segmentCount] : default;
        Span<uint> cacheDepMask = canCache ? stackalloc uint[segmentCount] : default;
        uint cacheValidMask = 0;
        uint cacheIsUniqueMask = 0;

        uint dirtyMask = 0;
        var uniqueCount = 0;
        for (var i = 0; i < segmentCount; i++)
        {
            var t = targets[i];
            var err = _known[i] ? Distance(t, _shown[i]) : UnknownError;
            _error[i] = err;
            _weight[i] = 1 + (Math.Clamp(nowSeconds - _lastSent[i], 0, MaxAgeSeconds) / AgeWeightSeconds);
            if (err > changeThreshold)
            {
                dirtyMask |= 1u << i;
            }

            var u = uniqueColors[..uniqueCount].IndexOf(t);
            if (u < 0)
            {
                u = uniqueCount++;
                uniqueColors[u] = t;
                uniqueGroupMask[u] = 0;
            }

            uniqueGroupMask[u] |= 1u << i;
            segToUnique[i] = (byte)u;

            if (useLinearMean)
            {
                linR[i] = Srgb.ToLinear(t.R);
                linG[i] = Srgb.ToLinear(t.G);
                linB[i] = Srgb.ToLinear(t.B);
            }
        }

        var distComputed = false;
        var planned = 0;
        while (planned < budget)
        {
            if (dirtyMask != 0 && !distComputed)
            {
                FillUniqueDistances(uniqueColors[..uniqueCount]);
                distComputed = true;
            }

            // Every segment that is visibly off proposes its own target; the members' average is tried as well,
            // since it can suit a group better than any one member's colour. Iterating dirtyMask in ascending bit
            // order with seenUniqueMask preserves the exact candidate order and tie-breaking of a 0..S-1 scan.
            var bestGain = 0.0;
            var bestColor = default(Rgb);
            uint bestMask = 0;
            var bestUnique = -1;

            uint seenUniqueMask = 0;
            uint lastMeanSourceMask = 0;
            var lastMeanColor = default(Rgb);
            uint lastMeanMask = 0;
            var lastMeanGain = 0.0;
            var rem = dirtyMask;
            while (rem != 0)
            {
                var j = BitOperations.TrailingZeroCount(rem);
                rem &= rem - 1;

                var u = segToUnique[j];
                var uBit = 1u << u;
                if ((seenUniqueMask & uBit) != 0)
                {
                    continue;
                }

                seenUniqueMask |= uBit;

                Rgb color;
                uint mask;
                double gain;
                int colorUnique;
                if (canCache && (cacheValidMask & uBit) != 0)
                {
                    color = cacheColor[u];
                    mask = cacheMask[u];
                    gain = cacheGain[u];
                    colorUnique = (cacheIsUniqueMask & uBit) != 0 ? u : -1;
                }
                else
                {
                    color = uniqueColors[u];
                    colorUnique = u;
                    (mask, gain) = EvaluateUnique(segToUnique, u, uniqueCount);
                    var depMask = mask;
                    if ((mask & ~uniqueGroupMask[u]) != 0)
                    {
                        Rgb mean;
                        uint meanMask;
                        double meanGain;
                        if (mask == lastMeanSourceMask)
                        {
                            mean = lastMeanColor;
                            meanMask = lastMeanMask;
                            meanGain = lastMeanGain;
                        }
                        else
                        {
                            mean = useLinearMean
                                ? LinearMeanFast(linR, linG, linB, mask)
                                : Mean(targets, mask);
                            if (mean != color)
                            {
                                (meanMask, meanGain) = EvaluateColor(targets, uniqueColors[..uniqueCount], segToUnique, mean);
                            }
                            else
                            {
                                (meanMask, meanGain) = (mask, gain);
                            }

                            lastMeanSourceMask = mask;
                            lastMeanColor = mean;
                            lastMeanMask = meanMask;
                            lastMeanGain = meanGain;
                        }

                        if (mean != color)
                        {
                            depMask |= meanMask;
                            if (Better(meanGain, gain))
                            {
                                (color, mask, gain) = (mean, meanMask, meanGain);
                                colorUnique = -1;
                            }
                        }
                    }

                    if (canCache)
                    {
                        cacheColor[u] = color;
                        cacheMask[u] = mask;
                        cacheGain[u] = gain;
                        cacheDepMask[u] = depMask;
                        cacheValidMask |= uBit;
                        if (colorUnique >= 0)
                        {
                            cacheIsUniqueMask |= uBit;
                        }
                        else
                        {
                            cacheIsUniqueMask &= ~uBit;
                        }
                    }
                }

                if (Better(gain, bestGain))
                {
                    (bestGain, bestColor, bestMask, bestUnique) = (gain, color, mask, colorUnique);
                }
            }

            if (bestMask == 0)
            {
                // Nothing is visibly off. Re-send what has gone longest without a packet, in case one was lost.
                (bestColor, bestMask, bestUnique) = PlanRefresh(targets, segToUnique, uniqueCount, distComputed, nowSeconds);
                if (bestMask == 0)
                {
                    break;
                }
            }

            output[planned++] = new SegmentUpdate(bestColor, bestMask);

            var hasMoreIterations = planned < budget;
            var updated = bestMask;
            while (updated != 0)
            {
                var i = BitOperations.TrailingZeroCount(updated);
                updated &= updated - 1;
                _shown[i] = bestColor;
                _known[i] = true;
                _lastSent[i] = nowSeconds;

                if (hasMoreIterations)
                {
                    var err = bestUnique >= 0 && distComputed
                        ? _uniqueDist[(segToUnique[i] * uniqueCount) + bestUnique]
                        : Distance(targets[i], bestColor);
                    _error[i] = err;
                    _weight[i] = 1.0;
                    if (err > changeThreshold)
                    {
                        dirtyMask |= 1u << i;
                    }
                    else
                    {
                        dirtyMask &= ~(1u << i);
                    }
                }
            }

            if (hasMoreIterations && canCache)
            {
                var cached = cacheValidMask;
                while (cached != 0)
                {
                    var cu = BitOperations.TrailingZeroCount(cached);
                    cached &= cached - 1;
                    if ((cacheDepMask[cu] & bestMask) != 0)
                    {
                        cacheValidMask &= ~(1u << cu);
                    }
                }
            }
        }

        return planned;
    }

    private void FillUniqueDistances(ReadOnlySpan<Rgb> uniqueColors)
    {
        var uniqueCount = uniqueColors.Length;
        var dist = _uniqueDist;
        var perceptual = UsePerceptualDistance;
        for (var a = 0; a < uniqueCount; a++)
        {
            var rowA = a * uniqueCount;
            dist[rowA + a] = 0;
            var ca = uniqueColors[a];
            for (var b = a + 1; b < uniqueCount; b++)
            {
                var d = perceptual ? PerceptualDistance(ca, uniqueColors[b]) : ca.DistanceTo(uniqueColors[b]);
                dist[rowA + b] = d;
                dist[(b * uniqueCount) + a] = d;
            }
        }
    }

    /// <summary>
    /// The segments that <paramref name="candidateUnique"/> helps, and how much visible error it removes from them
    /// (weighted by how long each has waited). Uses precomputed pairwise distances between unique target colours.
    /// </summary>
    private (uint Mask, double Gain) EvaluateUnique(ReadOnlySpan<byte> segToUnique, int candidateUnique, int uniqueCount)
    {
        uint mask = 0;
        var gain = 0.0;
        var rowOffset = candidateUnique * uniqueCount;
        var dist = _uniqueDist;
        var error = _error;
        var weight = _weight;
        var changeThreshold = ChangeThreshold;
        var groupTolerance = GroupTolerance;
        var segmentCount = SegmentCount;

        for (var i = 0; i < segmentCount; i++)
        {
            var before = error[i];
            var after = dist[rowOffset + segToUnique[i]];
            var helps = after < before
                ? after <= groupTolerance || after * 2 <= before
                : after <= changeThreshold;
            if (!helps)
            {
                continue;
            }

            mask |= 1u << i;
            gain += weight[i] * ((before > changeThreshold ? before : 0) - (after > changeThreshold ? after : 0));
        }

        return (mask, gain);
    }

    /// <summary>
    /// The segments that <paramref name="color"/> helps, and how much visible error it removes from them (weighted
    /// by how long each has waited). A segment takes the colour when it ends up close to its target, or at least
    /// twice as close as before; one that is already right joins when it stays right, which refreshes it for free.
    /// </summary>
    private (uint Mask, double Gain) EvaluateColor(
        ReadOnlySpan<Rgb> targets,
        ReadOnlySpan<Rgb> uniqueColors,
        ReadOnlySpan<byte> segToUnique,
        Rgb color)
    {
        uint mask = 0;
        var gain = 0.0;
        var error = _error;
        var weight = _weight;
        var changeThreshold = ChangeThreshold;
        var groupTolerance = GroupTolerance;
        var perceptual = UsePerceptualDistance;
        var segmentCount = SegmentCount;

        if (uniqueColors.Length < segmentCount)
        {
            Span<int> distToUnique = stackalloc int[uniqueColors.Length];
            for (var u = 0; u < uniqueColors.Length; u++)
            {
                distToUnique[u] = perceptual ? PerceptualDistance(uniqueColors[u], color) : uniqueColors[u].DistanceTo(color);
            }

            for (var i = 0; i < segmentCount; i++)
            {
                var before = error[i];
                var after = distToUnique[segToUnique[i]];
                var helps = after < before
                    ? after <= groupTolerance || after * 2 <= before
                    : after <= changeThreshold;
                if (!helps)
                {
                    continue;
                }

                mask |= 1u << i;
                gain += weight[i] * ((before > changeThreshold ? before : 0) - (after > changeThreshold ? after : 0));
            }

            return (mask, gain);
        }

        for (var i = 0; i < segmentCount; i++)
        {
            var before = error[i];
            var after = perceptual ? PerceptualDistance(targets[i], color) : targets[i].DistanceTo(color);
            var helps = after < before
                ? after <= groupTolerance || after * 2 <= before
                : after <= changeThreshold;
            if (!helps)
            {
                continue;
            }

            mask |= 1u << i;
            gain += weight[i] * ((before > changeThreshold ? before : 0) - (after > changeThreshold ? after : 0));
        }

        return (mask, gain);
    }

    private (Rgb Color, uint Mask, int UniqueIndex) PlanRefresh(
        ReadOnlySpan<Rgb> targets,
        ReadOnlySpan<byte> segToUnique,
        int uniqueCount,
        bool distComputed,
        double now)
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
            return (default, 0, -1);
        }

        var color = targets[stalest];
        var stalestUnique = segToUnique[stalest];
        var changeThreshold = ChangeThreshold;
        uint mask = 0;
        if (distComputed)
        {
            var rowOffset = stalestUnique * uniqueCount;
            var dist = _uniqueDist;
            for (var i = 0; i < SegmentCount; i++)
            {
                if (dist[rowOffset + segToUnique[i]] <= changeThreshold)
                {
                    mask |= 1u << i;
                }
            }
        }
        else
        {
            for (var i = 0; i < SegmentCount; i++)
            {
                if (Distance(targets[i], color) <= changeThreshold)
                {
                    mask |= 1u << i;
                }
            }
        }

        return (color, mask, stalestUnique);
    }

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
        return peak >= DarkPeakLimit ? raw : DarkPerceptualTable[(peak * DarkPeakLimit) + raw];
    }

    private static byte[] BuildDarkPerceptualTable()
    {
        var table = new byte[DarkPeakLimit * DarkPeakLimit];
        for (var peak = 0; peak < DarkPeakLimit; peak++)
        {
            var boost = 1.0 + (2.0 * (DarkPeakLimit - peak) / DarkPeakLimit);
            var rowOffset = peak * DarkPeakLimit;
            for (var raw = 1; raw < DarkPeakLimit; raw++)
            {
                table[rowOffset + raw] = (byte)Math.Round(raw * boost, MidpointRounding.AwayFromZero);
            }
        }

        return table;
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

    private static Rgb LinearMeanFast(ReadOnlySpan<double> linR, ReadOnlySpan<double> linG, ReadOnlySpan<double> linB, uint mask)
    {
        double r = 0, g = 0, b = 0;
        var n = 0;
        var m = mask;
        while (m != 0)
        {
            var i = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            r += linR[i];
            g += linG[i];
            b += linB[i];
            n++;
        }

        if (n == 0)
        {
            return default;
        }

        var inv = 1.0 / n;
        return new Rgb(
            Srgb.FromLinearFast((float)(r * inv)),
            Srgb.FromLinearFast((float)(g * inv)),
            Srgb.FromLinearFast((float)(b * inv)));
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

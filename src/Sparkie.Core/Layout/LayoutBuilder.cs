using Sparkie.Core.Devices;

namespace Sparkie.Core.Layout;

public static class LayoutBuilder
{
    /// <summary>
    /// Zones for each of a device's segments; null where no run covers a segment (the segment stays dark).
    /// Later runs win when runs overlap.
    /// </summary>
    public static RectN?[] BuildZones(int segmentCount, IEnumerable<SegmentRun> runs, double overlap = 0, double edgeInset = 0)
    {
        var zones = new RectN?[Math.Max(0, segmentCount)];
        foreach (var run in runs)
        {
            for (var i = 0; i < run.Count; i++)
            {
                var segment = run.Start + i;
                if (segment >= 0 && segment < zones.Length)
                {
                    zones[segment] = run.ZoneAt(i, overlap, edgeInset);
                }
            }
        }

        return zones;
    }

    /// <summary>
    /// Resolves screen-sampling zones indexed by visual segment <c>v</c>: starts from <see cref="BuildZones"/>
    /// over <see cref="DeviceConfig.Runs"/>, overlays any per-segment <see cref="DeviceConfig.SegmentRegions"/> overrides,
    /// and nulls out <see cref="DeviceConfig.ExcludedSegments"/> so excluded segments stay dark with zero screen sampling.
    /// </summary>
    public static RectN?[] ResolveVisualZones(DeviceConfig device, double overlap = 0, double edgeInset = 0) =>
        ResolveVisualZonesCore(device, overlap, edgeInset, includeExcluded: false);

    /// <summary>
    /// Resolves placement geometry indexed by visual segment <c>v</c>, retaining rectangles for
    /// <see cref="DeviceConfig.ExcludedSegments"/> so perimeter previews can render turned-off segments in place
    /// while leaving genuinely unplaced segments <c>null</c>.
    /// </summary>
    public static RectN?[] ResolvePlacementZones(DeviceConfig device, double overlap = 0, double edgeInset = 0) =>
        ResolveVisualZonesCore(device, overlap, edgeInset, includeExcluded: true);

    private static RectN?[] ResolveVisualZonesCore(DeviceConfig device, double overlap, double edgeInset, bool includeExcluded)
    {
        ArgumentNullException.ThrowIfNull(device);

        var effectiveCount = Math.Max(1, device.EffectiveSegmentCount);
        if (effectiveCount == 1)
        {
            if (!includeExcluded && device.ExcludedSegments is { Count: > 0 } && device.ExcludedSegments.Contains(0))
            {
                return [null];
            }

            if (device.SegmentRegions is { Count: > 0 })
            {
                RectN? singleOverride = null;
                foreach (var mapping in device.SegmentRegions)
                {
                    if (mapping is { SegmentIndex: 0 })
                    {
                        singleOverride = mapping.Area.Clamped();
                    }
                }

                if (singleOverride is RectN area)
                {
                    return [area];
                }
            }

            return BuildZones(device.SegmentCount, device.Runs, overlap, edgeInset);
        }

        var zones = BuildZones(effectiveCount, device.Runs, overlap, edgeInset);
        if (device.SegmentRegions is { Count: > 0 })
        {
            foreach (var mapping in device.SegmentRegions)
            {
                if (mapping is not null && mapping.SegmentIndex >= 0 && mapping.SegmentIndex < effectiveCount)
                {
                    zones[mapping.SegmentIndex] = mapping.Area.Clamped();
                }
            }
        }

        if (!includeExcluded && device.ExcludedSegments is { Count: > 0 })
        {
            foreach (var index in device.ExcludedSegments)
            {
                if ((uint)index < (uint)zones.Length)
                {
                    zones[index] = null;
                }
            }
        }

        return zones;
    }

    /// <summary>A single run covering every segment along one edge.</summary>
    public static SegmentRun EdgeRun(EdgePreset edge, int segmentCount, bool reverse = false, double depth = 0.2) => new()
    {
        Start = 0,
        Count = Math.Max(1, segmentCount),
        Edge = edge,
        Reverse = reverse,
        Depth = depth,
    };

    /// <summary>
    /// Runs for a strip wrapped around the screen (classic ambilight), viewed from the front.
    /// Sides with a count of zero are skipped.
    /// </summary>
    public static List<SegmentRun> Perimeter(int left, int top, int right, int bottom, StartCorner start, bool clockwise, double depth = 0.15)
    {
        // Each side with the direction a clockwise walk takes along it.
        // Clockwise (viewed from the front): left side goes up, top goes right, right side goes down, bottom goes left.
        var sides = new (EdgePreset Edge, int Count, bool ReverseWhenClockwise)[]
        {
            (EdgePreset.Left, left, true),
            (EdgePreset.Top, top, false),
            (EdgePreset.Right, right, false),
            (EdgePreset.Bottom, bottom, true),
        };

        // Index of the side a walk from each corner begins on.
        var first = (start, clockwise) switch
        {
            (StartCorner.BottomLeft, true) => 0,
            (StartCorner.TopLeft, true) => 1,
            (StartCorner.TopRight, true) => 2,
            (StartCorner.BottomRight, true) => 3,
            (StartCorner.TopLeft, false) => 0,
            (StartCorner.BottomLeft, false) => 3,
            (StartCorner.BottomRight, false) => 2,
            _ => 1, // TopRight, counter-clockwise
        };

        var runs = new List<SegmentRun>();
        var next = 0;
        for (var step = 0; step < 4; step++)
        {
            var index = clockwise ? (first + step) % 4 : ((first - step) % 4 + 4) % 4;
            var (edge, count, reverseWhenClockwise) = sides[index];
            if (count <= 0)
            {
                continue;
            }

            var isVertical = edge is EdgePreset.Left or EdgePreset.Right;
            runs.Add(new SegmentRun
            {
                Start = next,
                Count = count,
                Edge = edge,
                From = isVertical && top > 0 ? depth : 0,
                To = isVertical && bottom > 0 ? 1 - depth : 1,
                Depth = depth,
                Reverse = clockwise ? reverseWhenClockwise : !reverseWhenClockwise,
            });
            next += count;
        }

        return runs;
    }

    /// <summary>
    /// Returns the centered visual segment indices along the bottom run to turn off for a monitor or TV stand gap.
    /// </summary>
    public static List<int> PerimeterBottomGapSegments(IEnumerable<SegmentRun> runs, int bottomGap)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (bottomGap <= 0)
        {
            return [];
        }

        SegmentRun? bottomRun = null;
        foreach (var run in runs)
        {
            if (run is { Edge: EdgePreset.Bottom, Count: > 0 })
            {
                bottomRun = run;
                break;
            }
        }

        if (bottomRun is null)
        {
            return [];
        }

        var gap = Math.Min(bottomGap, bottomRun.Count);
        var offset = (bottomRun.Count - gap) / 2;
        var result = new List<int>(gap);
        for (var i = 0; i < gap; i++)
        {
            result.Add(bottomRun.Start + offset + i);
        }

        return result;
    }
}

namespace Sparkie.Core.Layout;

/// <summary>
/// Consecutive segments that act as one: they all show a single colour, taken from all of their screen areas
/// together. Fewer distinct colours also means fewer Bluetooth messages, so grouped lights keep up better.
/// </summary>
public sealed class SegmentGroup
{
    /// <summary>Index of the group's first segment (0-based).</summary>
    public int Start { get; set; }

    public int Count { get; set; } = 2;

    /// <summary>Index just past the group's last segment.</summary>
    public int End => Start + Count;

    public SegmentGroup Clone() => (SegmentGroup)MemberwiseClone();

    public bool Overlaps(int start, int count) => start < End && Start < start + count;
}

public static class SegmentGroups
{
    /// <summary>
    /// For each of <paramref name="segmentCount"/> segments, the first segment of its group, or the segment itself
    /// when it isn't grouped. Null when no group joins two or more segments, so callers can skip the work.
    /// </summary>
    public static int[]? Leaders(int segmentCount, IEnumerable<SegmentGroup>? groups)
    {
        if (groups is null || segmentCount < 2)
        {
            return null;
        }

        // Which group covers each segment. Groups made with Combine never overlap; if a hand-edited settings file
        // has them overlap, the later group wins and what is left of the earlier one stays grouped.
        var owner = new int[segmentCount];
        Array.Fill(owner, -1);
        var index = 0;
        foreach (var group in groups)
        {
            var start = Math.Max(0, group.Start);
            var end = Math.Min(segmentCount, group.End);
            for (var i = start; i < end; i++)
            {
                owner[i] = index;
            }

            index++;
        }

        // Each unbroken stretch of one group is led by its first segment.
        var leaders = new int[segmentCount];
        var grouped = false;
        for (var i = 0; i < segmentCount; i++)
        {
            if (owner[i] >= 0 && i > 0 && owner[i - 1] == owner[i])
            {
                leaders[i] = leaders[i - 1];
                grouped = true;
            }
            else
            {
                leaders[i] = i;
            }
        }

        return grouped ? leaders : null;
    }

    /// <summary>
    /// Joins segments <paramref name="start"/> to <paramref name="start"/> + <paramref name="count"/> - 1 into one
    /// group. Groups that share a segment with it are replaced, and returned so the change can be explained.
    /// </summary>
    public static IReadOnlyList<SegmentGroup> Combine(List<SegmentGroup> groups, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (start < 0 || count < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "A group joins two or more segments.");
        }

        var replaced = groups.Where(g => g.Overlaps(start, count)).ToList();
        groups.RemoveAll(g => g.Overlaps(start, count));
        groups.Add(new SegmentGroup { Start = start, Count = count });
        groups.Sort((a, b) => a.Start.CompareTo(b.Start));
        return replaced;
    }

    /// <summary>"Segments 4–6", numbered from 1 as people count them.</summary>
    public static string Describe(SegmentGroup group) => $"Segments {group.Start + 1}–{group.End}";
}

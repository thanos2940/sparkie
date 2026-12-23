using System.Text.RegularExpressions;

namespace Sparkie.Core.Layout;

/// <summary>
/// Segments that act as one: they all show a single colour, taken from all of their screen areas together. Fewer
/// distinct colours also means fewer Bluetooth messages, so grouped lights keep up better. A group is either a range
/// of consecutive segments (<see cref="Start"/>, <see cref="Count"/>) or, when segments that aren't next to each
/// other were merged, an explicit list of <see cref="Members"/>.
/// </summary>
public sealed class SegmentGroup
{
    /// <summary>Index of the group's first segment (0-based).</summary>
    public int Start { get; set; }

    public int Count { get; set; } = 2;

    /// <summary>
    /// The visual segments of a group that isn't one consecutive range, sorted (null for a range group). When set,
    /// <see cref="Start"/> and <see cref="Count"/> only describe the span from the first to the last member.
    /// </summary>
    public List<int>? Members { get; set; }

    /// <summary>Index just past the group's last segment.</summary>
    public int End => Start + Count;

    /// <summary>True when the group lists its <see cref="Members"/> instead of being a consecutive range.</summary>
    public bool HasMembers => Members is { Count: >= 2 };

    /// <summary>Every segment in the group, in order.</summary>
    public IEnumerable<int> Indices => HasMembers ? Members! : Enumerable.Range(Start, Math.Max(0, Count));

    public SegmentGroup Clone()
    {
        var copy = (SegmentGroup)MemberwiseClone();
        copy.Members = Members is { } members ? [.. members] : null;
        return copy;
    }

    public bool Contains(int index) => HasMembers ? Members!.Contains(index) : index >= Start && index < End;

    public bool Overlaps(int start, int count) =>
        HasMembers ? Members!.Any(m => m >= start && m < start + count) : start < End && Start < start + count;

    /// <summary>Sorts and de-duplicates <see cref="Members"/>, and keeps <see cref="Start"/>/<see cref="Count"/> spanning them.</summary>
    public void NormalizeMembers()
    {
        if (Members is null)
        {
            return;
        }

        var cleaned = Members.Where(m => m >= 0).Distinct().Order().ToList();
        if (cleaned.Count < 2)
        {
            Members = null;
            if (cleaned.Count == 1)
            {
                Start = cleaned[0];
                Count = 1;
            }

            return;
        }

        Start = cleaned[0];
        Count = cleaned[^1] - cleaned[0] + 1;

        // A member list that is one unbroken range is stored as a plain range, as older versions wrote it.
        Members = cleaned.Count == Count ? null : cleaned;
    }
}

public static partial class SegmentGroups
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
        var memberGroups = new List<bool>();
        var index = 0;
        foreach (var group in groups)
        {
            memberGroups.Add(group.HasMembers);
            if (group.HasMembers)
            {
                foreach (var member in group.Members!)
                {
                    if ((uint)member < (uint)segmentCount)
                    {
                        owner[member] = index;
                    }
                }
            }
            else
            {
                var start = Math.Max(0, group.Start);
                var end = Math.Min(segmentCount, group.End);
                for (var i = start; i < end; i++)
                {
                    owner[i] = index;
                }
            }

            index++;
        }

        // A range group: each unbroken stretch of it is led by its first segment. A member group is led by its
        // first member, wherever the others are.
        var leaders = new int[segmentCount];
        var firstMember = new Dictionary<int, int>();
        var grouped = false;
        for (var i = 0; i < segmentCount; i++)
        {
            var g = owner[i];
            if (g >= 0 && memberGroups[g])
            {
                if (firstMember.TryGetValue(g, out var leader))
                {
                    leaders[i] = leader;
                    grouped = true;
                }
                else
                {
                    firstMember[g] = i;
                    leaders[i] = i;
                }
            }
            else if (g >= 0 && i > 0 && owner[i - 1] == g)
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
    /// Mask-aware overload of <see cref="Leaders(int, IEnumerable{SegmentGroup}?)"/> that detaches excluded indices
    /// (<c>leaders[i] = i</c>) and elects the first non-excluded member as the leader for each remaining group.
    /// Returns <see langword="null"/> when masking leaves no group with two or more active members.
    /// </summary>
    public static int[]? Leaders(int segmentCount, IEnumerable<SegmentGroup>? groups, bool[]? excludedMask)
    {
        var leaders = Leaders(segmentCount, groups);
        if (leaders is null || excludedMask is null || excludedMask.Length == 0)
        {
            return leaders;
        }

        var activeLeader = new int[segmentCount];
        Array.Fill(activeLeader, -1);
        var grouped = false;

        for (var i = 0; i < segmentCount; i++)
        {
            if (i < excludedMask.Length && excludedMask[i])
            {
                leaders[i] = i;
                continue;
            }

            var originalLeader = leaders[i];
            var elected = activeLeader[originalLeader];
            if (elected >= 0)
            {
                leaders[i] = elected;
                grouped = true;
            }
            else
            {
                activeLeader[originalLeader] = i;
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

    /// <summary>
    /// Joins any two or more segments into one group, whether or not they are next to each other (consecutive
    /// segments become a plain range). Groups that share a segment with it are replaced and returned.
    /// </summary>
    public static IReadOnlyList<SegmentGroup> Merge(List<SegmentGroup> groups, IEnumerable<int> segments)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var members = segments?.Where(s => s >= 0).Distinct().Order().ToList() ?? [];
        if (members.Count < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(segments), "A group joins two or more segments.");
        }

        var group = new SegmentGroup { Members = members };
        group.NormalizeMembers();
        var memberSet = members.ToHashSet();
        var replaced = groups.Where(g => g.Indices.Any(memberSet.Contains)).ToList();
        groups.RemoveAll(g => g.Indices.Any(memberSet.Contains));
        groups.Add(group);
        groups.Sort((a, b) => a.Start.CompareTo(b.Start));
        return replaced;
    }

    /// <summary>Removes every group that contains any of <paramref name="segments"/>; returns what was removed.</summary>
    public static IReadOnlyList<SegmentGroup> Split(List<SegmentGroup> groups, IEnumerable<int> segments)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var set = segments?.ToHashSet() ?? [];
        var removed = groups.Where(g => g.Indices.Any(set.Contains)).ToList();
        groups.RemoveAll(g => g.Indices.Any(set.Contains));
        return removed;
    }

    /// <summary>"Segments 4–6" (or "Segments 2, 5–6, 9" for merged segments), numbered from 1 as people count them.</summary>
    public static string Describe(SegmentGroup group) =>
        group.HasMembers ? $"Segments {Ranges(group.Members!)}" : $"Segments {group.Start + 1}–{group.End}";

    /// <summary>"1–3, 7, 9–10" for 0-based indices 0,1,2,6,8,9.</summary>
    public static string Ranges(IEnumerable<int> indices)
    {
        var parts = new List<string>();
        int? start = null, end = null;
        foreach (var i in indices.Distinct().Order())
        {
            if (start is null)
            {
                start = end = i;
            }
            else if (i == end + 1)
            {
                end = i;
            }
            else
            {
                parts.Add(Format(start.Value, end!.Value));
                start = end = i;
            }
        }

        if (start is not null)
        {
            parts.Add(Format(start.Value, end!.Value));
        }

        return string.Join(", ", parts);

        static string Format(int a, int b) => a == b ? $"{a + 1}" : $"{a + 1}–{b + 1}";
    }

    /// <summary>
    /// Reads segment numbers as people type them, 1-based ("1-6, 9", "12–15", "3 to 5"), into sorted 0-based indices
    /// below <paramref name="count"/>. False with a short <paramref name="error"/> when something can't be read or
    /// names a segment the light doesn't have.
    /// </summary>
    public static bool TryParseRanges(string? text, int count, out IReadOnlyList<int> segments, out string error)
    {
        segments = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Type segment numbers, like 1-6, 9.";
            return false;
        }

        var normalized = text
            .Replace('–', '-').Replace('—', '-').Replace('‒', '-').Replace('−', '-')
            .Replace("..", "-", StringComparison.Ordinal);
        normalized = RangeSeparatorPattern().Replace(normalized, "-");
        var result = new SortedSet<int>();
        foreach (var token in normalized.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = token.Split('-');
            if (parts.Length is < 1 or > 2 || !int.TryParse(parts[0], out var first) ||
                !int.TryParse(parts[^1], out var last))
            {
                error = $"Couldn't read \"{token}\". Type segment numbers, like 1-6, 9.";
                return false;
            }

            if (first > last)
            {
                (first, last) = (last, first);
            }

            if (first < 1 || last > count)
            {
                error = count <= 1 ? "This light has only segment 1." : $"Segments go from 1 to {count}.";
                return false;
            }

            for (var n = first; n <= last; n++)
            {
                result.Add(n - 1);
            }
        }

        if (result.Count == 0)
        {
            error = "Type segment numbers, like 1-6, 9.";
            return false;
        }

        segments = [.. result];
        return true;
    }

    [GeneratedRegex(@"\s*(-|\bto\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex RangeSeparatorPattern();
}

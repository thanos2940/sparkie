using Sparkie.Core.Devices;

namespace Sparkie.Core.Layout;

/// <summary>
/// Undo and redo for one light's layout: its runs, merged segments, wiring (calibration), custom screen areas and
/// hand-made arrangement. The history looks at the layout after every change (<see cref="Observe"/>) and keeps the
/// layout from before it, so every way of changing a layout can be undone without each one having to remember to.
/// </summary>
public sealed class LayoutHistory
{
    /// <summary>Steps kept by default; the oldest are forgotten first.</summary>
    public const int DefaultCapacity = 50;

    private readonly int _capacity;
    private readonly LinkedList<HistoryEntry> _undo = new();
    private readonly Stack<HistoryEntry> _redo = new();
    private State? _baseline;
    private int _baselineCount;
    private string? _mergeKey;

    private readonly record struct HistoryEntry(State State, long? GroupId);

    public LayoutHistory(int capacity = DefaultCapacity) => _capacity = Math.Max(1, capacity);

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>Group id of the next step to undo, or null when ungrouped or empty.</summary>
    public long? PeekUndoGroupId() => _undo.Last?.Value.GroupId;

    /// <summary>Group id of the next step to redo, or null when ungrouped or empty.</summary>
    public long? PeekRedoGroupId() => _redo.Count > 0 ? _redo.Peek().GroupId : null;

    /// <summary>Starts afresh from <paramref name="device"/>'s layout as it is now, with nothing to undo or redo.</summary>
    public void Reset(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);
        Reset(device, Capture(device));
    }

    /// <summary>
    /// Looks at <paramref name="device"/>'s layout after a change. When it differs from the last look, the layout from
    /// before becomes a step to undo and what could be redone is forgotten. Changes in a row with the same
    /// <paramref name="mergeKey"/> (a slider being dragged, a tile nudged with the arrow keys) are one step. A changed
    /// segment count starts the history afresh: the older layouts were made for another number of segments.
    /// Returns true when the layout changed.
    /// </summary>
    public bool Observe(DeviceConfig device, string? mergeKey = null, long? groupId = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (_baseline is null || device.SegmentCount != _baselineCount)
        {
            Reset(device, Capture(device));
            return false;
        }

        if (_baseline.Matches(device))
        {
            return false;
        }

        if (groupId is not null || mergeKey is null || mergeKey != _mergeKey || _undo.Count == 0)
        {
            Push(new HistoryEntry(_baseline, groupId));
        }

        _redo.Clear();
        _baseline = Capture(device);
        _mergeKey = groupId is null ? mergeKey : null;
        return true;
    }

    /// <summary>The next change is a step of its own, even with the same merge key (another selection was picked).</summary>
    public void BreakMerge() => _mergeKey = null;

    /// <summary>Puts back the layout from before the last change. False when there is nothing to undo.</summary>
    public bool Undo(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);

        // A change nobody reported is a step too, so Undo never skips past it.
        Observe(device);
        _mergeKey = null;
        if (_undo.Last is not { } last)
        {
            return false;
        }

        _undo.RemoveLast();
        _redo.Push(new HistoryEntry(_baseline!, last.Value.GroupId));
        Restore(device, last.Value.State);
        _baseline = last.Value.State;
        return true;
    }

    /// <summary>Makes the last undone change again. False when there is nothing to redo.</summary>
    public bool Redo(DeviceConfig device)
    {
        ArgumentNullException.ThrowIfNull(device);

        // A change made since the undo replaces what could be redone.
        Observe(device);
        _mergeKey = null;
        if (!_redo.TryPop(out var next))
        {
            return false;
        }

        Push(new HistoryEntry(_baseline!, next.GroupId));
        Restore(device, next.State);
        _baseline = next.State;
        return true;
    }

    private void Reset(DeviceConfig device, State state)
    {
        _undo.Clear();
        _redo.Clear();
        _mergeKey = null;
        _baseline = state;
        _baselineCount = device.SegmentCount;
    }

    private void Push(HistoryEntry entry)
    {
        _undo.AddLast(entry);
        while (_undo.Count > _capacity)
        {
            _undo.RemoveFirst();
        }
    }

    private static State Capture(DeviceConfig device) => new(
        Runs: CloneList(device.Runs, static r => r.Clone()),
        Groups: CloneList(device.Groups, static g => g.Clone()),
        Calibration: device.Calibration?.Clone() ?? new SegmentCalibration(),
        SegmentRegions: CloneList(device.SegmentRegions, static r => r.Clone()),
        ExcludedSegments: device.ExcludedSegments is { Count: > 0 } ? [.. device.ExcludedSegments] : [],
        CustomLayout: device.CustomLayout?.Clone(),
        CanvasX: device.CanvasX,
        CanvasY: device.CanvasY,
        CanvasScale: device.CanvasScale,
        CanvasRotationDeg: device.CanvasRotationDeg,
        CanvasFlipX: device.CanvasFlipX,
        CanvasFlipY: device.CanvasFlipY);

    private static void Restore(DeviceConfig device, State state)
    {
        device.Runs = CloneList(state.Runs, static r => r.Clone());
        device.Groups = CloneList(state.Groups, static g => g.Clone());
        device.Calibration = state.Calibration.Clone();
        device.SegmentRegions = CloneList(state.SegmentRegions, static r => r.Clone());
        device.ExcludedSegments = state.ExcludedSegments.Count > 0 ? [.. state.ExcludedSegments] : [];
        device.CustomLayout = state.CustomLayout?.Clone();
        device.CanvasX = state.CanvasX;
        device.CanvasY = state.CanvasY;
        device.CanvasScale = state.CanvasScale;
        device.CanvasRotationDeg = state.CanvasRotationDeg;
        device.CanvasFlipX = state.CanvasFlipX;
        device.CanvasFlipY = state.CanvasFlipY;
    }

    private static List<T> CloneList<T>(List<T>? source, Func<T, T> clone)
        where T : class
    {
        if (source is null || source.Count == 0)
        {
            return [];
        }

        var copy = new List<T>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var item = source[i];
            if (item is not null)
            {
                copy.Add(clone(item));
            }
        }

        return copy;
    }

    private sealed class State(
        List<SegmentRun> Runs,
        List<SegmentGroup> Groups,
        SegmentCalibration Calibration,
        List<SegmentRegionMapping> SegmentRegions,
        List<int> ExcludedSegments,
        CustomSegmentLayout? CustomLayout,
        double? CanvasX,
        double? CanvasY,
        double? CanvasScale,
        double? CanvasRotationDeg,
        bool? CanvasFlipX,
        bool? CanvasFlipY)
    {
        public List<SegmentRun> Runs { get; } = Runs;

        public List<SegmentGroup> Groups { get; } = Groups;

        public SegmentCalibration Calibration { get; } = Calibration;

        public List<SegmentRegionMapping> SegmentRegions { get; } = SegmentRegions;

        public List<int> ExcludedSegments { get; } = ExcludedSegments;

        public CustomSegmentLayout? CustomLayout { get; } = CustomLayout;

        public double? CanvasX { get; } = CanvasX;

        public double? CanvasY { get; } = CanvasY;

        public double? CanvasScale { get; } = CanvasScale;

        public double? CanvasRotationDeg { get; } = CanvasRotationDeg;

        public bool? CanvasFlipX { get; } = CanvasFlipX;

        public bool? CanvasFlipY { get; } = CanvasFlipY;

        public bool Matches(DeviceConfig device) =>
            Nullable.Equals(CanvasX, device.CanvasX) &&
            Nullable.Equals(CanvasY, device.CanvasY) &&
            Nullable.Equals(CanvasScale, device.CanvasScale) &&
            Nullable.Equals(CanvasRotationDeg, device.CanvasRotationDeg) &&
            Nullable.Equals(CanvasFlipX, device.CanvasFlipX) &&
            Nullable.Equals(CanvasFlipY, device.CanvasFlipY) &&
            CalibrationEquals(Calibration, device.Calibration) &&
            RunsEqual(Runs, device.Runs) &&
            GroupsEqual(Groups, device.Groups) &&
            RegionsEqual(SegmentRegions, device.SegmentRegions) &&
            IntListEqualsNonNull(ExcludedSegments, device.ExcludedSegments) &&
            CustomLayoutEquals(CustomLayout, device.CustomLayout);

        private static bool RunsEqual(List<SegmentRun> saved, List<SegmentRun>? current)
        {
            var count = current?.Count ?? 0;
            if (saved.Count != count)
            {
                return false;
            }

            for (var i = 0; i < saved.Count; i++)
            {
                var a = saved[i];
                var b = current![i];
                if (b is null ||
                    a.Start != b.Start ||
                    a.Count != b.Count ||
                    a.Edge != b.Edge ||
                    !a.From.Equals(b.From) ||
                    !a.To.Equals(b.To) ||
                    !a.Depth.Equals(b.Depth) ||
                    a.Reverse != b.Reverse ||
                    !a.CustomArea.Equals(b.CustomArea) ||
                    a.CustomAxis != b.CustomAxis)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool GroupsEqual(List<SegmentGroup> saved, List<SegmentGroup>? current)
        {
            var count = current?.Count ?? 0;
            if (saved.Count != count)
            {
                return false;
            }

            for (var i = 0; i < saved.Count; i++)
            {
                var a = saved[i];
                var b = current![i];
                if (b is null ||
                    a.Start != b.Start ||
                    a.Count != b.Count ||
                    !IntListEquals(a.Members, b.Members))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool CalibrationEquals(SegmentCalibration saved, SegmentCalibration? current)
        {
            if (current is null)
            {
                return saved.Orientation == DeviceOrientation.Default &&
                    !saved.FlipHorizontal &&
                    !saved.FlipVertical &&
                    !saved.Reversed &&
                    saved.VisualToHardware is null;
            }

            return saved.Orientation == current.Orientation &&
                saved.FlipHorizontal == current.FlipHorizontal &&
                saved.FlipVertical == current.FlipVertical &&
                saved.Reversed == current.Reversed &&
                IntListEquals(saved.VisualToHardware, current.VisualToHardware);
        }

        private static bool RegionsEqual(List<SegmentRegionMapping> saved, List<SegmentRegionMapping>? current)
        {
            var count = current?.Count ?? 0;
            if (saved.Count != count)
            {
                return false;
            }

            for (var i = 0; i < saved.Count; i++)
            {
                var a = saved[i];
                var b = current![i];
                if (b is null ||
                    a.SegmentIndex != b.SegmentIndex ||
                    !a.Area.Equals(b.Area))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool CustomLayoutEquals(CustomSegmentLayout? saved, CustomSegmentLayout? current)
        {
            if (ReferenceEquals(saved, current))
            {
                return true;
            }

            if (saved is null || current is null)
            {
                return false;
            }

            if (!saved.AspectRatio.Equals(current.AspectRatio) || saved.GridRows != current.GridRows)
            {
                return false;
            }

            var savedNodes = saved.Nodes;
            var currentNodes = current.Nodes;
            var count = currentNodes?.Count ?? 0;
            if (savedNodes.Count != count)
            {
                return false;
            }

            for (var i = 0; i < savedNodes.Count; i++)
            {
                var a = savedNodes[i];
                var b = currentNodes![i];
                if (b is null ||
                    !a.Bounds.Equals(b.Bounds) ||
                    !string.Equals(a.Part, b.Part, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IntListEquals(List<int>? a, List<int>? b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }

            if (a is null || b is null || a.Count != b.Count)
            {
                return false;
            }

            for (var i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IntListEqualsNonNull(List<int> saved, List<int>? current)
        {
            var count = current?.Count ?? 0;
            if (saved.Count != count)
            {
                return false;
            }

            for (var i = 0; i < saved.Count; i++)
            {
                if (saved[i] != current![i])
                {
                    return false;
                }
            }

            return true;
        }
    }
}

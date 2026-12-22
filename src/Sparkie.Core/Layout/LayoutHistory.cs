using System.Text.Json;
using Sparkie.Core.Config;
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
    private readonly LinkedList<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private string? _baseline;
    private int _baselineCount;
    private string? _mergeKey;

    public LayoutHistory(int capacity = DefaultCapacity) => _capacity = Math.Max(1, capacity);

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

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
    public bool Observe(DeviceConfig device, string? mergeKey = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        var now = Capture(device);
        if (_baseline is null || device.SegmentCount != _baselineCount)
        {
            Reset(device, now);
            return false;
        }

        if (now == _baseline)
        {
            return false;
        }

        if (mergeKey is null || mergeKey != _mergeKey || _undo.Count == 0)
        {
            Push(_baseline);
        }

        _redo.Clear();
        _baseline = now;
        _mergeKey = mergeKey;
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
        _redo.Push(_baseline!);
        Restore(device, last.Value);
        _baseline = Capture(device);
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

        Push(_baseline!);
        Restore(device, next);
        _baseline = Capture(device);
        return true;
    }

    private void Reset(DeviceConfig device, string state)
    {
        _undo.Clear();
        _redo.Clear();
        _mergeKey = null;
        _baseline = state;
        _baselineCount = device.SegmentCount;
    }

    private void Push(string state)
    {
        _undo.AddLast(state);
        while (_undo.Count > _capacity)
        {
            _undo.RemoveFirst();
        }
    }

    private static string Capture(DeviceConfig device) => JsonSerializer.Serialize(new State
    {
        Runs = device.Runs ?? [],
        Groups = device.Groups ?? [],
        Calibration = device.Calibration ?? new SegmentCalibration(),
        SegmentRegions = device.SegmentRegions ?? [],
        ExcludedSegments = device.ExcludedSegments ?? [],
        CustomLayout = device.CustomLayout,
        CanvasX = device.CanvasX,
        CanvasY = device.CanvasY,
        CanvasScale = device.CanvasScale,
        CanvasRotationDeg = device.CanvasRotationDeg,
    }, ConfigStore.JsonOptions);

    private static void Restore(DeviceConfig device, string json)
    {
        var state = JsonSerializer.Deserialize<State>(json, ConfigStore.JsonOptions) ?? new State();
        device.Runs = state.Runs ?? [];
        device.Groups = state.Groups ?? [];
        device.Calibration = state.Calibration ?? new SegmentCalibration();
        device.SegmentRegions = state.SegmentRegions ?? [];
        device.ExcludedSegments = state.ExcludedSegments ?? [];
        device.CustomLayout = state.CustomLayout;
        device.CanvasX = state.CanvasX;
        device.CanvasY = state.CanvasY;
        device.CanvasScale = state.CanvasScale;
        device.CanvasRotationDeg = state.CanvasRotationDeg;
    }

    private sealed class State
    {
        public List<SegmentRun> Runs { get; set; } = [];

        public List<SegmentGroup> Groups { get; set; } = [];

        public SegmentCalibration Calibration { get; set; } = new();

        public List<SegmentRegionMapping> SegmentRegions { get; set; } = [];

        public List<int> ExcludedSegments { get; set; } = [];

        public CustomSegmentLayout? CustomLayout { get; set; }

        public double? CanvasX { get; set; }

        public double? CanvasY { get; set; }

        public double? CanvasScale { get; set; }

        public double? CanvasRotationDeg { get; set; }
    }
}

namespace Sparkie.Core.Capture;

/// <summary>
/// Occupancy state of a slot in <see cref="DxgiStagingRing"/>.
/// </summary>
internal enum DxgiStagingSlotState
{
    Empty,
    InFlight,
}

/// <summary>
/// Metadata for an in-flight or completed staging texture slot in <see cref="DxgiStagingRing"/>.
/// </summary>
public readonly record struct DxgiStagingSlot(int Index, bool ProtectedContent);

/// <summary>
/// Portable FIFO coordinator for a 2-slot DXGI staging texture ring buffer.
/// Tracks slot occupancy, read/write indices, and per-slot protected-content flags so GPU downscaling
/// and staging copies can overlap with non-blocking CPU readback (<c>MapFlags.DoNotWait</c>).
/// </summary>
public sealed class DxgiStagingRing
{
    public const int SlotCount = 2;

    private readonly SlotEntry[] _slots;
    private int _readIndex;
    private int _writeIndex;
    private int _inFlightCount;

    public DxgiStagingRing(int slotCount = SlotCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slotCount, 1);
        _slots = new SlotEntry[slotCount];
    }

    internal int Capacity => _slots.Length;

    internal int InFlightCount => _inFlightCount;

    public bool HasFreeSlot => _inFlightCount < _slots.Length;

    public bool HasInFlight => _inFlightCount > 0;

    internal int ReadIndex => _readIndex;

    internal int WriteIndex => _writeIndex;

    /// <summary>
    /// Returns the occupancy state of the specified staging slot.
    /// </summary>
    internal DxgiStagingSlotState GetSlotState(int slotIndex) => _slots[slotIndex].State;

    /// <summary>
    /// Returns <c>0</c> when at least one staging slot is already in flight so pending GPU readbacks
    /// drain immediately on static desktops; otherwise returns <paramref name="budgetMs"/> clamped to &gt;= 0.
    /// </summary>
    public int GetAcquireTimeoutMs(int budgetMs) => HasInFlight ? 0 : Math.Max(0, budgetMs);

    /// <summary>
    /// Reserves the next free FIFO write slot for a newly queued GPU staging copy.
    /// Returns <see langword="false"/> when all slots are already in flight (backpressure).
    /// </summary>
    public bool TryReserveWriteSlot(bool protectedContent, out int slotIndex)
    {
        if (!HasFreeSlot)
        {
            slotIndex = -1;
            return false;
        }

        slotIndex = _writeIndex;
        _slots[slotIndex] = new SlotEntry(DxgiStagingSlotState.InFlight, protectedContent);
        _writeIndex = (_writeIndex + 1) % _slots.Length;
        _inFlightCount++;
        return true;
    }

    /// <summary>
    /// Peeks the oldest in-flight slot without consuming it, allowing retries on <c>DXGI_ERROR_WAS_STILL_DRAWING</c>.
    /// </summary>
    public bool TryPeekInFlight(out DxgiStagingSlot slot)
    {
        if (!HasInFlight)
        {
            slot = default;
            return false;
        }

        slot = new DxgiStagingSlot(_readIndex, _slots[_readIndex].ProtectedContent);
        return true;
    }

    /// <summary>
    /// Marks the oldest in-flight slot as empty after CPU readback completes and advances the read index.
    /// </summary>
    public DxgiStagingSlot CompleteReadback()
    {
        if (!HasInFlight)
        {
            throw new InvalidOperationException("No in-flight staging slot to complete.");
        }

        var index = _readIndex;
        var entry = _slots[index];
        _slots[index] = default;
        _readIndex = (_readIndex + 1) % _slots.Length;
        _inFlightCount--;
        return new DxgiStagingSlot(index, entry.ProtectedContent);
    }

    /// <summary>
    /// Clears all slots and resets read/write indices (for example, on desktop format or resolution changes).
    /// </summary>
    public void Reset()
    {
        Array.Clear(_slots);
        _readIndex = 0;
        _writeIndex = 0;
        _inFlightCount = 0;
    }

    private readonly record struct SlotEntry(DxgiStagingSlotState State, bool ProtectedContent);
}

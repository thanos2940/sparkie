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
/// <param name="QueuedAt">Timestamp of when the picture was queued, as given by whoever queued it.</param>
public readonly record struct DxgiStagingSlot(int Index, bool ProtectedContent, long QueuedAt = 0);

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
    public bool TryReserveWriteSlot(bool protectedContent, out int slotIndex, long queuedAt = 0)
    {
        if (!HasFreeSlot)
        {
            slotIndex = -1;
            return false;
        }

        slotIndex = _writeIndex;
        _slots[slotIndex] = new SlotEntry(DxgiStagingSlotState.InFlight, protectedContent, queuedAt);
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

        slot = Describe(_readIndex);
        return true;
    }

    /// <summary>
    /// Peeks the newest in-flight slot without consuming it.
    /// </summary>
    public bool TryPeekNewest(out DxgiStagingSlot slot)
    {
        if (!HasInFlight)
        {
            slot = default;
            return false;
        }

        slot = Describe((_writeIndex + _slots.Length - 1) % _slots.Length);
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

        var slot = Describe(_readIndex);
        _slots[_readIndex] = default;
        _readIndex = (_readIndex + 1) % _slots.Length;
        _inFlightCount--;
        return slot;
    }

    /// <summary>
    /// Marks the newest in-flight slot as empty after CPU readback completes, and drops the older ones unread:
    /// their pictures are out of date.
    /// </summary>
    public DxgiStagingSlot CompleteNewest()
    {
        while (_inFlightCount > 1)
        {
            CompleteReadback();
        }

        return CompleteReadback();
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

    private DxgiStagingSlot Describe(int index) => new(index, _slots[index].ProtectedContent, _slots[index].QueuedAt);

    private readonly record struct SlotEntry(DxgiStagingSlotState State, bool ProtectedContent, long QueuedAt);
}

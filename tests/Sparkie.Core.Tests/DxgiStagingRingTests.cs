using Sparkie.Core.Capture;
using Xunit;

namespace Sparkie.Core.Tests;

public class DxgiStagingRingTests
{
    [Fact]
    public void InitialState_HasTwoEmptySlotsAndUsesFullAcquireTimeout()
    {
        var ring = new DxgiStagingRing();

        Assert.Equal(DxgiStagingRing.SlotCount, ring.Capacity);
        Assert.Equal(2, ring.Capacity);
        Assert.Equal(0, ring.InFlightCount);
        Assert.True(ring.HasFreeSlot);
        Assert.False(ring.HasInFlight);
        Assert.Equal(0, ring.ReadIndex);
        Assert.Equal(0, ring.WriteIndex);
        Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(0));
        Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(1));
        Assert.False(ring.TryPeekInFlight(out _));
        Assert.Equal(16, ring.GetAcquireTimeoutMs(16));
        Assert.Equal(0, ring.GetAcquireTimeoutMs(-5));
    }

    [Fact]
    public void OneFramePipelining_PreservesFifoOrderWrapAroundAndProtectedContent()
    {
        var ring = new DxgiStagingRing();

        // Tick 1: queue frame 0 into slot 0 (protected = false).
        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var slot0));
        Assert.Equal(0, slot0);
        Assert.Equal(1, ring.InFlightCount);
        Assert.Equal(DxgiStagingSlotState.InFlight, ring.GetSlotState(0));
        Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(1));
        Assert.Equal(0, ring.GetAcquireTimeoutMs(16));

        // Tick 2: queue frame 1 into slot 1 (protected = true), then complete oldest (slot 0).
        Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out var slot1));
        Assert.Equal(1, slot1);
        Assert.Equal(2, ring.InFlightCount);
        Assert.False(ring.HasFreeSlot);

        Assert.True(ring.TryPeekInFlight(out var peek0));
        Assert.Equal(new DxgiStagingSlot(0, ProtectedContent: false), peek0);

        var completed0 = ring.CompleteReadback();
        Assert.Equal(peek0, completed0);
        Assert.Equal(1, ring.InFlightCount);
        Assert.True(ring.HasFreeSlot);
        Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(0));
        Assert.Equal(DxgiStagingSlotState.InFlight, ring.GetSlotState(1));

        // Tick 3: wrap around write index to slot 0 (protected = false), then complete slot 1 (protected = true).
        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var slot2));
        Assert.Equal(0, slot2);
        Assert.Equal(2, ring.InFlightCount);

        Assert.True(ring.TryPeekInFlight(out var peek1));
        Assert.Equal(new DxgiStagingSlot(1, ProtectedContent: true), peek1);

        var completed1 = ring.CompleteReadback();
        Assert.Equal(peek1, completed1);
        Assert.Equal(1, ring.InFlightCount);
        Assert.Equal(0, ring.ReadIndex);
        Assert.Equal(1, ring.WriteIndex);

        // Drain final frame in slot 0.
        Assert.True(ring.TryPeekInFlight(out var peek2));
        Assert.Equal(new DxgiStagingSlot(0, ProtectedContent: false), peek2);
        Assert.Equal(peek2, ring.CompleteReadback());
        Assert.False(ring.HasInFlight);
        Assert.Equal(16, ring.GetAcquireTimeoutMs(16));
    }

    [Fact]
    public void Backpressure_RejectsReservationsWhenBothSlotsAreInFlight()
    {
        var ring = new DxgiStagingRing();

        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var first));
        Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out var second));
        Assert.Equal(0, first);
        Assert.Equal(1, second);
        Assert.False(ring.HasFreeSlot);
        Assert.Equal(2, ring.InFlightCount);

        // Third reservation fails until oldest slot completes.
        Assert.False(ring.TryReserveWriteSlot(protectedContent: false, out var rejected));
        Assert.Equal(-1, rejected);
        Assert.Equal(2, ring.InFlightCount);

        // Completing oldest slot frees slot 0 for the next frame.
        var completed = ring.CompleteReadback();
        Assert.Equal(0, completed.Index);
        Assert.False(completed.ProtectedContent);
        Assert.True(ring.HasFreeSlot);

        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var reused));
        Assert.Equal(0, reused);
        Assert.False(ring.HasFreeSlot);
    }

    [Fact]
    public void StaticDesktopDrain_UsesZeroAcquireTimeoutUntilRingIsEmpty()
    {
        var ring = new DxgiStagingRing();

        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out _));
        Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out _));

        // While two slots are in flight, acquire timeout is 0 ms.
        Assert.Equal(0, ring.GetAcquireTimeoutMs(33));

        // Drain first frame without queuing new frames; timeout remains 0 ms while second frame is still in flight.
        Assert.Equal(0, ring.CompleteReadback().Index);
        Assert.True(ring.HasInFlight);
        Assert.Equal(0, ring.GetAcquireTimeoutMs(33));

        // Drain final frame; ring is now empty and returns full acquire timeout budget.
        var last = ring.CompleteReadback();
        Assert.Equal(1, last.Index);
        Assert.True(last.ProtectedContent);
        Assert.False(ring.HasInFlight);
        Assert.Equal(33, ring.GetAcquireTimeoutMs(33));
    }

    [Fact]
    public void WasStillDrawingRetry_LeavesOldestSlotInFlightUntilCompleted()
    {
        var ring = new DxgiStagingRing();

        Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out var slot0));
        Assert.Equal(0, slot0);

        // Multiple WasStillDrawing polls must keep slot 0 in flight without advancing indices.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.True(ring.TryPeekInFlight(out var peeked));
            Assert.Equal(new DxgiStagingSlot(0, ProtectedContent: true), peeked);
            Assert.Equal(1, ring.InFlightCount);
            Assert.Equal(0, ring.ReadIndex);
            Assert.Equal(DxgiStagingSlotState.InFlight, ring.GetSlotState(0));
        }

        var completed = ring.CompleteReadback();
        Assert.Equal(new DxgiStagingSlot(0, ProtectedContent: true), completed);
        Assert.False(ring.HasInFlight);
        Assert.False(ring.TryPeekInFlight(out _));
    }

    [Fact]
    public void Reset_ClearsInFlightSlotsAndResetsIndicesOnFormatChange()
    {
        var ring = new DxgiStagingRing();

        Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out _));
        Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out _));
        Assert.Equal(0, ring.CompleteReadback().Index);
        Assert.Equal(1, ring.ReadIndex);
        Assert.Equal(0, ring.WriteIndex);

        ring.Reset();

        Assert.Equal(0, ring.InFlightCount);
        Assert.Equal(0, ring.ReadIndex);
        Assert.Equal(0, ring.WriteIndex);
        Assert.True(ring.HasFreeSlot);
        Assert.False(ring.HasInFlight);
        Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(0));
        Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(1));
        Assert.False(ring.TryPeekInFlight(out _));
        Assert.Equal(16, ring.GetAcquireTimeoutMs(16));

        // Fresh reservation after reset starts cleanly at slot 0 with cleared metadata.
        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var freshSlot));
        Assert.Equal(0, freshSlot);
        Assert.True(ring.TryPeekInFlight(out var peeked));
        Assert.Equal(new DxgiStagingSlot(0, ProtectedContent: false), peeked);
    }

    [Fact]
    public void CompleteNewest_ReturnsTheNewestSlotAndDropsOlderOnes()
    {
        var ring = new DxgiStagingRing();
        Assert.False(ring.TryPeekNewest(out _));
        Assert.Throws<InvalidOperationException>(() => ring.CompleteNewest());

        // Several rounds, so that the newest slot is the first and the last one in turn.
        for (var round = 0; round < 5; round++)
        {
            Assert.True(ring.TryReserveWriteSlot(protectedContent: true, out var first, queuedAt: 100 + round));
            Assert.True(ring.TryPeekNewest(out var onlyOne));
            Assert.Equal(new DxgiStagingSlot(first, ProtectedContent: true, QueuedAt: 100 + round), onlyOne);

            Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var second, queuedAt: 200 + round));
            Assert.NotEqual(first, second);
            Assert.True(ring.TryPeekNewest(out var newest));
            Assert.Equal(new DxgiStagingSlot(second, ProtectedContent: false, QueuedAt: 200 + round), newest);
            Assert.True(ring.TryPeekInFlight(out var oldest));
            Assert.Equal(onlyOne, oldest);

            Assert.Equal(newest, ring.CompleteNewest());
            Assert.False(ring.HasInFlight);
            Assert.True(ring.HasFreeSlot);
            Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(0));
            Assert.Equal(DxgiStagingSlotState.Empty, ring.GetSlotState(1));

            // Moves both indices on by one.
            Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var single));
            Assert.Equal(single, ring.CompleteNewest().Index);
        }
    }

    [Fact]
    public void InvalidOperations_ThrowExpectedExceptions()
    {
        var ring = new DxgiStagingRing();

        Assert.Throws<InvalidOperationException>(() => ring.CompleteReadback());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DxgiStagingRing(0));
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using Sparkie.Core.Capture;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class WgcFrameWaiterTests
{
    [Fact]
    public async Task StaleSignal_AfterImmediateDrain_DoesNotCauseZeroMsBailoutOnNextTick()
    {
        var ct = TestContext.Current.CancellationToken;
        using var waiter = new WgcFrameWaiter();
        var frames = new ConcurrentQueue<string>();

        // Tick 1: frame arrives, signal is set, and another signal fires while draining (leaving signal stale).
        frames.Enqueue("frame-1");
        waiter.Signal();
        var first = waiter.WaitForLatestFrame(
            timeoutMs: 250,
            static remaining => remaining,
            () =>
            {
                waiter.Signal();
                return frames.TryDequeue(out var item) ? item : null;
            },
            static () => false);
        Assert.Equal("frame-1", first);

        // Tick 2: no frame is queued yet. A background producer enqueues frame-2 only after the first drain sees empty.
        using var firstDrainEmpty = new ManualResetEventSlim(initialState: false);
        var producer = Task.Run(
            () =>
            {
                Assert.True(firstDrainEmpty.Wait(TimeSpan.FromSeconds(5), ct));
                frames.Enqueue("frame-2");
                waiter.Signal();
            },
            ct);

        var second = waiter.WaitForLatestFrame(
            timeoutMs: 250,
            static remaining => remaining,
            () =>
            {
                if (frames.TryDequeue(out var item))
                {
                    return item;
                }

                firstDrainEmpty.Set();
                return null;
            },
            static () => false);

        await producer;
        Assert.Equal("frame-2", second);
    }

    [Fact]
    public void ConcurrentArrivalBetweenDrainAndWait_IsNotLost()
    {
        using var waiter = new WgcFrameWaiter();
        string? pending = null;
        var drainCalls = 0;

        // Simulate OnFrameArrived firing right after DrainToLatestFrame sees empty and before Wait runs.
        var result = waiter.WaitForLatestFrame(
            timeoutMs: 250,
            static remaining => remaining,
            () =>
            {
                drainCalls++;
                if (drainCalls == 1)
                {
                    pending = "arrived-during-race";
                    waiter.Signal();
                    return null;
                }

                var frame = pending;
                pending = null;
                return frame;
            },
            static () => false);

        Assert.Equal("arrived-during-race", result);
        Assert.Equal(2, drainCalls);
    }

    [Fact]
    public void InFlightStagingSlot_UsesZeroWaitTimeout_AndDrainsPendingReadback()
    {
        const int frameTimeMs = 33;
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var readback = new DxgiReadback(clock, () => clock.Move(TimeSpan.FromMilliseconds(1)));
        var finishedAt = new double[DxgiStagingRing.SlotCount];
        using var waiter = new WgcFrameWaiter(clock);

        double Now() => clock.GetElapsedTime(0).TotalMilliseconds;

        ScreenFrame? TryRead(bool newest)
        {
            if (!(newest ? ring.TryPeekNewest(out var slot) : ring.TryPeekInFlight(out slot)) ||
                Now() < finishedAt[slot.Index])
            {
                return null;
            }

            var completed = newest ? ring.CompleteNewest() : ring.CompleteReadback();
            readback.Delivered(completed.QueuedAt);
            return new ScreenFrame(1, 1, new byte[4], completed.Index + 1);
        }

        // Tick 1: WGC delivers a frame, GPU needs 20 ms (> 11 ms readback wait cap), leaving slot 0 in flight.
        var tick1Start = Now();
        var pendingFrame = "wgc-frame-0";
        var acquired1 = waiter.WaitForLatestFrame(
            frameTimeMs,
            ring.GetAcquireTimeoutMs,
            () =>
            {
                var next = pendingFrame;
                pendingFrame = null;
                return next;
            },
            static () => false);
        Assert.Equal("wgc-frame-0", acquired1);
        Assert.True(ring.TryReserveWriteSlot(protectedContent: false, out var slot0, clock.GetTimestamp()));
        finishedAt[slot0] = Now() + 20;
        Assert.Null(readback.Read(queued: true, frameTimeMs, TryRead));
        Assert.True(ring.HasInFlight);

        // Advance to Tick 2 (GPU has now finished slot 0, and the window stops repainting).
        clock.Move(TimeSpan.FromMilliseconds(tick1Start + frameTimeMs - Now()));

        // Tick 2: no new WGC frame arrives. Because HasInFlight is true, wait timeout is 0 ms (no sleeping).
        // Use a large nominal timeout (2000 ms) so a CI scheduler stall can't trip the assertion while any
        // regression that actually sleeps for timeoutMs still fails cleanly.
        var drainCalls = 0;
        var computedWaitMs = -1;
        var sw = Stopwatch.StartNew();
        var acquired2 = waiter.WaitForLatestFrame(
            timeoutMs: 2000,
            remaining =>
            {
                computedWaitMs = ring.GetAcquireTimeoutMs(remaining);
                return computedWaitMs;
            },
            () =>
            {
                drainCalls++;
                return (string?)null;
            },
            static () => false);
        sw.Stop();

        Assert.Null(acquired2);
        Assert.Equal(1, drainCalls);
        Assert.Equal(0, computedWaitMs);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected 0 ms wait while slot is in flight, took {sw.ElapsedMilliseconds} ms.");

        // Readback immediately drains the finished in-flight slot on Tick 2.
        var delivered = readback.Read(queued: false, frameTimeMs, TryRead);
        Assert.NotNull(delivered);
        Assert.False(ring.HasInFlight);
        Assert.Equal(frameTimeMs, ring.GetAcquireTimeoutMs(frameTimeMs));
    }

    [Fact]
    public async Task ItemCloseDuringWait_WakesImmediatelyAndReturnsNull()
    {
        var ct = TestContext.Current.CancellationToken;
        using var waiter = new WgcFrameWaiter();
        using var drainEntered = new ManualResetEventSlim(initialState: false);
        var closed = false;

        var closer = Task.Run(
            () =>
            {
                Assert.True(drainEntered.Wait(TimeSpan.FromSeconds(5), ct));
                Volatile.Write(ref closed, true);
                waiter.Signal();
            },
            ct);

        // Use a 5000 ms wait timeout so 4-core CI threadpool scheduling jitter cannot falsely fail,
        // while any regression that ignores Signal()/isClosed waits the full 5000 ms and fails cleanly.
        var sw = Stopwatch.StartNew();
        var result = waiter.WaitForLatestFrame<string>(
            timeoutMs: 5000,
            static remaining => remaining,
            () =>
            {
                drainEntered.Set();
                return null;
            },
            () => Volatile.Read(ref closed));
        sw.Stop();

        await closer;
        Assert.Null(result);
        Assert.True(sw.ElapsedMilliseconds < 2500, $"Expected early exit on item close, waited {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void ItemAlreadyClosed_ReturnsNullWithoutWaiting()
    {
        using var waiter = new WgcFrameWaiter();
        var getTimeoutCalled = false;

        var result = waiter.WaitForLatestFrame<string>(
            timeoutMs: 250,
            remaining =>
            {
                getTimeoutCalled = true;
                return remaining;
            },
            static () => null,
            static () => true);

        Assert.Null(result);
        Assert.False(getTimeoutCalled);
    }

    [Fact]
    public void SpuriousWakeups_BoundLoopToRemainingTimeoutBudget()
    {
        var clock = new SimulatedClock();
        using var waiter = new WgcFrameWaiter(clock);
        var observedRemaining = new List<int>();
        var drainCalls = 0;

        var result = waiter.WaitForLatestFrame<string>(
            timeoutMs: 30,
            remaining =>
            {
                observedRemaining.Add(remaining);
                return remaining;
            },
            () =>
            {
                drainCalls++;
                if (drainCalls > 1)
                {
                    clock.Move(TimeSpan.FromMilliseconds(10));
                }

                // Trigger a spurious wakeup so Wait returns immediately without blocking wall-clock time.
                waiter.Signal();
                return null;
            },
            static () => false);

        Assert.Null(result);
        Assert.Equal([30, 20, 10, 0], observedRemaining);
    }

    [Fact]
    public void ResetAndDispose_AreSafeAgainstLateSignals()
    {
        var waiter = new WgcFrameWaiter();
        waiter.Signal();
        waiter.Reset();

        // After Reset, zero-timeout wait still drains cleanly and returns null.
        Assert.Null(waiter.WaitForLatestFrame<string>(
            timeoutMs: 0,
            static remaining => remaining,
            static () => null,
            static () => false));

        waiter.Dispose();
        waiter.Signal();
        waiter.Reset();
        waiter.Dispose();
    }
}

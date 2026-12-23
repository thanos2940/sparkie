using System.Collections.Concurrent;
using Sparkie.Core.Capture;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class WgcFrameCoordinatorTests
{
    [Fact]
    public void CaptureFrame_DisposesCaptureFrameBeforeTryReadback()
    {
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var log = new RecordingLog();
        var events = new List<string>();
        var nextId = 0;

        var coordinator = new WgcFrameCoordinator<TrackedFrame>(
            hasFreeSlot: () => ring.HasFreeSlot,
            getAcquireTimeoutMs: ring.GetAcquireTimeoutMs,
            tryAcquireFrame: _ =>
            {
                var id = ++nextId;
                events.Add($"acquire:{id}");
                return new TrackedFrame(id, onDispose: () => events.Add($"dispose:{id}"));
            },
            tryQueueFrame: frame =>
            {
                events.Add($"queue:{frame.Id}");
                Assert.False(frame.IsDisposed);
                return ring.TryReserveWriteSlot(protectedContent: false, out _, clock.GetTimestamp());
            },
            tryReadback: newest =>
            {
                events.Add($"readback:{newest}");
                if (!(newest ? ring.TryPeekNewest(out var slot) : ring.TryPeekInFlight(out slot)))
                {
                    return (null, 0);
                }

                var completed = newest ? ring.CompleteNewest() : ring.CompleteReadback();
                return (new ScreenFrame(16, 9, new byte[16 * 9 * 4], nextId), completed.QueuedAt);
            },
            resetPending: ring.Reset,
            log: log,
            time: clock,
            sleep: () => clock.Move(TimeSpan.FromMilliseconds(1)));

        var frame = coordinator.CaptureFrame(timeoutMs: 33);

        Assert.NotNull(frame);
        Assert.Equal(["acquire:1", "queue:1", "dispose:1", "readback:True"], events);
    }

    [Fact]
    public void CaptureFrame_DisposesCaptureFrameEvenWhenQueueReturnsFalse()
    {
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var log = new RecordingLog();
        var events = new List<string>();

        var coordinator = new WgcFrameCoordinator<TrackedFrame>(
            hasFreeSlot: () => ring.HasFreeSlot,
            getAcquireTimeoutMs: ring.GetAcquireTimeoutMs,
            tryAcquireFrame: _ =>
            {
                events.Add("acquire");
                return new TrackedFrame(1, onDispose: () => events.Add("dispose"));
            },
            tryQueueFrame: _ =>
            {
                events.Add("queue:false");
                return false;
            },
            tryReadback: newest =>
            {
                events.Add($"readback:{newest}");
                return (null, 0);
            },
            resetPending: ring.Reset,
            log: log,
            time: clock,
            sleep: () => clock.Move(TimeSpan.FromMilliseconds(1)));

        var frame = coordinator.CaptureFrame(timeoutMs: 33);

        Assert.Null(frame);
        Assert.Equal(["acquire", "queue:false", "dispose", "readback:True", "readback:False"], events);
    }

    [Fact]
    public void CaptureFrame_TwoSlotRingTransitionsAndBackpressure()
    {
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var log = new RecordingLog();
        var slotFinishedAtMs = new double[DxgiStagingRing.SlotCount];
        var slotSequence = new long[DxgiStagingRing.SlotCount];
        var acquireCalls = 0;
        var disposedCount = 0;

        double NowMs() => clock.GetElapsedTime(0).TotalMilliseconds;

        var coordinator = new WgcFrameCoordinator<TrackedFrame>(
            hasFreeSlot: () => ring.HasFreeSlot,
            getAcquireTimeoutMs: ring.GetAcquireTimeoutMs,
            tryAcquireFrame: _ =>
            {
                acquireCalls++;
                return new TrackedFrame(acquireCalls, onDispose: () => disposedCount++);
            },
            tryQueueFrame: frame =>
            {
                if (!ring.TryReserveWriteSlot(protectedContent: false, out var slot, clock.GetTimestamp()))
                {
                    return false;
                }

                // Make the first two frames finish after 50 ms so both slots fill up.
                slotFinishedAtMs[slot] = NowMs() + 50;
                slotSequence[slot] = frame.Id;
                return true;
            },
            tryReadback: newest =>
            {
                if (!(newest ? ring.TryPeekNewest(out var slot) : ring.TryPeekInFlight(out slot)))
                {
                    return (null, 0);
                }

                if (NowMs() < slotFinishedAtMs[slot.Index])
                {
                    return (null, 0);
                }

                var completed = newest ? ring.CompleteNewest() : ring.CompleteReadback();
                return (new ScreenFrame(4, 4, new byte[64], slotSequence[completed.Index]), completed.QueuedAt);
            },
            resetPending: ring.Reset,
            log: log,
            time: clock,
            sleep: () => clock.Move(TimeSpan.FromMilliseconds(1)));

        // Tick 1: fills slot 0; GPU not ready within 11 ms wait.
        Assert.Null(coordinator.CaptureFrame(timeoutMs: 33));
        Assert.Equal(1, acquireCalls);
        Assert.Equal(1, disposedCount);
        Assert.Equal(1, ring.InFlightCount);
        Assert.True(ring.HasFreeSlot);

        // Tick 2: fills slot 1; both slots now in flight.
        clock.Move(TimeSpan.FromMilliseconds(22));
        Assert.Null(coordinator.CaptureFrame(timeoutMs: 33));
        Assert.Equal(2, acquireCalls);
        Assert.Equal(2, disposedCount);
        Assert.Equal(2, ring.InFlightCount);
        Assert.False(ring.HasFreeSlot);

        // Tick 3: backpressure — HasFreeSlot is false, so acquire is skipped while slot 0 & 1 finish.
        clock.Move(TimeSpan.FromMilliseconds(40));
        var delivered = coordinator.CaptureFrame(timeoutMs: 33);
        Assert.NotNull(delivered);
        Assert.Equal(2, delivered.Sequence); // Newest finished frame wins.
        Assert.Equal(2, acquireCalls);       // Acquire was skipped due to backpressure.
        Assert.False(ring.HasInFlight);
        Assert.True(ring.HasFreeSlot);

        // Tick 4: wraps around cleanly and acquires frame 3.
        slotFinishedAtMs[0] = 0;
        slotFinishedAtMs[1] = 0;
        var next = coordinator.CaptureFrame(timeoutMs: 33);
        Assert.Null(next); // Frame 3 queued with +50ms latency, not ready yet.
        Assert.Equal(3, acquireCalls);
        Assert.Equal(3, disposedCount);
        Assert.Equal(1, ring.InFlightCount);
    }

    [Fact]
    public void CaptureFrame_StaticWindowDrainsInFlightSlotWithZeroAcquireTimeout()
    {
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var log = new RecordingLog();
        var acquireTimeouts = new List<int>();
        var deliverFrameOnFirstAcquire = true;
        var gpuReady = false;

        var coordinator = new WgcFrameCoordinator<TrackedFrame>(
            hasFreeSlot: () => ring.HasFreeSlot,
            getAcquireTimeoutMs: ring.GetAcquireTimeoutMs,
            tryAcquireFrame: acquireTimeoutMs =>
            {
                acquireTimeouts.Add(acquireTimeoutMs);
                if (!deliverFrameOnFirstAcquire)
                {
                    return null;
                }

                deliverFrameOnFirstAcquire = false;
                return new TrackedFrame(1, onDispose: static () => { });
            },
            tryQueueFrame: frame => ring.TryReserveWriteSlot(protectedContent: false, out _, clock.GetTimestamp()),
            tryReadback: newest =>
            {
                if (!gpuReady || !(newest ? ring.TryPeekNewest(out var slot) : ring.TryPeekInFlight(out slot)))
                {
                    return (null, 0);
                }

                var completed = newest ? ring.CompleteNewest() : ring.CompleteReadback();
                return (new ScreenFrame(4, 4, new byte[64], 1), completed.QueuedAt);
            },
            resetPending: ring.Reset,
            log: log,
            time: clock,
            sleep: () => clock.Move(TimeSpan.FromMilliseconds(1)));

        // Tick 1: ring is empty -> full 33 ms acquire timeout; queues frame 1, GPU still busy.
        Assert.Null(coordinator.CaptureFrame(timeoutMs: 33));
        Assert.Equal([33], acquireTimeouts);
        Assert.True(ring.HasInFlight);

        // Tick 2: window is static (no new WGC frame), GPU finishes frame 1 -> must pass 0 ms acquire timeout and drain it.
        gpuReady = true;
        var drained = coordinator.CaptureFrame(timeoutMs: 33);
        Assert.NotNull(drained);
        Assert.Equal([33, 0], acquireTimeouts);
        Assert.False(ring.HasInFlight);

        // Tick 3: ring is empty again -> full 33 ms acquire timeout restored.
        Assert.Null(coordinator.CaptureFrame(timeoutMs: 33));
        Assert.Equal([33, 0, 33], acquireTimeouts);
    }

    [Fact]
    public void ResetPending_OnSessionStop_ClearsInFlightSlotsAndPreventsStaleDelivery()
    {
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var log = new RecordingLog();
        var nextFrameId = 0;
        var produceFrame = true;
        var gpuReady = false;
        var slotFrameId = new long[DxgiStagingRing.SlotCount];

        var coordinator = new WgcFrameCoordinator<TrackedFrame>(
            hasFreeSlot: () => ring.HasFreeSlot,
            getAcquireTimeoutMs: ring.GetAcquireTimeoutMs,
            tryAcquireFrame: _ => produceFrame
                ? new TrackedFrame(++nextFrameId, onDispose: static () => { })
                : null,
            tryQueueFrame: frame =>
            {
                if (!ring.TryReserveWriteSlot(protectedContent: false, out var slot, clock.GetTimestamp()))
                {
                    return false;
                }

                slotFrameId[slot] = frame.Id;
                return true;
            },
            tryReadback: newest =>
            {
                if (!gpuReady || !(newest ? ring.TryPeekNewest(out var slot) : ring.TryPeekInFlight(out slot)))
                {
                    return (null, 0);
                }

                var completed = newest ? ring.CompleteNewest() : ring.CompleteReadback();
                return (new ScreenFrame(4, 4, new byte[64], slotFrameId[completed.Index]), completed.QueuedAt);
            },
            resetPending: ring.Reset,
            log: log,
            time: clock,
            sleep: () => clock.Move(TimeSpan.FromMilliseconds(1)));

        // Queue a frame that has not completed readback yet.
        Assert.Null(coordinator.CaptureFrame(timeoutMs: 33));
        Assert.True(ring.HasInFlight);

        // Window closes -> StopSession invokes ResetPending().
        coordinator.ResetPending();
        Assert.False(ring.HasInFlight);

        // Even once GPU finishes, no stale frame is delivered while no new frame is produced.
        produceFrame = false;
        gpuReady = true;
        Assert.Null(coordinator.CaptureFrame(timeoutMs: 33));

        // Window reopens -> fresh frame is queued at slot 0 and delivered cleanly.
        produceFrame = true;
        var fresh = coordinator.CaptureFrame(timeoutMs: 33);
        Assert.NotNull(fresh);
        Assert.Equal(2, fresh.Sequence);
    }

    [Fact]
    public void CaptureFrame_LogsTenSecondDebugSummary()
    {
        var clock = new SimulatedClock();
        var ring = new DxgiStagingRing();
        var log = new RecordingLog();
        var sequence = 0L;

        var coordinator = new WgcFrameCoordinator<TrackedFrame>(
            hasFreeSlot: () => ring.HasFreeSlot,
            getAcquireTimeoutMs: ring.GetAcquireTimeoutMs,
            tryAcquireFrame: _ => new TrackedFrame(1, onDispose: static () => { }),
            tryQueueFrame: frame => ring.TryReserveWriteSlot(protectedContent: false, out _, clock.GetTimestamp()),
            tryReadback: newest =>
            {
                if (!(newest ? ring.TryPeekNewest(out var slot) : ring.TryPeekInFlight(out slot)))
                {
                    return (null, 0);
                }

                var completed = newest ? ring.CompleteNewest() : ring.CompleteReadback();
                return (new ScreenFrame(4, 4, new byte[64], ++sequence), completed.QueuedAt);
            },
            resetPending: ring.Reset,
            log: log,
            time: clock,
            sleep: () => clock.Move(TimeSpan.FromMilliseconds(1)));

        Assert.NotNull(coordinator.CaptureFrame(timeoutMs: 16));
        Assert.Empty(log.Entries);

        clock.Move(TimeSpan.FromSeconds(10));
        Assert.NotNull(coordinator.CaptureFrame(timeoutMs: 16));

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Equal("Capture", entry.Source);
        Assert.Contains("1 pictures", entry.Message, StringComparison.Ordinal);
    }

    private sealed class TrackedFrame(int id, Action onDispose) : IDisposable
    {
        public int Id => id;

        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            onDispose();
        }
    }

    private sealed class RecordingLog : ILog
    {
        public ConcurrentQueue<(LogLevel Level, string Source, string Message)> Entries { get; } = new();

        public void Write(LogLevel level, string source, string message, Exception? error = null) =>
            Entries.Enqueue((level, source, message));
    }
}

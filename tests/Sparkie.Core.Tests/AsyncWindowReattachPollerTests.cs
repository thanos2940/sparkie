using Sparkie.Core.Capture;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class AsyncWindowReattachPollerTests(ITestOutputHelper output)
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Poll_ReturnsNullImmediately_WhileBackgroundQueryIsBlocked_AndDeliversMatchOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        using var queryFinished = new ManualResetEventSlim(false);
        var expected = new WindowDescriptor(404, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440);

        using var poller = new AsyncWindowReattachPoller(
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                queryStarted.Set();
                releaseQuery.Wait(GateTimeout, ct);
                queryFinished.Set();
                return expected;
            },
            timeProvider: time);

        // Before interval elapses, Poll does not schedule a query.
        Assert.Null(poller.Poll());
        Assert.False(poller.IsPolling);

        // Advance past interval: Poll queues background query and returns null immediately.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        Assert.True(queryStarted.Wait(GateTimeout, ct), "Background window poll did not start.");

        // Capture thread must never block while the background query is stuck on the gate.
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(poller.Poll());
        }

        releaseQuery.Set();
        Assert.True(queryFinished.Wait(GateTimeout, ct), "Background window poll did not finish.");

        await WaitUntilAsync(() => poller.HasPendingMatch && !poller.IsPolling, ct);

        // First Poll claims and clears the published match; subsequent Poll returns null until next interval.
        Assert.Equal(expected, poller.Poll());
        Assert.False(poller.HasPendingMatch);
        Assert.Null(poller.Poll());
        Assert.False(poller.IsPolling);
    }

    [Fact]
    public async Task SingleFlight_DeduplicatesConcurrentPolls_AndPollsAgainAfterInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var firstStarted = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var secondFinished = new ManualResetEventSlim(false);

        var invocations = 0;
        var active = 0;
        var maxConcurrent = 0;
        var firstWindow = new WindowDescriptor(101, "Game", "game.exe", 1920, 1080);
        var secondWindow = new WindowDescriptor(202, "Game", "game.exe", 1920, 1080);

        using var poller = new AsyncWindowReattachPoller(
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                var concurrent = Interlocked.Increment(ref active);
                InterlockedMax(ref maxConcurrent, concurrent);
                try
                {
                    var call = Interlocked.Increment(ref invocations);
                    if (call == 1)
                    {
                        firstStarted.Set();
                        releaseFirst.Wait(GateTimeout, ct);
                        return firstWindow;
                    }

                    secondFinished.Set();
                    return secondWindow;
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
            timeProvider: time);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        Assert.True(firstStarted.Wait(GateTimeout, ct), "First background poll did not start.");

        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Null(poller.Poll());
        }

        Assert.Equal(1, Volatile.Read(ref invocations));
        Assert.Equal(1, Volatile.Read(ref maxConcurrent));

        releaseFirst.Set();
        await WaitUntilAsync(() => poller.HasPendingMatch && !poller.IsPolling, ct);

        // Claim first match (simulating a stale HWND that fails CreateCaptureItemForWindow).
        Assert.Equal(firstWindow, poller.Poll());
        Assert.Null(poller.Poll());
        Assert.Equal(1, Volatile.Read(ref invocations));

        // After the 1-second interval elapses, a second poll runs and finds the replacement HWND.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        Assert.True(secondFinished.Wait(GateTimeout, ct), "Second background poll did not finish.");

        await WaitUntilAsync(() => poller.HasPendingMatch && !poller.IsPolling, ct);
        Assert.Equal(secondWindow, poller.Poll());
        Assert.Equal(2, Volatile.Read(ref invocations));
        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
    }

    [Fact]
    public async Task QueryNullOrException_RetriesAfterInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var step = 0;
        var completed = 0;
        var recovered = new WindowDescriptor(303, "VLC", "vlc.exe", 1920, 1080);

        using var poller = new AsyncWindowReattachPoller(
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                var currentStep = Interlocked.Increment(ref step);
                try
                {
                    return currentStep switch
                    {
                        1 => null,
                        2 => throw new InvalidOperationException("Transient Win32 enumeration error."),
                        _ => recovered,
                    };
                }
                finally
                {
                    Interlocked.Increment(ref completed);
                }
            },
            timeProvider: time);

        // Attempt 1: null (window still closed).
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 1 && !poller.IsPolling, ct);
        Assert.False(poller.HasPendingMatch);

        // Attempt 2: exception is swallowed and poller stays healthy.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 2 && !poller.IsPolling, ct);
        Assert.False(poller.HasPendingMatch);

        // Attempt 3: window reopens and is published.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        await WaitUntilAsync(() => poller.HasPendingMatch && !poller.IsPolling, ct);
        Assert.Equal(recovered, poller.Poll());
    }

    [Fact]
    public async Task Reset_ClearsPendingMatch_AndRestartsInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var invocations = 0;

        using var poller = new AsyncWindowReattachPoller(
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                var call = Interlocked.Increment(ref invocations);
                return new WindowDescriptor(call, "Game", "game.exe", 1920, 1080);
            },
            timeProvider: time);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        await WaitUntilAsync(() => poller.HasPendingMatch && !poller.IsPolling, ct);

        poller.Reset();
        Assert.False(poller.HasPendingMatch);

        // Immediately after Reset, interval has not elapsed so no new poll is scheduled.
        Assert.Null(poller.Poll());
        Assert.False(poller.IsPolling);
        Assert.Equal(1, Volatile.Read(ref invocations));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        await WaitUntilAsync(() => poller.HasPendingMatch && !poller.IsPolling, ct);
        Assert.Equal(2, poller.Poll()?.Handle);
    }

    [Fact]
    public async Task Dispose_DuringInFlightQuery_DiscardsLateMatch_AndStopsScheduling()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        using var queryExited = new ManualResetEventSlim(false);

        var invocations = 0;
        var poller = new AsyncWindowReattachPoller(
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                Interlocked.Increment(ref invocations);
                queryStarted.Set();
                releaseQuery.Wait(GateTimeout, ct);
                queryExited.Set();
                return new WindowDescriptor(505, "Late Window", "late.exe", 1280, 720);
            },
            timeProvider: time);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(poller.Poll());
        Assert.True(queryStarted.Wait(GateTimeout, ct), "Background poll did not start.");

        poller.Dispose();
        releaseQuery.Set();
        Assert.True(queryExited.Wait(GateTimeout, ct), "Background poll did not exit.");

        await WaitUntilAsync(() => !poller.IsPolling, ct);
        Assert.False(poller.HasPendingMatch);

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(poller.Poll());
        Assert.Equal(1, Volatile.Read(ref invocations));
    }

    [Fact]
    public async Task HotPathStallRegression_AsyncPollerEliminatesCaptureThreadWindowScans()
    {
        var ct = TestContext.Current.CancellationToken;
        const int framesPerInterval = 50;
        const int intervals = 5;
        const int totalFrames = framesPerInterval * intervals;
        var frameStep = TimeSpan.FromMilliseconds(20);
        var reattachInterval = TimeSpan.FromSeconds(1);

        // Baseline (before): synchronous polling executes FindMatchingWindow inline on the capture thread.
        var syncTime = new FakeTimeProvider();
        var syncLastCheck = syncTime.GetTimestamp();
        var syncInlineScans = 0;

        for (var frame = 0; frame < totalFrames; frame++)
        {
            syncTime.Advance(frameStep);
            if (syncTime.GetElapsedTime(syncLastCheck) >= reattachInterval)
            {
                syncLastCheck = syncTime.GetTimestamp();
                syncInlineScans++;
            }
        }

        // After: AsyncWindowReattachPoller offloads FindMatchingWindow to the thread pool, yielding 0 capture-thread scans.
        var asyncTime = new FakeTimeProvider();
        using var insidePoll = new ThreadLocal<bool>();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        var asyncInlineScans = 0;
        var backgroundScansCompleted = 0;

        using var poller = new AsyncWindowReattachPoller(
            interval: reattachInterval,
            query: () =>
            {
                if (insidePoll.Value)
                {
                    Interlocked.Increment(ref asyncInlineScans);
                }

                queryStarted.Set();
                releaseQuery.Wait(GateTimeout, ct);
                Interlocked.Increment(ref backgroundScansCompleted);
                return null;
            },
            timeProvider: asyncTime);

        for (var interval = 1; interval <= intervals; interval++)
        {
            queryStarted.Reset();
            releaseQuery.Reset();

            for (var frame = 0; frame < framesPerInterval; frame++)
            {
                asyncTime.Advance(frameStep);
                insidePoll.Value = true;
                try
                {
                    _ = poller.Poll();
                }
                finally
                {
                    insidePoll.Value = false;
                }
            }

            Assert.True(queryStarted.Wait(GateTimeout, ct), $"Background poll for interval {interval} did not start.");
            releaseQuery.Set();
            await WaitUntilAsync(() => Volatile.Read(ref backgroundScansCompleted) >= interval && !poller.IsPolling, ct);
        }

        Assert.Equal(intervals, syncInlineScans);
        Assert.Equal(0, Volatile.Read(ref asyncInlineScans));
        Assert.Equal(intervals, Volatile.Read(ref backgroundScansCompleted));
        output.WriteLine($"Capture-thread FindMatchingWindow calls over {totalFrames} frames (5 s): sync={syncInlineScans}, async={asyncInlineScans} (background scans={backgroundScansCompleted}).");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + GateTimeout;
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for background poll state.");
            await Task.Delay(5, ct);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond * 100;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }
}

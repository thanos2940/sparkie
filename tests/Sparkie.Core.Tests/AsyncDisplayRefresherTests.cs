using Sparkie.Core.Capture;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class AsyncDisplayRefresherTests(ITestOutputHelper output)
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task GetValue_ReturnsCachedValueImmediately_WhileBackgroundQueryIsBlocked()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        using var queryFinished = new ManualResetEventSlim(false);

        using var refresher = new AsyncDisplayRefresher<float?>(
            initialValue: null,
            interval: TimeSpan.FromSeconds(2),
            query: () =>
            {
                queryStarted.Set();
                releaseQuery.Wait(GateTimeout, ct);
                queryFinished.Set();
                return 3.0f;
            },
            triggerInitialRefresh: true,
            timeProvider: time);

        Assert.True(queryStarted.Wait(GateTimeout, ct), "Background query did not start.");

        // Capture thread must never block while the background query is stuck on the gate.
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(refresher.GetValue());
        }

        releaseQuery.Set();
        Assert.True(queryFinished.Wait(GateTimeout, ct), "Background query did not finish.");

        await WaitUntilAsync(() => refresher.Current is float v && Math.Abs(v - 3.0f) < 0.001f, ct);
        Assert.Equal(3.0f, refresher.GetValue());
    }

    [Fact]
    public async Task SingleFlight_DeduplicatesConcurrentRefreshes_AndRefreshesAgainAfterInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var firstStarted = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var secondFinished = new ManualResetEventSlim(false);

        var invocations = 0;
        var active = 0;
        var maxConcurrent = 0;

        using var refresher = new AsyncDisplayRefresher<(int Width, int Height, string Label)>(
            initialValue: (1920, 1080, "Display 1"),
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
                        return (2560, 1440, "Display 1");
                    }

                    secondFinished.Set();
                    return (3840, 2160, "Display 2");
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
            timeProvider: time);

        // Before interval elapses, no background refresh is scheduled.
        Assert.Equal((1920, 1080, "Display 1"), refresher.GetValue());
        Assert.Equal(0, Volatile.Read(ref invocations));

        // Advance past interval and hammer GetValue / TriggerRefresh while first query is blocked.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((1920, 1080, "Display 1"), refresher.GetValue());
        Assert.True(firstStarted.Wait(GateTimeout, ct), "First background query did not start.");

        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal((1920, 1080, "Display 1"), refresher.GetValue());
            refresher.TriggerRefresh();
        }

        Assert.Equal(1, Volatile.Read(ref invocations));
        Assert.Equal(1, Volatile.Read(ref maxConcurrent));

        // Complete first refresh and verify atomic tuple publication.
        releaseFirst.Set();
        await WaitUntilAsync(() => refresher.Current == (2560, 1440, "Display 1") && !refresher.IsRefreshing, ct);

        // Immediately after completion, interval has not elapsed again.
        Assert.Equal((2560, 1440, "Display 1"), refresher.GetValue());
        Assert.Equal(1, Volatile.Read(ref invocations));

        // Advance past interval to trigger the second refresh.
        time.Advance(TimeSpan.FromSeconds(1));
        _ = refresher.GetValue();
        Assert.True(secondFinished.Wait(GateTimeout, ct), "Second background query did not finish.");

        await WaitUntilAsync(() => refresher.Current == (3840, 2160, "Display 2") && !refresher.IsRefreshing, ct);
        Assert.Equal(2, Volatile.Read(ref invocations));
        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
    }

    [Fact]
    public async Task QueryNullOrException_RetainsLastValidValue_AndRetriesAfterInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var step = 0;
        var completed = 0;

        using var refresher = new AsyncDisplayRefresher<float?>(
            initialValue: 2.5f,
            interval: TimeSpan.FromSeconds(2),
            query: () =>
            {
                var currentStep = Interlocked.Increment(ref step);
                try
                {
                    return currentStep switch
                    {
                        1 => null,
                        2 => throw new InvalidOperationException("Display transition in progress."),
                        _ => 4.0f,
                    };
                }
                finally
                {
                    Interlocked.Increment(ref completed);
                }
            },
            timeProvider: time);

        // Attempt 1: query returns null -> keeps 2.5f.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2.5f, refresher.GetValue());
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 1 && !refresher.IsRefreshing, ct);
        Assert.Equal(2.5f, refresher.Current);

        // Attempt 2: query throws InvalidOperationException -> keeps 2.5f without faulting caller.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2.5f, refresher.GetValue());
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 2 && !refresher.IsRefreshing, ct);
        Assert.Equal(2.5f, refresher.Current);

        // Attempt 3: query recovers and publishes 4.0f.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2.5f, refresher.GetValue());
        await WaitUntilAsync(() => refresher.Current is float v && Math.Abs(v - 4.0f) < 0.001f && !refresher.IsRefreshing, ct);
        Assert.Equal(4.0f, refresher.GetValue());
    }

    [Fact]
    public async Task Dispose_DuringInFlightQuery_DiscardsLateResult_AndStopsScheduling()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        using var queryExited = new ManualResetEventSlim(false);

        var invocations = 0;
        var refresher = new AsyncDisplayRefresher<float?>(
            initialValue: 2.5f,
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                Interlocked.Increment(ref invocations);
                queryStarted.Set();
                releaseQuery.Wait(GateTimeout, ct);
                queryExited.Set();
                return 6.0f;
            },
            triggerInitialRefresh: true,
            timeProvider: time);

        Assert.True(queryStarted.Wait(GateTimeout, ct), "Background query did not start.");

        // Dispose while background query is still blocked.
        refresher.Dispose();
        releaseQuery.Set();
        Assert.True(queryExited.Wait(GateTimeout, ct), "Background query did not exit.");

        // Wait for the background worker to finish its finally block, then verify late result was discarded.
        await WaitUntilAsync(() => !refresher.IsRefreshing, ct);
        Assert.Equal(2.5f, refresher.Current);

        // Subsequent reads/triggers after Dispose must not schedule new queries.
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2.5f, refresher.GetValue());
        refresher.TriggerRefresh();
        Assert.Equal(1, Volatile.Read(ref invocations));
    }

    [Fact]
    public async Task HotPathStallRegression_AsyncRefresherEliminatesCaptureThreadStalls()
    {
        var ct = TestContext.Current.CancellationToken;
        const int framesPerInterval = 50;
        const int intervals = 5;
        const int totalFrames = framesPerInterval * intervals;
        var frameStep = TimeSpan.FromMilliseconds(20);
        var refreshInterval = TimeSpan.FromSeconds(1);

        // Baseline (before): synchronous polling executes the Win32 query inline on the capture thread.
        var syncTime = new FakeTimeProvider();
        var syncLastCheck = syncTime.GetTimestamp();
        var syncStalls = 0;
        var syncValue = 2.5f;

        for (var frame = 0; frame < totalFrames; frame++)
        {
            syncTime.Advance(frameStep);
            if (syncTime.GetElapsedTime(syncLastCheck) >= refreshInterval)
            {
                syncLastCheck = syncTime.GetTimestamp();
                syncStalls++;
                syncValue += 0.25f;
            }
        }

        // After: AsyncDisplayRefresher offloads the query to the thread pool, yielding 0 capture-thread stalls.
        var asyncTime = new FakeTimeProvider();
        using var insideGetValue = new ThreadLocal<bool>();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        var asyncHotPathStalls = 0;
        var backgroundCompleted = 0;
        var publishedStep = 0;

        using var refresher = new AsyncDisplayRefresher<float?>(
            initialValue: 2.5f,
            interval: refreshInterval,
            query: () =>
            {
                if (insideGetValue.Value)
                {
                    Interlocked.Increment(ref asyncHotPathStalls);
                }

                queryStarted.Set();
                releaseQuery.Wait(GateTimeout, ct);
                var nextStep = Interlocked.Increment(ref publishedStep);
                Interlocked.Increment(ref backgroundCompleted);
                return 2.5f + (nextStep * 0.25f);
            },
            timeProvider: asyncTime);

        for (var interval = 1; interval <= intervals; interval++)
        {
            queryStarted.Reset();
            releaseQuery.Reset();

            for (var frame = 0; frame < framesPerInterval; frame++)
            {
                asyncTime.Advance(frameStep);
                insideGetValue.Value = true;
                try
                {
                    _ = refresher.GetValue();
                }
                finally
                {
                    insideGetValue.Value = false;
                }
            }

            // All frames in the interval completed immediately even while the background query gate is closed.
            Assert.True(queryStarted.Wait(GateTimeout, ct), $"Background query for interval {interval} did not start.");
            releaseQuery.Set();
            await WaitUntilAsync(() => Volatile.Read(ref backgroundCompleted) >= interval && !refresher.IsRefreshing, ct);
        }

        await WaitUntilAsync(() => refresher.Current is float v && Math.Abs(v - syncValue) < 0.001f, ct);
        Assert.Equal(intervals, syncStalls);
        Assert.Equal(0, Volatile.Read(ref asyncHotPathStalls));
        Assert.Equal(syncValue, refresher.Current);
        output.WriteLine($"Capture-thread display-query stalls over {totalFrames} frames: sync={syncStalls}, async={asyncHotPathStalls} (final value={refresher.Current}).");
    }

    [Fact]
    public async Task PublishNullResults_ClearsStaleHdrWhiteLevelOnNull_WhileRetainingValueOnException()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var step = 0;
        var completed = 0;

        using var refresher = new AsyncDisplayRefresher<float?>(
            initialValue: 6.0f,
            interval: TimeSpan.FromSeconds(2),
            query: () =>
            {
                var currentStep = Interlocked.Increment(ref step);
                try
                {
                    return currentStep switch
                    {
                        1 => throw new InvalidOperationException("Transient display transition."),
                        2 => null,
                        _ => 2.5f,
                    };
                }
                finally
                {
                    Interlocked.Increment(ref completed);
                }
            },
            timeProvider: time,
            publishNullResults: true);

        // Exception still retains the prior cached white level (6.0f).
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(6.0f, refresher.GetValue());
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 1 && !refresher.IsRefreshing, ct);
        Assert.Equal(6.0f, refresher.Current);

        // Confirmed null result (e.g., switched to SDR or monitor with no white level) clears stale 6.0f.
        time.Advance(TimeSpan.FromSeconds(2));
        _ = refresher.GetValue();
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 2 && !refresher.IsRefreshing, ct);
        Assert.Null(refresher.Current);
        Assert.Null(refresher.GetValue());

        // Subsequent valid HDR white level publishes normally.
        time.Advance(TimeSpan.FromSeconds(2));
        _ = refresher.GetValue();
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 3 && !refresher.IsRefreshing, ct);
        Assert.Equal(2.5f, refresher.Current);
    }

    [Fact]
    public async Task Reset_DuringInFlightQuery_DiscardsStaleMonitorResult_AndRequeriesImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var firstStarted = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var monitorIndex = 1;
        var invocations = 0;
        var completed = 0;

        using var refresher = new AsyncDisplayRefresher<float?>(
            initialValue: 6.0f,
            interval: TimeSpan.FromSeconds(2),
            query: () =>
            {
                var call = Interlocked.Increment(ref invocations);
                var activeMonitor = Volatile.Read(ref monitorIndex);
                try
                {
                    if (call == 1)
                    {
                        firstStarted.Set();
                        releaseFirst.Wait(GateTimeout, ct);
                        return 6.0f; // Stale 480-nit HDR monitor A
                    }

                    return activeMonitor == 2 ? 2.0f : null; // New 160-nit HDR monitor B
                }
                finally
                {
                    Interlocked.Increment(ref completed);
                }
            },
            triggerInitialRefresh: true,
            timeProvider: time,
            publishNullResults: true);

        Assert.True(firstStarted.Wait(GateTimeout, ct), "First monitor query did not start.");

        // Window moves to monitor B while monitor A's query is still running.
        Volatile.Write(ref monitorIndex, 2);
        refresher.Reset(value: null, triggerRefresh: true);
        Assert.Null(refresher.Current);

        // Release monitor A's stale query; its 6.0f result must be discarded and monitor B queried immediately.
        releaseFirst.Set();
        await WaitUntilAsync(() => Volatile.Read(ref completed) == 2 && !refresher.IsRefreshing, ct);

        Assert.Equal(2, Volatile.Read(ref invocations));
        Assert.Equal(2.0f, refresher.Current);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + GateTimeout;
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for background refresh state.");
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

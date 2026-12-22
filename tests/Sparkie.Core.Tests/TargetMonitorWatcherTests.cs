using System.Diagnostics;
using Sparkie.Core.Capture;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.Core.Tests;

public class TargetMonitorWatcherTests(ITestOutputHelper output)
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ThrowIfTargetChanged_ExplicitMonitorId_TriggersIOExceptionWhenTargetReturnsAfterInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var resolvedMonitor = @"\\.\DISPLAY1";
        string? observedId = null;
        var resolveCalls = 0;

        using var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            id =>
            {
                Volatile.Write(ref observedId, id);
                Interlocked.Increment(ref resolveCalls);
                return Volatile.Read(ref resolvedMonitor);
            },
            time);

        // Before 1 second elapses, no resolve occurs even if the target monitor reappeared.
        Volatile.Write(ref resolvedMonitor, @"\\.\DISPLAY2");
        time.Advance(TimeSpan.FromMilliseconds(999));
        watcher.ThrowIfTargetChanged();
        Assert.Equal(0, Volatile.Read(ref resolveCalls));
        Assert.False(watcher.IsRefreshing);

        // At 1 second, ThrowIfTargetChanged schedules the background resolve without blocking,
        // and the next call observes the new target and throws IOException.
        time.Advance(TimeSpan.FromMilliseconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref resolveCalls) == 1 && !watcher.IsRefreshing, ct);

        var ex = Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
        Assert.Equal(1, Volatile.Read(ref resolveCalls));
        Assert.Equal(@"\\.\DISPLAY2", Volatile.Read(ref observedId));
        Assert.Contains(@"\\.\DISPLAY1", ex.Message, StringComparison.Ordinal);
        Assert.Contains(@"\\.\DISPLAY2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThrowIfTargetChanged_NullMonitorId_TriggersIOExceptionWhenPrimaryDisplayChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var primaryDevice = @"\\.\DISPLAY1";
        var passedNull = 0;
        var resolveCalls = 0;

        using var watcher = new TargetMonitorWatcher(
            configuredMonitorId: null,
            activeDeviceName: @"\\.\DISPLAY1",
            id =>
            {
                Volatile.Write(ref passedNull, id is null ? 1 : 0);
                Interlocked.Increment(ref resolveCalls);
                return Volatile.Read(ref primaryDevice);
            },
            time);

        // While primary display is unchanged, no recreation triggers.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref resolveCalls) == 1 && !watcher.IsRefreshing, ct);
        watcher.ThrowIfTargetChanged();
        Assert.Equal(1, Volatile.Read(ref passedNull));

        // Laptop docks and external monitor becomes primary.
        Volatile.Write(ref primaryDevice, @"\\.\DISPLAY2");
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref resolveCalls) == 2 && !watcher.IsRefreshing, ct);
        Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
    }

    [Fact]
    public async Task ThrowIfTargetChanged_MatchingDeviceNameCaseInsensitive_DoesNotThrow()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var resolveCalls = 0;

        using var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY1",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                Interlocked.Increment(ref resolveCalls);
                return @"\\.\display1";
            },
            time);

        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref resolveCalls) == 1 && !watcher.IsRefreshing, ct);
        watcher.ThrowIfTargetChanged();

        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref resolveCalls) == 2 && !watcher.IsRefreshing, ct);
        watcher.ThrowIfTargetChanged();

        Assert.Equal(2, Volatile.Read(ref resolveCalls));
    }

    [Fact]
    public async Task ThrowIfTargetChanged_TransientInvalidOperationException_IsIgnoredAndRetriedNextInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var call = 0;

        using var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                var currentCall = Interlocked.Increment(ref call);
                return currentCall switch
                {
                    1 => throw new InvalidOperationException("No displays found."),
                    2 => string.Empty,
                    3 => @"\\.\DISPLAY1",
                    _ => @"\\.\DISPLAY2",
                };
            },
            time);

        // First interval: transient empty enumeration exception is ignored.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref call) == 1 && !watcher.IsRefreshing, ct);
        watcher.ThrowIfTargetChanged();

        // Within the next interval, it remains throttled (does not spin on transient failure).
        time.Advance(TimeSpan.FromMilliseconds(500));
        watcher.ThrowIfTargetChanged();
        Assert.Equal(1, Volatile.Read(ref call));
        Assert.False(watcher.IsRefreshing);

        // Second interval: empty string result retains last valid device name without throwing.
        time.Advance(TimeSpan.FromMilliseconds(500));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref call) == 2 && !watcher.IsRefreshing, ct);
        watcher.ThrowIfTargetChanged();

        // Third interval: still on fallback display.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref call) == 3 && !watcher.IsRefreshing, ct);
        watcher.ThrowIfTargetChanged();

        // Fourth interval: target display reconnected -> triggers recreation.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        await WaitUntilAsync(() => Volatile.Read(ref call) == 4 && !watcher.IsRefreshing, ct);
        Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
        Assert.Equal(4, Volatile.Read(ref call));
    }

    [Fact]
    public async Task ThrowIfTargetChanged_ReturnsImmediately_WhileResolveIsBlockedOnGate()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        using var resolveStarted = new ManualResetEventSlim(false);
        using var releaseResolve = new ManualResetEventSlim(false);
        using var resolveFinished = new ManualResetEventSlim(false);
        var resolveCalls = 0;

        using var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                Interlocked.Increment(ref resolveCalls);
                resolveStarted.Set();
                releaseResolve.Wait(GateTimeout, ct);
                resolveFinished.Set();
                return @"\\.\DISPLAY2";
            },
            time);

        // Trigger the background check; the call must return immediately without blocking.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        Assert.True(resolveStarted.Wait(GateTimeout, ct), "Background monitor resolve did not start.");

        // Repeated calls while the background query is blocked must not block, throw, or overlap queries.
        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            watcher.ThrowIfTargetChanged();
        }

        Assert.Equal(1, Volatile.Read(ref resolveCalls));

        releaseResolve.Set();
        Assert.True(resolveFinished.Wait(GateTimeout, ct), "Background monitor resolve did not finish.");
        await WaitUntilAsync(() => !watcher.IsRefreshing, ct);

        var ex = Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
        Assert.Contains(@"\\.\DISPLAY2", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref resolveCalls));
    }

    [Fact]
    public async Task HotPathStallRegression_AsyncMonitorPollingEliminatesCaptureThreadStalls()
    {
        var ct = TestContext.Current.CancellationToken;
        const int framesPerInterval = 50;
        const int intervals = 5;
        const int totalFrames = framesPerInterval * intervals;
        var frameStep = TimeSpan.FromMilliseconds(20);
        var refreshInterval = TargetMonitorWatcher.DefaultCheckInterval;

        // Baseline (before): synchronous polling executes Monitors.Resolve inline on the capture thread.
        var syncTime = new ManualTimeProvider();
        var syncLastCheck = syncTime.GetTimestamp();
        var syncStalls = 0;

        for (var frame = 0; frame < totalFrames; frame++)
        {
            syncTime.Advance(frameStep);
            if (syncTime.GetElapsedTime(syncLastCheck) >= refreshInterval)
            {
                syncLastCheck = syncTime.GetTimestamp();
                syncStalls++;
            }
        }

        // After: TargetMonitorWatcher offloads resolution to AsyncDisplayRefresher, yielding 0 capture-thread stalls.
        var asyncTime = new ManualTimeProvider();
        using var insideThrowIfTargetChanged = new ThreadLocal<bool>();
        using var resolveStarted = new ManualResetEventSlim(false);
        using var releaseResolve = new ManualResetEventSlim(false);
        var asyncHotPathStalls = 0;
        var backgroundCompleted = 0;

        using var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                if (insideThrowIfTargetChanged.Value)
                {
                    Interlocked.Increment(ref asyncHotPathStalls);
                }

                resolveStarted.Set();
                releaseResolve.Wait(GateTimeout, ct);
                var completed = Interlocked.Increment(ref backgroundCompleted);
                return completed >= intervals ? @"\\.\DISPLAY2" : @"\\.\DISPLAY1";
            },
            asyncTime,
            refreshInterval);

        for (var interval = 1; interval <= intervals; interval++)
        {
            resolveStarted.Reset();
            releaseResolve.Reset();

            for (var frame = 0; frame < framesPerInterval; frame++)
            {
                asyncTime.Advance(frameStep);
                insideThrowIfTargetChanged.Value = true;
                try
                {
                    watcher.ThrowIfTargetChanged();
                }
                finally
                {
                    insideThrowIfTargetChanged.Value = false;
                }
            }

            // All frames in the interval completed immediately even while the background resolver gate is closed.
            Assert.True(resolveStarted.Wait(GateTimeout, ct), $"Background resolve for interval {interval} did not start.");
            releaseResolve.Set();
            await WaitUntilAsync(() => Volatile.Read(ref backgroundCompleted) >= interval && !watcher.IsRefreshing, ct);
        }

        Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
        Assert.Equal(intervals, syncStalls);
        Assert.Equal(0, Volatile.Read(ref asyncHotPathStalls));
        output.WriteLine($"Capture-thread monitor-poll stalls over {totalFrames} frames: sync={syncStalls}, async={asyncHotPathStalls}.");
    }

    [Fact]
    public async Task Dispose_DuringInFlightResolve_DiscardsLateResult_AndStopsScheduling()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        using var resolveStarted = new ManualResetEventSlim(false);
        using var releaseResolve = new ManualResetEventSlim(false);
        using var resolveExited = new ManualResetEventSlim(false);
        var resolveCalls = 0;

        var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                Interlocked.Increment(ref resolveCalls);
                resolveStarted.Set();
                releaseResolve.Wait(GateTimeout, ct);
                resolveExited.Set();
                return @"\\.\DISPLAY2";
            },
            time);

        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        Assert.True(resolveStarted.Wait(GateTimeout, ct), "Background monitor resolve did not start.");

        // Dispose while the background query is still in flight.
        watcher.Dispose();
        releaseResolve.Set();
        Assert.True(resolveExited.Wait(GateTimeout, ct), "Background monitor resolve did not exit.");
        await WaitUntilAsync(() => !watcher.IsRefreshing, ct);

        // The late result must have been discarded and no further refreshes should be scheduled.
        watcher.ThrowIfTargetChanged();
        time.Advance(TimeSpan.FromSeconds(10));
        watcher.ThrowIfTargetChanged();
        Assert.False(watcher.IsRefreshing);
        Assert.Equal(1, Volatile.Read(ref resolveCalls));
    }

    [Fact]
    public async Task SyncEngine_IdleFallbackReturningWaitTimeout_StillDetectsReconnectedTargetAndRecreatesCapture()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider();
        var targetReconnected = 0;
        var provider = new ReconnectingTargetCaptureProvider(
            time,
            () => Volatile.Read(ref targetReconnected) == 1 ? @"\\.\DISPLAY2" : @"\\.\DISPLAY1");

        using var lan = new GoveeLanClient(
            NullLog.Instance,
            new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, null, NullLog.Instance), NullLog.Instance);

        var switchedToTarget = new TaskCompletionSource<EngineSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SnapshotReady += snapshot =>
        {
            if (snapshot.CaptureDescription == @"Desktop Duplication · \\.\DISPLAY2" &&
                snapshot.CaptureError is null &&
                snapshot.Frame is not null)
            {
                switchedToTarget.TrySetResult(snapshot);
            }
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.MonitorId = @"\\.\DISPLAY2";
        config.Capture.TargetFps = 60;

        engine.Start(config);

        // Wait until the idle fallback capture has timed out at least once (simulating WaitTimeout on static desktop).
        Assert.True(SpinWait.SpinUntil(() => provider.FallbackTimeoutCalls >= 2, 5000));
        Assert.Equal(1, provider.CreateCount);

        // Reconnect the target monitor and advance the watcher's clock past the 1-second check interval.
        Volatile.Write(ref targetReconnected, 1);
        time.Advance(TargetMonitorWatcher.DefaultCheckInterval);

        var snapshot = await switchedToTarget.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(@"Desktop Duplication · \\.\DISPLAY2", snapshot.CaptureDescription);
        Assert.Null(snapshot.CaptureError);
        Assert.Equal(1, provider.FallbackDisposes);
        Assert.True(provider.CreateCount >= 2);
        Assert.NotNull(provider.RecreateDelay);
        Assert.True(
            provider.RecreateDelay!.Value >= DxgiCapturePolicy.CaptureInterruptedSettleDelay,
            $"Expected recreate settle delay >= 500 ms after target monitor change, got {provider.RecreateDelay.Value.TotalMilliseconds:F1} ms.");

        await engine.StopAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + GateTimeout;
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for background monitor refresh.");
            await Task.Delay(5, ct);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private sealed class ReconnectingTargetCaptureProvider(
        TimeProvider timeProvider,
        Func<string> resolveTargetDeviceName) : IScreenCaptureProvider
    {
        private int _createCount;
        private int _fallbackTimeoutCalls;
        private int _fallbackDisposes;
        private long _interruptedAt;
        private TimeSpan? _recreateDelay;

        public int CreateCount => Volatile.Read(ref _createCount);

        public int FallbackTimeoutCalls => Volatile.Read(ref _fallbackTimeoutCalls);

        public int FallbackDisposes => Volatile.Read(ref _fallbackDisposes);

        public TimeSpan? RecreateDelay => _recreateDelay;

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.Auto];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
        [
            new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 1920, 1080, true),
            new MonitorDescriptor(@"\\.\DISPLAY2", "Display 2", 2560, 1440, false),
        ];

        public IScreenCapture Create(CaptureSettings settings)
        {
            var count = Interlocked.Increment(ref _createCount);
            var resolved = resolveTargetDeviceName();
            if (count == 1)
            {
                return new IdleFallbackCapture(
                    settings.MonitorId,
                    resolved,
                    _ => resolveTargetDeviceName(),
                    timeProvider,
                    () => Interlocked.Increment(ref _fallbackTimeoutCalls),
                    () => Volatile.Write(ref _interruptedAt, Stopwatch.GetTimestamp()),
                    () => Interlocked.Increment(ref _fallbackDisposes));
            }

            var interruptedAt = Volatile.Read(ref _interruptedAt);
            if (interruptedAt != 0 && _recreateDelay is null)
            {
                _recreateDelay = Stopwatch.GetElapsedTime(interruptedAt);
            }

            return new ActiveTargetCapture(resolved);
        }

        private sealed class IdleFallbackCapture(
            string? configuredMonitorId,
            string activeDeviceName,
            Func<string?, string> resolveDeviceName,
            TimeProvider timeProvider,
            Action onTimeout,
            Action onTargetChanged,
            Action onDispose) : IScreenCapture
        {
            private readonly TargetMonitorWatcher _watcher = new(configuredMonitorId, activeDeviceName, resolveDeviceName, timeProvider);

            public string Description => $"Desktop Duplication · {activeDeviceName}";

            public ScreenFrame? CaptureFrame(int timeoutMs)
            {
                try
                {
                    _watcher.ThrowIfTargetChanged();
                }
                catch (IOException)
                {
                    onTargetChanged();
                    throw;
                }

                // Simulate AcquireNextFrame returning WaitTimeout on a static fallback desktop.
                onTimeout();
                return null;
            }

            public void Dispose()
            {
                _watcher.Dispose();
                onDispose();
            }
        }

        private sealed class ActiveTargetCapture(string deviceName) : IScreenCapture
        {
            private readonly byte[] _pixels = new byte[4 * 4 * 4];
            private long _sequence;

            public string Description => $"Desktop Duplication · {deviceName}";

            public ScreenFrame? CaptureFrame(int timeoutMs) =>
                new(4, 4, _pixels, Interlocked.Increment(ref _sequence));

            public void Dispose()
            {
            }
        }
    }
}

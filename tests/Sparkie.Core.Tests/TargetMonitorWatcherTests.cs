using System.Diagnostics;
using Sparkie.Core.Capture;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.Core.Tests;

public class TargetMonitorWatcherTests
{
    [Fact]
    public void ThrowIfTargetChanged_ExplicitMonitorId_TriggersIOExceptionWhenTargetReturnsAfterInterval()
    {
        var time = new ManualTimeProvider();
        var resolvedMonitor = @"\\.\DISPLAY1";
        string? observedId = null;
        var resolveCalls = 0;

        var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            id =>
            {
                observedId = id;
                resolveCalls++;
                return resolvedMonitor;
            },
            time);

        // Before 1 second elapses, no resolve occurs even if the target monitor reappeared.
        resolvedMonitor = @"\\.\DISPLAY2";
        time.Advance(TimeSpan.FromMilliseconds(999));
        watcher.ThrowIfTargetChanged();
        Assert.Equal(0, resolveCalls);

        // At 1 second, resolve runs with the configured explicit MonitorId and throws IOException.
        time.Advance(TimeSpan.FromMilliseconds(1));
        var ex = Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
        Assert.Equal(1, resolveCalls);
        Assert.Equal(@"\\.\DISPLAY2", observedId);
        Assert.Contains(@"\\.\DISPLAY1", ex.Message, StringComparison.Ordinal);
        Assert.Contains(@"\\.\DISPLAY2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThrowIfTargetChanged_NullMonitorId_TriggersIOExceptionWhenPrimaryDisplayChanges()
    {
        var time = new ManualTimeProvider();
        var primaryDevice = @"\\.\DISPLAY1";
        var passedNull = false;

        var watcher = new TargetMonitorWatcher(
            configuredMonitorId: null,
            activeDeviceName: @"\\.\DISPLAY1",
            id =>
            {
                passedNull = id is null;
                return primaryDevice;
            },
            time);

        // While primary display is unchanged, no recreation triggers.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        Assert.True(passedNull);

        // Laptop docks and external monitor becomes primary.
        primaryDevice = @"\\.\DISPLAY2";
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
    }

    [Fact]
    public void ThrowIfTargetChanged_MatchingDeviceNameCaseInsensitive_DoesNotThrow()
    {
        var time = new ManualTimeProvider();
        var resolveCalls = 0;

        var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY1",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                resolveCalls++;
                return @"\\.\display1";
            },
            time);

        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();

        Assert.Equal(2, resolveCalls);
    }

    [Fact]
    public void ThrowIfTargetChanged_TransientInvalidOperationException_IsIgnoredAndRetriedNextInterval()
    {
        var time = new ManualTimeProvider();
        var call = 0;

        var watcher = new TargetMonitorWatcher(
            configuredMonitorId: @"\\.\DISPLAY2",
            activeDeviceName: @"\\.\DISPLAY1",
            _ =>
            {
                call++;
                return call switch
                {
                    1 => throw new InvalidOperationException("No displays found."),
                    2 => @"\\.\DISPLAY1",
                    _ => @"\\.\DISPLAY2",
                };
            },
            time);

        // First interval: transient empty enumeration is ignored.
        time.Advance(TimeSpan.FromSeconds(1));
        watcher.ThrowIfTargetChanged();
        Assert.Equal(1, call);

        // Within the next interval, it remains throttled (does not spin on transient failure).
        time.Advance(TimeSpan.FromMilliseconds(500));
        watcher.ThrowIfTargetChanged();
        Assert.Equal(1, call);

        // Second interval: still on fallback display.
        time.Advance(TimeSpan.FromMilliseconds(500));
        watcher.ThrowIfTargetChanged();
        Assert.Equal(2, call);

        // Third interval: target display reconnected -> triggers recreation.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Throws<IOException>(() => watcher.ThrowIfTargetChanged());
        Assert.Equal(3, call);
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

            public void Dispose() => onDispose();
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

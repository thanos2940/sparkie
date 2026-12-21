using System.Collections.Concurrent;
using System.Diagnostics;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.Core.Tests;

public class DxgiCapturePolicyTests
{
    public static TheoryData<int> TransientHResults =>
    [
        DxgiCapturePolicy.HResultAccessDenied,
        DxgiCapturePolicy.HResultDxgiUnsupported,
        DxgiCapturePolicy.HResultDxgiDeviceRemoved,
        DxgiCapturePolicy.HResultDxgiDeviceReset,
        DxgiCapturePolicy.HResultDxgiNotCurrentlyAvailable,
        DxgiCapturePolicy.HResultDxgiAccessLost,
        DxgiCapturePolicy.HResultDxgiSessionDisconnected,
    ];

    public static TheoryData<int> NonTransientHResults =>
    [
        0,
        unchecked((int)0x80004005), // E_FAIL
        unchecked((int)0x80004002), // E_NOINTERFACE
        unchecked((int)0x80070057), // E_INVALIDARG
    ];

    [Theory]
    [MemberData(nameof(TransientHResults))]
    public void IsTransientHResult_ReturnsTrueForAllTransientCodes(int hresult)
    {
        Assert.True(DxgiCapturePolicy.IsTransientHResult(hresult));
    }

    [Fact]
    public void IsTransientHResult_IncludesDxgiErrorUnsupported()
    {
        Assert.Equal(unchecked((int)0x887A0004), DxgiCapturePolicy.HResultDxgiUnsupported);
        Assert.True(DxgiCapturePolicy.IsTransientHResult(unchecked((int)0x887A0004)));
    }

    [Theory]
    [MemberData(nameof(NonTransientHResults))]
    public void IsTransientHResult_ReturnsFalseForNonTransientCodes(int hresult)
    {
        Assert.False(DxgiCapturePolicy.IsTransientHResult(hresult));
    }

    [Fact]
    public void IsTransientException_ClassifiesHResultAndInvalidOperation()
    {
        var unsupported = new FakeDxgiException(DxgiCapturePolicy.HResultDxgiUnsupported);
        var accessLost = new FakeDxgiException(DxgiCapturePolicy.HResultDxgiAccessLost);
        var eFail = new FakeDxgiException(unchecked((int)0x80004005));

        static int? Extract(Exception ex) => ex is FakeDxgiException f ? f.HResultCode : null;

        Assert.True(DxgiCapturePolicy.IsTransientException(unsupported, Extract));
        Assert.True(DxgiCapturePolicy.IsTransientException(accessLost, Extract));
        Assert.True(DxgiCapturePolicy.IsTransientException(new InvalidOperationException("No DXGI output found"), Extract));
        Assert.False(DxgiCapturePolicy.IsTransientException(eFail, Extract));
        Assert.False(DxgiCapturePolicy.IsTransientException(new NotSupportedException("Rotated"), Extract));
    }

    [Theory]
    [MemberData(nameof(TransientHResults))]
    public void ShouldFallbackToSdrDuplicateOutput_RejectsAllTransientErrorsOnSdrAndHdr(int hresult)
    {
        Assert.False(DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput: false, hresult));
        Assert.False(DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput: true, hresult));
    }

    [Theory]
    [MemberData(nameof(NonTransientHResults))]
    public void ShouldFallbackToSdrDuplicateOutput_NeverDowngradesHdrOutputs(int hresult)
    {
        Assert.False(DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput: true, hresult));
    }

    [Fact]
    public void ShouldFallbackToSdrDuplicateOutput_AllowsFallbackOnlyOnSdrWithoutOutput5OrNonTransientError()
    {
        // HDR output must never downgrade to 8-bit DuplicateOutput, even if IDXGIOutput5 is missing.
        Assert.False(DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput: true, duplicateOutput1HResult: null));

        // SDR output may use IDXGIOutput1.DuplicateOutput when IDXGIOutput5 is unavailable or fails non-transiently.
        Assert.True(DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput: false, duplicateOutput1HResult: null));
        Assert.True(DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput: false, duplicateOutput1HResult: unchecked((int)0x80004002)));
    }

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 30)]
    [InlineData(6, 30)]
    [InlineData(100, 30)]
    [InlineData(int.MaxValue, 30)]
    public void GetUpgradeRetryDelay_FollowsCappedExponentialBackoff(int failedAttempts, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), DxgiCapturePolicy.GetUpgradeRetryDelay(failedAttempts));
    }

    [Theory]
    [InlineData(-5, true, 500)]
    [InlineData(0, true, 500)]
    [InlineData(1, true, 500)]
    [InlineData(2, true, 1000)]
    [InlineData(3, true, 2000)]
    [InlineData(4, true, 4000)]
    [InlineData(5, true, 8000)]
    [InlineData(6, true, 16000)]
    [InlineData(7, true, 30000)]
    [InlineData(20, true, 30000)]
    [InlineData(int.MaxValue, true, 30000)]
    [InlineData(-5, false, 200)]
    [InlineData(0, false, 200)]
    [InlineData(1, false, 200)]
    [InlineData(2, false, 400)]
    [InlineData(3, false, 800)]
    [InlineData(4, false, 1600)]
    [InlineData(5, false, 3200)]
    [InlineData(6, false, 6400)]
    [InlineData(7, false, 12800)]
    [InlineData(8, false, 25600)]
    [InlineData(9, false, 30000)]
    [InlineData(20, false, 30000)]
    [InlineData(int.MaxValue, false, 30000)]
    public void GetCaptureRecreateDelay_UsesSettleDelayForInterruptions(int failures, bool interrupted, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), DxgiCapturePolicy.GetCaptureRecreateDelay(failures, interrupted));
    }

    [Fact]
    public void AutoUpgradeCapture_BacksOffOnTransientErrorsAndRecoversToDxgi()
    {
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var fallback = new FakeCapture("GDI fallback");
        var dxgi = new FakeCapture("Desktop Duplication · HDR", notice: "HDR active");
        var attempts = 0;

        Exception[] failures =
        [
            new FakeDxgiException(DxgiCapturePolicy.HResultDxgiUnsupported),
            new FakeDxgiException(DxgiCapturePolicy.HResultDxgiAccessLost),
            new FakeDxgiException(DxgiCapturePolicy.HResultAccessDenied),
            new InvalidOperationException("No DXGI output found"),
            new FakeDxgiException(DxgiCapturePolicy.HResultDxgiNotCurrentlyAvailable),
            new FakeDxgiException(DxgiCapturePolicy.HResultDxgiDeviceReset),
        ];

        using var capture = new AutoUpgradeCapture(
            () =>
            {
                var index = attempts++;
                if (index < failures.Length)
                {
                    throw failures[index];
                }

                return dxgi;
            },
            ex => DxgiCapturePolicy.IsTransientException(ex, static e => e is FakeDxgiException f ? f.HResultCode : null),
            fallback,
            log,
            time);

        Assert.True(capture.IsUsingFallback);
        Assert.Equal("GDI fallback", capture.Description);

        // Expected backoff intervals before each retry: 1s, 2s, 4s, 8s, 16s, 30s, then 30s (recovery).
        int[] expectedSeconds = [1, 2, 4, 8, 16, 30];
        for (var i = 0; i < expectedSeconds.Length; i++)
        {
            // Just before the interval elapses, no upgrade attempt should run.
            time.Advance(TimeSpan.FromMilliseconds((expectedSeconds[i] * 1000) - 1));
            capture.CaptureFrame(16);
            Assert.Equal(i, attempts);

            // Once the interval elapses, exactly one upgrade attempt runs and fails transiently.
            time.Advance(TimeSpan.FromMilliseconds(1));
            capture.CaptureFrame(16);
            Assert.Equal(i + 1, attempts);
            Assert.True(capture.IsUsingFallback);
            Assert.Equal(i + 1, capture.FailedUpgradeAttempts);
            Assert.False(fallback.Disposed);
        }

        // Next retry is still capped at 30 s and recovers back to DXGI.
        time.Advance(TimeSpan.FromSeconds(29));
        capture.CaptureFrame(16);
        Assert.Equal(6, attempts);
        Assert.True(capture.IsUsingFallback);

        time.Advance(TimeSpan.FromSeconds(1));
        var recoveredFrame = capture.CaptureFrame(16);
        Assert.NotNull(recoveredFrame);
        Assert.Equal(7, attempts);
        Assert.False(capture.IsUsingFallback);
        Assert.Equal(0, capture.FailedUpgradeAttempts);
        Assert.True(fallback.Disposed);
        Assert.Equal("Desktop Duplication · HDR", capture.Description);
        Assert.Equal("HDR active", capture.Notice);
        Assert.Equal(1, dxgi.FramesCaptured);

        // Further frames go directly to DXGI without calling the factory again.
        time.Advance(TimeSpan.FromMinutes(5));
        capture.CaptureFrame(16);
        Assert.Equal(7, attempts);
        Assert.Equal(2, dxgi.FramesCaptured);
    }

    [Fact]
    public void AutoUpgradeCapture_NeverPermanentlyLocksOutOnUnrecognizedErrorAndAvoidsLogSpam()
    {
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var fallback = new FakeCapture("GDI fallback");
        var dxgi = new FakeCapture("Desktop Duplication · Recovered");
        var attempts = 0;

        using var capture = new AutoUpgradeCapture(
            () =>
            {
                attempts++;
                if (attempts <= 3)
                {
                    throw new FakeDxgiException(unchecked((int)0x80004005)); // Unrecognized / non-transient E_FAIL
                }

                return dxgi;
            },
            ex => DxgiCapturePolicy.IsTransientException(ex, static e => e is FakeDxgiException f ? f.HResultCode : null),
            fallback,
            log,
            time);

        // 3 consecutive unrecognized failures must not permanently disable retries, and should only log once.
        time.Advance(TimeSpan.FromSeconds(1));
        capture.CaptureFrame(16);
        time.Advance(TimeSpan.FromSeconds(2));
        capture.CaptureFrame(16);
        time.Advance(TimeSpan.FromSeconds(4));
        capture.CaptureFrame(16);

        Assert.Equal(3, attempts);
        Assert.True(capture.IsUsingFallback);
        Assert.Single(log.Messages, m => m.Contains("keeping GDI and retrying", StringComparison.Ordinal));

        // 4th attempt after 8 s succeeds and restores DXGI.
        time.Advance(TimeSpan.FromSeconds(8));
        capture.CaptureFrame(16);

        Assert.Equal(4, attempts);
        Assert.False(capture.IsUsingFallback);
        Assert.True(fallback.Disposed);
        Assert.Equal("Desktop Duplication · Recovered", capture.Description);
    }

    [Fact]
    public void AutoUpgradeCapture_Dispose_DisposesActiveCaptureAndRejectsFurtherFrames()
    {
        var fallback = new FakeCapture("GDI");
        var capture = new AutoUpgradeCapture(
            () => new FakeCapture("DXGI"),
            _ => true,
            fallback,
            NullLog.Instance,
            new ManualTimeProvider());

        capture.Dispose();
        Assert.True(fallback.Disposed);
        Assert.Throws<ObjectDisposedException>(() => capture.CaptureFrame(16));
    }

    [Fact]
    public void AutoUpgradeCapture_StartingOnFallback_UpgradesToDxgiAndRevertsToGdiOnRuntimeNotSupportedException()
    {
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var initialFallback = new FakeCapture("GDI fallback #1");
        var secondFallback = new FakeCapture("GDI fallback #2");
        var unsupportedDxgi = new ThrowingCapture("Desktop Duplication · Unsupported", () => new NotSupportedException("Unsupported desktop pixel format"));
        var healthyDxgi = new FakeCapture("Desktop Duplication · Healthy");
        var preferredAttempts = 0;
        var fallbackCreates = 0;

        using var capture = new AutoUpgradeCapture(
            () =>
            {
                preferredAttempts++;
                return preferredAttempts == 1 ? unsupportedDxgi : healthyDxgi;
            },
            _ => true,
            initialFallback,
            log,
            time,
            createFallback: () =>
            {
                fallbackCreates++;
                return secondFallback;
            },
            initialUsingFallback: true);

        Assert.True(capture.IsUsingFallback);

        // First upgrade attempt succeeds to unsupportedDxgi, whose CaptureFrame throws NotSupportedException.
        // AutoUpgradeCapture must revert cleanly to GDI without escaping NotSupportedException.
        time.Advance(TimeSpan.FromSeconds(1));
        var fallbackFrame = capture.CaptureFrame(16);

        Assert.NotNull(fallbackFrame);
        Assert.Equal(1, preferredAttempts);
        Assert.Equal(1, fallbackCreates);
        Assert.True(initialFallback.Disposed);
        Assert.True(unsupportedDxgi.Disposed);
        Assert.False(secondFallback.Disposed);
        Assert.True(capture.IsUsingFallback);
        Assert.Equal(1, capture.FailedUpgradeAttempts);
        Assert.Equal("GDI fallback #2", capture.Description);
        Assert.Equal(1, secondFallback.FramesCaptured);

        // Next upgrade retry waits for backoff (2 s for FailedUpgradeAttempts == 1), then recovers to healthyDxgi.
        time.Advance(TimeSpan.FromMilliseconds(1999));
        capture.CaptureFrame(16);
        Assert.Equal(1, preferredAttempts);
        Assert.True(capture.IsUsingFallback);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var recoveredFrame = capture.CaptureFrame(16);
        Assert.NotNull(recoveredFrame);
        Assert.Equal(2, preferredAttempts);
        Assert.False(capture.IsUsingFallback);
        Assert.Equal(0, capture.FailedUpgradeAttempts);
        Assert.True(secondFallback.Disposed);
        Assert.Equal("Desktop Duplication · Healthy", capture.Description);
        Assert.Equal(1, healthyDxgi.FramesCaptured);
    }

    [Fact]
    public void CaptureFallbackLogState_LogsOnlyOnTransitionsAndResetsAfterRecovery()
    {
        var state = new CaptureFallbackLogState();

        Assert.True(state.ShouldLog("m1", "Desktop Duplication temporarily unavailable (E_ACCESSDENIED); using GDI until it recovers."));
        Assert.False(state.ShouldLog("m1", "Desktop Duplication temporarily unavailable (E_ACCESSDENIED); using GDI until it recovers."));
        Assert.True(state.ShouldLog("m1", "Desktop Duplication unavailable (E_FAIL); using GDI and retrying periodically."));
        Assert.False(state.ShouldLog("m1", "Desktop Duplication unavailable (E_FAIL); using GDI and retrying periodically."));
        Assert.True(state.ShouldLog("m2", "Desktop Duplication unavailable (E_FAIL); using GDI and retrying periodically."));

        state.Reset();
        Assert.True(state.ShouldLog("m2", "Desktop Duplication unavailable (E_FAIL); using GDI and retrying periodically."));
    }

    [Fact]
    public async Task SyncEngine_RepeatedCreateAndCaptureFrameFailures_DoNotEmitRepeatedCaptureOrDxgiUnavailableInfoLogs()
    {
        var ct = TestContext.Current.CancellationToken;
        var log = new RecordingLog();
        var provider = new LockScreenThenRecoverCaptureProvider(log, failuresBeforeRecovery: 3);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, null, NullLog.Instance), log);

        var recovered = new TaskCompletionSource<EngineSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SnapshotReady += snapshot =>
        {
            if (snapshot.CaptureDescription == "DXGI · Recovered" && snapshot.CaptureError is null && snapshot.Frame is not null)
            {
                recovered.TrySetResult(snapshot);
            }
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetFps = 60;

        engine.Start(config);

        var snapshot = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await engine.StopAsync();

        Assert.Equal("DXGI · Recovered", snapshot.CaptureDescription);
        Assert.True(provider.CreateCount >= 4);

        var messages = log.Messages.ToArray();
        var dxgiUnavailableInfos = messages.Where(m => m.StartsWith("Info:Capture:Desktop Duplication temporarily unavailable", StringComparison.Ordinal)).ToArray();
        var capturingInfos = messages.Where(m => m.StartsWith("Info:Sync:Capturing:", StringComparison.Ordinal)).ToArray();

        Assert.Single(dxgiUnavailableInfos);
        Assert.Single(capturingInfos);
        Assert.Equal("Info:Sync:Capturing: DXGI · Recovered", capturingInfos[0]);
    }

    [Fact]
    public async Task SyncEngine_WaitsAtLeast500MsBeforeRecreateAfterAccessLostAndRecoversCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new InterruptThenRecoverCaptureProvider();
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, null, NullLog.Instance), NullLog.Instance);

        var recovered = new TaskCompletionSource<EngineSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SnapshotReady += snapshot =>
        {
            if (snapshot.CaptureDescription == "DXGI · Recovered" && snapshot.CaptureError is null && snapshot.Frame is not null)
            {
                recovered.TrySetResult(snapshot);
            }
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetFps = 60;

        engine.Start(config);

        var snapshot = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("DXGI · Recovered", snapshot.CaptureDescription);
        Assert.Null(snapshot.CaptureError);
        Assert.True(provider.CreateCount >= 2);
        Assert.NotNull(provider.RecreateDelay);
        Assert.True(
            provider.RecreateDelay!.Value >= TimeSpan.FromMilliseconds(500),
            $"Expected recreate settle delay >= 500 ms after AccessLost, got {provider.RecreateDelay.Value.TotalMilliseconds:F1} ms.");

        await engine.StopAsync();
    }

    private sealed class FakeDxgiException(int hresult) : Exception($"DXGI error 0x{hresult:X8}")
    {
        public int HResultCode => hresult;
    }

    private sealed class FakeCapture(string description, string? notice = null) : IScreenCapture
    {
        private readonly byte[] _pixels = new byte[4 * 4 * 4];
        private long _sequence;

        public string Description => description;

        public string? Notice => notice;

        public bool Disposed { get; private set; }

        public int FramesCaptured { get; private set; }

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            FramesCaptured++;
            return new ScreenFrame(4, 4, _pixels, ++_sequence);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private sealed class RecordingLog : ILog
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public void Write(LogLevel level, string source, string message, Exception? exception = null) =>
            Messages.Enqueue($"{level}:{source}:{message}");
    }

    private sealed class ThrowingCapture(string description, Func<Exception> createException) : IScreenCapture
    {
        public string Description => description;

        public bool Disposed { get; private set; }

        public ScreenFrame? CaptureFrame(int timeoutMs) => throw createException();

        public void Dispose() => Disposed = true;
    }

    private sealed class LockScreenThenRecoverCaptureProvider(ILog log, int failuresBeforeRecovery) : IScreenCaptureProvider
    {
        private readonly CaptureFallbackLogState _fallbackLog = new();
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.Auto];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new MonitorDescriptor("m1", "Monitor 1", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings)
        {
            var attempt = Interlocked.Increment(ref _createCount);
            if (attempt <= failuresBeforeRecovery)
            {
                const string message = "Desktop Duplication temporarily unavailable (Access denied); using GDI until it recovers.";
                if (_fallbackLog.ShouldLog(settings.MonitorId, message))
                {
                    log.Info("Capture", message);
                }

                return new ThrowingCapture("GDI · Locked", () => new InvalidOperationException("StretchBlt failed on locked desktop."));
            }

            _fallbackLog.Reset();
            return new NullFirstFrameCapture("DXGI · Recovered");
        }

        private sealed class NullFirstFrameCapture(string description) : IScreenCapture
        {
            private readonly byte[] _pixels = new byte[4 * 4 * 4];
            private int _calls;

            public string Description => description;

            public ScreenFrame? CaptureFrame(int timeoutMs)
            {
                var call = Interlocked.Increment(ref _calls);
                return call == 1 ? null : new ScreenFrame(4, 4, _pixels, call);
            }

            public void Dispose()
            {
            }
        }
    }

    private sealed class InterruptThenRecoverCaptureProvider : IScreenCaptureProvider
    {
        private int _createCount;
        private long _interruptedAt;
        private TimeSpan? _recreateDelay;

        public int CreateCount => Volatile.Read(ref _createCount);

        public TimeSpan? RecreateDelay => _recreateDelay;

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.Auto];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new MonitorDescriptor("m1", "Monitor 1", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings)
        {
            var count = Interlocked.Increment(ref _createCount);
            if (count == 1)
            {
                return new InterruptingCapture(() => Volatile.Write(ref _interruptedAt, Stopwatch.GetTimestamp()));
            }

            var interruptedAt = Volatile.Read(ref _interruptedAt);
            if (interruptedAt != 0 && _recreateDelay is null)
            {
                _recreateDelay = Stopwatch.GetElapsedTime(interruptedAt);
            }

            return new FakeCapture("DXGI · Recovered");
        }

        private sealed class InterruptingCapture(Action onInterrupted) : IScreenCapture
        {
            private readonly byte[] _pixels = new byte[4 * 4 * 4];
            private int _frames;

            public string Description => "DXGI · Initial";

            public ScreenFrame? CaptureFrame(int timeoutMs)
            {
                if (++_frames == 1)
                {
                    return new ScreenFrame(4, 4, _pixels, 1);
                }

                onInterrupted();
                throw new IOException("Desktop capture was interrupted (display mode change, UAC prompt or fullscreen switch).");
            }

            public void Dispose()
            {
            }
        }
    }
}

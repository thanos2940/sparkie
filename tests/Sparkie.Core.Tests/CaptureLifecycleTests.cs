using System.Diagnostics;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class CaptureLifecycleTests
{
    [Fact]
    public async Task SyncEngine_ContinuesSyncing_AfterInternalCaptureFallback()
    {
        var link = new FakeBleLink();
        var capture = new InternalFallbackCapture();
        var provider = new FakeScreenCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        engine.Start(config);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is not null
                && s.CaptureDescription.StartsWith("GDI", StringComparison.Ordinal)
                && s.CaptureError is null
                && s.CaptureNotice is null
                && s.ScreenAverage is { R: > 200, G: < 30, B: < 30 }
                && !link.Frames.IsEmpty;
        }, 5000));

        Assert.Equal(1, provider.CreateCount);
        Assert.Equal(0, capture.Disposes);

        await engine.StopAsync();
        Assert.Equal(1, capture.Disposes);
    }

    [Fact]
    public async Task SyncEngine_ContinuesSyncing_AfterMidStreamFrameDimensionChange()
    {
        var link = new FakeBleLink();
        var capture = new ResizingCapture();
        var provider = new FakeScreenCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);
        engine.PreviewFrames = true;

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        config.Capture.LetterboxDetection = true;
        engine.Start(config);

        // Wait for initial 160x90 green frames.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { Frame: { Width: 160, Height: 90 }, CaptureError: null }
                && s.ScreenAverage is { G: > 200, R: < 30, B: < 30 };
        }, 5000));

        // Simulate a monitor rotation / resolution change mid-stream (90x160 blue frames).
        capture.SwitchToPortrait();

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { Frame: { Width: 90, Height: 160 }, CaptureError: null }
                && s.CaptureDescription.Contains("90×160", StringComparison.Ordinal)
                && s.ScreenAverage is { B: > 200, R: < 30, G: < 30 };
        }, 5000));

        Assert.Equal(1, provider.CreateCount);
        Assert.Equal(0, capture.Disposes);

        await engine.StopAsync();
        Assert.Equal(1, capture.Disposes);
    }

    [Fact]
    public async Task SyncEngine_RetriesTransientCaptureException_AndRecovers()
    {
        var link = new FakeBleLink();
        var first = new TransientFailureCapture();
        var second = FakeScreenCapture.Solid(new Rgb(0, 0, 255), width: 160, height: 90, description: "Desktop Duplication · Display 1 · 1920×1080 → 160×90 · HDR", incrementSequence: true);
        var provider = new FakeScreenCaptureProvider(attempt => attempt == 1 ? first : second);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        engine.Start(config);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return provider.CreateCount >= 2
                && first.Disposes == 1
                && s is { CaptureError: null }
                && s.CaptureDescription.Contains("HDR", StringComparison.Ordinal)
                && s.ScreenAverage is { B: > 200, R: < 30, G: < 30 };
        }, 5000));

        await engine.StopAsync();
        Assert.Equal(1, second.Disposes);
    }

    [Fact]
    public async Task SyncEngine_WakesImmediately_WhenSwitchingToAmbientDuringCaptureBackoff()
    {
        var link = new FakeBleLink();
        var provider = new FakeScreenCaptureProvider((_, _) => throw new IOException("Display disconnected."));

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        engine.Start(config);

        // Wait for 3 failures so capture enters the 2000 ms escalated backoff.
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 3, 5000));

        var ambientConfig = CreateTestConfig();
        ambientConfig.Lighting.Mode = LightingMode.SolidColor;
        ambientConfig.Lighting.SolidColor = new Rgb(0, 255, 0);
        ambientConfig.Lighting.Brightness = 1.0;

        engine.UpdateConfig(ambientConfig);

        // Must wake immediately rather than waiting out the 2000 ms retry delay.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureError: null, CaptureDescription: "Solid colour", Devices.Count: > 0 }
                && s.Devices[0].Colors.Count > 0
                && s.Devices[0].Colors[0] is { G: > 200, R: < 30, B: < 30 }
                && !link.Frames.IsEmpty;
        }, 1000));

        Assert.Equal(3, provider.CreateCount);
        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_WakesImmediatelyAndResetsBackoff_WhenSwitchingCaptureSource()
    {
        var link = new FakeBleLink();
        var display2Attempts = 0;
        var recovered = FakeScreenCapture.Solid(new Rgb(0, 0, 255), width: 160, height: 90, description: "Desktop Duplication · Display 2 · 1920×1080 → 160×90", incrementSequence: true);
        var provider = new FakeScreenCaptureProvider((_, settings) =>
        {
            if (settings.MonitorId == @"\\.\DISPLAY2")
            {
                if (Interlocked.Increment(ref display2Attempts) == 1)
                {
                    throw new InvalidOperationException("Transient init error on Display 2.");
                }

                return recovered;
            }

            throw new IOException("Display 1 unavailable.");
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        config.Capture.MonitorId = @"\\.\DISPLAY1";
        engine.Start(config);

        // Wait for 3 failures on Display 1 (entering 2000 ms escalated backoff).
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 3, 5000));

        var switchedConfig = CreateTestConfig();
        switchedConfig.Capture.MonitorId = @"\\.\DISPLAY2";
        engine.UpdateConfig(switchedConfig);

        // Switching source must wake immediately AND reset failures so Display 2's first failure uses fresh
        // 200 ms backoff instead of inheriting Display 1's escalated backoff (1600+ ms).
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return Volatile.Read(ref display2Attempts) >= 2
                && s is { CaptureError: null }
                && s.CaptureDescription.Contains("Display 2", StringComparison.Ordinal)
                && s.ScreenAverage is { B: > 200, R: < 30, G: < 30 };
        }, 1200));

        await engine.StopAsync();
        Assert.Equal(1, recovered.Disposes);
    }

    [Fact]
    public async Task SyncEngine_RendersTestPatternAndStaticFrame_DuringCaptureBackoff()
    {
        var link = new FakeBleLink();
        var provider = new FakeScreenCaptureProvider((_, _) => throw new IOException("Display unavailable."));

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        engine.Start(config);

        // Wait for 3 failures so capture enters the 2000 ms escalated backoff.
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 3, 5000));

        engine.SetTestPattern("dev1", TestPattern.Red);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { Devices.Count: > 0 }
                && s.Devices[0].Colors.Count > 0
                && s.Devices[0].Colors[0] is { R: > 200, G: < 30, B: < 30 }
                && !link.Frames.IsEmpty;
        }, 1000));

        Assert.Equal(3, provider.CreateCount);

        engine.SetStaticFrame("dev1", [new Rgb(0, 255, 0), new Rgb(0, 255, 0)]);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { Devices.Count: > 0 }
                && s.Devices[0].Colors.Count > 0
                && s.Devices[0].Colors[0] is { G: > 200, R: < 30, B: < 30 };
        }, 1000));

        Assert.Equal(3, provider.CreateCount);

        engine.ClearStaticFrame("dev1");
        engine.SetTestPattern("dev1", null);
        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_PreservesCaptureBackoff_OnNonSourceConfigUpdate()
    {
        var link = new FakeBleLink();
        long attempt3Timestamp = 0;
        long attempt4Timestamp = 0;
        var provider = new FakeScreenCaptureProvider((attempt, _) =>
        {
            if (attempt == 3)
            {
                Volatile.Write(ref attempt3Timestamp, Stopwatch.GetTimestamp());
            }
            else if (attempt == 4)
            {
                Volatile.Write(ref attempt4Timestamp, Stopwatch.GetTimestamp());
            }

            throw new IOException("Display unavailable.");
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        var config = CreateTestConfig();
        engine.Start(config);

        // Wait for 3 failures so capture enters the 2000 ms escalated backoff.
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 3 && Volatile.Read(ref attempt3Timestamp) != 0, 5000));

        // Non-source config edit (only brightness changes; Backend, MonitorId, SampleWidth are unchanged).
        var editedConfig = CreateTestConfig();
        editedConfig.Color.Brightness = 0.75;
        engine.UpdateConfig(editedConfig);

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(3, provider.CreateCount);

        // Wait for the 4th attempt after the remaining 2000 ms backoff elapses.
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 4 && Volatile.Read(ref attempt4Timestamp) != 0, 5000));

        var elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref attempt3Timestamp), Volatile.Read(ref attempt4Timestamp));
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(1500), $"Expected preserved ~2000 ms backoff, got {elapsed.TotalMilliseconds:F0} ms.");

        await engine.StopAsync();
    }

    private static AppConfig CreateTestConfig()
    {
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetFps = 60;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:99",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });
        return config;
    }

    private static byte[] SolidBgra(int width, int height, Rgb color)
    {
        var buffer = new byte[width * height * 4];
        for (var i = 0; i < buffer.Length; i += 4)
        {
            buffer[i] = color.B;
            buffer[i + 1] = color.G;
            buffer[i + 2] = color.R;
            buffer[i + 3] = 255;
        }

        return buffer;
    }

    private sealed class InternalFallbackCapture : IScreenCapture
    {
        private readonly byte[] _red = SolidBgra(160, 90, new Rgb(255, 0, 0));
        private long _sequence;
        private int _disposes;

        public string Description { get; private set; } = "Desktop Duplication · Display 1 · 1920×1080 → 160×90";

        public string? Notice { get; private set; } = "Protected content";

        public int Disposes => Volatile.Read(ref _disposes);

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            // Simulate AutoUpgradeCapture catching NotSupportedException internally and switching to GDI.
            Description = "GDI · Display 1 · 1920×1080 → 160×90";
            Notice = null;
            return new ScreenFrame(160, 90, _red, Interlocked.Increment(ref _sequence));
        }

        public void Dispose() => Interlocked.Increment(ref _disposes);
    }

    private sealed class ResizingCapture : IScreenCapture
    {
        private readonly byte[] _landscape = SolidBgra(160, 90, new Rgb(0, 255, 0));
        private readonly byte[] _portrait = SolidBgra(90, 160, new Rgb(0, 0, 255));
        private int _portraitMode;
        private long _sequence;
        private int _disposes;

        public string Description { get; private set; } = "GDI · Display 1 · 1920×1080 → 160×90";

        public int Disposes => Volatile.Read(ref _disposes);

        public void SwitchToPortrait() => Volatile.Write(ref _portraitMode, 1);

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            var seq = Interlocked.Increment(ref _sequence);
            if (Volatile.Read(ref _portraitMode) == 1)
            {
                Description = "GDI · Display 1 · 1080×1920 → 90×160";
                return new ScreenFrame(90, 160, _portrait, seq);
            }

            return new ScreenFrame(160, 90, _landscape, seq);
        }

        public void Dispose() => Interlocked.Increment(ref _disposes);
    }

    private sealed class TransientFailureCapture : IScreenCapture
    {
        private readonly byte[] _red = SolidBgra(160, 90, new Rgb(255, 0, 0));
        private long _sequence;
        private int _disposes;

        public string Description => "Desktop Duplication · Display 1 · 1920×1080 → 160×90";

        public int Disposes => Volatile.Read(ref _disposes);

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            var seq = Interlocked.Increment(ref _sequence);
            if (seq >= 2)
            {
                throw new IOException("Desktop capture was interrupted (display mode change, UAC prompt or fullscreen switch).");
            }

            return new ScreenFrame(160, 90, _red, seq);
        }

        public void Dispose() => Interlocked.Increment(ref _disposes);
    }

    [Fact]
    public async Task SyncEngine_PublishesPausedHealthState_ClearsStaleFrame_AndRecoversOnFreshFrame()
    {
        var link = new FakeBleLink();
        var capture = new PausableCapture();
        var provider = new FakeScreenCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);
        engine.PreviewFrames = true;

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        engine.Start(CreateTestConfig());

        // Active state with live frames first.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureState: CaptureHealthState.Active, CaptureError: null, Frame: not null };
        }, 5000));

        // Minimize / pause the target window.
        capture.Pause("The selected window is minimised — lights are paused until it is restored.");

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureState: CaptureHealthState.Paused, CaptureError: null, Frame: null }
                && s.CaptureNotice is not null
                && s.CaptureNotice.Contains("minimised", StringComparison.OrdinalIgnoreCase);
        }, 5000));

        // Restore the window: fresh frame immediately returns health state to Active and clears notice.
        capture.Resume();

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureState: CaptureHealthState.Active, CaptureError: null, CaptureNotice: null, Frame: not null };
        }, 5000));

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_RetryCapture_ImmediatelyRecreatesCaptureWithoutWaitingForBackoff()
    {
        var link = new FakeBleLink();
        var failing = new AlwaysFailingCapture("Graphics device lost.");
        var healthy = FakeScreenCapture.Solid(new Rgb(0, 200, 120), width: 160, height: 90, description: "WGC · Display 1 · 1920×1080 → 160×90", incrementSequence: true);
        var failAttempts = 1;
        var provider = new FakeScreenCaptureProvider(attempt =>
        {
            if (attempt <= Volatile.Read(ref failAttempts))
            {
                return failing;
            }

            return healthy;
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        // Keep failing until we explicitly allow attempt #N+1 so the engine enters a multi-second backoff.
        Volatile.Write(ref failAttempts, 100);
        engine.Start(CreateTestConfig());

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureState: CaptureHealthState.Error }
                && s.CaptureError == "Graphics device lost."
                && provider.CreateCount >= 1;
        }, 5000));

        // Allow the next create attempt to succeed and call RetryCapture() to bypass backoff immediately.
        var createsBeforeRetry = provider.CreateCount;
        Volatile.Write(ref failAttempts, createsBeforeRetry);
        var sw = Stopwatch.StartNew();
        engine.RetryCapture();

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return provider.CreateCount > createsBeforeRetry
                && s is { CaptureState: CaptureHealthState.Active, CaptureError: null };
        }, 1500), $"Expected RetryCapture to recreate capture immediately; elapsed={sw.ElapsedMilliseconds}ms, creates={provider.CreateCount}");

        await engine.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncEngine_RecoverCapture_EndsBackoffOfAFailedCapture(bool displaysChanged)
    {
        var allowed = false;
        var provider = new FakeScreenCaptureProvider(_ => Volatile.Read(ref allowed)
            ? FakeScreenCapture.Solid(new Rgb(0, 200, 120), width: 160, height: 90, description: "Display 1", incrementSequence: true)
            : new AlwaysFailingCapture("Locked."));
        var clock = new SimulatedClock();
        await using var engine = new SyncEngine(provider, d => throw new NotSupportedException(d.Name), NullLog.Instance) { TimeProvider = clock };
        var state = CaptureHealthState.Active;
        engine.SnapshotReady += s => state = s.CaptureState;
        var config = CreateTestConfig();
        config.Devices.Clear();
        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => state == CaptureHealthState.Error, 5000));

        // The engine's clock stands still, so its backoff can't run out by itself.
        Volatile.Write(ref allowed, true);
        var creates = provider.CreateCount;
        engine.RecoverCapture(displaysChanged);
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount == creates + 1, 5000));
        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_RecoverCapture_RecreatesAWorkingCaptureOnlyWhenDisplaysChanged()
    {
        var provider = new FakeScreenCaptureProvider(_ =>
            FakeScreenCapture.Solid(new Rgb(0, 200, 120), width: 160, height: 90, description: "Display 1", incrementSequence: true));
        await using var engine = new SyncEngine(provider, d => throw new NotSupportedException(d.Name), NullLog.Instance);
        var config = CreateTestConfig();
        config.Devices.Clear();
        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount == 1 && engine.LoopIterationCount > 2, 5000));

        engine.RecoverCapture(displaysChanged: false);
        var loops = engine.LoopIterationCount;
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount > loops + 2, 5000));
        Assert.Equal(1, provider.CreateCount);

        engine.RecoverCapture(displaysChanged: true);
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount == 2, 5000));
        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_RefusedWindow_ReportsAnErrorAndBacksOff()
    {
        var failure = WindowCaptureRejectedException.TryCreate(new UnauthorizedAccessException("Access is denied."), "Task Manager", true, false)!;
        var provider = new FakeScreenCaptureProvider(_ => throw failure);
        var clock = new SimulatedClock();
        await using var engine = new SyncEngine(provider, d => throw new NotSupportedException(d.Name), NullLog.Instance) { TimeProvider = clock };
        EngineSnapshot? latest = null;
        engine.SnapshotReady += s => Volatile.Write(ref latest, s);
        var config = CreateTestConfig();
        config.Devices.Clear();
        engine.Start(config);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref latest) is { CaptureState: CaptureHealthState.Error }, 5000));
        Assert.Contains("administrator", Volatile.Read(ref latest)!.CaptureError);
        var loops = engine.LoopIterationCount;
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount > loops + 1, 5000));
        Assert.Equal(1, provider.CreateCount);
        await engine.StopAsync();
    }

    [Fact]
    public void WindowCaptureRejection_IsToldApartFromAWindowThatWentAway()
    {
        var denied = new IOException("Access is denied.", unchecked((int)0x80070005));
        var other = new InvalidOperationException("The parameter is incorrect.");

        Assert.Contains("administrator", WindowCaptureRejectedException.TryCreate(denied, "Task Manager", true, false)!.Message);
        Assert.Contains("administrator", WindowCaptureRejectedException.TryCreate(new AggregateException(denied), "Task Manager", true, true)!.Message);
        var refused = WindowCaptureRejectedException.TryCreate(other, "Game", true, false)!;
        Assert.DoesNotContain("administrator", refused.Message);
        Assert.Contains("Game", refused.Message);
        Assert.Same(other, refused.InnerException);

        Assert.Null(WindowCaptureRejectedException.TryCreate(other, "Game", true, true));
        Assert.Null(WindowCaptureRejectedException.TryCreate(denied, "Game", false, false));
    }

    [Fact]
    public void CaptureRecoveryCoordinator_CoalescesABurst_RemembersDisplayChanges_AndStopsWhenDisposed()
    {
        var clock = new SimulatedClock();
        var events = new FakeSystemLifecycleEvents();
        var recoveries = new List<bool>();
        var coordinator = new CaptureRecoveryCoordinator(events, recoveries.Add, NullLog.Instance, clock);

        void Wait(int ms)
        {
            clock.Move(TimeSpan.FromMilliseconds(ms));
            clock.FireDue();
        }

        // Each event starts the wait again.
        events.Recover();
        Wait(400);
        events.ChangeDisplays();
        Wait(400);
        events.Recover();
        Wait(499);
        Assert.Empty(recoveries);
        Wait(1);
        Assert.Equal([true], recoveries);

        events.Recover();
        Wait(500);
        Assert.Equal([true, false], recoveries);

        events.ChangeDisplays();
        coordinator.Dispose();
        Wait(500);
        events.Recover();
        Assert.Equal(0, clock.Armed);
        Assert.Equal(2, recoveries.Count);
        Assert.Equal(0, events.SubscriberCount);
    }

    private sealed class PausableCapture : IScreenCapture
    {
        private readonly byte[] _blue = SolidBgra(160, 90, new Rgb(40, 120, 255));
        private long _sequence;
        private volatile bool _paused;
        private volatile string? _notice;

        public string Description => "Windows Graphics Capture · VLC Media Player · 1920×1080 → 160×90";

        public string? Notice => _notice;

        public CaptureHealthState HealthState => _paused ? CaptureHealthState.Paused : CaptureHealthState.Active;

        public void Pause(string notice)
        {
            _notice = notice;
            _paused = true;
        }

        public void Resume()
        {
            _notice = null;
            _paused = false;
        }

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            if (_paused)
            {
                return null;
            }

            return new ScreenFrame(160, 90, _blue, Interlocked.Increment(ref _sequence));
        }

        public void Dispose()
        {
        }
    }

    private sealed class AlwaysFailingCapture(string message) : IScreenCapture
    {
        public string Description => "Desktop Duplication · Display 1";

        public ScreenFrame? CaptureFrame(int timeoutMs) => throw new InvalidOperationException(message);

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task SyncEngine_StillScreenIdleWait_UsesLongerTimeoutAndWakesImmediatelyOnNextFrame()
    {
        var link = new FakeBleLink();
        var capture = new SignalledStillScreenCapture(new Rgb(220, 30, 30));
        var provider = new FakeScreenCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new DelegateBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = CreateTestConfig();
        config.Capture.TargetFps = 60;
        config.Color.SmoothingMs = 0;
        engine.Start(config);

        // Wait until the engine settles on the initial Red frame and enters idle wait (timeout >= IdleCaptureWaitMs, settled == true).
        Assert.True(SpinWait.SpinUntil(() => capture.InIdleWait, 5000), "Expected SyncEngine to enter still-screen idle capture wait once settled.");
        Assert.True(capture.LastTimeoutMs >= SyncEngine.IdleCaptureWaitMs, $"Expected idle timeout >= {SyncEngine.IdleCaptureWaitMs} ms, got {capture.LastTimeoutMs} ms.");
        Assert.True(capture.LastSettled);

        // Signal a brand-new Green frame while parked inside CaptureFrame(75, settled: true); must wake immediately.
        var sw = Stopwatch.StartNew();
        capture.PublishNextFrame(new Rgb(20, 230, 40));

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { ScreenAverage: { G: > 200, R: < 40, B: < 60 } }
                && s.Devices.Count > 0
                && s.Devices[0].Colors.Count > 0
                && s.Devices[0].Colors[0] is { G: > 180, R: < 50 };
        }, 1000), $"Expected instant wakeup on next frame after idle wait (elapsed={sw.ElapsedMilliseconds} ms).");

        // After the new frame arrives, the very next capture call must drop out of settled/idle wait.
        Assert.True(SpinWait.SpinUntil(() => capture.ActiveCallsAfterLastFrame >= 1, 2000), "Expected capture to exit settled wait on new frame.");

        await engine.StopAsync();
    }

    [Theory]
    [InlineData(ColorExtractionMode.Balanced)]
    [InlineData(ColorExtractionMode.Vivid)]
    public async Task SyncEngine_WholeScreenAccentChallenge_StaysOutOfIdleWaitAndDeliversFlippedColorWithoutNewFrame(
        ColorExtractionMode extractionMode)
    {
        var red = new Rgb(230, 20, 20);
        var blue = new Rgb(20, 60, 240);
        var neutral = new Rgb(30, 30, 30);

        // Frame 1: Red (25% width) beats Blue (15% width) on a dark neutral background so allModeAccentLock locks onto Red.
        // Frame 2: Blue (25% width) beats Red (15% width) by ~1.67x — inside (TakeoverHysteresisRatio=1.3, TakeoverFastRatio=2.5)
        // with only 20% of pixels changed so scene cut detection does not fire and the 0.20s dwell timer must run.
        var redDominantFrame = SplitHueBgra(160, 90, red, redColumns: 40, blue, blueColumns: 24, neutral);
        var blueChallengingFrame = SplitHueBgra(160, 90, red, redColumns: 24, blue, blueColumns: 40, neutral);

        var challengeActive = 0;
        var flippedToBlue = 0;
        var idleCallsDuringChallenge = 0;
        var activeCallsDuringChallenge = 0;
        var submittedColor = Rgb.Black;

        var capture = new SignalledStillScreenCapture(
            redDominantFrame,
            onCaptureCall: (timeoutMs, settled) =>
            {
                if (Volatile.Read(ref challengeActive) == 0 || Volatile.Read(ref flippedToBlue) != 0)
                {
                    return;
                }

                if (settled || timeoutMs >= SyncEngine.IdleCaptureWaitMs)
                {
                    Interlocked.Increment(ref idleCallsDuringChallenge);
                }
                else
                {
                    Interlocked.Increment(ref activeCallsDuringChallenge);
                }
            });

        var provider = new FakeScreenCaptureProvider(_ => capture);
        await using var engine = new SyncEngine(
            provider,
            device => new CallbackLightOutput(device, colors =>
            {
                if (colors.Length == 0)
                {
                    return;
                }

                var first = colors[0];
                submittedColor = first;
                if (Volatile.Read(ref challengeActive) != 0 && first.B > first.R + 40)
                {
                    Volatile.Write(ref flippedToBlue, 1);
                }
            }),
            NullLog.Instance);

        var config = CreateTestConfig();
        config.Capture.TargetFps = 60;
        config.Color.SyncMode = SyncMode.All;
        config.Color.ExtractionMode = extractionMode;
        config.Color.SmoothingMs = 0;
        engine.Start(config);

        // Wait until Frame 1 locks onto Red and settles into idle capture wait.
        Assert.True(
            SpinWait.SpinUntil(() => submittedColor.R > submittedColor.B + 40 && capture.InIdleWait, 5000),
            $"Expected SyncEngine to lock onto Red and enter idle wait (last={submittedColor}, inIdle={capture.InIdleWait}).");

        // Publish Frame 2 once; no Frame 3 will ever be published.
        Volatile.Write(ref challengeActive, 1);
        capture.PublishNextFrame(blueChallengingFrame);

        // Wait for the 0.20s accent challenge dwell to finish and deliver the flipped Blue hue on duplicate frames.
        Assert.True(
            SpinWait.SpinUntil(() => Volatile.Read(ref flippedToBlue) != 0, 5000),
            $"Expected SyncEngine to deliver the flipped Blue hue without a new GPU frame (last={submittedColor}).");

        // While the challenge was dwelling, SyncEngine must have stayed out of idle capture wait.
        Assert.Equal(0, Volatile.Read(ref idleCallsDuringChallenge));
        Assert.True(
            Volatile.Read(ref activeCallsDuringChallenge) >= 2,
            $"Expected multiple active (non-idle) duplicate-frame ticks during the 0.20s dwell, got {Volatile.Read(ref activeCallsDuringChallenge)}.");

        // Once the flipped colour has been delivered and settled, SyncEngine must re-enter idle capture wait.
        Assert.True(
            SpinWait.SpinUntil(() => capture.InIdleWait, 5000),
            "Expected SyncEngine to enter idle capture wait after the flipped Whole Screen colour settled.");
        Assert.True(capture.LastTimeoutMs >= SyncEngine.IdleCaptureWaitMs);
        Assert.True(capture.LastSettled);

        await engine.StopAsync();
    }

    private static byte[] SplitHueBgra(int width, int height, Rgb leftColor, int redColumns, Rgb rightColor, int blueColumns, Rgb background)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                Rgb c;
                if (x < redColumns)
                {
                    c = leftColor;
                }
                else if (x >= width - blueColumns)
                {
                    c = rightColor;
                }
                else
                {
                    c = background;
                }

                var i = ((y * width) + x) * 4;
                pixels[i] = c.B;
                pixels[i + 1] = c.G;
                pixels[i + 2] = c.R;
                pixels[i + 3] = 255;
            }
        }

        return pixels;
    }

    private sealed class CallbackLightOutput(DeviceConfig device, Action<ReadOnlySpan<Rgb>> onSubmit) : ILightOutput
    {
        public DeviceConfig Device { get; private set; } = device;
        public OutputState State => OutputState.Running;
        public string Status => "Running";
        public double FramesPerSecond => 0;
        public double PacketsPerSecond => 0;
        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start() { }
        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0) => onSubmit(colors);
        public void UpdateSettings(DeviceConfig updated) => Device = updated;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SignalledStillScreenCapture : IScreenCapture
    {
        private readonly ManualResetEventSlim _frameReady = new(true);
        private readonly Lock _lock = new();
        private readonly Action<int, bool>? _onCaptureCall;
        private byte[] _pixels;
        private long _sequence = 1;
        private long _deliveredSequence;
        private int _lastTimeoutMs;
        private int _lastSettled;
        private int _inIdleWait;
        private int _activeCallsAfterLastFrame;

        public SignalledStillScreenCapture(Rgb initialColor)
            : this(SolidBgra(160, 90, initialColor))
        {
        }

        public SignalledStillScreenCapture(byte[] initialPixels, Action<int, bool>? onCaptureCall = null)
        {
            _pixels = initialPixels;
            _onCaptureCall = onCaptureCall;
        }

        public string Description => "Desktop Duplication · Display 1 · 1920×1080 → 160×90";

        public int LastTimeoutMs => Volatile.Read(ref _lastTimeoutMs);

        public bool LastSettled => Volatile.Read(ref _lastSettled) != 0;

        public bool InIdleWait => Volatile.Read(ref _inIdleWait) != 0;

        public int ActiveCallsAfterLastFrame => Volatile.Read(ref _activeCallsAfterLastFrame);

        public void PublishNextFrame(Rgb color) => PublishNextFrame(SolidBgra(160, 90, color));

        public void PublishNextFrame(byte[] pixels)
        {
            lock (_lock)
            {
                _pixels = pixels;
                _sequence++;
                Volatile.Write(ref _activeCallsAfterLastFrame, 0);
                _frameReady.Set();
            }
        }

        public ScreenFrame? CaptureFrame(int timeoutMs) => CaptureFrame(timeoutMs, settled: false);

        public ScreenFrame? CaptureFrame(int timeoutMs, bool settled)
        {
            Volatile.Write(ref _lastTimeoutMs, timeoutMs);
            Volatile.Write(ref _lastSettled, settled ? 1 : 0);
            _onCaptureCall?.Invoke(timeoutMs, settled);
            if (!settled)
            {
                Interlocked.Increment(ref _activeCallsAfterLastFrame);
            }

            if (TryTakeFrame() is { } immediate)
            {
                return immediate;
            }

            if (settled)
            {
                Volatile.Write(ref _inIdleWait, 1);
            }

            try
            {
                _frameReady.Wait(Math.Max(1, timeoutMs));
            }
            finally
            {
                Volatile.Write(ref _inIdleWait, 0);
            }

            return TryTakeFrame();
        }

        private ScreenFrame? TryTakeFrame()
        {
            lock (_lock)
            {
                if (_sequence == _deliveredSequence)
                {
                    return null;
                }

                _deliveredSequence = _sequence;
                _frameReady.Reset();
                return new ScreenFrame(160, 90, _pixels, _sequence);
            }
        }

        public void Dispose() => _frameReady.Dispose();
    }
}

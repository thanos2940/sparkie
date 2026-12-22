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
        var provider = new DelegateCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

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
                && link.Frames.Count > 0;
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
        var provider = new DelegateCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);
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
        var second = new SolidColorCapture(new Rgb(0, 0, 255), "Desktop Duplication · Display 1 · 1920×1080 → 160×90 · HDR");
        var provider = new DelegateCaptureProvider(attempt => attempt == 1 ? first : second);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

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
        var provider = new DelegateCaptureProvider((_, _) => throw new IOException("Display disconnected."));

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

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
        var recovered = new SolidColorCapture(new Rgb(0, 0, 255), "Desktop Duplication · Display 2 · 1920×1080 → 160×90");
        var provider = new DelegateCaptureProvider((_, settings) =>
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
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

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
        var provider = new DelegateCaptureProvider((_, _) => throw new IOException("Display unavailable."));

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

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
        var provider = new DelegateCaptureProvider((attempt, _) =>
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
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);

        var config = CreateTestConfig();
        engine.Start(config);

        // Wait for 3 failures so capture enters the 2000 ms escalated backoff.
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 3, 5000));

        // Non-source config edit (only brightness changes; Backend, MonitorId, SampleWidth are unchanged).
        var editedConfig = CreateTestConfig();
        editedConfig.Color.Brightness = 0.75;
        engine.UpdateConfig(editedConfig);

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(3, provider.CreateCount);

        // Wait for the 4th attempt after the remaining 2000 ms backoff elapses.
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 4, 5000));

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

    private sealed class SingleLinkBluetoothPlatform(IBleLinkFactory links) : IBluetoothPlatform
    {
        public IBleLinkFactory Links => links;

        public IBleScanner CreateScanner() => throw new NotSupportedException();

        public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
    }

    private sealed class DelegateCaptureProvider(Func<int, CaptureSettings, IScreenCapture> factory) : IScreenCaptureProvider
    {
        private int _createCount;

        public DelegateCaptureProvider(Func<int, IScreenCapture> factory)
            : this((attempt, _) => factory(attempt))
        {
        }

        public int CreateCount => Volatile.Read(ref _createCount);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.Auto];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings) => factory(Interlocked.Increment(ref _createCount), settings);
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

    private sealed class SolidColorCapture(Rgb color, string description) : IScreenCapture
    {
        private readonly byte[] _pixels = SolidBgra(160, 90, color);
        private long _sequence;
        private int _disposes;

        public string Description => description;

        public int Disposes => Volatile.Read(ref _disposes);

        public ScreenFrame? CaptureFrame(int timeoutMs) =>
            new(160, 90, _pixels, Interlocked.Increment(ref _sequence));

        public void Dispose() => Interlocked.Increment(ref _disposes);
    }
}

using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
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

    private sealed class DelegateCaptureProvider(Func<int, IScreenCapture> factory) : IScreenCaptureProvider
    {
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.Auto];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings) => factory(Interlocked.Increment(ref _createCount));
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

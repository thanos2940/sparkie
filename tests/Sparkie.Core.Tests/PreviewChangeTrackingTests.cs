using System.Collections.Concurrent;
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

public sealed class PreviewChangeTrackingTests
{
    [Fact]
    public async Task SyncEngine_StaticFrameSequence_CopiesOnlyOnce_AndRefreshesOnToggleRecreateOrSequenceAdvance()
    {
        var link = new FakeBleLink();
        var captures = new List<ControllableCapture>();
        var provider = new DelegateCaptureProvider(attempt =>
        {
            var capture = new ControllableCapture($"Static #{attempt}");
            lock (captures)
            {
                captures.Add(capture);
            }

            return capture;
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            UseMulticast = false,
            UseBroadcast = false,
            ListenPort = LanTransportTests.FreeUdpPort(),
        });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);
        engine.PreviewFrames = true;

        var snapshots = new ConcurrentQueue<EngineSnapshot>();
        var totalSnapshots = 0;
        var frameSnapshots = 0;
        engine.SnapshotReady += s =>
        {
            snapshots.Enqueue(s);
            Interlocked.Increment(ref totalSnapshots);
            if (s.Frame is not null)
            {
                Interlocked.Increment(ref frameSnapshots);
                engine.ReturnPreviewFrame(s.Frame);
            }
        };

        var config = CreateConfig();
        engine.Start(config);

        // Wait for at least 15 snapshots while the capture stays on sequence 1.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref totalSnapshots) >= 15, 5000));
        Assert.Equal(1, Volatile.Read(ref frameSnapshots));
        Assert.Equal(1, engine.PreviewCopyCount);

        // Toggling PreviewFrames false -> true must immediately emit a fresh copied Frame even though Sequence is unchanged.
        engine.PreviewFrames = false;
        engine.PreviewFrames = true;
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref frameSnapshots) >= 2, 3000));
        Assert.Equal(2, Volatile.Read(ref frameSnapshots));
        Assert.Equal(2, engine.PreviewCopyCount);

        // Recreating capture (changing SampleWidth restarts Sequence at 1) must emit a fresh copied Frame.
        var recreatedConfig = CreateConfig();
        recreatedConfig.Capture.SampleWidth = 200;
        engine.UpdateConfig(recreatedConfig);
        Assert.True(SpinWait.SpinUntil(() => provider.CreateCount >= 2 && Volatile.Read(ref frameSnapshots) >= 3, 3000));
        Assert.Equal(3, Volatile.Read(ref frameSnapshots));
        Assert.Equal(3, engine.PreviewCopyCount);

        // Advancing Sequence on the active capture must immediately emit a fresh copied Frame.
        ControllableCapture activeCapture;
        lock (captures)
        {
            activeCapture = captures[^1];
        }

        activeCapture.AdvanceSequence();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref frameSnapshots) >= 4, 3000));
        Assert.Equal(4, Volatile.Read(ref frameSnapshots));
        Assert.Equal(4, engine.PreviewCopyCount);

        // Remaining idle snapshots should not copy again.
        var snapshotsBeforeIdle = Volatile.Read(ref totalSnapshots);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref totalSnapshots) >= snapshotsBeforeIdle + 10, 3000));
        Assert.Equal(4, Volatile.Read(ref frameSnapshots));
        Assert.Equal(4, engine.PreviewCopyCount);

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_ReturnPreviewFrame_ReusesBuffersWithoutLeaksOrDoubleReturns_UnderRapidBurstsAndCoalescing()
    {
        var link = new FakeBleLink();
        var capture = new ControllableCapture("Burst");
        var provider = new DelegateCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            UseMulticast = false,
            UseBroadcast = false,
            ListenPort = LanTransportTests.FreeUdpPort(),
        });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);
        engine.PreviewFrames = true;

        var seenBuffers = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        var uniqueBufferCount = 0;
        var deliveredFrames = 0;
        EngineSnapshot? latest = null;

        // Simulate OnSnapshot coalescing on the engine thread while advancing frames rapidly.
        engine.SnapshotReady += snapshot =>
        {
            while (true)
            {
                var previous = Volatile.Read(ref latest);
                var next = snapshot;
                ScreenFrame? displaced = null;
                if (previous?.Frame is { } pending)
                {
                    if (snapshot.Frame is null && snapshot.CaptureError is null)
                    {
                        next = snapshot with { Frame = pending };
                    }
                    else
                    {
                        displaced = pending;
                    }
                }

                if (ReferenceEquals(Interlocked.CompareExchange(ref latest, next, previous), previous))
                {
                    if (displaced is not null)
                    {
                        engine.ReturnPreviewFrame(displaced);
                    }

                    break;
                }
            }

            if (snapshot.Frame is { } copied)
            {
                lock (seenBuffers)
                {
                    if (seenBuffers.Add(copied.Bgra))
                    {
                        uniqueBufferCount++;
                    }
                }

                Interlocked.Increment(ref deliveredFrames);
                capture.AdvanceSequence();
            }
        };

        var config = CreateConfig();
        engine.Start(config);

        // Drain on a simulated UI loop, including deliberate duplicate ReturnPreviewFrame calls to verify pool deduplication.
        ScreenFrame? shown = null;
        var drainedFrames = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && drainedFrames < 20)
        {
            var snap = Interlocked.Exchange(ref latest, null);
            if (snap?.Frame is { } nextFrame)
            {
                if (shown is not null && !ReferenceEquals(shown, nextFrame))
                {
                    engine.ReturnPreviewFrame(shown);
                    engine.ReturnPreviewFrame(shown); // Duplicate return must be ignored cleanly.
                }

                shown = nextFrame;
                drainedFrames++;
            }

            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        if (shown is not null)
        {
            engine.ReturnPreviewFrame(shown);
        }

        await engine.StopAsync();

        Assert.True(Volatile.Read(ref deliveredFrames) >= 20, $"Expected >= 20 copied frames, got {deliveredFrames}");
        // Because buffers are returned and reused, total distinct byte[] allocations stay far below deliveredFrames.
        Assert.True(uniqueBufferCount <= SyncEngine.MaxPooledPreviewFrames + 2,
            $"Expected buffer reuse (<= {SyncEngine.MaxPooledPreviewFrames + 2} distinct buffers), got {uniqueBufferCount} across {deliveredFrames} frames");
    }

    [Fact]
    public async Task SyncEngine_ThirtyTicks_StaticScreenAndSettledSolidColor_ZeroSteadyStateCopies()
    {
        var link = new FakeBleLink();
        var capture = new ControllableCapture("Static Benchmark");
        var provider = new DelegateCaptureProvider(_ => capture);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            UseMulticast = false,
            UseBroadcast = false,
            ListenPort = LanTransportTests.FreeUdpPort(),
        });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), NullLog.Instance), NullLog.Instance);
        engine.PreviewFrames = true;

        var totalSnapshots = 0;
        engine.SnapshotReady += s =>
        {
            Interlocked.Increment(ref totalSnapshots);
            if (s.Frame is not null)
            {
                engine.ReturnPreviewFrame(s.Frame);
            }
        };

        var config = CreateConfig();
        engine.Start(config);

        // 30 ticks (~1 second) of static screen sync: 1 initial copy, 0 steady-state copies.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref totalSnapshots) >= 30, 5000));
        Assert.Equal(1, engine.PreviewCopyCount);

        // Switch to settled SolidColor mode for 30 more ticks: 0 additional copies.
        var solidConfig = CreateConfig();
        solidConfig.Lighting.Mode = LightingMode.SolidColor;
        solidConfig.Lighting.SolidColor = new Rgb(255, 160, 80);
        engine.UpdateConfig(solidConfig);

        var copiesBeforeSolid = engine.PreviewCopyCount;
        var snapsBeforeSolid = Volatile.Read(ref totalSnapshots);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref totalSnapshots) >= snapsBeforeSolid + 30, 5000));
        Assert.Equal(copiesBeforeSolid, engine.PreviewCopyCount);

        await engine.StopAsync();
    }

    private static AppConfig CreateConfig()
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
            SegmentCount = 4,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
        });
        return config;
    }

    private sealed class SingleLinkBluetoothPlatform(IBleLinkFactory links) : IBluetoothPlatform
    {
        public IBleLinkFactory Links => links;

        public IBleScanner CreateScanner() => throw new NotSupportedException();

        public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
    }

    private sealed class DelegateCaptureProvider(Func<int, IScreenCapture> create) : IScreenCaptureProvider
    {
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends => [CaptureBackendKind.Auto];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 1920, 1080, true)];

        public IScreenCapture Create(CaptureSettings settings) => create(Interlocked.Increment(ref _createCount));
    }

    private sealed class ControllableCapture(string description) : IScreenCapture
    {
        private readonly byte[] _buffer = CreateSolidBgra(160, 90, new Rgb(40, 120, 220));
        private long _sequence = 1;
        private long _returnedSequence;

        public string Description { get; } = description;

        public void AdvanceSequence() => Interlocked.Increment(ref _sequence);

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            var current = Volatile.Read(ref _sequence);
            if (current == Volatile.Read(ref _returnedSequence))
            {
                return null;
            }

            Volatile.Write(ref _returnedSequence, current);
            return new ScreenFrame(160, 90, _buffer, current);
        }

        public void Dispose()
        {
        }

        private static byte[] CreateSolidBgra(int width, int height, Rgb color)
        {
            var data = new byte[width * height * 4];
            for (var i = 0; i < data.Length; i += 4)
            {
                data[i] = color.B;
                data[i + 1] = color.G;
                data[i + 2] = color.R;
                data[i + 3] = 255;
            }

            return data;
        }
    }
}

using System.Collections.Concurrent;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.Core.Tests;

public class PipelineSnapshotTests
{
    [Fact]
    public async Task RapidModeSwitches_SolidColorAndScreenSync_NeverRenderFallbackScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var screenGreen = new Rgb(0, 255, 0);
        var solidRed = new Rgb(255, 0, 0);
        var outputs = new ConcurrentDictionary<string, RecordingLightOutput>();

        await using var engine = new SyncEngine(
            new SolidColorCaptureProvider(screenGreen),
            device =>
            {
                var output = new RecordingLightOutput(device);
                outputs[device.Id] = output;
                return output;
            },
            NullLog.Instance);

        var config = CreateBaseConfig(
            LightingMode.SolidColor,
            solidRed,
            sceneId: "ocean",
            CreateTestDevice("light-1", "Desk Strip", 6));

        engine.Start(config);
        var light = outputs["light-1"];

        await WaitUntilAsync(
            () => light.LastFrame is { Length: 6 } f && f.All(c => c.R > 220 && c.G < 10 && c.B < 10),
            TimeSpan.FromSeconds(3),
            ct);

        // Stress rapid mode switches between SolidColor (red, with blue-heavy fallback SceneId="ocean")
        // and ScreenSync (pure green screen). No frame may ever contain blue from the fallback scene.
        for (var i = 0; i < 300; i++)
        {
            config.Lighting.Mode = (i & 1) == 0 ? LightingMode.ScreenSync : LightingMode.SolidColor;
            engine.UpdateConfig(config);
            if ((i & 7) == 0)
            {
                Thread.Yield();
            }
        }

        // End on ScreenSync and verify it settles on pure green without any fallback scene flash.
        config.Lighting.Mode = LightingMode.ScreenSync;
        engine.UpdateConfig(config);

        await WaitUntilAsync(
            () => light.LastFrame is { Length: 6 } f && f.All(c => c.R < 10 && c.G > 220 && c.B < 10),
            TimeSpan.FromSeconds(3),
            ct);

        await engine.StopAsync();

        var frames = light.SnapshotFrames();
        Assert.NotEmpty(frames);
        Assert.Contains(frames, f => f.All(c => c.R > 220 && c.G < 10 && c.B < 10));
        Assert.Contains(frames, f => f.All(c => c.R < 10 && c.G > 220 && c.B < 10));

        // Any blue > 20 would indicate the "ocean" fallback scene rendered on a ScreenSync slot.
        Assert.All(frames, frame => Assert.All(frame, c => Assert.True(c.B <= 20, $"Unexpected blue channel {c} from fallback scene.")));
    }

    [Fact]
    public async Task RapidMixedModeSwitches_NeverRenderFallbackScene_AndKeepSlotsConsistent()
    {
        var ct = TestContext.Current.CancellationToken;
        var screenGreen = new Rgb(0, 255, 0);
        var solidRed = new Rgb(255, 0, 0);
        var solidDarkRed = new Rgb(160, 0, 0);
        var outputs = new ConcurrentDictionary<string, RecordingLightOutput>();

        await using var engine = new SyncEngine(
            new SolidColorCaptureProvider(screenGreen),
            device =>
            {
                var output = new RecordingLightOutput(device);
                outputs[device.Id] = output;
                return output;
            },
            NullLog.Instance);

        var lightA = CreateTestDevice("light-a", "Left Bar", 4);
        var lightB = CreateTestDevice("light-b", "Right Bar", 4);
        lightB.LightingOverride = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = solidDarkRed,
            Brightness = 1.0,
            SceneId = "ocean",
        };

        var config = CreateBaseConfig(LightingMode.SolidColor, solidRed, sceneId: "ocean", lightA, lightB);
        engine.Start(config);

        var outA = outputs["light-a"];
        var outB = outputs["light-b"];

        await WaitUntilAsync(
            () => outA.LastFrame is { Length: 4 } a && a.All(c => c.R > 220 && c.G < 10 && c.B < 10)
               && outB.LastFrame is { Length: 4 } b && b.All(c => c.R is > 130 and < 190 && c.G < 10 && c.B < 10),
            TimeSpan.FromSeconds(3),
            ct);

        for (var i = 0; i < 250; i++)
        {
            config.Lighting.Mode = (i & 1) == 0 ? LightingMode.ScreenSync : LightingMode.SolidColor;
            config.Devices[1].LightingOverride = new LightingSettings
            {
                Mode = (i % 3) == 0 ? LightingMode.ScreenSync : LightingMode.SolidColor,
                SolidColor = solidDarkRed,
                Brightness = 1.0,
                SceneId = "ocean",
            };
            engine.UpdateConfig(config);
            if ((i & 7) == 0)
            {
                Thread.Yield();
            }
        }

        // Settle in mixed mode: light-a = ScreenSync (green), light-b = SolidColor (dark red).
        config.Lighting.Mode = LightingMode.ScreenSync;
        config.Devices[1].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = solidDarkRed,
            Brightness = 1.0,
            SceneId = "ocean",
        };
        engine.UpdateConfig(config);

        await WaitUntilAsync(
            () => outA.LastFrame is { Length: 4 } a && a.All(c => c.R < 10 && c.G > 220 && c.B < 10)
               && outB.LastFrame is { Length: 4 } b && b.All(c => c.R is > 130 and < 190 && c.G < 10 && c.B < 10),
            TimeSpan.FromSeconds(3),
            ct);

        await engine.StopAsync();

        Assert.All(outA.SnapshotFrames(), frame => Assert.All(frame, c => Assert.True(c.B <= 20, $"light-a saw fallback blue: {c}")));
        Assert.All(outB.SnapshotFrames(), frame => Assert.All(frame, c => Assert.True(c.B <= 20, $"light-b saw fallback blue: {c}")));
    }

    [Fact]
    public async Task ConcurrentEdgeInsetAndSpatialBlendUpdates_NeverLoseUpdatesOrRevert()
    {
        var ct = TestContext.Current.CancellationToken;
        // Left 15% of the screen is pure red; the remaining 85% is pure blue.
        var splitProvider = new SplitScreenCaptureProvider(
            splitFractionX: 0.15,
            leftColor: new Rgb(255, 0, 0),
            rightColor: new Rgb(0, 0, 255));
        var outputs = new ConcurrentDictionary<string, RecordingLightOutput>();

        await using var engine = new SyncEngine(
            splitProvider,
            device =>
            {
                var output = new RecordingLightOutput(device);
                outputs[device.Id] = output;
                return output;
            },
            NullLog.Instance);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += snap => Volatile.Write(ref latestSnapshot, snap);

        var device = CreateTestDevice("edge-strip", "Init", 4);
        device.Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Left, Depth = 0.10 }];

        var config = CreateBaseConfig(LightingMode.ScreenSync, new Rgb(255, 255, 255), sceneId: "aurora", device);
        config.Color.EdgeInset = 0.0f;
        config.Color.SpatialBlend = 0.0f;

        engine.Start(config);
        var light = outputs["edge-strip"];

        // With EdgeInset = 0.0, Left edge (0..0.10) sits inside the red 0..0.15 band.
        await WaitUntilAsync(
            () => light.LastFrame is { Length: 4 } f && f.All(c => c.R > 220 && c.B < 10),
            TimeSpan.FromSeconds(3),
            ct);

        // Rapidly update EdgeInset, SpatialBlend, and device settings concurrently while Loop is running.
        for (var i = 0; i < 300; i++)
        {
            config.Color.EdgeInset = (i % 10) * 0.02f;
            config.Color.SpatialBlend = (i % 8) * 0.10f;
            config.Devices[0].Name = $"Strip-{i}";
            engine.UpdateConfig(config);
            if ((i & 7) == 0)
            {
                Thread.Yield();
            }
        }

        // Final update: EdgeInset = 0.16f pushes the Left edge zone past the 0.15 red band into pure blue,
        // and SpatialBlend = 0.50f + Name = "Final-Strip" + Brightness = 0.5 must all stick atomically.
        const float finalEdgeInset = 0.16f;
        const float finalSpatialBlend = 0.50f;
        config.Color.EdgeInset = finalEdgeInset;
        config.Color.SpatialBlend = finalSpatialBlend;
        config.Devices[0].Name = "Final-Strip";
        config.Devices[0].Brightness = 0.5;
        engine.UpdateConfig(config);

        var expectedZones = LayoutBuilder.ResolveVisualZones(config.Devices[0], finalSpatialBlend * 0.35, finalEdgeInset);

        await WaitUntilAsync(
            () =>
            {
                var snap = Volatile.Read(ref latestSnapshot);
                var frame = light.LastFrame;
                return snap is { Devices.Count: 1 }
                    && snap.Devices[0].Name == "Final-Strip"
                    && ZonesEqual(snap.Devices[0].Zones, expectedZones)
                    && frame is { Length: 4 }
                    && frame.All(c => c.R < 10 && c.B is > 100 and < 220);
            },
            TimeSpan.FromSeconds(3),
            ct);

        // Let the loop run several more iterations and confirm no stale _config overwrite reverts the state.
        var iterationsBefore = engine.LoopIterationCount;
        await WaitUntilAsync(() => engine.LoopIterationCount >= iterationsBefore + 15, TimeSpan.FromSeconds(2), ct);

        var settledSnapshot = Volatile.Read(ref latestSnapshot);
        Assert.NotNull(settledSnapshot);
        Assert.Single(settledSnapshot.Devices);
        Assert.Equal("Final-Strip", settledSnapshot.Devices[0].Name);
        Assert.True(ZonesEqual(settledSnapshot.Devices[0].Zones, expectedZones), "Published zones reverted from final EdgeInset/SpatialBlend.");

        var settledFrame = light.LastFrame;
        Assert.NotNull(settledFrame);
        Assert.All(settledFrame, c =>
        {
            Assert.True(c.R < 10, $"Expected blue region after EdgeInset=0.16, got {c}");
            Assert.True(c.B is > 100 and < 220, $"Expected ~50% brightness blue, got {c}");
        });

        await engine.StopAsync();
    }

    [Fact]
    public async Task SpatialScene_MultiBulbBucketing_AppliesAtomicallyBeforePipelinePublish()
    {
        var ct = TestContext.Current.CancellationToken;
        var outputs = new ConcurrentDictionary<string, RecordingLightOutput>();

        await using var engine = new SyncEngine(
            new SolidColorCaptureProvider(new Rgb(0, 0, 0)),
            device =>
            {
                var output = new RecordingLightOutput(device);
                outputs[device.Id] = output;
                return output;
            },
            NullLog.Instance);

        var bulb1 = CreateTestDevice("bulb-1", "Bulb 1", 1);
        var config = CreateBaseConfig(LightingMode.Scene, new Rgb(255, 255, 255), sceneId: "rainbow", bulb1);
        config.Lighting.SpatialScenes = true;
        config.Lighting.SceneDirectionDegrees = 0.0;
        config.Lighting.SceneSpeed = 1.0;

        engine.Start(config);

        await WaitUntilAsync(() => outputs["bulb-1"].LastFrame is { Length: 1 }, TimeSpan.FromSeconds(3), ct);

        // Add two more identical FullScreen bulbs; ResolveSpatialCoordinates must bucket all three
        // before _pipeline is published so they immediately render distinct rainbow phases.
        var bulb2 = CreateTestDevice("bulb-2", "Bulb 2", 1);
        var bulb3 = CreateTestDevice("bulb-3", "Bulb 3", 1);
        config.Devices.Add(bulb2);
        config.Devices.Add(bulb3);
        engine.UpdateConfig(config);

        await WaitUntilAsync(
            () => outputs.TryGetValue("bulb-2", out var o2) && o2.LastFrame is { Length: 1 }
               && outputs.TryGetValue("bulb-3", out var o3) && o3.LastFrame is { Length: 1 },
            TimeSpan.FromSeconds(3),
            ct);

        var c1 = outputs["bulb-1"].LastFrame![0];
        var c2 = outputs["bulb-2"].LastFrame![0];
        var c3 = outputs["bulb-3"].LastFrame![0];
        Assert.True(
            c1.DistanceTo(c2) > 10 || c2.DistanceTo(c3) > 10 || c1.DistanceTo(c3) > 10,
            $"Expected distinct spatial rainbow colors across bucketed bulbs, got {c1}, {c2}, {c3}.");

        await engine.StopAsync();
    }

    [Fact]
    public async Task OnAddressChanged_ReusesOutputAcrossAddressUpdate_WithoutReconnecting()
    {
        var ct = TestContext.Current.CancellationToken;
        var createCount = 0;
        RecordingLightOutput? created = null;

        await using var engine = new SyncEngine(
            new SolidColorCaptureProvider(new Rgb(0, 255, 0)),
            device =>
            {
                Interlocked.Increment(ref createCount);
                created = new RecordingLightOutput(device);
                return created;
            },
            NullLog.Instance);

        var device = CreateTestDevice("lan-1", "Living Room", 4);
        device.Address = "127.0.0.1";
        var config = CreateBaseConfig(LightingMode.ScreenSync, new Rgb(255, 0, 0), sceneId: "aurora", device);

        engine.Start(config);
        Assert.NotNull(created);
        Assert.Equal(1, Volatile.Read(ref createCount));

        await WaitUntilAsync(() => created!.LastFrame is { Length: 4 }, TimeSpan.FromSeconds(3), ct);

        created!.RaiseAddressChanged("127.0.0.2");
        config.Devices[0].Address = "127.0.0.2";
        config.Devices[0].Name = "Living Room Renamed";
        engine.UpdateConfig(config);

        Assert.Equal(1, Volatile.Read(ref createCount));
        Assert.True(engine.HasOutputFor("lan-1"));
        Assert.Single(engine.Outputs);
        Assert.Same(created, engine.Outputs[0]);

        await engine.StopAsync();
    }

    private static AppConfig CreateBaseConfig(LightingMode mode, Rgb solidColor, string sceneId, params DeviceConfig[] devices) =>
        new()
        {
            Capture = new CaptureSettings
            {
                Backend = CaptureBackendKind.TestRainbow,
                TargetFps = 120,
                LetterboxDetection = false,
            },
            Lighting = new LightingSettings
            {
                Mode = mode,
                SolidColor = solidColor,
                Brightness = 1.0,
                SceneId = sceneId,
                SceneSpeed = 1.0,
                SpatialScenes = true,
            },
            Color = new ColorSettings
            {
                Brightness = 1.0,
                Saturation = 1.0,
                Gamma = 1.0,
                BlackThreshold = 0,
                MinBrightness = 0f,
                RelativeBrightness = 0f,
                SmoothingMs = 0,
                EdgeInset = 0f,
                SpatialBlend = 0f,
            },
            Devices = [.. devices],
        };

    private static DeviceConfig CreateTestDevice(string id, string name, int segments) =>
        new()
        {
            Id = id,
            Name = name,
            Enabled = true,
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            Address = "127.0.0.1",
            SegmentCount = segments,
            MaxFps = 120,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = segments, Edge = EdgePreset.FullScreen }],
        };

    private static bool ZonesEqual(IReadOnlyList<RectN?> actual, RectN?[] expected)
    {
        if (actual.Count != expected.Length)
        {
            return false;
        }

        for (var i = 0; i < actual.Count; i++)
        {
            if (actual[i] is null != expected[i] is null)
            {
                return false;
            }

            if (actual[i] is RectN a && expected[i] is RectN e)
            {
                if (Math.Abs(a.X - e.X) > 1e-6 ||
                    Math.Abs(a.Y - e.Y) > 1e-6 ||
                    Math.Abs(a.W - e.W) > 1e-6 ||
                    Math.Abs(a.H - e.H) > 1e-6)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"Condition was not met within {timeout.TotalSeconds:0.#}s.");
            }

            await Task.Delay(5, ct);
        }
    }

    private sealed class RecordingLightOutput(DeviceConfig device) : ILightOutput
    {
        private readonly Lock _gate = new();
        private readonly List<Rgb[]> _frames = [];
        private volatile Rgb[]? _lastFrame;

        public DeviceConfig Device { get; private set; } = device;
        public OutputState State { get; private set; } = OutputState.Stopped;
        public string Status => "Running";
        public double FramesPerSecond => 0;
        public double PacketsPerSecond => 0;
        public event EventHandler<string>? AddressChanged;

        public Rgb[]? LastFrame => _lastFrame;

        public void RaiseAddressChanged(string address) => AddressChanged?.Invoke(this, address);

        public void Start() => State = OutputState.Running;

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
            var copy = colors.ToArray();
            _lastFrame = copy;
            lock (_gate)
            {
                _frames.Add(copy);
            }
        }

        public Rgb[][] SnapshotFrames()
        {
            lock (_gate)
            {
                return [.. _frames];
            }
        }

        public void UpdateSettings(DeviceConfig updated) => Device = updated;

        public Task StopAsync()
        {
            State = OutputState.Stopped;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = OutputState.Stopped;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SolidColorCaptureProvider(Rgb color) : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new("m1", "Monitor", 20, 10, true)];
        public IScreenCapture Create(CaptureSettings settings) => new SolidCapture(color);

        private sealed class SolidCapture : IScreenCapture
        {
            private readonly byte[] _bgra;
            private long _seq;

            public SolidCapture(Rgb color)
            {
                _bgra = new byte[20 * 10 * 4];
                for (var i = 0; i < _bgra.Length; i += 4)
                {
                    _bgra[i] = color.B;
                    _bgra[i + 1] = color.G;
                    _bgra[i + 2] = color.R;
                    _bgra[i + 3] = 255;
                }
            }

            public string Description => "Solid";
            public ScreenFrame? CaptureFrame(int timeoutMs) => new(20, 10, _bgra, ++_seq);
            public void Dispose() { }
        }
    }

    private sealed class SplitScreenCaptureProvider(double splitFractionX, Rgb leftColor, Rgb rightColor) : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [new("m1", "Monitor", 100, 10, true)];
        public IScreenCapture Create(CaptureSettings settings) => new SplitCapture(splitFractionX, leftColor, rightColor);

        private sealed class SplitCapture : IScreenCapture
        {
            private const int Width = 100;
            private const int Height = 10;
            private readonly byte[] _bgra;
            private long _seq;

            public SplitCapture(double splitFractionX, Rgb leftColor, Rgb rightColor)
            {
                _bgra = new byte[Width * Height * 4];
                var splitX = (int)Math.Round(Width * splitFractionX);
                for (var y = 0; y < Height; y++)
                {
                    for (var x = 0; x < Width; x++)
                    {
                        var c = x < splitX ? leftColor : rightColor;
                        var idx = ((y * Width) + x) * 4;
                        _bgra[idx] = c.B;
                        _bgra[idx + 1] = c.G;
                        _bgra[idx + 2] = c.R;
                        _bgra[idx + 3] = 255;
                    }
                }
            }

            public string Description => "Split";
            public ScreenFrame? CaptureFrame(int timeoutMs) => new(Width, Height, _bgra, ++_seq);
            public void Dispose() { }
        }
    }
}

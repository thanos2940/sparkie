using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

/// <summary>Tests for <see cref="DeviceConfig.SyncDelayMs"/>. Engine tests run on a clock that only the engine's own waits move.</summary>
public sealed class SyncDelayTests
{
    private const int TimeoutMs = 10_000;

    // ── FrameDelayLine ──────────────────────────────────────────────────────

    [Fact]
    public void DelayLine_SendsEachFrameOnceItsDelayHasPassed_InOrder_WithItsWhiteSettings()
    {
        var output = new RecordingOutput(new SimulatedClock());
        var line = new FrameDelayLine();

        line.Advance(Ms(0), Ms(100), output);
        line.Enqueue([new Rgb(1, 0, 0), new Rgb(1, 1, 0)], 2700, 40, output);
        line.Advance(Ms(20), Ms(100), output);
        line.Enqueue([new Rgb(2, 0, 0), new Rgb(2, 2, 0)], 0, 0, output);
        Assert.Equal(Ms(100), line.NextDue);

        line.Advance(Ms(99), Ms(100), output);
        Assert.Empty(output.Frames);

        line.Advance(Ms(100), Ms(100), output);
        var first = Assert.Single(output.Frames);
        Assert.Equal([new Rgb(1, 0, 0), new Rgb(1, 1, 0)], first.Colors);
        Assert.Equal((2700, 40), (first.Kelvin, first.BrightnessPercent));
        Assert.Equal(Ms(120), line.NextDue);

        line.Advance(Ms(120), Ms(100), output);
        Assert.Equal([1, 2], output.Reds);
        Assert.Null(line.NextDue);
    }

    [Fact]
    public void DelayLine_AfterAStall_SkipsToTheNewestDueFrame()
    {
        var output = new RecordingOutput(new SimulatedClock());
        var line = new FrameDelayLine();
        for (byte i = 1; i <= 5; i++)
        {
            line.Advance(Ms(i * 10), Ms(100), output);
            line.Enqueue([new Rgb(i, 0, 0)], 0, 0, output);
        }

        line.Advance(Ms(135), Ms(100), output);

        Assert.Equal([3], output.Reds);
        Assert.Equal(2, line.Count);
        Assert.Equal(Ms(140), line.NextDue);
    }

    [Fact]
    public void DelayLine_ChangingTheDelay_MovesWaitingFramesAndKeepsTheirOrder()
    {
        var output = new RecordingOutput(new SimulatedClock());
        var line = new FrameDelayLine();
        line.Advance(Ms(0), Ms(300), output);
        line.Enqueue([new Rgb(1, 0, 0)], 0, 0, output);
        line.Advance(Ms(10), Ms(50), output);
        line.Enqueue([new Rgb(2, 0, 0)], 0, 0, output);

        line.Advance(Ms(50), Ms(50), output);
        line.Advance(Ms(60), Ms(50), output);

        Assert.Equal([1, 2], output.Reds);
    }

    [Fact]
    public void DelayLine_WhenFull_SendsTheOldestInsteadOfLosingTheNewest()
    {
        var output = new RecordingOutput(new SimulatedClock());
        var line = new FrameDelayLine();
        line.Advance(Ms(0), Ms(500), output);
        for (var i = 0; i < FrameDelayLine.Capacity + 2; i++)
        {
            line.Enqueue([new Rgb((byte)i, 0, 0)], 0, 0, output);
        }

        Assert.Equal([0, 1], output.Reds);
        Assert.Equal(FrameDelayLine.Capacity, line.Count);
    }

    [Fact]
    public void DelayLine_AllocatesNothingOnceItsBuffersExist()
    {
        var output = new SilentOutput();
        var line = new FrameDelayLine();
        var colors = new Rgb[20];

        void Run(int from, int count)
        {
            for (var i = from; i < from + count; i++)
            {
                line.Advance(Ms(i * 16), Ms(500), output);
                line.Enqueue(colors, 0, 0, output);
            }
        }

        Run(0, 500);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(500, 5000);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(output.Submits > 5000);
    }

    // ── SyncEngine ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ScreenSync_DelayedLightGetsTheSameColours_TheSetTimeLater()
    {
        var clock = new SimulatedClock();
        var instant = Device("instant", 0);
        var delayed = Device("delayed", 180);
        var outputs = Outputs(clock, instant, delayed);
        await using var engine = Engine(clock, new FakeScreenCaptureProvider(_ => new SteppingCapture()), outputs);

        engine.Start(ScreenConfig(instant, delayed));
        Assert.True(SpinWait.SpinUntil(() => outputs["delayed"].Count >= 40, TimeoutMs));
        await engine.StopAsync();

        var direct = outputs["instant"].Frames;
        var late = outputs["delayed"].Frames;
        Assert.True(direct.Count > late.Count);
        for (var i = 0; i < late.Count; i++)
        {
            Assert.Equal(direct[i].Colors, late[i].Colors);

            // The engine doesn't wait for less than a millisecond, so a frame can leave that much later.
            var lag = (late[i].At - direct[i].At).TotalMilliseconds;
            Assert.InRange(lag, 180, 181.5);
        }
    }

    [Fact]
    public async Task StaticColour_IsStillSentAfterTheDelay_BeforeTheEngineGoesIdle()
    {
        var clock = new SimulatedClock();
        var instant = Device("instant", 0);
        var delayed = Device("delayed", 500);
        var outputs = Outputs(clock, instant, delayed);
        await using var engine = Engine(clock, new PortableCaptureProvider(), outputs);

        engine.Start(SolidConfig(new Rgb(200, 40, 10), instant, delayed));
        Assert.True(SpinWait.SpinUntil(() => outputs["delayed"].Count >= 1, TimeoutMs));
        await engine.StopAsync();

        var late = Assert.Single(outputs["delayed"].Frames);
        var direct = Assert.Single(outputs["instant"].Frames);
        Assert.Equal(direct.Colors, late.Colors);
        Assert.InRange((late.At - direct.At).TotalMilliseconds, 500, 501.5);
    }

    [Fact]
    public async Task ScreenSync_BlockingCapture_DeliversDelayedFramesOnTime()
    {
        var clock = new SimulatedClock();
        var instant = Device("instant", 0);
        var delayed = Device("delayed", 135);
        var outputs = Outputs(clock, instant, delayed);
        var capture = new BlockingCapture(clock, [Ms(0), Ms(250), Ms(500), Ms(750), Ms(1000)]);
        var config = ScreenConfig(instant, delayed);
        config.Capture.TargetFps = 10; // 100 ms interval: delayed due times fall inside blocking capture waits.
        await using var engine = Engine(clock, new FakeScreenCaptureProvider(_ => capture), outputs);

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => outputs["delayed"].Count >= 5, TimeoutMs));
        await engine.StopAsync();

        var direct = outputs["instant"].Frames;
        var late = outputs["delayed"].Frames;
        Assert.Equal(5, direct.Count);
        Assert.Equal(5, late.Count);
        for (var i = 0; i < late.Count; i++)
        {
            Assert.Equal(direct[i].Colors, late[i].Colors);
            var lag = (late[i].At - direct[i].At).TotalMilliseconds;
            Assert.InRange(lag, 135, 137);
        }
    }

    [Fact]
    public async Task StaticFrameOverride_MatchingLastQueuedColour_FlushesImmediatelyClearsDelayLineAndSuppressesRepeats()
    {
        var clock = new SimulatedClock();
        var instant = Device("instant", 0);
        var delayed = Device("delayed", 500); // BLE: MaxUnchangedRepeats == 0
        var outputs = Outputs(clock, instant, delayed);
        SyncEngine? engine = null;
        var overrideAt = TimeSpan.Zero;
        Rgb overrideColor = default;

        var capture = new SteppingCapture(sequence =>
        {
            if (sequence == 6)
            {
                overrideAt = clock.Now();
                overrideColor = outputs["instant"].Last.Colors[0];
                engine!.SetStaticFrame("delayed", [overrideColor]);
            }
        });
        engine = Engine(clock, new FakeScreenCaptureProvider(_ => capture), outputs);
        await using var running = engine;

        engine.Start(ScreenConfig(instant, delayed));
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount > 100, TimeoutMs));
        await engine.StopAsync();

        var delivered = Assert.Single(outputs["delayed"].Frames);
        Assert.Equal(overrideColor, delivered.Colors[0]);
        Assert.InRange((delivered.At - overrideAt).TotalMilliseconds, 0, 2);
    }

    [Fact]
    public async Task PickedSegments_SkipTheDelay_AndDropColoursStillWaiting()
    {
        var clock = new SimulatedClock();
        var delayed = Device("delayed", 500);
        var outputs = Outputs(clock, delayed);
        var picked = new Rgb(1, 2, 3);
        SyncEngine? engine = null;
        var pickedAt = TimeSpan.Zero;

        // Picked on the engine's own thread, while 30 frames' worth of screen colours are waiting.
        var capture = new SteppingCapture(sequence =>
        {
            if (sequence == 60)
            {
                pickedAt = clock.Now();
                engine!.SetStaticFrame("delayed", [picked]);
            }
        });
        engine = Engine(clock, new FakeScreenCaptureProvider(_ => capture), outputs);
        await using var running = engine;

        engine.Start(ScreenConfig(delayed));
        Assert.True(SpinWait.SpinUntil(() => engine.LoopIterationCount > 200, TimeoutMs));
        await engine.StopAsync();

        var frames = outputs["delayed"].Frames;
        var index = frames.ToList().FindIndex(f => f.Colors[0] == picked);
        Assert.True(index > 0);
        Assert.InRange((frames[index].At - pickedAt).TotalMilliseconds, 0, 20);
        Assert.All(frames.Skip(index), f => Assert.Equal(picked, f.Colors[0]));
    }

    [Fact]
    public async Task ChangingTheDelayWhileRunning_AppliesWithoutReconnecting()
    {
        var clock = new SimulatedClock();
        var instant = Device("instant", 0);
        var light = Device("light", 0);
        var outputs = Outputs(clock, instant, light);
        var created = 0;
        await using var engine = new SyncEngine(new PortableCaptureProvider(), d =>
        {
            Interlocked.Increment(ref created);
            return outputs[d.Id];
        }, NullLog.Instance)
        {
            TimeProvider = clock,
            Sleep = clock.Move,
        };

        engine.Start(SolidConfig(new Rgb(200, 40, 10), instant, light));
        Assert.True(SpinWait.SpinUntil(() => outputs["light"].Count >= 1 && outputs["instant"].Count >= 1, TimeoutMs));
        Assert.Equal(outputs["instant"].Frames[0].At, outputs["light"].Frames[0].At);

        var slower = light.Clone();
        slower.SyncDelayMs = 250;
        engine.UpdateConfig(SolidConfig(new Rgb(10, 40, 200), instant, slower));
        Assert.True(SpinWait.SpinUntil(() => outputs["light"].Count >= 2, TimeoutMs));
        Assert.InRange((outputs["light"].Frames[1].At - outputs["instant"].Frames[1].At).TotalMilliseconds, 250, 251.5);

        // A colour change fades over many frames. Once the delay is off again, both lights show the same one at the same time.
        engine.UpdateConfig(SolidConfig(new Rgb(10, 200, 40), instant, light));
        Assert.True(SpinWait.SpinUntil(() => outputs.Values.All(o => o.Last.Colors[0].G > 120), TimeoutMs));
        await engine.StopAsync();
        Assert.Equal(outputs["instant"].Last.At, outputs["light"].Last.At);
        Assert.Equal(outputs["instant"].Last.Colors, outputs["light"].Last.Colors);
        Assert.Equal(2, Volatile.Read(ref created));
    }

    // ── Config ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(-20, 0)]
    [InlineData(0, 0)]
    [InlineData(135, 135)]
    [InlineData(9000, DeviceConfig.MaxSyncDelayMs)]
    public void Config_KeepsTheDelayInRange(int saved, int expected)
    {
        var config = new AppConfig { Devices = [Device("light", saved)] };
        ConfigStore.Normalize(config);
        Assert.Equal(expected, config.Devices[0].SyncDelayMs);
        Assert.Equal(expected, config.Clone().Devices[0].SyncDelayMs);
        Assert.Equal(expected, ConfigStore.Deserialize(ConfigStore.Serialize(config)).Devices[0].SyncDelayMs);
    }

    [Fact]
    public void Config_FromBeforeTheSetting_HasNoDelay() =>
        Assert.Equal(0, Assert.Single(ConfigStore.Deserialize("""{"devices":[{"id":"old","name":"Old light"}]}""").Devices).SyncDelayMs);

    [Fact]
    public void Config_DeviceSceneModeWithoutAScene_FallsBackToScreenSync()
    {
        var config = new AppConfig { Lighting = new LightingSettings { Mode = LightingMode.DeviceScene } };
        ConfigStore.Normalize(config);
        Assert.Equal(LightingMode.ScreenSync, config.Lighting.Mode);

        config.Lighting.Mode = LightingMode.DeviceScene;
        config.Lighting.DeviceScene = new DeviceSceneSelection { SceneId = 3853, ParamId = 4280, Name = "Sunrise" };
        ConfigStore.Normalize(config);
        var loaded = ConfigStore.Deserialize(ConfigStore.Serialize(config));
        Assert.Equal(LightingMode.DeviceScene, loaded.Lighting.Mode);
        Assert.Equal((3853, 4280, "Sunrise"), (loaded.Lighting.DeviceScene!.SceneId, loaded.Lighting.DeviceScene.ParamId, loaded.Lighting.DeviceScene.Name));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    private static DeviceConfig Device(string id, int delayMs) => new()
    {
        Id = id,
        Name = id,
        Transport = TransportKind.Ble, // No repeats of unchanged colours, so every submit is a new colour.
        Address = "A4:C1:38:00:00:01",
        SegmentCount = 1,
        MaxFps = 60,
        SyncDelayMs = delayMs,
        Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
    };

    private static AppConfig ScreenConfig(params DeviceConfig[] devices) => new()
    {
        Capture = new CaptureSettings { TargetFps = 60, SampleWidth = 16 },
        Color = new ColorSettings { Saturation = 1.0, Gamma = 1.0, SmoothingMs = 0, BlackThreshold = 0, SpatialBlend = 0f },
        Devices = [.. devices],
    };

    private static AppConfig SolidConfig(Rgb color, params DeviceConfig[] devices)
    {
        var config = ScreenConfig(devices);
        config.Lighting = new LightingSettings { Mode = LightingMode.SolidColor, SolidColor = color };
        return config;
    }

    private static Dictionary<string, RecordingOutput> Outputs(SimulatedClock clock, params DeviceConfig[] devices) =>
        devices.ToDictionary(d => d.Id, _ => new RecordingOutput(clock), StringComparer.Ordinal);

    private static SyncEngine Engine(SimulatedClock clock, IScreenCaptureProvider capture, Dictionary<string, RecordingOutput> outputs) =>
        new(capture, d => outputs[d.Id], NullLog.Instance) { TimeProvider = clock, Sleep = clock.Move };

    /// <summary>A new, clearly different colour in every frame.</summary>
    private sealed class SteppingCapture(Action<long>? onCapture = null) : IScreenCapture
    {
        private long _sequence;

        public string Description => "stepping";

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            var sequence = ++_sequence;
            onCapture?.Invoke(sequence);
            var bgra = new byte[16 * 9 * 4];
            for (var i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = (byte)(40 + (sequence * 37 % 200));
                bgra[i + 1] = 90;
                bgra[i + 2] = (byte)(40 + (sequence * 61 % 200));
                bgra[i + 3] = 255;
            }

            return new ScreenFrame(16, 9, bgra, sequence);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Simulates a blocking capture backend (DXGI/WGC) that sleeps up to <c>timeoutMs</c> when no new frame arrives.</summary>
    private sealed class BlockingCapture(SimulatedClock clock, TimeSpan[] frameTimes) : IScreenCapture
    {
        private int _nextIndex;

        public string Description => "blocking";

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            var budget = TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs));
            var now = clock.Now();
            if (_nextIndex < frameTimes.Length)
            {
                var nextAt = frameTimes[_nextIndex];
                if (nextAt <= now + budget)
                {
                    if (nextAt > now)
                    {
                        clock.Move(nextAt - now);
                    }

                    var sequence = ++_nextIndex;
                    var bgra = new byte[16 * 9 * 4];
                    for (var i = 0; i < bgra.Length; i += 4)
                    {
                        bgra[i] = (byte)(40 + (sequence * 37 % 200));
                        bgra[i + 1] = 90;
                        bgra[i + 2] = (byte)(40 + (sequence * 61 % 200));
                        bgra[i + 3] = 255;
                    }

                    return new ScreenFrame(16, 9, bgra, sequence);
                }
            }

            if (budget > TimeSpan.Zero)
            {
                clock.Move(budget);
            }

            return null;
        }

        public void Dispose()
        {
        }
    }

    private sealed record Frame(TimeSpan At, Rgb[] Colors, int Kelvin, int BrightnessPercent);

    private sealed class RecordingOutput(SimulatedClock clock) : StubOutput
    {
        private readonly List<Frame> _frames = [];

        public int Count
        {
            get
            {
                lock (_frames)
                {
                    return _frames.Count;
                }
            }
        }

        public IReadOnlyList<Frame> Frames
        {
            get
            {
                lock (_frames)
                {
                    return [.. _frames];
                }
            }
        }

        public Frame Last
        {
            get
            {
                lock (_frames)
                {
                    return _frames[^1];
                }
            }
        }

        public IEnumerable<int> Reds => Frames.Select(f => (int)f.Colors[0].R);

        public override void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
            lock (_frames)
            {
                _frames.Add(new Frame(clock.Now(), colors.ToArray(), kelvin, brightnessPercent));
            }
        }
    }

    private sealed class SilentOutput : StubOutput
    {
        public int Submits { get; private set; }

        public override void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0) => Submits++;
    }

    private abstract class StubOutput : ILightOutput
    {
        public DeviceConfig Device { get; private set; } = new();

        public OutputState State => OutputState.Running;

        public string Status => "Running";

        public double FramesPerSecond => 0;

        public double PacketsPerSecond => 0;

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public abstract void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0);

        public void UpdateSettings(DeviceConfig device) => Device = device;

        public Task StopAsync() => Task.CompletedTask;

        public Task PowerOffAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

file static class ClockExtensions
{
    public static TimeSpan Now(this SimulatedClock clock) => TimeSpan.FromTicks(clock.GetTimestamp());
}

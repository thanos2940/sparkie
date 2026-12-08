using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class ConnectivityAndLifecycleTests
{
    [Fact]
    public async Task SyncEngine_StopAsync_DoesNotStartQueuedReplacementOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstLink = new SlowDisposeBleLink(firstDisposing, firstDisposeGate.Task);
        var replacementLink = new FakeBleLink();
        var call = 0;
        var platform = new DelegateBluetoothPlatform((address, _) =>
            Interlocked.Increment(ref call) == 1 ? firstLink : replacementLink);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => firstLink.Connected, 3000));

        // Force replacement while the old output is still disposing (queues continuation to start replacement).
        config.Devices[0].BleMode = BleStreamMode.SingleColor;
        engine.UpdateConfig(config);
        await firstDisposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Stop sync BEFORE the old output finishes disposing.
        var stopTask = engine.StopAsync();
        firstDisposeGate.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Give any stray continuation a chance to run; replacement must never have connected.
        await Task.Delay(150, ct);
        Assert.Equal(0, replacementLink.Connects);
        Assert.Empty(engine.Outputs);
    }

    [Fact]
    public async Task LightOutputBase_DisposeAsync_PreventsSubsequentStartAndSubmit()
    {
        var output = new CountingOutput(new DeviceConfig { Name = "Disposable" });
        output.Start();
        Assert.True(SpinWait.SpinUntil(() => output.SessionsStarted >= 1, 3000));

        await output.DisposeAsync();
        Assert.Equal(OutputState.Stopped, output.State);

        // Starting or submitting after disposal must be a safe no-op.
        output.Start();
        output.Submit([new Rgb(255, 0, 0)]);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(1, output.SessionsStarted);
        Assert.Equal(OutputState.Stopped, output.State);
    }

    [Fact]
    public async Task DeviceTestRunner_SegmentCountChange_UpdatesBufferAndSettingsWithoutReconnecting()
    {
        var link = new FakeBleLink { MaxWriteLength = 100 };
        var platform = new DelegateBluetoothPlatform((_, _) => link);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var runner = new DeviceTestRunner(new LightOutputFactory(lan, platform, NullLog.Instance));

        var device = new DeviceConfig
        {
            Id = "strip1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:02",
            BleMode = BleStreamMode.RazerExperimental,
            SegmentCount = 3,
            TurnOnWhenSyncStarts = false,
        };

        await runner.RunAsync(device, TestPattern.Red);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.Length == 7 + (3 * 3)), 3000));
        Assert.Equal(1, link.Connects);

        // Increase segment count while test is running (same ConnectionKey).
        device.SegmentCount = 6;
        await runner.RunAsync(device, TestPattern.Blue);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.Length == 7 + (6 * 3)), 3000));
        Assert.Equal(1, link.Connects);
        Assert.Equal(6, runner.Output!.Device.SegmentCount);

        await runner.StopAsync();
        Assert.Null(runner.Output);
    }

    [Fact]
    public async Task BleConnectGate_SerializesManyLightsWithoutThunderingHerd()
    {
        var tracker = new ConnectTracker();
        var gate = new SemaphoreSlim(1, 1);
        var stuck = new FakeBleLink { ConnectDelay = TimeSpan.FromSeconds(10), Tracker = tracker };
        var healthyLinks = Enumerable.Range(0, 4)
            .Select(_ => new FakeBleLink { ConnectDelay = TimeSpan.FromMilliseconds(40), Tracker = tracker })
            .ToArray();

        var stuckOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:10", TurnOnWhenSyncStarts = false },
            stuck,
            NullLog.Instance,
            gate)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
        };

        var healthyOutputs = healthyLinks.Select((l, i) => new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = $"A4:C1:38:00:00:1{i + 1}", TurnOnWhenSyncStarts = false },
            l,
            NullLog.Instance,
            gate)
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
        }).ToArray();

        try
        {
            stuckOutput.Start();
            foreach (var output in healthyOutputs)
            {
                output.Start();
            }

            Assert.True(SpinWait.SpinUntil(() => healthyLinks.All(l => l.Connects >= 1), 5000));
            Assert.Equal(0, stuck.Connects);
            Assert.Equal(1, tracker.MaxConcurrent);
        }
        finally
        {
            await stuckOutput.DisposeAsync();
            foreach (var output in healthyOutputs)
            {
                await output.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task BleConnectGate_PrepareAsyncRunsOutsideGate_SoOfflineLightNeverBlocksHealthyLight()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new SemaphoreSlim(1, 1);
        var prepareStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = new SlowPrepareBleLink(prepareStarted);
        var healthy = new FakeBleLink();

        await using var offlineOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:51", TurnOnWhenSyncStarts = false },
            offline,
            NullLog.Instance,
            gate);
        await using var healthyOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:52", TurnOnWhenSyncStarts = false },
            healthy,
            NullLog.Instance,
            gate);

        var sawWaiting = false;
        healthyOutput.StatusChanged += (_, _) =>
        {
            if (healthyOutput.Status.StartsWith("Waiting for another", StringComparison.Ordinal))
            {
                sawWaiting = true;
            }
        };

        offlineOutput.Start();
        await prepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Offline light is waiting for an advertisement in PrepareAsync, so the connect gate must stay free.
        Assert.Equal(1, gate.CurrentCount);

        healthyOutput.Start();
        Assert.True(SpinWait.SpinUntil(() => healthy.Connects == 1, 2000), healthyOutput.Status);
        Assert.False(sawWaiting);
        Assert.Equal(0, offline.Connects);
    }

    [Fact]
    public async Task BleConnectGate_ReleasesBeforeNegotiateAsync_SoHandshakeDoesNotBlockNextLight()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new SemaphoreSlim(1, 1);
        var negotiateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNegotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var negotiating = new SlowNegotiateBleLink(negotiateStarted, releaseNegotiate.Task);
        var second = new FakeBleLink();

        await using var firstOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:61", BleEncryption = BleEncryptionMode.Auto, TurnOnWhenSyncStarts = false },
            negotiating,
            NullLog.Instance,
            gate);
        await using var secondOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:62", TurnOnWhenSyncStarts = false },
            second,
            NullLog.Instance,
            gate);

        firstOutput.Start();
        await negotiateStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Once GATT ConnectAsync is done and firstOutput is reading version / negotiating, the gate is already released.
        Assert.Equal(1, gate.CurrentCount);

        secondOutput.Start();
        Assert.True(SpinWait.SpinUntil(() => second.Connects == 1, 2000), secondOutput.Status);

        releaseNegotiate.TrySetResult();
    }

    [Fact]
    public async Task BleLightOutput_PrioritizesHighThroughputForMultiSegmentLightsOnly()
    {
        var recorded = new ConcurrentDictionary<string, bool>();
        var links = new DelegateBluetoothPlatform((address, highThroughput) =>
        {
            recorded[address] = highThroughput;
            return new FakeBleLink();
        });

        var strip = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:21",
            SegmentCount = 15,
            BleMode = BleStreamMode.Segments,
            TurnOnWhenSyncStarts = false,
        };
        var bulb = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:22",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            TurnOnWhenSyncStarts = false,
        };

        await using var stripOut = new BleLightOutput(strip, links, NullLog.Instance);
        await using var bulbOut = new BleLightOutput(bulb, links, NullLog.Instance);
        stripOut.Start();
        bulbOut.Start();

        Assert.True(SpinWait.SpinUntil(() => recorded.Count == 2, 3000));
        Assert.True(recorded[strip.Address]);
        Assert.False(recorded[bulb.Address]);
    }

    [Fact]
    public async Task BleLightOutput_WriteTimeout_CancelsTokenPassedToLink()
    {
        var writeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new HangingWriteBleLink(writeCancelled);
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:31",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColor,
            TurnOnWhenSyncStarts = true,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(100),
        };
        output.Start();

        await writeCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BleLightOutput_NegotiateAsync_FailsFastOnDisconnect()
    {
        var link = new DisconnectDuringHandshakeBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:32",
            SegmentCount = 1,
            BleEncryption = BleEncryptionMode.On,
            TurnOnWhenSyncStarts = false,
        };

        var sw = Stopwatch.StartNew();
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Retrying, 2000), output.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"handshake disconnect took {sw.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public async Task BleLightOutput_RazerExperimentalEncrypted_RespectsAttMtuWithEncryptionOverhead()
    {
        // 40-byte ATT write MTU minus 20-byte AES-GCM overhead (4 counter + 16 tag) = 20 plain bytes -> 4 colours (19 plain bytes, 39 sealed).
        var link = new FakeBleLink { Encrypted = true, AcceptTagLength = 16, MaxWriteLength = 40 };
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:41",
            SegmentCount = 12,
            BleMode = BleStreamMode.RazerExperimental,
            BleEncryption = BleEncryptionMode.On,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        Rgb red = new(255, 0, 0), blue = new(0, 0, 255);
        Rgb[] colors = [red, red, red, red, red, red, blue, blue, blue, blue, blue, blue];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 2, TimeSpan.FromSeconds(5)));

        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeRazer.Enable.ToArray(), frames[0]);
        Assert.Equal(GoveeRazer.Frame([red, red, blue, blue], gradient: false), frames[1]);
    }

    [Theory]
    [InlineData(BleStreamMode.Segments)]
    [InlineData(BleStreamMode.SingleColorAlt)]
    [InlineData(BleStreamMode.RazerExperimental)]
    public async Task BleLightOutput_SendsKeepAlivePeriodically_EvenWhileStreamingColours(BleStreamMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:42",
            SegmentCount = mode == BleStreamMode.SingleColorAlt ? 1 : 2,
            BleMode = mode,
            BlePacketsPerSecond = 40,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance)
        {
            KeepAliveInterval = TimeSpan.FromMilliseconds(120),
        };
        output.Start();

        var keepAlive = GoveeBle.KeepAlive();
        var razerEnable = GoveeRazer.Enable.ToArray();
        var step = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        static bool IsKeepAlive(byte[] f, byte[] ka) => f.SequenceEqual(ka);
        static bool IsColorFrame(byte[] f, byte[] ka, byte[] enable) => !f.SequenceEqual(ka) && !f.SequenceEqual(enable);

        while (DateTime.UtcNow < deadline)
        {
            step++;
            var c1 = new Rgb((byte)(step * 37 % 256), (byte)(step * 73 % 256), (byte)(step * 113 % 256));
            var c2 = new Rgb((byte)(step * 53 % 256), (byte)(step * 97 % 256), (byte)(step * 131 % 256));
            output.Submit(device.SegmentCount == 1 ? [c1] : [c1, c2]);

            var snapshot = link.Frames.ToArray();
            if (snapshot.Count(f => IsKeepAlive(f, keepAlive)) >= 2
                && snapshot.Count(f => IsColorFrame(f, keepAlive, razerEnable)) >= 5)
            {
                break;
            }

            await Task.Delay(15, ct);
        }

        var frames = link.Frames.ToArray();
        var keepAliveCount = frames.Count(f => IsKeepAlive(f, keepAlive));
        var colorCount = frames.Count(f => IsColorFrame(f, keepAlive, razerEnable));
        Assert.True(keepAliveCount >= 2, $"expected >= 2 keep-alives during active {mode} streaming, got {keepAliveCount}");
        Assert.True(colorCount >= 5, $"expected >= 5 colour frames during active {mode} streaming, got {colorCount}");
    }

    [Fact]
    public void ModelCatalogAndMatcher_SupportH617CAndNonHexSkus()
    {
        var h617c = ModelCatalog.Find("H617C");
        Assert.NotNull(h617c);
        Assert.Equal(15, h617c.Segments);
        Assert.Null(h617c.LanMode);
        Assert.Equal(BleStreamMode.Segments, h617c.BleMode);

        Assert.Equal("H617C", ModelCatalog.ExtractSku("Govee_H617C_6B18"));
        Assert.Equal("H619Z", ModelCatalog.ExtractSku("Govee_H619Z_1234"));
        Assert.Equal("H70G1", ModelCatalog.ExtractSku("ihoment_H70G1_ABCD"));
        Assert.Null(ModelCatalog.ExtractSku("Hello World"));

        Assert.True(GoveeNameMatcher.LooksAutomatic("Govee_H619Z_1234", "H619Z"));
        var matched = GoveeNameMatcher.Match(
            [new GoveeName { DeviceId = "AA:BB:CC:DD:EE:FF:12:34", Sku = "H619Z", Name = "Desk Strip" }],
            [new LightIdentity(null, null, "H619Z", "Govee_H619Z_1234")]);
        Assert.Equal("Desk Strip", matched[0]);
    }

    [Fact]
    public void ConfigStore_Normalize_HandlesNullsNaNInfinityAndOutOfRangeValues()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sparkie-norm-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
            {
              "capture": { "sampleWidth": -10, "targetFps": 500 },
              "color": { "saturation": -5, "gamma": 0, "brightness": 5, "smoothingMs": -1, "blackThreshold": 999, "fastChangeThreshold": -5 },
              "devices": [
                null,
                {
                  "id": "",
                  "name": null,
                  "address": null,
                  "segmentCount": 0,
                  "maxFps": 999,
                  "blePacketsPerSecond": 0,
                  "razerStartDelayMs": -50,
                  "brightness": 3.0,
                  "runs": [null],
                  "groups": [null]
                }
              ],
              "extraLanAddresses": ["", " ", "192.168.1.50"],
              "goveeNames": [null, { "name": "" }, { "name": "Lamp" }]
            }
            """);

            var config = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            Assert.Equal(16, config.Capture.SampleWidth);
            Assert.Equal(120, config.Capture.TargetFps);
            Assert.Equal(0, config.Color.Saturation);
            Assert.Equal(0.1, config.Color.Gamma);
            Assert.Equal(1.0, config.Color.Brightness);
            Assert.Equal(0, config.Color.SmoothingMs);
            Assert.Equal(255, config.Color.BlackThreshold);
            Assert.Equal(0, config.Color.FastChangeThreshold);

            var device = Assert.Single(config.Devices);
            Assert.False(string.IsNullOrWhiteSpace(device.Id));
            Assert.Equal("Govee light", device.Name);
            Assert.Equal(string.Empty, device.Address);
            Assert.Equal(1, device.SegmentCount);
            Assert.Equal(120, device.MaxFps);
            Assert.Equal(1, device.BlePacketsPerSecond);
            Assert.Equal(0, device.RazerStartDelayMs);
            Assert.Equal(1.0, device.Brightness);
            Assert.Empty(device.Runs);
            Assert.Empty(device.Groups);
            Assert.Single(config.ExtraLanAddresses, "192.168.1.50");
            Assert.Single(config.GoveeNames);

            // Also verify NaN / Infinity sanitization directly.
            config.Color.Saturation = double.NaN;
            config.Color.Gamma = double.PositiveInfinity;
            config.Color.Brightness = double.NegativeInfinity;
            config.Color.SmoothingMs = double.NaN;
            device.Brightness = double.NaN;
            device.RedGain = double.PositiveInfinity;
            device.GreenGain = double.NegativeInfinity;
            device.BlueGain = double.NaN;

            ConfigStore.Normalize(config);
            Assert.True(double.IsFinite(config.Color.Saturation));
            Assert.True(double.IsFinite(config.Color.Gamma));
            Assert.True(double.IsFinite(config.Color.Brightness));
            Assert.True(double.IsFinite(config.Color.SmoothingMs));
            Assert.True(double.IsFinite(device.Brightness));
            Assert.True(double.IsFinite(device.RedGain));
            Assert.True(double.IsFinite(device.GreenGain));
            Assert.True(double.IsFinite(device.BlueGain));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task GoveeLanClient_CoalescesConcurrentLocateScansAndDisposesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = LanTransportTests.FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        });

        var locates = Enumerable.Range(0, 5)
            .Select(i => client.LocateAsync($"AA:BB:CC:DD:EE:FF:00:0{i}", TimeSpan.FromMilliseconds(350), ct))
            .ToArray();

        var results = await Task.WhenAll(locates);
        Assert.All(results, Assert.Null);
        Assert.Equal(1, client.ScanCount);

        client.RefreshMulticast();

        // Disposal must wake any pending LocateAsync immediately and be idempotent.
        var pending = client.LocateAsync("AA:BB:CC:DD:EE:FF:99:99", TimeSpan.FromSeconds(30), ct);
        client.Dispose();
        client.Dispose();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));
    }

    [Fact]
    public async Task GoveeCloudClient_WrapsBodyReadTimeoutAsGoveeCloudException()
    {
        using var http = new HttpClient(new BodyTimeoutHandler());
        var client = new GoveeCloudClient(http);
        await Assert.ThrowsAsync<GoveeCloudException>(() => client.GetNamesAsync("valid-key", TestContext.Current.CancellationToken));
    }

    private sealed class CountingOutput(DeviceConfig device) : LightOutputBase(device, NullLog.Instance)
    {
        private int _sessionsStarted;

        public int SessionsStarted => Volatile.Read(ref _sessionsStarted);

        protected override async Task RunSessionAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _sessionsStarted);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    private sealed class DelegateBluetoothPlatform(Func<string, bool, IBleLink> create) : IBluetoothPlatform, IBleLinkFactory
    {
        public IBleLinkFactory Links => this;

        public IBleLink Create(string address) => create(address, false);

        public IBleLink Create(string address, bool highThroughput) => create(address, highThroughput);

        public IBleScanner CreateScanner() => throw new NotSupportedException();

        public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
    }

    private sealed class SlowDisposeBleLink(TaskCompletionSource disposing, Task releaseDispose) : IBleLink
    {
        public string Address => "A4:C1:38:00:00:01";

        public int MaxWriteLength => 20;

        public bool Connected { get; private set; }

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(CancellationToken ct)
        {
            Connected = true;
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(byte[] data, CancellationToken ct) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            disposing.TrySetResult();
            await releaseDispose;
        }
    }

    private sealed class HangingWriteBleLink(TaskCompletionSource writeCancelled) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public async Task WriteAsync(byte[] data, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                writeCancelled.TrySetResult();
                throw;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DisconnectDuringHandshakeBleLink : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 244;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected;

        public IBleLink Create(string address)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>([0x01, 0x02]);

        public Task WriteAsync(byte[] data, CancellationToken ct)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(30);
                Disconnected?.Invoke();
            });
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SlowPrepareBleLink(TaskCompletionSource prepareStarted) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public int Connects;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address)
        {
            Address = address;
            return this;
        }

        public async Task PrepareAsync(CancellationToken ct)
        {
            prepareStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }

        public Task ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Connects);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(byte[] data, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SlowNegotiateBleLink(TaskCompletionSource negotiateStarted, Task releaseNegotiate) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task<byte[]?> ReadVersionAsync(CancellationToken ct)
        {
            negotiateStarted.TrySetResult();
            await releaseNegotiate.WaitAsync(ct);
            return null;
        }

        public Task WriteAsync(byte[] data, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BodyTimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new TimeoutContent() });

        private sealed class TimeoutContent : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                throw new TaskCanceledException("Simulated HTTP client timeout during body read.");

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }
}

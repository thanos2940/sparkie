using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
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

public sealed class ChallengerRegressionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("H6054", 1)]
    [InlineData("H6054", 3)]
    [InlineData("H6054", 7)]
    [InlineData("H6054", 12)]
    [InlineData("H6054", 13)]
    [InlineData("H6199", 3)]
    [InlineData("H6199", 7)]
    [InlineData("H6199", 15)]
    [InlineData("H6199", 17)]
    [InlineData("H617C", 1)]
    [InlineData("H617C", 7)]
    [InlineData("H617C", 13)]
    [InlineData("H617C", 15)]
    [InlineData("H617C", 17)]
    [InlineData("H6022", 1)]
    [InlineData("H6022", 7)]
    [InlineData("H6022", 13)]
    [InlineData("H6022", 14)]
    [InlineData("H6022", 15)]
    [InlineData("H6069", 1)]
    [InlineData("H6069", 13)]
    [InlineData("H6069", 17)]
    [InlineData("H6069", 19)]
    [InlineData("H6069", 20)]
    [InlineData("H70B1", 3)]
    [InlineData("H70B1", 17)]
    [InlineData("H6072", 13)]
    public void Calibration_AlgebraicInvariants_HoldBeforeAndAfterInteractiveCalibration(string sku, int n)
    {
        var device = new DeviceConfig
        {
            Sku = sku,
            Transport = TransportKind.Lan,
            LanMode = LanStreamMode.Razer,
            SegmentCount = n,
        };

        // Test both flag-based (VisualToHardware == null) and explicit interactive permutation.
        foreach (var useCustom in new[] { false, true })
        {
            device.Calibration.Reset();
            int[] baseline;
            if (useCustom)
            {
                var custom = Enumerable.Range(0, n).Reverse().ToList();
                if (n >= 3)
                {
                    (custom[0], custom[n / 2]) = (custom[n / 2], custom[0]);
                }

                device.Calibration.VisualToHardware = custom;
                baseline = [.. custom];
            }
            else
            {
                baseline = Enumerable.Range(0, n).ToArray();
            }

            var layout = DeviceGeometryBuilder.Build(device);

            // 1. Reverse x 2 == identity
            var r1 = device.Calibration.ApplyReverse(layout);
            AssertValidBijection(r1, n);
            var r2 = device.Calibration.ApplyReverse(layout);
            Assert.Equal(baseline, r2);

            // 2. FlipHorizontal x 2 == identity
            var h1 = device.Calibration.ApplyFlipHorizontal(layout);
            AssertValidBijection(h1, n);
            var h2 = device.Calibration.ApplyFlipHorizontal(layout);
            Assert.Equal(baseline, h2);

            // 3. FlipVertical x 2 == identity
            var v1 = device.Calibration.ApplyFlipVertical(layout);
            AssertValidBijection(v1, n);
            var v2 = device.Calibration.ApplyFlipVertical(layout);
            Assert.Equal(baseline, v2);

            // 4. Rotate90 x 4 == identity (rebuilding layout each step just like LayoutPageViewModel)
            for (var step = 0; step < 4; step++)
            {
                var stepLayout = DeviceGeometryBuilder.Build(device);
                var map = device.Calibration.ApplyRotate90(stepLayout);
                AssertValidBijection(map, n);
                var inv = device.Calibration.ResolveHardwareToVisual(DeviceGeometryBuilder.Build(device));
                for (var v = 0; v < n; v++)
                {
                    Assert.Equal(v, inv[map[v]]);
                }
            }

            Assert.Equal(DeviceOrientation.Default, device.Calibration.Orientation);
            Assert.Equal(baseline, device.Calibration.ResolveVisualToHardware(DeviceGeometryBuilder.Build(device)));
        }
    }

    [Fact]
    public void HighSegmentCounts_132_174_255_ProduceValidGeometryAndBoundedCalibrationTime()
    {
        var cases = new (string Sku, int N, DeviceShapeKind ExpectedShape)[]
        {
            ("H6022", 132, DeviceShapeKind.TableLamp),
            ("H607C", 174, DeviceShapeKind.FloorLamp),
            ("H617C", 255, DeviceShapeKind.LedStrip),
        };

        foreach (var (sku, n, expectedShape) in cases)
        {
            var device = new DeviceConfig
            {
                Sku = sku,
                Transport = TransportKind.Lan,
                LanMode = LanStreamMode.Razer,
                SegmentCount = n,
            };

            var sw = Stopwatch.StartNew();
            var layout = DeviceGeometryBuilder.Build(device);
            Assert.Equal(expectedShape, layout.Shape);
            Assert.Equal(n, layout.Nodes.Count);
            for (var i = 0; i < n; i++)
            {
                var b = layout.Nodes[i].Bounds;
                Assert.True(b.W > 0 && b.H > 0);
                Assert.InRange(b.X, 0, 1);
                Assert.InRange(b.Y, 0, 1);
                Assert.True(b.Right <= 1.000001 && b.Bottom <= 1.000001);
            }

            // FlipHorizontal/FlipVertical/Reverse round-trip on high N
            device.Calibration.ApplyFlipHorizontal(layout);
            device.Calibration.ApplyFlipHorizontal(layout);
            device.Calibration.ApplyFlipVertical(layout);
            device.Calibration.ApplyFlipVertical(layout);
            Assert.Equal(Enumerable.Range(0, n), device.Calibration.ResolveVisualToHardware(layout));
            sw.Stop();
            output.WriteLine($"{sku} N={n}: build + 4x PairReflection took {sw.Elapsed.TotalMilliseconds:0.1} ms");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"{sku} N={n} took {sw.Elapsed.TotalSeconds:0.2} s");
        }
    }

    [Fact]
    public void SegmentScheduler_Plan_MatchesNonDeduplicatedReferenceOracle_AcrossFuzzWorkloads()
    {
        var rng = new Random(123456);
        int[] counts = [1, 3, 7, 12, 15, 17, 32];

        foreach (var n in counts)
        {
            var sut = new SegmentScheduler(n);
            var oracle = new ReferenceSegmentScheduler(n);
            var sutOut = new SegmentUpdate[16];
            var oracleOut = new SegmentUpdate[16];
            var targets = new Rgb[n];
            var now = 0.0;

            for (var step = 0; step < 80; step++)
            {
                if (step % 20 == 0)
                {
                    sut.Reset();
                    oracle.Reset();
                }

                // Mix of grouped/identical colours, near-threshold noise, and random targets.
                var mode = step % 4;
                for (var i = 0; i < n; i++)
                {
                    targets[i] = mode switch
                    {
                        0 => new Rgb(200, 100, 50),
                        1 => (i % 3) switch
                        {
                            0 => new Rgb(255, 0, 0),
                            1 => new Rgb(0, 255, 0),
                            _ => new Rgb(0, 0, 255),
                        },
                        2 => new Rgb((byte)((i / 2) * 15), (byte)((i % 2) * 5), 128),
                        _ => new Rgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)),
                    };
                }

                var ct = 3 + (step % 3);
                var gt = 6 + ((step * 2) % 7);
                sut.ChangeThreshold = ct;
                sut.GroupTolerance = gt;
                oracle.ChangeThreshold = ct;
                oracle.GroupTolerance = gt;

                var budget = (step % Math.Min(n, 8)) + 1;
                now += 0.025 + (step % 5 == 0 ? 2.1 : 0.0);

                var c1 = sut.Plan(targets, budget, now, sutOut);
                var c2 = oracle.Plan(targets, budget, now, oracleOut);
                Assert.Equal(c2, c1);
                for (var k = 0; k < c1; k++)
                {
                    Assert.Equal(oracleOut[k], sutOut[k]);
                }
            }
        }
    }

    [Fact]
    public void SegmentScheduler_Plan_MatchesReferenceOracle_AcrossPerceptualDarkAndNarrowTolerance()
    {
        var rng = new Random(789012);
        int[] counts = [1, 4, 12, 15, 32];
        bool[] perceptualModes = [false, true];

        foreach (var perceptual in perceptualModes)
        {
            foreach (var n in counts)
            {
                var sut = new SegmentScheduler(n) { UsePerceptualDistance = perceptual };
                var oracle = new ReferenceSegmentScheduler(n) { UsePerceptualDistance = perceptual };
                var sutOut = new SegmentUpdate[16];
                var oracleOut = new SegmentUpdate[16];
                var targets = new Rgb[n];
                var now = 0.0;

                for (var step = 0; step < 60; step++)
                {
                    if (step % 15 == 0)
                    {
                        sut.Reset();
                        oracle.Reset();
                    }

                    var mode = step % 4;
                    for (var i = 0; i < n; i++)
                    {
                        targets[i] = mode switch
                        {
                            // Dark gradients (peak < 48) exercising dark perceptual table and tie-breaking.
                            0 => new Rgb((byte)(i % 40), (byte)((40 - i) % 44), (byte)((i * 2) % 46)),
                            1 => new Rgb((byte)rng.Next(48), (byte)rng.Next(48), (byte)rng.Next(48)),
                            // Near-threshold mixed dark/bright transitions.
                            2 => new Rgb((byte)((i * 7) % 64), (byte)((i * 5) % 64), (byte)((i * 3) % 64)),
                            _ => new Rgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)),
                        };
                    }

                    // Alternate between standard GroupTolerance >= ChangeThreshold and GroupTolerance < ChangeThreshold.
                    var ct = step % 2 == 0 ? 6 + (step % 4) : 3 + (step % 3);
                    var gt = step % 2 == 0 ? 1 + (step % 4) : ct + (step % 7);
                    sut.ChangeThreshold = ct;
                    sut.GroupTolerance = gt;
                    oracle.ChangeThreshold = ct;
                    oracle.GroupTolerance = gt;

                    var budget = Math.Clamp((step % Math.Min(n, 16)) + 1, 1, 16);
                    now += 0.025 + (step % 7 == 0 ? 2.1 : 0.0);

                    var c1 = sut.Plan(targets, budget, now, sutOut);
                    var c2 = oracle.Plan(targets, budget, now, oracleOut);
                    Assert.Equal(c2, c1);
                    for (var k = 0; k < c1; k++)
                    {
                        Assert.Equal(oracleOut[k], sutOut[k]);
                    }
                }
            }
        }
    }

    [Fact]
    public void RectN_Clamped_SanitizesNaNInfinityAndNegativeDimensions()
    {
        var nanRect = new RectN(double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.NaN).Clamped();
        Assert.True(double.IsFinite(nanRect.X) && nanRect.X is >= 0 and <= 1, $"X was {nanRect.X}");
        Assert.True(double.IsFinite(nanRect.Y) && nanRect.Y is >= 0 and <= 1, $"Y was {nanRect.Y}");
        Assert.True(double.IsFinite(nanRect.W) && nanRect.W is >= 0 and <= 1, $"W was {nanRect.W}");
        Assert.True(double.IsFinite(nanRect.H) && nanRect.H is >= 0 and <= 1, $"H was {nanRect.H}");
        Assert.True(nanRect.Right <= 1.0 && nanRect.Bottom <= 1.0);

        var negRect = new RectN(0.5, 0.5, -0.3, -0.2).Clamped();
        Assert.Equal(new RectN(0.5, 0.5, 0.0, 0.0), negRect);
    }

    [Fact]
    public void ConfigStore_NormalizesCorruptCalibrationAndSegmentRegions_RespectingEffectiveSegmentCount()
    {
        const string corruptJson = """
        {
          "schemaVersion": 1,
          "devices": [
            {
              "name": "BLE Over 32",
              "sku": "H6022",
              "transport": "Ble",
              "bleMode": "Segments",
              "segmentCount": 40,
              "calibration": {
                "orientation": "Default",
                "visualToHardware": [0, 0, 1, 2, 3]
              },
              "segmentRegions": [
                null,
                { "segmentIndex": -2, "area": { "x": 0, "y": 0, "w": 1, "h": 1 } },
                { "segmentIndex": 35, "area": { "x": 0.1, "y": 0.1, "w": 0.2, "h": 0.2 } },
                { "segmentIndex": 5, "area": { "x": 0.2, "y": 0.2, "w": 0.3, "h": 0.3 } },
                { "segmentIndex": 5, "area": { "x": 0.8, "y": 0.8, "w": 0.5, "h": 0.5 } }
              ]
            },
            {
              "name": "Unknown Zero",
              "sku": "UNKNOWN_XYZ",
              "transport": "Lan",
              "segmentCount": 0,
              "calibration": null,
              "segmentRegions": null
            }
          ]
        }
        """;

        var dir = Directory.CreateTempSubdirectory("sparkie-corrupt-test").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, corruptJson);
            var cfg = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            Assert.Equal(2, cfg.Devices.Count);

            var ble40 = cfg.Devices[0];
            Assert.Equal(32, ble40.EffectiveSegmentCount);
            Assert.Null(ble40.Calibration.VisualToHardware);

            // BLE EffectiveSegmentCount is 32, so SegmentIndex 35 cannot be displayed or controlled on BLE.
            var singleRegion = Assert.Single(ble40.SegmentRegions);
            Assert.Equal(5, singleRegion.SegmentIndex);
            Assert.Equal(0.8, singleRegion.Area.X, 9);
            Assert.Equal(0.8, singleRegion.Area.Y, 9);
            Assert.Equal(0.2, singleRegion.Area.W, 9);
            Assert.Equal(0.2, singleRegion.Area.H, 9);

            var unknown = cfg.Devices[1];
            Assert.Equal(1, unknown.SegmentCount);
            Assert.NotNull(unknown.Calibration);
            Assert.NotNull(unknown.SegmentRegions);
            var unknownLayout = DeviceGeometryBuilder.Build(unknown);
            Assert.Single(unknownLayout.Nodes);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BleLightOutput_DisconnectDuringWaitForFrameAndDelayUntil_WakesImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:30:00:01",
            SegmentCount = 4,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 2, // 500 ms slot so DelayUntilAsync blocks cleanly
            TurnOnWhenSyncStarts = false,
        };

        // 1. Disconnect while idle inside WaitForFrameAsync
        await using (var ble = new BleLightOutput(device, link, NullLog.Instance) { KeepAliveInterval = TimeSpan.FromSeconds(10) })
        {
            ble.Start();
            Assert.True(SpinWait.SpinUntil(() => ble.State == OutputState.Running && link.Connects == 1, 3000));

            var sw = Stopwatch.StartNew();
            link.SimulateDisconnect();
            Assert.True(SpinWait.SpinUntil(() => ble.State == OutputState.Retrying || link.Connects >= 2, 2000), ble.Status);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"WaitForFrame disconnect took {sw.Elapsed.TotalSeconds:0.00} s");
        }

        // 2. Disconnect while pacing inside DelayUntilAsync
        var slowLink = new FakeBleLink();
        await using (var ble2 = new BleLightOutput(device, slowLink, NullLog.Instance) { KeepAliveInterval = TimeSpan.FromSeconds(10) })
        {
            ble2.Start();
            Assert.True(SpinWait.SpinUntil(() => ble2.State == OutputState.Running && slowLink.Connects == 1, 3000));
            ble2.Submit([new Rgb(255, 0, 0), new Rgb(0, 255, 0), new Rgb(0, 0, 255), Rgb.White]);
            Assert.True(SpinWait.SpinUntil(() => !slowLink.Frames.IsEmpty, 2000));

            // Next slot is ~500 ms away; disconnect immediately and expect fast wake without waiting 500 ms + retry.
            var sw = Stopwatch.StartNew();
            slowLink.SimulateDisconnect();
            Assert.True(SpinWait.SpinUntil(() => ble2.State == OutputState.Retrying || slowLink.Connects >= 2, 1500), ble2.Status);
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(450), $"DelayUntil disconnect took {sw.Elapsed.TotalMilliseconds:0} ms");
        }

        await Task.Delay(10, ct);
    }

    [Fact]
    public async Task BleLightOutput_WriteTimeout_ResetsAndRecoversOnReconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new TimeoutOnceBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:30:00:02",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            TurnOnWhenSyncStarts = false,
        };

        await using var ble = new BleLightOutput(device, link, NullLog.Instance)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(120),
        };
        ble.Start();
        ble.Submit([new Rgb(100, 150, 200)]);

        Assert.True(SpinWait.SpinUntil(() => link.Connects >= 2 && !link.Frames.IsEmpty, 4000), ble.Status);
        await Task.Delay(10, ct);
    }

    [Fact]
    public async Task SyncEngine_RapidConfigReloadAndConcurrentSnapshotReads_RemainConsistent()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort, "H6054");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });

        var device = new DeviceConfig
        {
            Id = "fuzz-sync",
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 4,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 4)],
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Capture.TargetFps = 60;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0 };
        config.Devices.Add(device);

        var snapshots = new ConcurrentQueue<DeviceSnapshot>();
        await using var engine = new SyncEngine(new SolidCaptureProvider(new Rgb(200, 50, 50)), new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count == 1)
            {
                snapshots.Enqueue(snap.Devices[0]);
            }
        };

        engine.Start(config);

        for (var i = 0; i < 40; i++)
        {
            config.Devices[0].Calibration.Reversed = (i % 2) == 1;
            engine.UpdateConfig(config);
            if (i % 5 == 0)
            {
                engine.SetTestPattern(device.Id, TestPattern.Blue);
            }
            else if (i % 5 == 2)
            {
                engine.SetTestPattern(device.Id, null);
            }

            await Task.Delay(10, ct);
        }

        engine.SetTestPattern(device.Id, null);
        await Task.Delay(80, ct);

        Assert.NotEmpty(snapshots);
        foreach (var snap in snapshots)
        {
            Assert.Equal(snap.Colors.Count, snap.VisualColors.Count);
        }

        await engine.StopAsync();
    }

    [Fact]
    public async Task SyncEngine_VisualColors_UpdatesWhenCalibrationChangesEvenIfHardwareColorsMatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort, "H6054");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });

        var device = new DeviceConfig
        {
            Id = "solid-cal",
            Name = "Flow Pro",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 4,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 4)],
            Calibration = new SegmentCalibration { Reversed = true },
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0 };
        config.Devices.Add(device);

        DeviceSnapshot? latest = null;
        await using var engine = new SyncEngine(new SolidCaptureProvider(new Rgb(255, 0, 0)), new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);
        engine.SnapshotReady += snap =>
        {
            if (snap.Devices.Count == 1 && snap.Devices[0].Colors.Count == 4)
            {
                Volatile.Write(ref latest, snap.Devices[0]);
            }
        };

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref latest) is not null, 3000));
        Assert.False(ReferenceEquals(Volatile.Read(ref latest)!.Colors, Volatile.Read(ref latest)!.VisualColors));

        // Reset calibration to identity while screen stays solid red (hardware output [Red,Red,Red,Red] is unchanged).
        config.Devices[0].Calibration.Reset();
        engine.UpdateConfig(config);

        Assert.True(
            SpinWait.SpinUntil(() =>
            {
                var s = Volatile.Read(ref latest);
                return s is not null && ReferenceEquals(s.Colors, s.VisualColors);
            }, 2000),
            "Snapshot.VisualColors remained stale after Calibration reset when hardware colors did not change.");

        await engine.StopAsync();
        await Task.Delay(10, ct);
    }

    private static void AssertValidBijection(int[] map, int n)
    {
        Assert.Equal(n, map.Length);
        Assert.True(SegmentCalibration.IsValidBijection(map, n), $"Not a valid bijection of 0..{n - 1}: [{string.Join(",", map)}]");
    }

    private sealed class ReferenceSegmentScheduler
    {
        private const int UnknownError = 512;
        private const double AgeWeightSeconds = 0.5;
        private const double MaxAgeSeconds = 30;
        private readonly Rgb[] _shown;
        private readonly bool[] _known;
        private readonly double[] _lastSent;
        private readonly int[] _error;
        private readonly double[] _weight;

        public ReferenceSegmentScheduler(int segmentCount)
        {
            SegmentCount = segmentCount;
            _shown = new Rgb[segmentCount];
            _known = new bool[segmentCount];
            _lastSent = new double[segmentCount];
            _error = new int[segmentCount];
            _weight = new double[segmentCount];
        }

        public int SegmentCount { get; }
        public int ChangeThreshold { get; set; } = 3;
        public int GroupTolerance { get; set; } = 6;
        public double RefreshSeconds { get; set; } = 2.0;
        public bool UsePerceptualDistance { get; set; }

        public void Reset() => Array.Clear(_known);

        public int Plan(ReadOnlySpan<Rgb> targets, int budget, double nowSeconds, Span<SegmentUpdate> output)
        {
            budget = Math.Min(budget, output.Length);
            var planned = 0;
            while (planned < budget)
            {
                for (var i = 0; i < SegmentCount; i++)
                {
                    _error[i] = _known[i] ? Distance(targets[i], _shown[i]) : UnknownError;
                    _weight[i] = 1 + (Math.Clamp(nowSeconds - _lastSent[i], 0, MaxAgeSeconds) / AgeWeightSeconds);
                }

                var bestGain = 0.0;
                var bestColor = default(Rgb);
                uint bestMask = 0;
                for (var j = 0; j < SegmentCount; j++)
                {
                    if (_error[j] <= ChangeThreshold)
                    {
                        continue;
                    }

                    var color = targets[j];
                    var (mask, gain) = Evaluate(targets, color);
                    var mean = Mean(targets, mask);
                    if (mean != color)
                    {
                        var (meanMask, meanGain) = Evaluate(targets, mean);
                        if (Better(meanGain, gain))
                        {
                            (color, mask, gain) = (mean, meanMask, meanGain);
                        }
                    }

                    if (Better(gain, bestGain))
                    {
                        (bestGain, bestColor, bestMask) = (gain, color, mask);
                    }
                }

                if (bestMask == 0)
                {
                    (bestColor, bestMask) = PlanRefresh(targets, nowSeconds);
                    if (bestMask == 0)
                    {
                        break;
                    }
                }

                var updated = bestMask;
                while (updated != 0)
                {
                    var i = BitOperations.TrailingZeroCount(updated);
                    updated &= updated - 1;
                    _shown[i] = bestColor;
                    _known[i] = true;
                    _lastSent[i] = nowSeconds;
                }

                output[planned++] = new SegmentUpdate(bestColor, bestMask);
            }

            return planned;
        }

        private (uint Mask, double Gain) Evaluate(ReadOnlySpan<Rgb> targets, Rgb color)
        {
            uint mask = 0;
            var gain = 0.0;
            for (var i = 0; i < SegmentCount; i++)
            {
                var before = _error[i];
                var after = Distance(targets[i], color);
                var helps = after < before ? after <= GroupTolerance || after * 2 <= before : after <= ChangeThreshold;
                if (!helps) continue;
                mask |= 1u << i;
                gain += _weight[i] * ((before > ChangeThreshold ? before : 0) - (after > ChangeThreshold ? after : 0));
            }

            return (mask, gain);
        }

        private (Rgb Color, uint Mask) PlanRefresh(ReadOnlySpan<Rgb> targets, double now)
        {
            var stalest = -1;
            for (var i = 0; i < SegmentCount; i++)
            {
                if (now - _lastSent[i] >= RefreshSeconds && (stalest < 0 || _lastSent[i] < _lastSent[stalest]))
                {
                    stalest = i;
                }
            }

            if (stalest < 0) return (default, 0);
            var color = targets[stalest];
            uint mask = 0;
            for (var i = 0; i < SegmentCount; i++)
            {
                if (Distance(targets[i], color) <= ChangeThreshold) mask |= 1u << i;
            }

            return (color, mask);
        }

        private int Distance(Rgb a, Rgb b)
        {
            var raw = a.DistanceTo(b);
            if (!UsePerceptualDistance || raw == 0)
            {
                return raw;
            }

            var peak = Math.Max(a.Max, b.Max);
            if (peak >= 48)
            {
                return raw;
            }

            var boost = 1.0 + (2.0 * (48 - peak) / 48.0);
            return (int)Math.Round(raw * boost, MidpointRounding.AwayFromZero);
        }

        private static bool Better(double gain, double than) => gain > than + (Math.Abs(than) * 1e-9) + 1e-9;

        private static Rgb Mean(ReadOnlySpan<Rgb> targets, uint mask)
        {
            int r = 0, g = 0, b = 0, n = 0;
            var m = mask;
            while (m != 0)
            {
                var i = BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                var c = targets[i];
                r += c.R;
                g += c.G;
                b += c.B;
                n++;
            }

            return n == 0 ? default : new Rgb((byte)((r + (n / 2)) / n), (byte)((g + (n / 2)) / n), (byte)((b + (n / 2)) / n));
        }
    }

    private sealed class TimeoutOnceBleLink : IBleLink, IBleLinkFactory
    {
        private int _attempt;
        public string Address { get; private set; } = string.Empty;
        public int MaxWriteLength => 20;
        public int Connects;
        public ConcurrentQueue<byte[]> Frames { get; } = new();
        public event Action<byte[]>? Notification { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Connects);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _attempt) == 1)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            Frames.Enqueue(data.ToArray());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SolidCaptureProvider(Rgb color) : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [];
        public IScreenCapture Create(CaptureSettings settings) => new SolidCapture(color);

        private sealed class SolidCapture(Rgb color) : IScreenCapture
        {
            private readonly ScreenFrame _frame = new(32, 18, Frames.Solid(32, 18, color).Bgra, sequence: 1);
            public string Description => "solid";
            public ScreenFrame? CaptureFrame(int timeoutMs) => _frame;
            public void Dispose() { }
        }
    }
}

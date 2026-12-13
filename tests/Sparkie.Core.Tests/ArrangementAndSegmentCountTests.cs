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

/// <summary>The segment counter, hand-arranged segments, merged (non-consecutive) segments and the sync override.</summary>
public class ArrangementAndSegmentCountTests
{
    // ---- Segment counter ---------------------------------------------------------------------------------------

    /// <summary>Answers the probe as a light with <paramref name="actual"/> segments would be seen: segment k lights iff k &lt; actual.</summary>
    private static SegmentCountProbe Solve(SegmentCountProbe probe, int actual)
    {
        var guard = 0;
        while (probe.ProbeIndex is int index)
        {
            Assert.True(++guard <= 64, "The probe never finished.");
            Assert.InRange(index, 0, probe.UpperBound - 1);
            probe.Answer(index < actual);
        }

        return probe;
    }

    [Theory]
    [InlineData(32)]
    [InlineData(255)]
    public void Probe_finds_every_count_for_every_guess(int limit)
    {
        int?[] guesses = [null, 1, 2, 6, 12, 15, 20, limit - 1, limit];
        var maxBinary = (int)Math.Ceiling(Math.Log2(limit));
        for (var actual = 1; actual <= limit; actual++)
        {
            foreach (var guess in guesses.Append(actual).Append(Math.Max(1, actual - 1)).Append(Math.Min(limit, actual + 1)))
            {
                var probe = Solve(new SegmentCountProbe(limit, guess), actual);
                Assert.True(probe.IsComplete);
                Assert.Equal(actual, probe.Result);
                Assert.Equal(0, probe.QuestionsLeft);

                // The guess costs at most two questions on top of a plain binary search.
                Assert.True(probe.QuestionsAnswered <= maxBinary + 2, $"{probe.QuestionsAnswered} questions for {actual} (guess {guess}).");
            }
        }
    }

    [Fact]
    public void Probe_confirms_a_right_guess_in_two_questions()
    {
        for (var actual = 2; actual < 32; actual++)
        {
            var probe = new SegmentCountProbe(32, actual);

            // First: is the guessed last segment there? Then: is the one after it dark?
            Assert.Equal(actual - 1, probe.ProbeIndex);
            probe.Answer(true);
            Assert.Equal(actual, probe.ProbeIndex);
            probe.Answer(false);
            Assert.Equal(actual, probe.Result);
            Assert.Equal(2, probe.QuestionsAnswered);
        }
    }

    [Fact]
    public void Probe_undo_takes_back_answers_and_flags_lights_that_light_everything()
    {
        var probe = new SegmentCountProbe(32, 15);
        Assert.False(probe.CanUndo);
        Assert.Equal(1, probe.Low);
        Assert.Equal(32, probe.High);
        Assert.Equal(14, probe.ProbeIndex);
        Assert.Equal(5, probe.QuestionsLeft);

        probe.Answer(false);                      // Misclick: segment 15 is actually lit.
        Assert.Equal(14, probe.High);
        probe.Undo();
        Assert.Equal(32, probe.High);
        Assert.Equal(14, probe.ProbeIndex);

        Solve(probe, 12);
        Assert.Equal(12, probe.Result);
        Assert.False(probe.ReachedUpperBound);
        probe.Undo();
        Assert.False(probe.IsComplete);
        Assert.NotNull(probe.ProbeIndex);

        // A light that lights up whatever segment is asked for (or really has the maximum) is flagged.
        var everything = Solve(new SegmentCountProbe(32, 15), int.MaxValue);
        Assert.Equal(32, everything.Result);
        Assert.True(everything.ReachedUpperBound);
    }

    [Fact]
    public void Probe_guesses_the_models_count_and_uses_the_protocols_limit()
    {
        var tv = new DeviceConfig { Sku = "H6199", Transport = TransportKind.Ble, BleMode = BleStreamMode.Segments, SegmentCount = 3 };
        var tvProbe = SegmentCountProbe.For(tv);
        Assert.Equal(32, tvProbe.UpperBound);
        Assert.Equal(15, tvProbe.Guess);

        // Table Lamp 2: 15 segments over Bluetooth, 132 over Wi-Fi razer.
        var lampBle = new DeviceConfig { Sku = "H6022", Transport = TransportKind.Ble, BleMode = BleStreamMode.Segments };
        Assert.Equal(15, SegmentCountProbe.For(lampBle).Guess);
        var lampLan = new DeviceConfig { Sku = "H6022", Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer };
        var lanProbe = SegmentCountProbe.For(lampLan);
        Assert.Equal(255, lanProbe.UpperBound);
        Assert.Equal(132, lanProbe.Guess);

        // Unknown model: the current count, else the common 15.
        Assert.Equal(9, SegmentCountProbe.For(new DeviceConfig { Sku = "H9999", Transport = TransportKind.Ble, SegmentCount = 9 }).Guess);
        Assert.Equal(SegmentCountProbe.DefaultGuess, SegmentCountProbe.For(new DeviceConfig { Sku = "", Transport = TransportKind.Ble }).Guess);

        // Single-colour modes have nothing to count.
        Assert.False(SegmentCountProbe.CanProbe(new DeviceConfig { Transport = TransportKind.Ble, BleMode = BleStreamMode.SingleColorAlt }));
        Assert.False(SegmentCountProbe.CanProbe(new DeviceConfig { Transport = TransportKind.Lan, LanMode = LanStreamMode.ColorWc }));
        Assert.True(SegmentCountProbe.CanProbe(tv));
    }

    [Fact]
    public void Probe_frames_address_every_segment_the_protocol_can()
    {
        var device = new DeviceConfig
        {
            Sku = "H6054", Transport = TransportKind.Ble, BleMode = BleStreamMode.Segments, SegmentCount = 12,
            Groups = [new SegmentGroup { Start = 0, Count = 3 }],
        };
        var probeDevice = SegmentCountProbe.ProbeDevice(device);
        Assert.Equal(32, probeDevice.SegmentCount);
        Assert.Equal(32, probeDevice.EffectiveSegmentCount);
        Assert.Empty(probeDevice.Groups);
        Assert.Equal(12, device.SegmentCount);
        Assert.Single(device.Groups);

        var frame = SegmentCountProbe.Frame(13, 32);
        Assert.Equal(32, frame.Length);
        Assert.Equal(Rgb.White, frame[13]);
        Assert.True(frame[0].R > 0 && frame[0].G == 0 && frame[0].B == 0);
        Assert.Equal(30, frame.Count(c => c == Rgb.Black));

        var result = SegmentCountProbe.ResultFrame(12, 32);
        Assert.Equal(new Rgb(255, 0, 0), result[0]);
        Assert.Equal(new Rgb(0, 255, 0), result[11]);
        Assert.Equal(30, result.Count(c => c == Rgb.Black));
    }

    // ---- Hand-arranged segments --------------------------------------------------------------------------------

    private static DeviceConfig Bars() => new()
    {
        Name = "Gaming bars",
        Sku = "H6047",
        Transport = TransportKind.Ble,
        BleMode = BleStreamMode.Segments,
        SegmentCount = 20,
    };

    [Fact]
    public void Custom_arrangement_replaces_the_preset_shape_and_starts_from_it()
    {
        var device = Bars();
        var preset = DeviceGeometryBuilder.Build(device);
        Assert.Equal(DeviceShapeKind.DualLightBars, preset.Shape);

        device.CustomLayout = CustomSegmentLayout.FromLayout(preset);
        var custom = DeviceGeometryBuilder.Build(device);
        Assert.Equal(DeviceShapeKind.Custom, custom.Shape);
        Assert.Equal(20, custom.Nodes.Count);

        // The tall bars get a wider canvas with room beside them; every segment keeps its drawn size and spacing
        // (the same in canvas pixels), centred where it was.
        Assert.True(preset.AspectRatio < CustomSegmentLayout.MinArrangeAspect);
        Assert.Equal(CustomSegmentLayout.MinArrangeAspect, custom.AspectRatio, 6);
        var squeeze = preset.AspectRatio / custom.AspectRatio;
        for (var v = 0; v < 20; v++)
        {
            var before = preset.Nodes[v].Bounds;
            var after = custom.Nodes[v].Bounds;
            Assert.Equal(v, custom.Nodes[v].VisualIndex);
            Assert.Equal(before.Y, after.Y, 6);
            Assert.Equal(before.H, after.H, 6);
            Assert.Equal(before.W * squeeze, after.W, 6);
            Assert.Equal(0.5 + ((before.X - 0.5) * squeeze), after.X, 6);
        }

        // The preset's part names come along, so its part buttons keep working.
        Assert.Equal(preset.PartHeaders, custom.PartHeaders);

        // A long strip gets a taller canvas instead, and a light already in range keeps its proportions exactly.
        var strip = new DeviceConfig { Sku = "H617C", Transport = TransportKind.Ble, SegmentCount = 8, Calibration = { Orientation = DeviceOrientation.Horizontal } };
        var stripPreset = DeviceGeometryBuilder.Build(strip);
        Assert.True(stripPreset.AspectRatio > CustomSegmentLayout.MaxArrangeAspect);
        var stripCustom = CustomSegmentLayout.FromLayout(stripPreset);
        Assert.Equal(CustomSegmentLayout.MaxArrangeAspect, stripCustom.AspectRatio, 6);
        Assert.Equal(stripPreset.Nodes[0].Bounds.W, stripCustom.Nodes[0].Bounds.W, 6);
        Assert.True(stripCustom.Nodes[0].Bounds.H < stripPreset.Nodes[0].Bounds.H);

        var tv = new DeviceConfig { Sku = "H6199", Transport = TransportKind.Ble, SegmentCount = 15 };
        var tvPreset = DeviceGeometryBuilder.Build(tv);
        Assert.Equal(tvPreset.Nodes.Select(n => n.Bounds), CustomSegmentLayout.FromLayout(tvPreset).Nodes.Select(n => n.Bounds));
    }

    [Fact]
    public void Custom_arrangement_follows_segment_count_changes()
    {
        var device = Bars();
        device.CustomLayout = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));

        device.SegmentCount = 24;
        var grown = DeviceGeometryBuilder.Build(device);
        Assert.Equal(24, grown.Nodes.Count);
        foreach (var node in grown.Nodes.Skip(20))
        {
            AssertInside(node.Bounds);
            Assert.Equal("New segments", node.PartLabel);
        }

        device.SegmentCount = 8;
        var shrunk = DeviceGeometryBuilder.Build(device);
        Assert.Equal(8, shrunk.Nodes.Count);
        Assert.Equal(20, device.CustomLayout.Nodes.Count);

        device.CustomLayout.EnsureCount(24);
        Assert.Equal(24, device.CustomLayout.Nodes.Count);
    }

    [Fact]
    public void Moving_segments_keeps_them_together_and_on_the_canvas()
    {
        var layout = new CustomSegmentLayout
        {
            Nodes =
            [
                new CustomSegmentNode { Bounds = new RectN(0.10, 0.10, 0.10, 0.10) },
                new CustomSegmentNode { Bounds = new RectN(0.30, 0.20, 0.10, 0.10) },
                new CustomSegmentNode { Bounds = new RectN(0.50, 0.50, 0.10, 0.10) },
            ],
        };

        layout.Move([0, 1], 0.05, 0.10);
        Assert.Equal(new RectN(0.15, 0.20, 0.10, 0.10), Round(layout.Nodes[0].Bounds));
        Assert.Equal(new RectN(0.35, 0.30, 0.10, 0.10), Round(layout.Nodes[1].Bounds));
        Assert.Equal(new RectN(0.50, 0.50, 0.10, 0.10), layout.Nodes[2].Bounds);

        // Too far: the group stops at the edge instead of squashing against it.
        layout.Move([0, 1], 5, -5);
        Assert.Equal(1.0, layout.Nodes[1].Bounds.Right, 6);
        Assert.Equal(0.0, layout.Nodes[0].Bounds.Y, 6);
        Assert.Equal(0.20, layout.Nodes[1].Bounds.X - layout.Nodes[0].Bounds.X, 6);
        Assert.Equal(0.10, layout.Nodes[1].Bounds.Y - layout.Nodes[0].Bounds.Y, 6);

        // Unknown indices and non-finite distances are ignored.
        layout.Move([7], 0.1, 0.1);
        layout.Move([2], double.NaN, 0.1);
        Assert.Equal(new RectN(0.50, 0.50, 0.10, 0.10), layout.Nodes[2].Bounds);
    }

    [Fact]
    public void Lining_up_spaces_segments_evenly_in_their_current_order()
    {
        var layout = new CustomSegmentLayout
        {
            Nodes =
            [
                new CustomSegmentNode { Bounds = new RectN(0.60, 0.40, 0.08, 0.06) },
                new CustomSegmentNode { Bounds = new RectN(0.10, 0.10, 0.10, 0.10) },
                new CustomSegmentNode { Bounds = new RectN(0.35, 0.70, 0.12, 0.08) },
                new CustomSegmentNode { Bounds = new RectN(0.90, 0.90, 0.05, 0.05) },
            ],
        };

        layout.LineUp([0, 1, 2], row: true);
        var row = new[] { 1, 2, 0 }.Select(i => layout.Nodes[i].Bounds).ToList();
        Assert.All(row, b => Assert.Equal(row[0].Y, b.Y, 6));
        Assert.All(row, b => Assert.Equal(row[0].W, b.W, 6));
        Assert.True(row[0].Right <= row[1].X && row[1].Right <= row[2].X, "The row keeps left-to-right order without overlaps.");
        Assert.Equal(row[1].X - row[0].X, row[2].X - row[1].X, 6);
        Assert.Equal(new RectN(0.90, 0.90, 0.05, 0.05), layout.Nodes[3].Bounds);
        Assert.All(layout.Nodes, n => AssertInside(n.Bounds));

        layout.LineUp([0, 1, 2], row: false);
        var column = new[] { 1, 2, 0 }.OrderBy(i => layout.Nodes[i].Bounds.Y).Select(i => layout.Nodes[i].Bounds).ToList();
        Assert.All(column, b => Assert.Equal(column[0].X, b.X, 6));
        Assert.True(column[0].Bottom <= column[1].Y && column[1].Bottom <= column[2].Y);
        Assert.All(layout.Nodes, n => AssertInside(n.Bounds));
    }

    [Fact]
    public void Named_parts_become_part_headers()
    {
        var device = Bars();
        device.CustomLayout = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));
        device.CustomLayout.SetPart([0, 1, 2], " Back of left bar ");
        device.CustomLayout.SetPart([19], "Underneath");
        var layout = DeviceGeometryBuilder.Build(device);
        Assert.Contains("Back of left bar", layout.PartHeaders);
        Assert.Contains("Underneath", layout.PartHeaders);
        Assert.Equal(new[] { "Back of left bar" }, layout.Nodes.Take(3).Select(n => n.PartLabel).Distinct());
        Assert.Equal("Underneath", layout.Nodes[19].PartLabel);
    }

    [Fact]
    public void Calibration_tools_work_on_a_custom_arrangement()
    {
        var device = Bars();
        device.CustomLayout = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));
        var layout = DeviceGeometryBuilder.Build(device);
        var calibration = new SegmentCalibration { VisualToHardware = [.. Enumerable.Range(0, 20).Reverse()] };

        var flipped = calibration.ApplyFlipHorizontal(layout);
        Assert.True(SegmentCalibration.IsValidBijection(flipped, 20));
        var rotated = calibration.ApplyRotate90(layout);
        Assert.True(SegmentCalibration.IsValidBijection(rotated, 20));

        // The drawing ignores orientation: it is wherever the user put it.
        device.Calibration = calibration;
        Assert.Equal(layout.Nodes.Select(n => n.Bounds), DeviceGeometryBuilder.Build(device).Nodes.Select(n => n.Bounds));
    }

    [Fact]
    public void Arrangement_and_merged_segments_survive_saving_and_hand_edits()
    {
        var device = Bars();
        device.CustomLayout = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));
        device.CustomLayout.SetPart([3], "Front");
        device.Groups = [new SegmentGroup { Members = [2, 9, 15] }, new SegmentGroup { Start = 4, Count = 2 }];
        device.Groups[0].NormalizeMembers();
        var config = new AppConfig { Devices = [device] };

        var copy = ConfigStore.Deserialize(ConfigStore.Serialize(config));
        ConfigStore.Normalize(copy);
        var loaded = copy.Devices[0];
        Assert.NotNull(loaded.CustomLayout);
        Assert.Equal(device.CustomLayout.Nodes.Select(n => n.Bounds), loaded.CustomLayout!.Nodes.Select(n => n.Bounds));
        Assert.Equal("Front", loaded.CustomLayout.Nodes[3].Part);
        Assert.Equal(new[] { 2, 9, 15 }, loaded.Groups[0].Members!);
        Assert.Equal((2, 14), (loaded.Groups[0].Start, loaded.Groups[0].Count));
        Assert.Null(loaded.Groups[1].Members);

        // Clones are deep.
        var clone = loaded.Clone();
        clone.CustomLayout!.Nodes[0].Bounds = new RectN(0, 0, 0.5, 0.5);
        clone.Groups[0].Members!.Add(19);
        Assert.NotEqual(clone.CustomLayout.Nodes[0].Bounds, loaded.CustomLayout.Nodes[0].Bounds);
        Assert.Equal(3, loaded.Groups[0].Members!.Count);

        // Hand-edited nonsense is repaired: bad bounds clamped, an empty arrangement dropped, a member list that is a
        // plain range stored as one, duplicate members removed.
        var json = """
        {
          "devices": [
            { "name": "a", "segmentCount": 4,
              "customLayout": { "aspectRatio": -3, "nodes": [ { "bounds": { "x": 1.5, "y": -2, "w": 9, "h": 0 } }, null ] },
              "groups": [ { "members": [3, 1, 2, 2] }, { "members": [5, 0] } ] },
            { "name": "b", "customLayout": { "nodes": [] } }
          ]
        }
        """;
        var edited = ConfigStore.Deserialize(json);
        ConfigStore.Normalize(edited);
        var a = edited.Devices[0];
        var node = Assert.Single(a.CustomLayout!.Nodes);
        AssertInside(node.Bounds);
        Assert.InRange(a.CustomLayout.AspectRatio, 0.3, 4.0);
        Assert.Null(a.Groups[0].Members);
        Assert.Equal((1, 3), (a.Groups[0].Start, a.Groups[0].Count));
        Assert.Equal(new[] { 0, 5 }, a.Groups[1].Members!);
        Assert.Null(edited.Devices[1].CustomLayout);
    }

    // ---- Merged segments ---------------------------------------------------------------------------------------

    [Fact]
    public void Merged_segments_that_arent_next_to_each_other_share_one_leader()
    {
        List<SegmentGroup> groups = [];
        Assert.Empty(SegmentGroups.Merge(groups, [9, 1, 5]));
        var merged = Assert.Single(groups);
        Assert.Equal(new[] { 1, 5, 9 }, merged.Members!);
        Assert.Equal("Segments 2, 6, 10", SegmentGroups.Describe(merged));

        var leaders = SegmentGroups.Leaders(12, groups)!;
        Assert.Equal(1, leaders[5]);
        Assert.Equal(1, leaders[9]);
        Assert.Equal(1, leaders[1]);
        Assert.All(new[] { 0, 2, 3, 4, 6, 7, 8, 10, 11 }, i => Assert.Equal(i, leaders[i]));

        // Merging consecutive segments makes a plain range, as before.
        List<SegmentGroup> ranges = [];
        SegmentGroups.Merge(ranges, [4, 3, 5]);
        Assert.Null(ranges[0].Members);
        Assert.Equal((3, 3), (ranges[0].Start, ranges[0].Count));
        Assert.Equal("Segments 4–6", SegmentGroups.Describe(ranges[0]));

        // A merge replaces every group it shares a segment with.
        groups.Add(new SegmentGroup { Start = 10, Count = 2 });
        var replaced = SegmentGroups.Merge(groups, [5, 11]);
        Assert.Equal(2, replaced.Count);
        Assert.Equal(new[] { 5, 11 }, Assert.Single(groups).Members!);

        // Split removes the groups holding any of the given segments.
        var removed = SegmentGroups.Split(groups, [11, 0]);
        Assert.Single(removed);
        Assert.Empty(groups);
        Assert.Throws<ArgumentOutOfRangeException>(() => SegmentGroups.Merge(groups, [3]));
        Assert.Equal("1–3, 7, 9–10", SegmentGroups.Ranges([0, 1, 2, 6, 8, 9]));
    }

    [Fact]
    public void Range_groups_keep_their_old_leaders_next_to_merged_ones()
    {
        List<SegmentGroup> groups =
        [
            new() { Start = 0, Count = 3 },
            new() { Members = [4, 7] },
        ];
        var leaders = SegmentGroups.Leaders(8, groups)!;
        Assert.Equal(new[] { 0, 0, 0, 3, 4, 5, 6, 4 }, leaders);
        Assert.True(groups[1].Contains(7));
        Assert.False(groups[1].Contains(5));
        Assert.True(groups[1].Overlaps(6, 2));
        Assert.False(groups[1].Overlaps(5, 2));
    }

    // ---- Sync engine -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Sync_engine_shows_static_frames_and_merged_colours_on_the_wire()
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

        // Four segments: 0 and 1 sample the left (red) half, 2 and 3 the right (blue) half. Merging 0 with 3 makes
        // them one colour from both halves together; a reversed calibration checks the frame stays in hardware order.
        var device = new DeviceConfig
        {
            Id = "bars",
            Name = "Bars",
            Sku = "H6054",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 4,
            LanMode = LanStreamMode.Razer,
            RazerStartDelayMs = 0,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
            Groups = [new SegmentGroup { Members = [0, 3] }],
            Calibration = new SegmentCalibration { VisualToHardware = [3, 2, 1, 0] },
        };

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0 };
        config.Devices.Add(device);

        await using var engine = new SyncEngine(new SplitScreen(), new LightOutputFactory(client, null, NullLog.Instance), NullLog.Instance);
        engine.Start(config);

        // Merged segments 0 and 3 (hardware 3 and 0) show the same mixed colour; 1 is red and 2 is blue.
        var merged = await light.WaitForRazerFrameAsync(
            f => f.Length == 4 && f[0] == f[3] && f[0].R > 40 && f[0].B > 40 && f[2].R > 200 && f[1].B > 200,
            TimeSpan.FromSeconds(5));
        Assert.Equal(merged[0], merged[3]);

        // A static frame replaces the screen colours exactly as given, in hardware order, with no processing.
        Rgb[] selection = [Rgb.Black, Rgb.White, Rgb.Black, Rgb.Black];
        engine.SetStaticFrame(device.Id, selection);
        var shown = await light.WaitForRazerFrameAsync(f => f.SequenceEqual(selection), TimeSpan.FromSeconds(5));
        Assert.Equal(selection, shown);

        // It wins over a test pattern, and clearing it gives the light back to the screen.
        engine.SetTestPattern(device.Id, TestPattern.Green);
        await Task.Delay(150, ct);
        Assert.Equal(selection, light.RazerFrames.Last());
        engine.ClearStaticFrame(device.Id);
        await light.WaitForRazerFrameAsync(f => f.All(c => c == new Rgb(0, 255, 0)), TimeSpan.FromSeconds(5));
        engine.SetTestPattern(device.Id, null);
        await light.WaitForRazerFrameAsync(f => f.Length == 4 && f[0] == f[3] && f[2].R > 200, TimeSpan.FromSeconds(5));

        await engine.StopAsync();
    }

    private static RectN Round(RectN r) => new(Math.Round(r.X, 6), Math.Round(r.Y, 6), Math.Round(r.W, 6), Math.Round(r.H, 6));

    private static void AssertInside(RectN b)
    {
        Assert.True(double.IsFinite(b.X) && double.IsFinite(b.Y) && double.IsFinite(b.W) && double.IsFinite(b.H), $"Non-finite bounds {b}.");
        Assert.True(b.W >= CustomSegmentLayout.MinNodeSize && b.H >= CustomSegmentLayout.MinNodeSize, $"Collapsed bounds {b}.");
        Assert.True(b.X >= 0 && b.Y >= 0 && b.Right <= 1.0 + 1e-9 && b.Bottom <= 1.0 + 1e-9, $"Off-canvas bounds {b}.");
    }

    /// <summary>A still screen: red on the left half, blue on the right.</summary>
    private sealed class SplitScreen : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } = [CaptureBackendKind.TestRainbow];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => [];

        public IScreenCapture Create(CaptureSettings settings) => new Capture();

        private sealed class Capture : IScreenCapture
        {
            private readonly ScreenFrame _frame = new(
                32,
                18,
                Frames.Split(32, 18, new Rgb(255, 0, 0), new Rgb(0, 0, 255)).Bgra,
                sequence: 1);

            public string Description => "split";

            public ScreenFrame? CaptureFrame(int timeoutMs) => _frame;

            public void Dispose()
            {
            }
        }
    }
}

/// <summary>Lights reporting their own segment count (AA A5 readback), and lights that never answer.</summary>
public class SegmentReadbackTests
{
    private static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty));

    [Fact]
    public void Readback_pages_captured_from_real_lights_give_their_segment_counts()
    {
        // H6199 DreamView T1 (15 segments), probed 2026-12-10: the 16th slot is the 92 marker.
        List<byte[]> tv =
        [
            Hex("AA A5 01 64 46 4B 53 64 46 4B 53 64 53 53 59 64 64 3C 41 4E"),
            Hex("AA A5 02 64 64 3C 41 64 40 41 51 64 40 41 51 64 40 41 51 44"),
            Hex("AA A5 03 64 40 41 51 64 40 41 51 64 40 41 51 64 50 41 4C 01"),
        ];
        Assert.False(GoveeBle.TryCountSegments(tv, out _));
        tv.Add(Hex("AA A5 04 64 50 41 4C 64 50 41 4C 64 50 41 4C 92 64 64 64 C4"));
        Assert.True(GoveeBle.TryCountSegments(tv, out var tvCount));
        Assert.Equal(15, tvCount);

        // H6054 Flow Pro (12 segments): the marker opens page 4.
        List<byte[]> bars =
        [
            Hex("AA A5 01 64 98 AC A6 64 98 AC A6 64 98 AC A6 64 98 AC A6 0E"),
            Hex("AA A5 02 64 98 AC A6 64 98 AC A6 64 A6 B1 93 64 A6 B1 93 0D"),
            Hex("AA A5 03 64 C3 CA A6 64 C3 CA A6 64 9B B2 A8 64 9B B2 A8 0C"),
            Hex("AA A5 04 92 64 64 64 01 64 64 64 08 64 64 64 00 64 64 64 90"),
        ];
        Assert.True(GoveeBle.TryCountSegments(bars, out var barCount));
        Assert.Equal(12, barCount);

        // Pages out of order or not readback replies count nothing.
        Assert.False(GoveeBle.TryCountSegments([bars[1], bars[0]], out _));
        Assert.False(GoveeBle.TryCountSegments([GoveeBle.KeepAlive()], out _));
        Assert.Equal(Hex("AA A5 03 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 0C"), GoveeBle.SegmentReadbackQuery(3));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(15)]
    [InlineData(32)]
    public async Task Bluetooth_output_reads_the_lights_segment_count_between_frames(int count)
    {
        var link = new FakeBleLink { SegmentReadbackCount = count };
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 4, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();
        output.Submit([new Rgb(255, 0, 0), new Rgb(0, 255, 0), new Rgb(0, 0, 255), Rgb.White]);

        var reported = await output.ReadSegmentCountAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(count, reported);

        // It asked page by page and stopped at the page holding the end marker.
        var pagesAsked = link.Frames.Count(f => f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdSegmentReadback);
        Assert.Equal((count / 4) + 1, pagesAsked);

        // Colours keep flowing afterwards.
        var before = link.Frames.Count;
        output.Submit([Rgb.White, Rgb.White, Rgb.White, new Rgb(1, 2, 3)]);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Skip(before).Any(f => f[2] == 0x15), 3000));
    }

    [Fact]
    public async Task A_light_that_doesnt_answer_the_readback_reports_nothing()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 4, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance) { ReadbackReplyTimeout = TimeSpan.FromMilliseconds(100) };
        output.Start();
        Assert.Null(await output.ReadSegmentCountAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(1, link.Frames.Count(f => f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdSegmentReadback));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_light_that_never_answers_explains_why_it_keeps_dropping(bool echoes)
    {
        var link = new FakeBleLink { EchoKeepAlives = echoes };
        var device = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", SegmentCount = 4, BleMode = BleStreamMode.Segments };
        await using var output = new BleLightOutput(device, link, NullLog.Instance) { KeepAliveInterval = TimeSpan.FromMilliseconds(40) };
        output.Start();
        output.Submit([Rgb.White, Rgb.White, Rgb.White, Rgb.White]);

        // A few keep-alives go out (and, for a healthy light, come back) before the light drops the link.
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Count(f => f[0] == GoveeBle.HeadQuery && f[1] == GoveeBle.CmdKeepAlive) >= 4, 5000));
        link.SimulateDisconnect();
        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Retrying, 5000), output.Status);
        if (echoes)
        {
            Assert.DoesNotContain("never answers", output.Status);
        }
        else
        {
            Assert.Contains("never answers", output.Status);
            Assert.Contains("Wi-Fi", output.Status);
        }
    }
}

/// <summary>Wi-Fi replies come back on UDP 4002; another app holding it must not deafen Sparkie for good.</summary>
public class LanReplyPortTests
{
    [Fact]
    public async Task The_reply_port_is_taken_over_once_the_other_app_lets_it_go()
    {
        // Another app (Govee Desktop, SignalRGB…) holds the reply port exclusively when Sparkie starts.
        var blocker = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        blocker.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)blocker.LocalEndPoint!).Port;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(50),
        });
        client.Start();
        Assert.True(client.IsListenPortContested);
        Assert.NotNull(client.ListenWarning);

        // While it holds on, Sparkie keeps trying without spamming the log.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.True(client.IsListenPortContested);

        // Once it closes, Sparkie takes the port without a restart.
        blocker.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested, 5000), "Sparkie never took the reply port back.");
        Assert.Null(client.ListenWarning);

        // And it really holds it now: nobody else can bind it exclusively.
        using var probe = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        Assert.Throws<System.Net.Sockets.SocketException>(() => probe.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port)));
    }
}

/// <summary>Smooth blend: Govee-style fades with an eased start and finish, scene cuts included.</summary>
public class SmoothBlendTests
{
    private static ColorSettings Settings(TransitionStyle style, double smoothingMs = 300) => new()
    {
        Gamma = 1, Saturation = 1, BlackThreshold = 0, Brightness = 1, SmoothingMs = smoothingMs, Transition = style,
        EyeComfortDamping = false,
    };

    /// <summary>Runs a black→<paramref name="to"/> change and returns the output every frame for <paramref name="seconds"/>.</summary>
    private static List<Rgb> Run(ColorSettings settings, Rgb to, double fps = 60, double seconds = 2)
    {
        var processor = new ColorProcessor();
        var output = new Rgb[1];
        processor.Process([Rgb.Black], output, settings, DeviceColorAdjust.Neutral, 1 / fps);
        var frames = new List<Rgb>();
        for (var t = 0; t < (int)(seconds * fps); t++)
        {
            processor.Process([to], output, settings, DeviceColorAdjust.Neutral, 1 / fps);
            frames.Add(output[0]);
        }

        return frames;
    }

    [Fact]
    public void Scene_cuts_fade_instead_of_snapping()
    {
        var red = new Rgb(255, 0, 0);
        Assert.Equal(red, Run(Settings(TransitionStyle.Responsive), red)[0]);
        var blend = Run(Settings(TransitionStyle.Blend), red);
        Assert.True(blend[0].R < 10, $"First blended frame jumped to {blend[0]}.");
        Assert.Equal(red, blend[^1]);
    }

    [Fact]
    public void A_blend_eases_in_and_out_without_overshoot_and_keeps_the_hue_line()
    {
        var settings = Settings(TransitionStyle.Blend, 300);
        settings.AdaptiveSmoothing = false;
        var to = new Rgb(255, 0, 200);
        var blend = Run(settings, to);

        // Never moves backwards, never passes the target, never leaves the straight red–magenta line (G stays 0).
        for (var i = 1; i < blend.Count; i++)
        {
            Assert.True(blend[i].R >= blend[i - 1].R && blend[i].R <= 255);
            Assert.Equal(0, blend[i].G);
        }

        // Eased start: the first steps are smaller than the steps in the middle of the fade, and much smaller than an
        // exponential filter's first step (which is its biggest).
        var steps = blend.Select((c, i) => c.R - (i == 0 ? 0 : blend[i - 1].R)).ToList();
        var biggest = steps.IndexOf(steps.Max());
        Assert.True(biggest >= 5, $"Fastest change at frame {biggest}: the fade doesn't ease in.");
        var exponential = Settings(TransitionStyle.Responsive, 300);
        exponential.AdaptiveSmoothing = false;
        exponential.FastChangeThreshold = 256;
        var expo = Run(exponential, to);
        Assert.True(steps[0] * 4 < expo[0].R, $"Blend first step {steps[0]} vs exponential {expo[0].R}.");

        // Same overall duration as the slider promises: about 95 % at 3τ (0.9 s), not much sooner.
        Assert.InRange(blend[(int)(0.9 * 60) - 1].R, 230, 250);
        Assert.True(blend[(int)(0.45 * 60)].R < 200);
    }

    [Fact]
    public void Blends_look_the_same_at_any_frame_rate_and_instant_stays_instant()
    {
        var to = new Rgb(40, 200, 255);
        var at30 = Run(Settings(TransitionStyle.Blend), to, fps: 30);
        var at120 = Run(Settings(TransitionStyle.Blend), to, fps: 120);
        foreach (var seconds in new[] { 0.2, 0.4, 0.8 })
        {
            var a = at30[(int)(seconds * 30) - 1];
            var b = at120[(int)(seconds * 120) - 1];
            Assert.True(Math.Abs(a.B - b.B) <= 4, $"At {seconds}s: {a} at 30 fps vs {b} at 120 fps.");
        }

        Assert.Equal(to, Run(Settings(TransitionStyle.Blend, smoothingMs: 0), to)[0]);
    }

    [Fact]
    public void A_finished_blend_settles_and_the_choice_is_saved()
    {
        var processor = new ColorProcessor();
        var output = new Rgb[2];
        var settings = Settings(TransitionStyle.Blend, 100);
        Rgb[] target = [new(255, 128, 0), new(0, 0, 255)];
        for (var i = 0; i < 240 && !processor.IsSettled; i++)
        {
            processor.Process(target, output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.True(processor.IsSettled);
        Assert.Equal(target, output);

        var config = new AppConfig { Color = { Transition = TransitionStyle.Blend } };
        var json = ConfigStore.Serialize(config);
        Assert.Contains("\"transition\": \"Blend\"", json);
        Assert.Equal(TransitionStyle.Blend, ConfigStore.Deserialize(json).Color.Transition);
        var broken = ConfigStore.Deserialize("""{ "color": { "transition": 7 } }""");
        ConfigStore.Normalize(broken);
        Assert.Equal(TransitionStyle.Responsive, broken.Color.Transition);
        Assert.Equal(TransitionStyle.Responsive, new ColorSettings().Transition);
    }
}

/// <summary>Smooth blend's perceptual interpolation (OKLab) and its "ignore small changes" deadband.</summary>
public class PerceptualBlendTests
{
    private static ColorSettings Blend(double smoothingMs = 300, float deadband = ColorSettings.DefaultBlendDeadband) => new()
    {
        Gamma = 1, Saturation = 1, BlackThreshold = 0, Brightness = 1, SmoothingMs = smoothingMs,
        Transition = TransitionStyle.Blend, BlendDeadband = deadband,
    };

    private static double Luminance(Rgb c) =>
        (0.2126 * Srgb.ToLinear(c.R)) + (0.7152 * Srgb.ToLinear(c.G)) + (0.0722 * Srgb.ToLinear(c.B));

    [Fact]
    public void OkLab_round_trips_colours_and_orders_lightness()
    {
        var rng = new Random(7);
        for (var n = 0; n < 2000; n++)
        {
            var c = new System.Numerics.Vector3(rng.NextSingle(), rng.NextSingle(), rng.NextSingle());
            var back = OkLab.ToSrgb(OkLab.FromSrgb(c));
            Assert.True(System.Numerics.Vector3.Distance(c, back) < 1e-3f, $"{c} -> {back}");
        }

        Assert.Equal(1f, OkLab.FromSrgb(System.Numerics.Vector3.One).X, 3);
        Assert.Equal(0f, OkLab.FromSrgb(System.Numerics.Vector3.Zero).X, 3);
        Assert.True(OkLab.FromSrgb(new(0, 1, 0)).X > OkLab.FromSrgb(new(1, 0, 0)).X);
    }

    [Fact]
    public void Blending_vivid_colours_never_dips_darker_than_either_end()
    {
        Rgb red = new(255, 0, 0), green = new(0, 255, 0);
        var processor = new ColorProcessor();
        var output = new Rgb[1];
        var settings = Blend();
        processor.Process([red], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        var floor = Math.Min(Luminance(red), Luminance(green));
        var frames = new List<Rgb>();
        for (var i = 0; i < 120; i++)
        {
            processor.Process([green], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
            frames.Add(output[0]);
        }

        Assert.Equal(green, frames[^1]);
        Assert.All(frames, c => Assert.True(Luminance(c) >= floor * 0.98, $"{c} dips to {Luminance(c):0.000} (ends {floor:0.000})."));

        // Blending the same pair in RGB would pass through a darker olive midpoint.
        var rgbMid = new Rgb(128, 128, 0);
        Assert.True(Luminance(rgbMid) < floor);
    }

    [Fact]
    public void Small_flicker_is_ignored_but_real_changes_still_fade_in()
    {
        var processor = new ColorProcessor();
        var output = new Rgb[1];
        var settings = Blend(deadband: 0.03f);
        var grey = new Rgb(128, 128, 128);
        for (var i = 0; i < 120; i++)
        {
            processor.Process([grey], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.Equal(grey, output[0]);

        // Video noise: ±3 per channel every frame. The light holds perfectly still.
        var rng = new Random(3);
        var shown = new HashSet<Rgb>();
        for (var i = 0; i < 180; i++)
        {
            byte Jitter() => (byte)(128 + rng.Next(-3, 4));
            processor.Process([new Rgb(Jitter(), Jitter(), Jitter())], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
            shown.Add(output[0]);
        }

        Assert.Equal(new[] { grey }, shown);
        Assert.True(processor.IsSettled);

        // A real change starts a fade (no jump) and arrives.
        var blue = new Rgb(40, 80, 220);
        processor.Process([blue], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        Assert.True(Math.Abs(output[0].B - grey.B) < 10, $"Jumped to {output[0]}.");
        for (var i = 0; i < 120; i++)
        {
            processor.Process([blue], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.Equal(blue, output[0]);

        // With the deadband off, the same flicker keeps the light moving.
        var follow = new ColorProcessor();
        var followSettings = Blend(deadband: 0f);
        for (var i = 0; i < 120; i++)
        {
            follow.Process([grey], output, followSettings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        var moved = new HashSet<Rgb>();
        for (var i = 0; i < 180; i++)
        {
            byte Jitter() => (byte)(128 + rng.Next(-3, 4));
            follow.Process([new Rgb(Jitter(), Jitter(), Jitter())], output, followSettings, DeviceColorAdjust.Neutral, 1 / 60.0);
            moved.Add(output[0]);
        }

        Assert.True(moved.Count > 1);
    }

    [Fact]
    public void The_deadband_is_saved_and_clamped()
    {
        Assert.Equal(0.02f, new ColorSettings().BlendDeadband);
        var json = ConfigStore.Serialize(new AppConfig { Color = { BlendDeadband = 0.05f } });
        Assert.Equal(0.05f, ConfigStore.Deserialize(json).Color.BlendDeadband);
        var wild = ConfigStore.Deserialize("""{ "color": { "blendDeadband": 9 } }""");
        ConfigStore.Normalize(wild);
        Assert.Equal(ColorSettings.MaxBlendDeadband, wild.Color.BlendDeadband);
    }

    [Fact]
    public void Hysteresis_deadband_glides_slow_pans_once_moving_and_converges()
    {
        var processor = new ColorProcessor();
        var output = new Rgb[1];
        var settings = Blend(smoothingMs: 150, deadband: 0.04f);

        // Start settled at 80 grey.
        processor.Process([new Rgb(80, 80, 80)], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        Assert.Equal(new Rgb(80, 80, 80), output[0]);

        // Kick off motion with a change larger than deadband (80 -> 140), then pan slowly in small 2-step increments.
        processor.Process([new Rgb(140, 140, 140)], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        for (byte v = 142; v <= 170; v += 2)
        {
            processor.Process([new Rgb(v, v, v)], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        // Hold at final 170: leaky convergence while moving must land on the exact final colour.
        for (var i = 0; i < 120; i++)
        {
            processor.Process([new Rgb(170, 170, 170)], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.Equal(new Rgb(170, 170, 170), output[0]);
        Assert.True(processor.IsSettled);
    }

    [Fact]
    public void EyeComfortDamping_softens_upward_luminance_spikes_compared_to_chroma()
    {
        var comfort = Blend(smoothingMs: 250, deadband: 0f);
        comfort.EyeComfortDamping = true;
        var raw = Blend(smoothingMs: 250, deadband: 0f);
        raw.EyeComfortDamping = false;

        var comfortProc = new ColorProcessor();
        var rawProc = new ColorProcessor();
        var comfortOut = new Rgb[1];
        var rawOut = new Rgb[1];

        // Start from black, then spike to bright white.
        comfortProc.Process([Rgb.Black], comfortOut, comfort, DeviceColorAdjust.Neutral, 1 / 60.0);
        rawProc.Process([Rgb.Black], rawOut, raw, DeviceColorAdjust.Neutral, 1 / 60.0);

        for (var i = 0; i < 10; i++)
        {
            comfortProc.Process([Rgb.White], comfortOut, comfort, DeviceColorAdjust.Neutral, 1 / 60.0);
            rawProc.Process([Rgb.White], rawOut, raw, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        // Eye-comfort damping softens upward luminance spikes so it rises more gently than uniform damping.
        Assert.True(comfortOut[0].R < rawOut[0].R, $"Expected comfort {comfortOut[0].R} < raw {rawOut[0].R}");
    }
}

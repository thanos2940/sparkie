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

    // ---- Arranging on the grid ---------------------------------------------------------------------------------

    /// <summary>A 1.5-wide canvas with a 10-row grid (15 × 10 square cells) and <paramref name="count"/> nodes in a corner.</summary>
    private static CustomSegmentLayout GridLayout(int count) => new()
    {
        AspectRatio = 1.5,
        GridRows = 10,
        Nodes = Enumerable.Range(0, count).Select(_ => new CustomSegmentNode { Bounds = new RectN(0.01, 0.01, 0.05, 0.08) }).ToList(),
    };

    private static (int Column, int Row) CellOf(CustomSegmentLayout layout, int node) => layout.Grid.CellOf(layout.Nodes[node].Bounds);

    [Fact]
    public void The_arranging_grid_has_square_cells_and_snaps_tiles_onto_whole_cells()
    {
        var layout = GridLayout(4);
        var grid = layout.Grid;
        Assert.Equal((15, 10), (grid.Columns, grid.Rows));
        Assert.Equal(grid.CellWidth * layout.AspectRatio, grid.CellHeight, 9);

        // Without a size the grid suits the segment count, within 12–40 rows; sizes are kept in range.
        Assert.Equal(12, CustomSegmentLayout.AutoGridRows(1));
        Assert.Equal(13, CustomSegmentLayout.AutoGridRows(20));
        Assert.Equal(34, CustomSegmentLayout.AutoGridRows(132));
        Assert.Equal(40, CustomSegmentLayout.AutoGridRows(10_000));
        layout.GridRows = 0;
        Assert.Equal(12, layout.Grid.Rows);
        layout.GridRows = 500;
        Assert.Equal(CustomSegmentLayout.MaxGridRows, layout.Grid.Rows);
        layout.Normalize();
        Assert.Equal(CustomSegmentLayout.MaxGridRows, layout.GridRows);
        layout.GridRows = -3;
        layout.Normalize();
        Assert.Equal(0, layout.GridRows);

        // A tile fills the middle of its cell; points off the grid belong to the nearest edge cell.
        var tile = grid.Tile(3, 2);
        Assert.Equal((3 * grid.CellWidth) + (grid.CellWidth * 0.1), tile.X, 9);
        Assert.Equal(grid.CellHeight * ArrangeGrid.TileFill, tile.H, 9);
        Assert.Equal((3, 2), grid.CellOf(tile));
        Assert.Equal((0, 9), grid.CellAt(-1, 5));
        Assert.Equal((14, 0), grid.CellAt(double.PositiveInfinity, double.NaN));

        // Snapping: a one-cell tile is centred in the nearest cell; a two-cell tile on the line between two cells.
        var small = new RectN(grid.CellWidth * 3.3, grid.CellHeight * 2.4, grid.CellWidth * 0.8, grid.CellHeight * 0.8);
        Assert.Equal(Round(grid.Tile(3, 2)), Round(grid.Snap(small)));
        var wide = new RectN(grid.CellWidth * 4.3, grid.CellHeight * 6.1, grid.CellWidth * 1.9, grid.CellHeight * 0.8);
        var snapped = grid.Snap(wide);
        Assert.Equal(grid.CellWidth * 5, snapped.X + (snapped.W / 2), 9);
        Assert.Equal(grid.CellHeight * 6.5, snapped.Y + (snapped.H / 2), 9);
        Assert.Equal(wide.W, snapped.W, 9);

        // The next segment is predicted one more step along the line, while the steps stay small and on the grid.
        Assert.Equal((4, 3), grid.PredictNext((2, 3), (3, 3)));
        Assert.Equal((5, 1), grid.PredictNext((5, 5), (5, 3)));
        Assert.Null(grid.PredictNext((2, 3), (2, 3)));
        Assert.Null(grid.PredictNext((0, 0), (5, 0)));
        Assert.Null(grid.PredictNext((13, 0), (14, 0)));
    }

    [Fact]
    public void Arranging_in_a_line_places_segments_in_number_order_from_the_selections_corner()
    {
        var layout = GridLayout(30);
        var grid = layout.Grid;
        layout.Nodes[4].Bounds = grid.Tile(6, 5);
        layout.Nodes[1].Bounds = grid.Tile(9, 3);
        layout.Nodes[2].Bounds = grid.Tile(2, 8);

        // The line starts at the cell at the top-left of the selection: column 2, row 3.
        layout.ArrangeInLine([4, 1, 2], ArrangeDirection.LeftToRight);
        Assert.Equal((2, 3), CellOf(layout, 1));
        Assert.Equal((3, 3), CellOf(layout, 2));
        Assert.Equal((4, 3), CellOf(layout, 4));
        Assert.Equal(Round(grid.Tile(2, 3)), Round(layout.Nodes[1].Bounds));

        layout.ArrangeInLine([1, 2, 4], ArrangeDirection.RightToLeft);
        Assert.Equal(new[] { (4, 3), (3, 3), (2, 3) }, new[] { 1, 2, 4 }.Select(i => CellOf(layout, i)));

        layout.ArrangeInLine([1, 2, 4], ArrangeDirection.TopToBottom);
        Assert.Equal(new[] { (2, 3), (2, 4), (2, 5) }, new[] { 1, 2, 4 }.Select(i => CellOf(layout, i)));

        layout.ArrangeInLine([1, 2, 4], ArrangeDirection.BottomToTop);
        Assert.Equal(new[] { (2, 5), (2, 4), (2, 3) }, new[] { 1, 2, 4 }.Select(i => CellOf(layout, i)));

        // Near the edge the line starts earlier so it fits.
        layout.Nodes[5].Bounds = grid.Tile(13, 9);
        layout.Nodes[6].Bounds = grid.Tile(14, 9);
        layout.Nodes[7].Bounds = grid.Tile(14, 8);
        layout.ArrangeInLine([5, 6, 7], ArrangeDirection.LeftToRight);
        Assert.Equal(new[] { (12, 8), (13, 8), (14, 8) }, new[] { 5, 6, 7 }.Select(i => CellOf(layout, i)));

        // More segments than cells across: squeezed along the whole canvas, still in order and apart.
        var all = Enumerable.Range(0, 30).ToList();
        layout.ArrangeInLine(all, ArrangeDirection.LeftToRight);
        var row = all.Select(i => layout.Nodes[i].Bounds).ToList();
        Assert.All(row, b => AssertInside(b));
        Assert.All(row, b => Assert.Equal(row[0].Y, b.Y, 9));
        for (var i = 1; i < row.Count; i++)
        {
            Assert.True(row[i - 1].Right <= row[i].X + 1e-9, $"Tiles {i - 1} and {i} overlap.");
        }
    }

    [Fact]
    public void Mirroring_and_turning_a_selection_keep_its_shape_on_the_canvas()
    {
        var layout = GridLayout(6);
        var grid = layout.Grid;
        for (var i = 0; i < 4; i++)
        {
            layout.Nodes[i].Bounds = grid.Tile(5 + i, 4);
        }

        layout.Mirror([0, 1, 2, 3], horizontal: true);
        Assert.Equal(new[] { (8, 4), (7, 4), (6, 4), (5, 4) }, Enumerable.Range(0, 4).Select(i => CellOf(layout, i)));
        layout.Mirror([0, 1, 2, 3], horizontal: true);
        Assert.Equal(new[] { (5, 4), (6, 4), (7, 4), (8, 4) }, Enumerable.Range(0, 4).Select(i => CellOf(layout, i)));
        layout.Mirror([0, 1, 2, 3], horizontal: false);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(4, CellOf(layout, i).Row));

        // A quarter turn clockwise: the row (1→4 left to right) becomes a column (1→4 top to bottom), with square
        // tiles still square on the canvas; four turns bring it back.
        var before = layout.Nodes.Select(n => n.Bounds).ToList();
        layout.Rotate90([0, 1, 2, 3]);
        var column = Enumerable.Range(0, 4).Select(i => layout.Nodes[i].Bounds).ToList();
        Assert.All(column, b => Assert.Equal(column[0].X, b.X, 9));
        Assert.True(column[0].Y < column[1].Y && column[1].Y < column[2].Y && column[2].Y < column[3].Y);
        Assert.All(column, b => Assert.Equal(b.W * layout.AspectRatio, b.H, 9));
        layout.Rotate90([0, 1, 2, 3]);
        layout.Rotate90([0, 1, 2, 3]);
        layout.Rotate90([0, 1, 2, 3]);
        Assert.Equal(before.Select(Round), layout.Nodes.Select(n => Round(n.Bounds)));

        // Turned at the edge, the group is kept on the canvas.
        for (var i = 0; i < 6; i++)
        {
            layout.Nodes[i].Bounds = grid.Tile(i, 0);
        }

        layout.Rotate90([0, 1, 2, 3, 4, 5]);
        Assert.All(layout.Nodes, n => AssertInside(n.Bounds));
        Assert.Equal(0, CellOf(layout, 0).Row);
    }

    [Fact]
    public void Dropping_a_tile_on_another_swaps_them_and_moves_land_on_the_grid()
    {
        var layout = GridLayout(3);
        var grid = layout.Grid;
        layout.Nodes[0].Bounds = grid.Tile(1, 1);
        layout.Nodes[1].Bounds = grid.Tile(4, 1);
        layout.Nodes[2].Bounds = grid.Tile(1, 5);

        // Dropped onto segment 2's tile: the two swap places.
        Assert.Equal(1, layout.Drop(0, grid.CellWidth * 3.2, 0.01, snap: true));
        Assert.Equal((4, 1), CellOf(layout, 0));
        Assert.Equal((1, 1), CellOf(layout, 1));

        // Dropped on empty canvas: snapped into the nearest cell, or exactly where it was let go.
        Assert.Equal(-1, layout.Drop(0, grid.CellWidth * 2.3, grid.CellHeight * 1.4, snap: true));
        Assert.Equal(Round(grid.Tile(6, 2)), Round(layout.Nodes[0].Bounds));
        var free = layout.Nodes[0].Bounds;
        Assert.Equal(-1, layout.Drop(0, 0.013, 0.021, snap: false));
        Assert.Equal(Round(new RectN(free.X + 0.013, free.Y + 0.021, free.W, free.H)), Round(layout.Nodes[0].Bounds));
        Assert.Equal(-1, layout.Drop(7, 0.1, 0.1, snap: true));

        // A group keeps its shape and its grabbed tile lands on the grid.
        layout.Nodes[0].Bounds = grid.Tile(1, 1);
        layout.MoveSnapped([0, 2], grid.CellWidth * 2.4, grid.CellHeight * 0.7, anchor: 2);
        Assert.Equal((3, 2), CellOf(layout, 0));
        Assert.Equal((3, 6), CellOf(layout, 2));
        Assert.Equal(Round(grid.Tile(3, 6)), Round(layout.Nodes[2].Bounds));

        // The edge stops the group as Move does.
        layout.MoveSnapped([0, 2], 5, 5, anchor: 0);
        Assert.All(layout.Nodes, n => AssertInside(n.Bounds));
        Assert.Equal(4, CellOf(layout, 2).Row - CellOf(layout, 0).Row);
        Assert.Equal(-1, CustomSegmentLayout.TileAt([new RectN(0, 0, 0.1, 0.1)], 0.5, 0.5));
        Assert.Equal(1, CustomSegmentLayout.TileAt([new RectN(0, 0, 0.5, 0.5), new RectN(0.1, 0.1, 0.2, 0.2)], 0.2, 0.2));
        Assert.Equal(0, CustomSegmentLayout.TileAt([new RectN(0, 0, 0.5, 0.5), new RectN(0.1, 0.1, 0.2, 0.2)], 0.2, 0.2, except: 1));
    }

    [Fact]
    public void Fitting_to_the_grid_gives_every_tile_its_own_nearest_cell()
    {
        var device = Bars();
        var custom = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));
        var before = custom.Nodes.Select(n => n.Bounds).ToList();
        var all = Enumerable.Range(0, 20).ToList();
        custom.FitToGrid(all);
        var grid = custom.Grid;
        var cells = all.Select(i => CellOf(custom, i)).ToList();
        Assert.Equal(20, cells.Distinct().Count());
        foreach (var i in all)
        {
            Assert.Equal(Round(grid.Tile(cells[i].Column, cells[i].Row)), Round(custom.Nodes[i].Bounds));

            // Each tile moves at most a couple of cells.
            var was = grid.CellOf(before[i]);
            Assert.True(Math.Abs(was.Column - cells[i].Column) <= 2 && Math.Abs(was.Row - cells[i].Row) <= 2, $"Tile {i} moved from {was} to {cells[i]}.");
        }

        // Each bar is still a straight column, in its drawn order.
        Assert.Single(cells.Take(10).Select(c => c.Column).Distinct());
        Assert.Equal(cells.Take(10).OrderBy(c => c.Row), cells.Take(10));

        // Two tiles wanting one cell: the nearer one keeps it, the other takes the closest free cell; cells under
        // other tiles count as taken.
        var layout = GridLayout(3);
        var g = layout.Grid;
        layout.Nodes[0].Bounds = g.Tile(5, 5);
        layout.Nodes[1].Bounds = new RectN((5 * g.CellWidth) + (g.CellWidth * 0.3), 5 * g.CellHeight, g.CellWidth * 0.5, g.CellHeight * 0.5);
        layout.Nodes[2].Bounds = new RectN((5 * g.CellWidth) + (g.CellWidth * 0.4), (5 * g.CellHeight) + (g.CellHeight * 0.4), g.CellWidth * 0.5, g.CellHeight * 0.5);
        layout.FitToGrid([1, 2]);
        Assert.Equal((5, 5), CellOf(layout, 0));
        Assert.NotEqual((5, 5), CellOf(layout, 1));
        Assert.NotEqual((5, 5), CellOf(layout, 2));
        Assert.NotEqual(CellOf(layout, 1), CellOf(layout, 2));
        Assert.All(new[] { 1, 2 }, i => Assert.True(Math.Abs(CellOf(layout, i).Column - 5) <= 1 && Math.Abs(CellOf(layout, i).Row - 5) <= 1));

        // Placing one segment puts it in exactly that cell.
        layout.PlaceInCell(2, 9, 9);
        Assert.Equal(Round(g.Tile(9, 9)), Round(layout.Nodes[2].Bounds));
        layout.PlaceInCell(2, 99, -4);
        Assert.Equal((14, 0), CellOf(layout, 2));
    }

    [Fact]
    public void Repeating_a_shape_lays_out_the_next_segments_the_same_way_beside_it()
    {
        // A bar of 5 front segments (column, bottom to top) and 5 back segments (column beside it, top to bottom).
        var layout = GridLayout(24);
        var grid = layout.Grid;
        for (var k = 0; k < 5; k++)
        {
            layout.Nodes[k].Bounds = grid.Tile(0, k);
            layout.Nodes[5 + k].Bounds = grid.Tile(1, k);
        }

        layout.ArrangeInLine([0, 1, 2, 3, 4], ArrangeDirection.BottomToTop);
        layout.ArrangeInLine([5, 6, 7, 8, 9], ArrangeDirection.TopToBottom);
        var front = CellOf(layout, 0);
        Assert.Equal((0, 4), front);
        Assert.Equal((1, 0), CellOf(layout, 5));

        var moved = layout.RepeatShape(Enumerable.Range(0, 10));
        Assert.Equal(Enumerable.Range(10, 10), moved);
        for (var i = 0; i < 10; i++)
        {
            var (c, r) = CellOf(layout, i);
            Assert.Equal((c + 3, r), CellOf(layout, i + 10));
            Assert.Equal(layout.Nodes[i].Bounds.W, layout.Nodes[i + 10].Bounds.W, 9);
        }

        Assert.Equal((front.Column + 3, front.Row), CellOf(layout, 10));

        // The pattern repeats one selection-span on: 0–1 and 3 give 4–5 and 7; only segments that exist are moved.
        Assert.Equal(new[] { 4, 5, 7 }, layout.RepeatShape([0, 1, 3]));
        Assert.Equal(new[] { 23 }, layout.RepeatShape([22, 21]).Where(i => i == 23));
        Assert.Empty(layout.RepeatShape([23]));
        Assert.Empty(layout.RepeatShape([99]));

        // No room to the right: the copy goes below.
        layout.Nodes[20].Bounds = grid.Tile(14, 0);
        layout.Nodes[21].Bounds = grid.Tile(14, 1);
        layout.RepeatShape([20, 21]);
        Assert.Equal((14, 3), CellOf(layout, 22));
        Assert.Equal((14, 4), CellOf(layout, 23));
        Assert.All(layout.Nodes, n => AssertInside(n.Bounds));
    }

    [Fact]
    public void The_grid_size_is_saved_with_the_arrangement_and_copied_with_it()
    {
        var device = Bars();
        device.CustomLayout = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));
        device.CustomLayout.GridRows = 18;
        var json = ConfigStore.Serialize(new AppConfig { Devices = [device] });
        Assert.Contains("\"gridRows\": 18", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"grid\":", json, StringComparison.Ordinal);
        var loaded = ConfigStore.Deserialize(json).Devices[0].CustomLayout!;
        Assert.Equal(18, loaded.GridRows);
        Assert.Equal(device.CustomLayout.Grid, loaded.Grid);
        Assert.Equal(18, device.Clone().CustomLayout!.GridRows);
    }

    // ---- Lights with many segments -----------------------------------------------------------------------------

    private static (double X, double Y) Centre(RectN r) => (r.X + (r.W * 0.5), r.Y + (r.H * 0.5));

    [Fact]
    public void Segments_spread_evenly_along_a_drawn_path_and_round_its_corners()
    {
        // Up a side and along the top of a 2-wide canvas: 0.8 up and 1.6 across (in canvas heights), 9 segments.
        var tiles = CustomSegmentLayout.SpreadAlongPath([(0.1, 0.9), (0.1, 0.1), (0.9, 0.1)], 9, thickness: 0.04, aspectRatio: 2.0);
        Assert.Equal(9, tiles.Length);
        (double X, double Y)[] expected =
            [(0.1, 0.9), (0.1, 0.6), (0.1, 0.3), (0.15, 0.1), (0.3, 0.1), (0.45, 0.1), (0.6, 0.1), (0.75, 0.1), (0.9, 0.1)];
        for (var k = 0; k < 9; k++)
        {
            var (x, y) = Centre(tiles[k]);
            Assert.Equal(expected[k].X, x, 9);
            Assert.Equal(expected[k].Y, y, 9);
        }

        // Each lies along its stretch of the line: long that way (most of the 0.3 spacing), the thickness across.
        Assert.Equal((0.02, 0.24), (Math.Round(tiles[0].W, 9), Math.Round(tiles[0].H, 9)));
        Assert.Equal((0.12, 0.04), (Math.Round(tiles[8].W, 9), Math.Round(tiles[8].H, 9)));

        // One segment sits on the first point; no points or no segments give nothing.
        var single = Assert.Single(CustomSegmentLayout.SpreadAlongPath([(0.4, 0.6), (0.9, 0.6)], 1, 0.1, 1.0));
        Assert.Equal((0.4, 0.6), (Math.Round(Centre(single).X, 9), Math.Round(Centre(single).Y, 9)));
        Assert.Empty(CustomSegmentLayout.SpreadAlongPath([], 5, 0.1, 1.0));
        Assert.Empty(CustomSegmentLayout.SpreadAlongPath([(0.1, 0.1), (0.5, 0.5)], 0, 0.1, 1.0));
    }

    [Fact]
    public void Laying_segments_along_a_path_puts_them_in_number_order_one_cell_thick()
    {
        var layout = GridLayout(12);
        var untouched = layout.Nodes[0].Bounds;
        layout.LayAlongPath([11, 10, 9, 8, 7, 6, 5, 4, 3, 2], [(0.1, 0.5), (0.9, 0.5)]);

        // Segment 3 (node 2) starts the line, node 11 ends it, the rest evenly between, a grid cell's tile thick.
        for (var node = 2; node < 12; node++)
        {
            var (x, y) = Centre(layout.Nodes[node].Bounds);
            Assert.Equal(0.1 + ((node - 2) * 0.8 / 9), x, 9);
            Assert.Equal(0.5, y, 9);
            Assert.Equal(layout.Grid.CellHeight * ArrangeGrid.TileFill, layout.Nodes[node].Bounds.H, 9);
        }

        Assert.Equal(untouched, layout.Nodes[0].Bounds);
        Assert.Equal(untouched, layout.Nodes[1].Bounds);
    }

    [Fact]
    public void A_strip_of_255_segments_fits_side_by_side_without_overlapping()
    {
        var layout = GridLayout(255);
        layout.LayAlongPath(Enumerable.Range(0, 255), [(0.005, 0.5), (0.995, 0.5)]);
        for (var k = 0; k < 255; k++)
        {
            var b = layout.Nodes[k].Bounds;
            Assert.True(b.W >= CustomSegmentLayout.MinNodeSize && b.X >= 0 && b.Right <= 1.0, $"Segment {k + 1} is {b}.");
            if (k > 0)
            {
                Assert.True(layout.Nodes[k - 1].Bounds.Right < b.X, $"Segments {k} and {k + 1} overlap.");
            }
        }

        // Tidied onto the grid they stay in that line: the finest grid has a cell for each of them.
        var all = Enumerable.Range(0, 255).ToList();
        layout.GridRows = layout.RowsToFit(all);
        Assert.InRange(layout.GridRows, 11, CustomSegmentLayout.MaxGridRows);
        layout.FitToGrid(all);
        Assert.Single(all.Select(k => CellOf(layout, k).Row).Distinct());
        for (var k = 1; k < 255; k++)
        {
            Assert.True(CellOf(layout, k).Column > CellOf(layout, k - 1).Column, $"Segment {k + 1} isn't right of segment {k}.");
            Assert.True(layout.Nodes[k - 1].Bounds.Right < layout.Nodes[k].Bounds.X, $"Segments {k} and {k + 1} overlap.");
        }
    }

    [Fact]
    public void A_grid_too_coarse_for_a_dense_strip_gets_finer_so_tidying_keeps_the_strip_in_line()
    {
        // 20 segments up a column, 0.04 apart: closer than the 0.1-high cells of a 10-row grid.
        var layout = GridLayout(20);
        for (var k = 0; k < 20; k++)
        {
            layout.Nodes[k].Bounds = new RectN(0.48, 0.09 + (k * 0.04), 0.04, 0.02);
        }

        // Tidied as it is, half of them would be pushed out of the column.
        var coarse = layout.Clone();
        coarse.FitToGrid(Enumerable.Range(0, 20));
        Assert.True(Enumerable.Range(0, 20).Select(k => CellOf(coarse, k).Column).Distinct().Count() > 1);

        // A grid fine enough to give each its own cell keeps them in one column, in order.
        var rows = layout.RowsToFit(Enumerable.Range(0, 20));
        Assert.Equal(28, rows);
        layout.GridRows = rows;
        layout.FitToGrid(Enumerable.Range(0, 20));
        Assert.Single(Enumerable.Range(0, 20).Select(k => CellOf(layout, k).Column).Distinct());
        for (var k = 1; k < 20; k++)
        {
            Assert.True(CellOf(layout, k).Row > CellOf(layout, k - 1).Row, $"Segment {k + 1} isn't below segment {k}.");
        }

        // Segments already a cell or more apart, or piled on one spot, keep the grid; it never passes the finest one.
        var bars = GridLayout(6);
        for (var k = 0; k < 6; k++)
        {
            bars.Nodes[k].Bounds = bars.Grid.Tile(2, 1 + k);
        }

        Assert.Equal(10, bars.RowsToFit(Enumerable.Range(0, 6)));
        Assert.Equal(10, GridLayout(6).RowsToFit(Enumerable.Range(0, 6)));
        var dense = GridLayout(60);
        dense.GridRows = 60;
        for (var k = 0; k < 60; k++)
        {
            dense.Nodes[k].Bounds = new RectN(0.5, 0.2 + (k * 0.004), 0.002, 0.002);
        }

        Assert.Equal(CustomSegmentLayout.MaxGridRows, dense.RowsToFit(Enumerable.Range(0, 60)));
    }

    [Fact]
    public void A_long_light_splits_into_parts_named_by_their_segment_numbers()
    {
        var layout = GridLayout(25);
        Assert.Equal(new[] { "1–10", "11–20", "21–25" }, layout.SplitIntoParts(Enumerable.Range(0, 25), 10));
        Assert.Equal("1–10", layout.Nodes[9].Part);
        Assert.Equal("11–20", layout.Nodes[10].Part);
        Assert.Equal(new[] { "1–10", "11–20", "21–25" }, layout.ToLayout(25).PartHeaders);

        // Only the given segments, in number order; nothing for a size below one.
        Assert.Equal(new[] { "1–2", "3, 8", "9" }, layout.SplitIntoParts([8, 0, 1, 2, 7], 2));
        Assert.Equal("3, 8", layout.Nodes[7].Part);
        Assert.Empty(layout.SplitIntoParts([0, 1], 0));
        Assert.Equal("1–2", layout.Nodes[0].Part);
    }

    // ---- Spreading an area over segments -----------------------------------------------------------------------

    [Fact]
    public void Segments_level_with_each_other_share_a_slice_when_an_area_is_spread()
    {
        // Front (1–5, bottom to top) and back (6–10, top to bottom) of a bar side by side, two base segments below.
        var layout = GridLayout(12);
        var grid = layout.Grid;
        for (var k = 0; k < 5; k++)
        {
            layout.Nodes[k].Bounds = grid.Tile(2, 5 - k);
            layout.Nodes[5 + k].Bounds = grid.Tile(3, 1 + k);
        }

        layout.Nodes[10].Bounds = grid.Tile(2, 7);
        layout.Nodes[11].Bounds = grid.Tile(3, 7);
        var drawing = layout.ToLayout(12);

        // Down the screen: front and back at each height share a slice, the base takes the bottom one.
        var levels = SegmentSpread.Levels(drawing, Enumerable.Range(0, 12), horizontal: false);
        Assert.Equal(6, levels.Count);
        Assert.Equal(new[] { 4, 5 }, levels[0]);
        Assert.Equal(new[] { 0, 9 }, levels[4]);
        Assert.Equal(new[] { 10, 11 }, levels[5]);

        // Across: the front column, then the back column and the base segment under each.
        var across = SegmentSpread.Levels(drawing, Enumerable.Range(0, 12), horizontal: true);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 10 }, across[0]);
        Assert.Equal(new[] { 5, 6, 7, 8, 9, 11 }, across[1]);

        // A single column spread across: the drawing gives no order, so each segment gets its own slice in number order.
        var column = SegmentSpread.Levels(drawing, [3, 0, 2, 1], horizontal: true);
        Assert.Equal(new[] { 0, 1, 2, 3 }, column.Select(l => Assert.Single(l)));

        // Segments the drawing doesn't show come last, one slice each.
        var undrawn = SegmentSpread.Levels(drawing, [40, 0, 4], horizontal: false);
        Assert.Equal(new[] { new[] { 4 }, new[] { 0 }, new[] { 40 } }, undrawn.Select(l => l.ToArray()));
        Assert.Empty(SegmentSpread.Levels(drawing, [], horizontal: false));

        Assert.Equal(new RectN(0.25, 0, 0.25, 1), SegmentSpread.Slice(new RectN(0, 0, 1, 1), 1, 4, horizontal: true));
        Assert.Equal(new RectN(0, 0.5, 0.2, 0.25), SegmentSpread.Slice(new RectN(0, 0, 0.2, 1), 2, 4, horizontal: false));
    }

    // ---- Undo and redo -----------------------------------------------------------------------------------------

    [Fact]
    public void Layout_history_undoes_and_redoes_every_kind_of_layout_change()
    {
        var device = Bars();
        device.Runs = [new SegmentRun { Start = 0, Count = 20, Edge = EdgePreset.FullScreen }];
        device.CustomLayout = CustomSegmentLayout.FromLayout(DeviceGeometryBuilder.Build(device));
        for (var i = 0; i < 20; i++)
        {
            device.CustomLayout.Nodes[i].Bounds = new RectN(0.1 + (i * 0.02), 0.3, 0.015, 0.1);
        }

        var history = new LayoutHistory();
        history.Reset(device);
        Assert.False(history.CanUndo);
        Assert.False(history.Undo(device));

        // The history looks at the layout after each change and keeps the layout from before it.
        var original = device.CustomLayout.Nodes[3].Bounds;
        var originalPart = device.CustomLayout.Nodes[0].Part;
        device.CustomLayout.Move([3], 0.1, 0.05);
        Assert.True(history.Observe(device));
        var moved = device.CustomLayout.Nodes[3].Bounds;

        SegmentGroups.Merge(device.Groups, [1, 7]);
        device.SegmentRegions.Add(new SegmentRegionMapping { SegmentIndex = 2, Area = new RectN(0, 0, 0.2, 1) });
        device.Calibration.VisualToHardware = [.. Enumerable.Range(0, 20).Reverse()];
        device.CustomLayout.SetPart([0], "Base");
        Assert.True(history.Observe(device));
        Assert.False(history.Observe(device));

        Assert.True(history.Undo(device));
        Assert.Empty(device.Groups);
        Assert.Empty(device.SegmentRegions);
        Assert.Null(device.Calibration.VisualToHardware);
        Assert.Equal(originalPart, device.CustomLayout!.Nodes[0].Part);
        Assert.Equal(moved, device.CustomLayout.Nodes[3].Bounds);
        Assert.True(history.CanRedo);

        Assert.True(history.Undo(device));
        Assert.Equal(original, device.CustomLayout!.Nodes[3].Bounds);
        Assert.False(history.CanUndo);

        Assert.True(history.Redo(device));
        Assert.True(history.Redo(device));
        Assert.Equal(new[] { 1, 7 }, Assert.Single(device.Groups).Members!);
        Assert.Equal(19, device.Calibration.VisualToHardware![0]);
        Assert.Equal("Base", device.CustomLayout!.Nodes[0].Part);
        Assert.Equal(20, device.Runs.Single().Count);
        Assert.False(history.Redo(device));

        // A new change forgets what could be redone; dropping the arrangement can be undone too.
        history.Undo(device);
        device.CustomLayout = null;
        Assert.True(history.Observe(device));
        Assert.False(history.CanRedo);
        history.Undo(device);
        Assert.NotNull(device.CustomLayout);

        // A change nobody reported is still a step of its own.
        var unreported = device.CustomLayout!.Nodes[4].Bounds;
        device.CustomLayout.Move([4], 0.05, 0);
        Assert.True(history.Undo(device));
        Assert.Equal(unreported, device.CustomLayout!.Nodes[4].Bounds);

        // Changes in a row with the same key (a slider being dragged) are one step; picking something else starts the next.
        history.Reset(device);
        var start = device.CustomLayout!.Nodes[0].Bounds;
        for (var i = 1; i <= 5; i++)
        {
            device.CustomLayout!.Move([0], 0.01, 0);
            Assert.True(history.Observe(device, mergeKey: "slider"));
        }

        var afterSlider = device.CustomLayout!.Nodes[0].Bounds;
        Assert.NotEqual(start, afterSlider);
        history.BreakMerge();
        device.CustomLayout.Move([0], 0.01, 0);
        history.Observe(device, mergeKey: "slider");
        Assert.True(history.Undo(device));
        Assert.Equal(afterSlider, device.CustomLayout!.Nodes[0].Bounds);
        Assert.True(history.Undo(device));
        Assert.Equal(start, device.CustomLayout!.Nodes[0].Bounds);
        Assert.False(history.CanUndo);

        // A new segment count starts afresh: the older layouts were made for another number of segments.
        device.CustomLayout!.Move([2], 0.02, 0);
        Assert.True(history.Observe(device));
        device.SegmentCount = 24;
        device.CustomLayout.Move([2], 0.02, 0);
        Assert.False(history.Observe(device));
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);

        // Only the newest steps are kept.
        var short_ = new LayoutHistory(capacity: 3);
        short_.Reset(device);
        for (var i = 0; i < 6; i++)
        {
            device.CustomLayout!.Move([5], 0.01, 0);
            Assert.True(short_.Observe(device));
        }

        var undone = 0;
        while (short_.Undo(device))
        {
            undone++;
        }

        Assert.Equal(3, undone);
    }

    [Fact]
    public void Layout_history_isolates_stored_snapshots_from_subsequent_device_mutations()
    {
        var device = Bars();
        device.Runs = [new SegmentRun { Start = 0, Count = 20, Edge = EdgePreset.Left, From = 0.1, To = 0.9, Depth = 0.25 }];
        device.Groups = [new SegmentGroup { Start = 1, Count = 7, Members = [1, 7] }];
        device.Calibration = new SegmentCalibration
        {
            Orientation = DeviceOrientation.Rotated90,
            FlipHorizontal = true,
            VisualToHardware = [.. Enumerable.Range(0, 20)],
        };
        device.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.1, 0.2, 0.3, 0.4) }];
        device.ExcludedSegments = [2, 4];
        device.CustomLayout = new CustomSegmentLayout
        {
            AspectRatio = 1.8,
            GridRows = 16,
            Nodes = [new CustomSegmentNode { Bounds = new RectN(0.2, 0.3, 0.1, 0.1), Part = "Left" }],
        };
        device.CanvasX = 0.25;
        device.CanvasY = 0.5;
        device.CanvasScale = 1.1;
        device.CanvasRotationDeg = 15.0;
        device.CanvasFlipX = false;
        device.CanvasFlipY = false;

        var history = new LayoutHistory();
        history.Reset(device);

        // Mutating nested collections and objects in place after Reset must not affect the stored baseline.
        device.Runs[0].Depth = 0.5;
        device.Groups[0].Members!.Add(12);
        device.Calibration.VisualToHardware![0] = 19;
        device.SegmentRegions[0].Area = new RectN(0.5, 0.5, 0.2, 0.2);
        device.ExcludedSegments.Add(6);
        device.CustomLayout.Nodes[0].Part = "Right";
        device.CustomLayout.Nodes[0].Bounds = new RectN(0.6, 0.6, 0.1, 0.1);
        device.CanvasX = 0.75;
        device.CanvasFlipX = true;

        Assert.True(history.Observe(device));

        // Mutating in place after Observe must not corrupt the observed baseline or undo stack.
        device.Runs[0].Depth = 0.8;
        device.Groups[0].Members!.Add(15);
        device.Calibration.VisualToHardware![0] = 18;
        device.ExcludedSegments.Add(8);
        device.CustomLayout.Nodes[0].Part = "Mutated";

        // Undo reverts the unreported mutation back to the observed step.
        Assert.True(history.Undo(device));
        Assert.Equal(0.5, device.Runs[0].Depth);
        Assert.Equal([1, 7, 12], device.Groups[0].Members!);
        Assert.Equal(19, device.Calibration.VisualToHardware![0]);
        Assert.Equal([2, 4, 6], device.ExcludedSegments);
        Assert.Equal("Right", device.CustomLayout!.Nodes[0].Part);
        Assert.Equal(0.75, device.CanvasX);
        Assert.True(device.CanvasFlipX);

        // Mutating after Undo must not corrupt the snapshot kept for Redo/Undo.
        device.Runs[0].Depth = 0.95;
        device.Groups[0].Members!.Clear();
        device.Calibration.VisualToHardware![0] = 5;
        device.ExcludedSegments.Clear();
        device.CustomLayout.Nodes[0].Part = "AfterUndo";

        // Undo first reverts that unreported mutation back to the observed step, then back to the original Reset snapshot.
        Assert.True(history.Undo(device));
        Assert.Equal(0.5, device.Runs[0].Depth);
        Assert.Equal([1, 7, 12], device.Groups[0].Members!);
        Assert.Equal(19, device.Calibration.VisualToHardware![0]);
        Assert.Equal([2, 4, 6], device.ExcludedSegments);
        Assert.Equal("Right", device.CustomLayout!.Nodes[0].Part);

        Assert.True(history.Undo(device));
        Assert.Equal(0.25, device.Runs[0].Depth);
        Assert.Equal([1, 7], device.Groups[0].Members!);
        Assert.Equal(0, device.Calibration.VisualToHardware![0]);
        Assert.Equal(new RectN(0.1, 0.2, 0.3, 0.4), device.SegmentRegions[0].Area);
        Assert.Equal([2, 4], device.ExcludedSegments);
        Assert.Equal("Left", device.CustomLayout!.Nodes[0].Part);
        Assert.Equal(new RectN(0.2, 0.3, 0.1, 0.1), device.CustomLayout.Nodes[0].Bounds);
        Assert.Equal(0.25, device.CanvasX);
        Assert.False(device.CanvasFlipX);

        // Redo restores the observed step cleanly, and mutating after Redo does not corrupt the undo snapshot.
        Assert.True(history.Redo(device));
        Assert.Equal(0.5, device.Runs[0].Depth);
        device.Runs[0].Depth = 0.99;
        Assert.True(history.Undo(device));
        Assert.Equal(0.5, device.Runs[0].Depth);
        Assert.True(history.Undo(device));
        Assert.Equal(0.25, device.Runs[0].Depth);
    }

    [Fact]
    public void Layout_history_structural_equality_detects_single_field_changes_and_ignores_identical_clones()
    {
        var device = Bars();
        device.Runs = [new SegmentRun { Start = 0, Count = 20, Edge = EdgePreset.Top, From = 0.0, To = 1.0, Depth = 0.2 }];
        device.Groups = [new SegmentGroup { Start = 0, Count = 4 }];
        device.Calibration = new SegmentCalibration { Orientation = DeviceOrientation.Horizontal };
        device.SegmentRegions = [new SegmentRegionMapping { SegmentIndex = 1, Area = new RectN(0, 0, 0.5, 0.5) }];
        device.CustomLayout = new CustomSegmentLayout
        {
            AspectRatio = 1.6,
            GridRows = 12,
            Nodes = [new CustomSegmentNode { Bounds = new RectN(0.1, 0.1, 0.2, 0.2), Part = "A" }],
        };
        device.CanvasX = 0.5;
        device.CanvasY = 0.5;
        device.CanvasScale = 1.0;
        device.CanvasRotationDeg = 0.0;

        var history = new LayoutHistory();
        history.Reset(device);

        // Replacing every property with a fresh structurally equal clone is not a change.
        var cloned = device.Clone();
        device.Runs = cloned.Runs;
        device.Groups = cloned.Groups;
        device.Calibration = cloned.Calibration;
        device.SegmentRegions = cloned.SegmentRegions;
        device.CustomLayout = cloned.CustomLayout;
        Assert.False(history.Observe(device));
        Assert.False(history.CanUndo);

        // Single-field mutations across each layout structure are detected.
        device.Runs[0].Reverse = true;
        Assert.True(history.Observe(device));

        device.Groups[0].Count = 5;
        Assert.True(history.Observe(device));

        device.Calibration.FlipVertical = true;
        Assert.True(history.Observe(device));

        device.SegmentRegions[0].Area = new RectN(0.1, 0, 0.5, 0.5);
        Assert.True(history.Observe(device));

        device.ExcludedSegments.Add(3);
        Assert.True(history.Observe(device));

        device.CustomLayout!.GridRows = 20;
        Assert.True(history.Observe(device));

        device.CanvasRotationDeg = 30.0;
        Assert.True(history.Observe(device));

        device.CanvasFlipX = true;
        Assert.True(history.Observe(device));

        device.CanvasFlipY = true;
        Assert.True(history.Observe(device));
        Assert.False(history.Observe(device));
    }

    // ---- Picking segments by number ----------------------------------------------------------------------------

    [Theory]
    [InlineData("1-6, 9", "0,1,2,3,4,5,8")]
    [InlineData("12–15", "11,12,13,14")]
    [InlineData("3 to 5", "2,3,4")]
    [InlineData("5-3", "2,3,4")]
    [InlineData(" 1 - 3; 7 ", "0,1,2,6")]
    [InlineData("9 9 1..2", "0,1,8")]
    [InlineData("20", "19")]
    public void Typed_segment_numbers_are_read_like_people_write_them(string text, string expected)
    {
        Assert.True(SegmentGroups.TryParseRanges(text, 20, out var segments, out var error), error);
        Assert.Equal(expected, string.Join(",", segments));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("21")]
    [InlineData("1-2-3")]
    [InlineData("4-")]
    public void Unreadable_segment_numbers_are_refused_with_a_reason(string text)
    {
        Assert.False(SegmentGroups.TryParseRanges(text, 20, out var segments, out var error));
        Assert.Empty(segments);
        Assert.False(string.IsNullOrWhiteSpace(error));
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

    [Fact]
    public async Task Sync_engine_handles_grouped_high_segment_device_under_capped_channel_mode()
    {
        var ct = TestContext.Current.CancellationToken;
        var replyPort = LanTransportTests.FreeUdpPort();
        using var light = new FakeGoveeLanDevice(replyPort, "H6022");
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            CommandPort = light.CommandPort,
            ScanPort = light.ScanPort,
            ListenPort = replyPort,
            UseMulticast = false,
            UseBroadcast = false,
        });

        // H6022 has 128 segments, while PtRealSegments caps active channels to GoveeBle.MaxMaskSegments (32).
        // Segments 0..15 sample the left (red) half and 16..31 sample the right (blue) half.
        var device = new DeviceConfig
        {
            Id = "lamp",
            Name = "Table Lamp 2",
            Sku = "H6022",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 128,
            LanMode = LanStreamMode.PtRealSegments,
            Runs = [new SegmentRun { Start = 0, Count = GoveeBle.MaxMaskSegments, Edge = EdgePreset.FullScreen }],
            Groups =
            [
                new SegmentGroup { Members = [0, 31] },
                new SegmentGroup { Members = [2, 29, 64] },
                new SegmentGroup { Start = 40, Count = 8 },
            ],
        };
        Assert.Equal(GoveeBle.MaxMaskSegments, device.EffectiveSegmentCount);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Color = new ColorSettings { Saturation = 1, Gamma = 1, SmoothingMs = 0, BlackThreshold = 0, SpatialBlend = 0 };
        config.Devices.Add(device);

        using var log = new MemoryLog();
        await using var engine = new SyncEngine(new SplitScreen(), new LightOutputFactory(client, null, log), log);
        var groupedSnapshot = new TaskCompletionSource<IReadOnlyList<Rgb>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aboveCapOnlySnapshot = new TaskCompletionSource<IReadOnlyList<Rgb>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingForAboveCapOnly = false;
        engine.SnapshotReady += snapshot =>
        {
            if (snapshot.Devices.Count == 1 && snapshot.Devices[0].Colors.Count == GoveeBle.MaxMaskSegments)
            {
                var colors = snapshot.Devices[0].Colors;
                if (!waitingForAboveCapOnly && colors[0].R > 40 && colors[0].B > 40 && colors[0] == colors[31])
                {
                    groupedSnapshot.TrySetResult(colors);
                }
                else if (waitingForAboveCapOnly && colors[0].R > 200 && colors[0].B < 40 && colors[31].B > 200 && colors[31].R < 40)
                {
                    aboveCapOnlySnapshot.TrySetResult(colors);
                }
            }
        };

        engine.Start(config);

        var colors = await groupedSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(GoveeBle.MaxMaskSegments, colors.Count);
        Assert.Equal(colors[0], colors[31]);
        Assert.True(colors[0].R > 40 && colors[0].B > 40, $"Expected mixed red+blue for group [0, 31], got {colors[0]}.");
        Assert.Equal(colors[2], colors[29]);
        Assert.True(colors[2].R > 40 && colors[2].B > 40, $"Expected mixed red+blue for clipped group [2, 29, 64], got {colors[2]}.");
        Assert.True(colors[1].R > 200 && colors[1].B < 40, $"Expected ungrouped left segment 1 to stay red, got {colors[1]}.");
        Assert.True(colors[30].B > 200 && colors[30].R < 40, $"Expected ungrouped right segment 30 to stay blue, got {colors[30]}.");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (light.PtRealFrames.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, ct);
        }

        Assert.NotEmpty(light.PtRealFrames);
        Assert.All(light.PtRealFrames.ToArray(), f => Assert.True(CoreTestHelpers.IsValidFrame(f)));

        // When all configured groups lie above the effective channel cap, Leaders becomes null and sync keeps updating cleanly.
        var aboveCapConfig = config.Clone();
        aboveCapConfig.Devices[0].Groups = [new SegmentGroup { Start = 40, Count = 8 }];
        waitingForAboveCapOnly = true;
        engine.UpdateConfig(aboveCapConfig);

        var ungrouped = await aboveCapOnlySnapshot.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(ungrouped[0].R > 200 && ungrouped[0].B < 40);
        Assert.True(ungrouped[31].B > 200 && ungrouped[31].R < 40);

        await engine.StopAsync();
        Assert.DoesNotContain(log.Snapshot(), e => e.Level == LogLevel.Error);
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

    [Fact]
    public async Task Shared_bind_contention_recovers_exclusive_ownership_when_other_app_exits()
    {
        // Another app holds the reply port with ReuseAddress when Sparkie starts, so Sparkie falls back to a shared bind.
        var blocker = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        blocker.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        blocker.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)blocker.LocalEndPoint!).Port;

        using var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
        var warningCount = 0;
        log.EntryAdded += entry =>
        {
            if (entry.Level == LogLevel.Warning)
            {
                Interlocked.Increment(ref warningCount);
            }
        };

        using var client = new GoveeLanClient(log, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(50),
        });
        client.Start();

        Assert.True(client.IsListenPortContested);
        Assert.False(client.ListeningForBroadcasts);
        Assert.NotNull(client.ListenWarning);
        Assert.True(client.IsListenRetryActive);
        Assert.True(client.IsSharedListenFallback);

        // Periodic retry ticks keep probing without spamming warnings while the shared blocker remains open.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.True(client.IsListenPortContested);
        Assert.False(client.ListeningForBroadcasts);
        Assert.True(client.IsListenRetryActive);
        Assert.Equal(1, Volatile.Read(ref warningCount));

        // Once the shared-bind app exits, Sparkie reclaims UDP 4002 exclusively and stops retrying.
        blocker.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested, 5000), "Sparkie never reclaimed exclusive ownership of the reply port.");
        Assert.True(client.ListeningForBroadcasts);
        Assert.Null(client.ListenWarning);
        Assert.False(client.IsListenRetryActive);

        // Exclusive ownership is confirmed: a new exclusive probe cannot bind the same port.
        using var probe = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        Assert.Throws<System.Net.Sockets.SocketException>(() => probe.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port)));
    }

    [Fact]
    public async Task Exclusive_blocker_replaced_by_shared_blocker_stays_contested_until_fully_free()
    {
        // Start with an exclusive blocker so Sparkie begins in Unavailable mode.
        var exclusiveBlocker = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        exclusiveBlocker.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)exclusiveBlocker.LocalEndPoint!).Port;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(100),
        });
        client.Start();
        Assert.True(client.IsListenPortContested);
        Assert.False(client.ListeningForBroadcasts);
        Assert.NotNull(client.ListenWarning);
        Assert.True(client.IsListenRetryActive);
        Assert.False(client.IsSharedListenFallback);

        // Replace the exclusive blocker with a shared-bind blocker before the retry tick runs.
        var sharedBlocker = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        sharedBlocker.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        exclusiveBlocker.Dispose();
        sharedBlocker.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port));

        try
        {
            // RetryListen attaches a shared fallback socket, but must stay contested and keep retrying.
            Assert.True(SpinWait.SpinUntil(() => client.IsSharedListenFallback, 5000), "Sparkie never attached the shared fallback socket.");
            await Task.Delay(250, TestContext.Current.CancellationToken);
            Assert.True(client.IsListenPortContested);
            Assert.False(client.ListeningForBroadcasts);
            Assert.NotNull(client.ListenWarning);
            Assert.True(client.IsListenRetryActive);
        }
        finally
        {
            sharedBlocker.Dispose();
        }

        // Once the shared blocker also exits, Sparkie claims exclusive ownership and clears the warning.
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested, 5000), "Sparkie never recovered exclusive ownership after shared blocker exited.");
        Assert.True(client.ListeningForBroadcasts);
        Assert.Null(client.ListenWarning);
        Assert.False(client.IsListenRetryActive);

        using var probe = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        Assert.Throws<System.Net.Sockets.SocketException>(() => probe.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port)));
    }

    [Fact]
    public async Task Reclaims_exclusive_ownership_after_reuse_address_occupier_closes_and_fires_ListenStateChanged()
    {
        var occupier = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        occupier.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        occupier.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)occupier.LocalEndPoint!).Port;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(50),
        });

        var stateChanges = 0;
        client.ListenStateChanged += () => Interlocked.Increment(ref stateChanges);

        client.Start();
        Assert.True(client.IsListenPortContested);
        Assert.False(client.ListeningForBroadcasts);
        Assert.NotNull(client.ListenWarning);
        var changesAfterStart = Volatile.Read(ref stateChanges);
        Assert.True(changesAfterStart >= 1, "Expected ListenStateChanged when contention is first detected.");

        // While the ReuseAddress occupier stays open, Sparkie keeps polling without clearing the warning.
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.True(client.IsListenPortContested);
        Assert.False(client.ListeningForBroadcasts);
        Assert.NotNull(client.ListenWarning);

        // Once the occupier exits, Sparkie upgrades from shared fallback to exclusive ownership.
        occupier.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested && client.ListeningForBroadcasts, 5000),
            "Sparkie never upgraded from shared fallback to exclusive UDP listen ownership.");
        Assert.Null(client.ListenWarning);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref stateChanges) > changesAfterStart, 5000),
            "Expected ListenStateChanged when UDP listen ownership recovered.");

        // Confirm exclusive ownership: another non-ReuseAddress bind on the same port fails.
        using var probe = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            probe.ExclusiveAddressUse = true;
        }

        Assert.Throws<System.Net.Sockets.SocketException>(() => probe.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port)));
    }

    [Fact]
    public void Contested_shared_fallback_retry_ticks_do_not_dispose_socket_or_enumerate_interfaces()
    {
        var occupier = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        occupier.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        occupier.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)occupier.LocalEndPoint!).Port;

        var createdSockets = new System.Collections.Concurrent.ConcurrentQueue<System.Net.Sockets.Socket>();
        var socketFactoryCalls = 0;
        var interfaceProviderCalls = 0;
        var retryTicks = 0;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(30),
            MaxListenRetryInterval = TimeSpan.FromMilliseconds(60),
        })
        {
            SocketFactory = () =>
            {
                Interlocked.Increment(ref socketFactoryCalls);
                var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
                createdSockets.Enqueue(s);
                return s;
            },
            InterfaceProvider = () =>
            {
                Interlocked.Increment(ref interfaceProviderCalls);
                return [(System.Net.IPAddress.Loopback, null)];
            },
            ListenRetryScheduled = _ => Interlocked.Increment(ref retryTicks),
        };

        try
        {
            client.Start();
            Assert.True(client.IsListenPortContested);
            Assert.True(client.IsSharedListenFallback);

            var socketsAfterStart = Volatile.Read(ref socketFactoryCalls);
            var interfacesAfterStart = Volatile.Read(ref interfaceProviderCalls);
            var ticksAfterStart = Volatile.Read(ref retryTicks);
            var fallbackSocket = createdSockets.Last();
            Assert.False(fallbackSocket.SafeHandle.IsClosed);

            // Wait for several background retry ticks while the ReuseAddress occupier remains open.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref retryTicks) >= ticksAfterStart + 3, 5000),
                "Expected multiple contested retry ticks to run.");

            // Also verify manual RetryListen() does not tear down the active fallback socket while contested.
            Assert.False(client.RetryListen());

            Assert.Equal(socketsAfterStart, Volatile.Read(ref socketFactoryCalls));
            Assert.Equal(interfacesAfterStart, Volatile.Read(ref interfaceProviderCalls));
            Assert.False(fallbackSocket.SafeHandle.IsClosed);
            Assert.True(client.IsSharedListenFallback);
            Assert.True(client.IsListenPortContested);
        }
        finally
        {
            occupier.Dispose();
        }

        // Once the occupier closes, Sparkie upgrades to Exclusive ownership automatically.
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested && client.ListeningForBroadcasts, 5000),
            "Sparkie did not reclaim exclusive ownership after the occupier exited.");
        Assert.False(client.IsListenRetryActive);
        Assert.Null(client.ListenWarning);
    }

    [Fact]
    public void RetryListen_regression_does_not_dispose_shared_fallback_while_another_listener_holds_port()
    {
        using var occupier = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        occupier.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        occupier.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)occupier.LocalEndPoint!).Port;

        var createdSockets = new List<System.Net.Sockets.Socket>();
        var listenerCount = 2;
        var interfaceCalls = 0;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromSeconds(30),
        })
        {
            SocketFactory = () =>
            {
                var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
                createdSockets.Add(s);
                return s;
            },
            InterfaceProvider = () =>
            {
                Interlocked.Increment(ref interfaceCalls);
                return [(System.Net.IPAddress.Loopback, null)];
            },
            UdpListenerCounter = _ => Volatile.Read(ref listenerCount),
        };

        client.Start();
        Assert.True(client.IsSharedListenFallback);
        var fallbackSocket = createdSockets[^1];
        var socketsAfterStart = createdSockets.Count;
        var interfacesAfterStart = Volatile.Read(ref interfaceCalls);

        // Regression check: RetryListen must NOT dispose the active SharedFallback socket while listenerCount > 1.
        Assert.False(client.RetryListen());
        Assert.False(fallbackSocket.SafeHandle.IsClosed);
        Assert.Equal(socketsAfterStart, createdSockets.Count);
        Assert.Equal(interfacesAfterStart, Volatile.Read(ref interfaceCalls));

        // Once only Sparkie remains bound, RetryListen releases the fallback socket and claims Exclusive ownership.
        occupier.Dispose();
        Volatile.Write(ref listenerCount, 1);
        Assert.True(client.RetryListen());
        Assert.True(fallbackSocket.SafeHandle.IsClosed);
        Assert.True(client.ListeningForBroadcasts);
        Assert.False(client.IsListenPortContested);
        Assert.False(client.IsListenRetryActive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetryListen_falls_back_to_teardown_probe_when_listener_inspection_throws(bool throwNetworkInfo)
    {
        var occupier = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        occupier.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        occupier.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)occupier.LocalEndPoint!).Port;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(40),
            MaxListenRetryInterval = TimeSpan.FromMilliseconds(120),
        })
        {
            UdpListenerCounter = _ => throw (throwNetworkInfo
                ? new System.Net.NetworkInformation.NetworkInformationException()
                : new PlatformNotSupportedException()),
        };

        client.Start();
        Assert.True(client.IsSharedListenFallback);
        Assert.True(client.IsListenPortContested);

        // Still contested while occupier is open.
        Assert.False(client.RetryListen());
        Assert.True(client.IsSharedListenFallback);
        Assert.True(client.IsListenPortContested);

        // Once occupier exits, fallback teardown-and-probe recovers Exclusive ownership.
        occupier.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested && client.ListeningForBroadcasts, 5000),
            "Fallback teardown-and-probe failed to recover exclusive ownership.");
        Assert.False(client.IsListenRetryActive);
    }

    [Fact]
    public void Retry_backoff_doubles_up_to_max_interval_resets_on_manual_retry_network_change_and_stops_when_exclusive()
    {
        var occupier = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        occupier.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        occupier.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)occupier.LocalEndPoint!).Port;

        var scheduledDelays = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
        var listenerCount = 2;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(30),
            MaxListenRetryInterval = TimeSpan.FromMilliseconds(100),
        })
        {
            UdpListenerCounter = _ => Volatile.Read(ref listenerCount),
            ListenRetryScheduled = d => scheduledDelays.Enqueue(d),
        };

        try
        {
            client.Start();

            // Wait for 4 scheduled delays: 30ms -> 60ms -> 100ms -> 100ms.
            Assert.True(SpinWait.SpinUntil(() => scheduledDelays.Count >= 4, 5000),
                $"Expected at least 4 scheduled retry delays, got {scheduledDelays.Count}.");

            var firstFour = scheduledDelays.ToArray().Take(4).ToArray();
            Assert.Equal(
                [
                    TimeSpan.FromMilliseconds(30),
                    TimeSpan.FromMilliseconds(60),
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromMilliseconds(100),
                ],
                firstFour);

            // Manual UI RetryListen() resets backoff back to ListenRetryInterval (30ms).
            while (scheduledDelays.TryDequeue(out _))
            {
            }

            Assert.False(client.RetryListen());
            Assert.True(scheduledDelays.TryDequeue(out var afterManualRetry));
            Assert.Equal(TimeSpan.FromMilliseconds(30), afterManualRetry);

            // Let backoff advance to 60ms, then trigger NetworkAddressChanged and verify reset to 30ms.
            Assert.True(SpinWait.SpinUntil(() => scheduledDelays.Any(d => d >= TimeSpan.FromMilliseconds(60)), 5000),
                "Expected backoff to advance after manual retry.");
            while (scheduledDelays.TryDequeue(out _))
            {
            }

            client.HandleNetworkAddressChanged();
            Assert.True(scheduledDelays.TryDequeue(out var afterNetworkChange));
            Assert.Equal(TimeSpan.FromMilliseconds(30), afterNetworkChange);
        }
        finally
        {
            occupier.Dispose();
        }

        // Release contention and verify retries stop once Exclusive ownership is claimed.
        Volatile.Write(ref listenerCount, 1);
        Assert.True(SpinWait.SpinUntil(() => !client.IsListenPortContested && client.ListeningForBroadcasts, 5000),
            "Sparkie never claimed exclusive ownership.");
        Assert.False(client.IsListenRetryActive);
        var countAfterExclusive = scheduledDelays.Count;
        Thread.Sleep(150);
        Assert.Equal(countAfterExclusive, scheduledDelays.Count);
    }

    [Fact]
    public void Retry_backoff_resets_when_bind_mode_changes_from_unavailable_to_shared_fallback()
    {
        var exclusiveBlocker = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        {
            ExclusiveAddressUse = true,
        };
        exclusiveBlocker.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var port = ((System.Net.IPEndPoint)exclusiveBlocker.LocalEndPoint!).Port;

        var scheduledDelays = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = port,
            UseMulticast = false,
            UseBroadcast = false,
            ListenRetryInterval = TimeSpan.FromMilliseconds(30),
            MaxListenRetryInterval = TimeSpan.FromMilliseconds(120),
        })
        {
            ListenRetryScheduled = d => scheduledDelays.Enqueue(d),
        };

        client.Start();
        Assert.False(client.IsSharedListenFallback);

        // Wait until backoff has advanced past the initial 30ms interval.
        Assert.True(SpinWait.SpinUntil(() => scheduledDelays.Any(d => d >= TimeSpan.FromMilliseconds(60)), 5000),
            "Expected backoff to advance while port is unavailable.");

        // Swap exclusive blocker for a shared blocker so bind mode transitions Unavailable -> SharedFallback.
        using var sharedBlocker = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        sharedBlocker.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        while (scheduledDelays.TryDequeue(out _))
        {
        }

        exclusiveBlocker.Dispose();
        sharedBlocker.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port));

        Assert.True(SpinWait.SpinUntil(() => client.IsSharedListenFallback && !scheduledDelays.IsEmpty, 5000),
            "Sparkie never transitioned to SharedFallback and scheduled the reset retry.");
        Assert.Contains(TimeSpan.FromMilliseconds(30), scheduledDelays.ToArray());
    }

    [Fact]
    public async Task JoinMulticastGroups_runs_outside_start_gate_so_concurrent_RefreshMulticast_and_Scan_do_not_block()
    {
        using var enteredStartJoin = new ManualResetEventSlim(false);
        using var releaseStartJoin = new ManualResetEventSlim(false);
        var providerCalls = 0;

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = 0,
            ScanPort = 0,
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            InterfaceProvider = () =>
            {
                if (Interlocked.Increment(ref providerCalls) == 1)
                {
                    enteredStartJoin.Set();
                    releaseStartJoin.Wait(TimeSpan.FromSeconds(10));
                }

                return [(System.Net.IPAddress.Loopback, null)];
            },
        };

        var ct = TestContext.Current.CancellationToken;
        var startTask = Task.Run(() => client.Start(), ct);
        try
        {
            Assert.True(enteredStartJoin.Wait(TimeSpan.FromSeconds(5), ct), "Start never entered JoinMulticastGroups.");

            // While Start() is blocked inside JoinMulticastGroups, RefreshMulticast (needs _startGate)
            // and Scan (needs Start() -> _startGate and _scanSendGate) must complete without blocking.
            var refreshTask = Task.Run(() => client.RefreshMulticast(), ct);
            var scanTask = Task.Run(() => client.Scan(), ct);

            await Task.WhenAll(refreshTask, scanTask).WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.False(startTask.IsCompleted, "Start's JoinMulticastGroups should still be blocked on releaseStartJoin.");
            Assert.True(client.ScanCount >= 1);
        }
        finally
        {
            releaseStartJoin.Set();
            await startTask;
        }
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

    [Theory]
    [InlineData(255, 0, 0)]
    [InlineData(0, 255, 0)]
    [InlineData(255, 255, 0)]
    [InlineData(255, 0, 255)]
    [InlineData(0, 255, 255)]
    public void EyeComfortDamping_fade_to_black_preserves_hue_line_with_zero_off_channel_bleed(byte r, byte g, byte b)
    {
        var start = new Rgb(r, g, b);
        var settings = Blend(smoothingMs: 200, deadband: 0f);
        settings.EyeComfortDamping = true;

        var processor = new ColorProcessor();
        var output = new Rgb[1];

        // Start settled on the pure primary or secondary colour.
        processor.Process([start], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        Assert.Equal(start, output[0]);

        for (var frame = 0; frame < 180; frame++)
        {
            processor.Process([Rgb.Black], output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
            var c = output[0];

            if (r == 0) Assert.Equal(0, c.R);
            if (g == 0) Assert.Equal(0, c.G);
            if (b == 0) Assert.Equal(0, c.B);
        }

        Assert.Equal(Rgb.Black, output[0]);
        Assert.True(processor.IsSettled);
    }

    [Fact]
    public void EyeComfortDamping_settles_cleanly_on_mid_fade_reversal()
    {
        var settings = Blend(smoothingMs: 200, deadband: 0f);
        settings.EyeComfortDamping = true;

        var processor = new ColorProcessor();
        var output = new Rgb[2];
        Rgb[] start = [new(255, 0, 0), new(0, 255, 255)];
        Rgb[] blacks = [Rgb.Black, Rgb.Black];
        Rgb[] reversed = [new(0, 255, 0), new(255, 0, 255)];

        processor.Process(start, output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);

        // Fade partway toward black, then reverse to vivid targets.
        for (var i = 0; i < 15; i++)
        {
            processor.Process(blacks, output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.False(processor.IsSettled);

        for (var i = 0; i < 240; i++)
        {
            processor.Process(reversed, output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.Equal(reversed, output);
        Assert.True(processor.IsSettled);

        // Now fade cleanly to black and verify full settling.
        for (var i = 0; i < 240; i++)
        {
            processor.Process(blacks, output, settings, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        Assert.Equal(blacks, output);
        Assert.True(processor.IsSettled);
    }

    [Fact]
    public void EyeComfortDamping_keeps_fast_chroma_on_constant_lightness_shift()
    {
        var comfort = Blend(smoothingMs: 250, deadband: 0f);
        comfort.EyeComfortDamping = true;
        var raw = Blend(smoothingMs: 250, deadband: 0f);
        raw.EyeComfortDamping = false;

        // Two vivid colours with matching OKLab lightness (both L ≈ 0.63).
        var from = new Rgb(255, 0, 0);
        var to = new Rgb(0, 145, 255);

        var comfortProc = new ColorProcessor();
        var rawProc = new ColorProcessor();
        var comfortOut = new Rgb[1];
        var rawOut = new Rgb[1];

        comfortProc.Process([from], comfortOut, comfort, DeviceColorAdjust.Neutral, 1 / 60.0);
        rawProc.Process([from], rawOut, raw, DeviceColorAdjust.Neutral, 1 / 60.0);

        for (var i = 0; i < 10; i++)
        {
            comfortProc.Process([to], comfortOut, comfort, DeviceColorAdjust.Neutral, 1 / 60.0);
            rawProc.Process([to], rawOut, raw, DeviceColorAdjust.Neutral, 1 / 60.0);
        }

        // Faster 1.25x chroma omega means the comfort blend moves closer to the new hue than uniform 1.0x damping.
        var toLab = OkLab.FromSrgb(new System.Numerics.Vector3(to.R / 255f, to.G / 255f, to.B / 255f));
        var comfortLab = OkLab.FromSrgb(new System.Numerics.Vector3(comfortOut[0].R / 255f, comfortOut[0].G / 255f, comfortOut[0].B / 255f));
        var rawLab = OkLab.FromSrgb(new System.Numerics.Vector3(rawOut[0].R / 255f, rawOut[0].G / 255f, rawOut[0].B / 255f));
        var comfortAbDist = System.Numerics.Vector2.Distance(
            new System.Numerics.Vector2(comfortLab.Y, comfortLab.Z),
            new System.Numerics.Vector2(toLab.Y, toLab.Z));
        var rawAbDist = System.Numerics.Vector2.Distance(
            new System.Numerics.Vector2(rawLab.Y, rawLab.Z),
            new System.Numerics.Vector2(toLab.Y, toLab.Z));

        Assert.True(comfortAbDist < rawAbDist, $"Expected comfort chroma distance {comfortAbDist:0.0000} < raw {rawAbDist:0.0000}");
    }
}

using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.Core.Tests;

public class GeometryAndCalibrationTests
{
    [Fact]
    public void ModelCatalog_AllSkus_ProduceValidNonOverlappingLayoutsMatchingEffectiveCount()
    {
        Assert.Equal(49, ModelCatalog.All.Count);

        foreach (var info in ModelCatalog.All)
        {
            var transport = info.LanMode is not null ? TransportKind.Lan : TransportKind.Ble;
            var device = new DeviceConfig { Sku = info.Sku, Name = info.Name, Transport = transport };
            ModelCatalog.ApplyDefaults(device);
            if (info.Sku == "H6056")
            {
                device.SegmentCount = 12;
            }

            var layout = DeviceGeometryBuilder.Build(device);
            var expectedCount = device.EffectiveSegmentCount;
            Assert.Equal(expectedCount, layout.Nodes.Count);
            Assert.NotEqual(DeviceShapeKind.Auto, layout.Shape);
            Assert.True(layout.AspectRatio > 0);
            Assert.NotEmpty(layout.PartHeaders);
            AssertValidNormalizedNonOverlappingNodes(layout);
        }
    }

    [Fact]
    public void UserHardwareSkus_MatchExpectedPhysicalShapesAndCounts()
    {
        // H6054 Flow Pro Light Bars: 12 segments in 2 columns of 6
        var h6054 = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h6054);
        Assert.Equal(12, h6054.SegmentCount);
        var h6054Layout = DeviceGeometryBuilder.Build(h6054);
        Assert.Equal(DeviceShapeKind.DualLightBars, h6054Layout.Shape);
        Assert.Equal(12, h6054Layout.Nodes.Count);
        Assert.Equal(["Left Bar", "Right Bar"], h6054Layout.PartHeaders);
        Assert.Equal(6, h6054Layout.Nodes.Count(n => n.PartLabel == "Left Bar"));
        Assert.Equal(6, h6054Layout.Nodes.Count(n => n.PartLabel == "Right Bar"));
        Assert.All(h6054Layout.Nodes.Take(6), n => Assert.True(n.Bounds.X + n.Bounds.W < 0.5));
        Assert.All(h6054Layout.Nodes.Skip(6), n => Assert.True(n.Bounds.X > 0.5));

        // H6199 DreamView T1: 15 segments in TV perimeter (3 left, 5 top, 3 right, 4 bottom)
        var h6199 = new DeviceConfig { Sku = "H6199", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h6199);
        var h6199Layout = DeviceGeometryBuilder.Build(h6199);
        Assert.Equal(DeviceShapeKind.TvPerimeter, h6199Layout.Shape);
        Assert.Equal(15, h6199Layout.Nodes.Count);
        Assert.Equal(3, h6199Layout.Nodes.Count(n => n.PartLabel == "Left"));
        Assert.Equal(5, h6199Layout.Nodes.Count(n => n.PartLabel == "Top"));
        Assert.Equal(3, h6199Layout.Nodes.Count(n => n.PartLabel == "Right"));
        Assert.Equal(4, h6199Layout.Nodes.Count(n => n.PartLabel == "Bottom"));

        // H617C: 15-segment LED strip
        var h617c = new DeviceConfig { Sku = "H617C", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h617c);
        var h617cLayout = DeviceGeometryBuilder.Build(h617c);
        Assert.Equal(DeviceShapeKind.LedStrip, h617cLayout.Shape);
        Assert.Equal(15, h617cLayout.Nodes.Count);

        // H6022 Table Lamp 2: transport-aware defaults (15 on BLE, 132 on LAN)
        var h6022Ble = new DeviceConfig { Sku = "H6022", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h6022Ble);
        Assert.Equal(15, h6022Ble.SegmentCount);
        Assert.Equal(BleStreamMode.Segments, h6022Ble.BleMode);
        var h6022BleLayout = DeviceGeometryBuilder.Build(h6022Ble);
        Assert.Equal(DeviceShapeKind.TableLamp, h6022BleLayout.Shape);
        Assert.Equal(15, h6022BleLayout.Nodes.Count);

        var h6022Lan = new DeviceConfig { Sku = "H6022", Transport = TransportKind.Lan };
        ModelCatalog.ApplyDefaults(h6022Lan);
        Assert.Equal(132, h6022Lan.SegmentCount);
        var h6022LanLayout = DeviceGeometryBuilder.Build(h6022Lan);
        Assert.Equal(DeviceShapeKind.TableLamp, h6022LanLayout.Shape);
        Assert.Equal(132, h6022LanLayout.Nodes.Count);
        AssertValidNormalizedNonOverlappingNodes(h6022LanLayout);

        // H6008: 1-segment smart bulb
        var h6008 = new DeviceConfig { Sku = "H6008", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h6008);
        var h6008Layout = DeviceGeometryBuilder.Build(h6008);
        Assert.Equal(DeviceShapeKind.Bulb, h6008Layout.Shape);
        var bulbNode = Assert.Single(h6008Layout.Nodes);
        Assert.Equal(SegmentPrimitive.BulbDome, bulbNode.Primitive);

        // H6069: 20-panel cluster (5 cols x 4 rows)
        var h6069 = new DeviceConfig { Sku = "H6069", Transport = TransportKind.Lan };
        ModelCatalog.ApplyDefaults(h6069);
        var h6069Layout = DeviceGeometryBuilder.Build(h6069);
        Assert.Equal(DeviceShapeKind.PanelCluster, h6069Layout.Shape);
        Assert.Equal(20, h6069Layout.Nodes.Count);
        Assert.All(h6069Layout.Nodes, n => Assert.Equal(SegmentPrimitive.PanelTile, n.Primitive));
        Assert.Equal(4, h6069Layout.Nodes.Select(n => Math.Round(n.Bounds.Y, 4)).Distinct().Count());
        Assert.Equal(5, h6069Layout.Nodes.Select(n => Math.Round(n.Bounds.X, 4)).Distinct().Count());

        // H70B1: 20 vertical curtain strands, rotatable to horizontal rows
        var h70b1 = new DeviceConfig { Sku = "H70B1", Transport = TransportKind.Lan };
        ModelCatalog.ApplyDefaults(h70b1);
        var h70b1Vert = DeviceGeometryBuilder.Build(h70b1);
        Assert.Equal(DeviceShapeKind.CurtainGrid, h70b1Vert.Shape);
        Assert.Equal(20, h70b1Vert.Nodes.Count);
        Assert.True(h70b1Vert.Nodes[0].Bounds.H > h70b1Vert.Nodes[0].Bounds.W);
        h70b1.Calibration.Orientation = DeviceOrientation.Horizontal;
        var h70b1Horiz = DeviceGeometryBuilder.Build(h70b1);
        Assert.True(h70b1Horiz.Nodes[0].Bounds.W > h70b1Horiz.Nodes[0].Bounds.H);

        // H617C vs short LedStrip (<=10 single row vs >10 two-row U-fold)
        var shortStrip = new DeviceConfig { Sku = "H617C", Transport = TransportKind.Ble, SegmentCount = 8 };
        var shortStripLayout = DeviceGeometryBuilder.Build(shortStrip);
        Assert.Single(shortStripLayout.Nodes.Select(n => Math.Round(n.Bounds.Y, 4)).Distinct());
        Assert.Equal(2, h617cLayout.Nodes.Select(n => Math.Round(n.Bounds.Y, 4)).Distinct().Count());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(15)]
    [InlineData(25)]
    public void ArbitraryAndOddSegmentCounts_ProduceExactNonOverlappingNodesAcrossShapes(int count)
    {
        string[] skus = ["H6054", "H6199", "H617C", "H6022", "H6072", "H70B1", "H6069", "H6008", "H6159"];
        foreach (var sku in skus)
        {
            var device = new DeviceConfig
            {
                Sku = sku,
                Transport = TransportKind.Lan,
                LanMode = LanStreamMode.Razer,
                SegmentCount = count,
            };

            var layout = DeviceGeometryBuilder.Build(device);
            Assert.Equal(count, layout.Nodes.Count);
            AssertValidNormalizedNonOverlappingNodes(layout);
        }
    }

    [Fact]
    public void UnknownSku_DerivesShapeFromNameAndRuns_AndRespectsSingleColorEffectiveCount()
    {
        var bulb = new DeviceConfig { Sku = "CUSTOM", Name = "Desk Bulb", SegmentCount = 5, Transport = TransportKind.Ble, BleMode = BleStreamMode.SingleColorAlt };
        var bulbLayout = DeviceGeometryBuilder.Build(bulb);
        Assert.Equal(DeviceShapeKind.Bulb, bulbLayout.Shape);
        Assert.Single(bulbLayout.Nodes);

        var bars = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 10,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 5, Edge = EdgePreset.Left },
                new SegmentRun { Start = 5, Count = 5, Edge = EdgePreset.Right },
            ],
        };
        Assert.Equal(DeviceShapeKind.DualLightBars, DeviceGeometryBuilder.Build(bars).Shape);

        // H617C strip wrapped around 3+ edges upgrades to TvPerimeter layout
        var wrappedStrip = new DeviceConfig
        {
            Sku = "H617C",
            Transport = TransportKind.Ble,
            SegmentCount = 15,
            Runs = LayoutBuilder.Perimeter(3, 5, 3, 4, StartCorner.BottomLeft, clockwise: true),
        };
        Assert.Equal(DeviceShapeKind.TvPerimeter, DeviceGeometryBuilder.Build(wrappedStrip).Shape);
    }

    [Fact]
    public void EdgeTallying_OpposingEdgesAndPerimeter_RejectUncoveredAndNonCardinalRuns()
    {
        // Top + Bottom opposing runs infer DualLightBars
        var topBottomBars = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 6,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 3, Edge = EdgePreset.Top },
                new SegmentRun { Start = 3, Count = 3, Edge = EdgePreset.Bottom },
            ],
        };
        Assert.Equal(DeviceShapeKind.DualLightBars, DeviceGeometryBuilder.Build(topBottomBars).Shape);

        // Uncovered segment prevents DualLightBars inference
        var uncoveredBars = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 6,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.Left },
                new SegmentRun { Start = 3, Count = 3, Edge = EdgePreset.Right },
            ],
        };
        Assert.Equal(DeviceShapeKind.LedStrip, DeviceGeometryBuilder.Build(uncoveredBars).Shape);

        // Non-cardinal edge prevents DualLightBars and TvPerimeter inference
        var nonCardinal = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 9,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 3, Edge = EdgePreset.Left },
                new SegmentRun { Start = 3, Count = 3, Edge = EdgePreset.Top },
                new SegmentRun { Start = 6, Count = 3, Edge = EdgePreset.Center },
            ],
        };
        Assert.Equal(DeviceShapeKind.LedStrip, DeviceGeometryBuilder.Build(nonCardinal).Shape);

        // Three distinct cardinal sides covering all segments infer TvPerimeter with matching side counts
        var threeSidePerimeter = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 10,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.Left },
                new SegmentRun { Start = 2, Count = 5, Edge = EdgePreset.Top },
                new SegmentRun { Start = 7, Count = 3, Edge = EdgePreset.Right },
            ],
        };
        var perimeterLayout = DeviceGeometryBuilder.Build(threeSidePerimeter);
        Assert.Equal(DeviceShapeKind.TvPerimeter, perimeterLayout.Shape);
        Assert.Equal(2, perimeterLayout.Nodes.Count(n => n.PartLabel == "Left"));
        Assert.Equal(5, perimeterLayout.Nodes.Count(n => n.PartLabel == "Top"));
        Assert.Equal(3, perimeterLayout.Nodes.Count(n => n.PartLabel == "Right"));
        Assert.Equal(0, perimeterLayout.Nodes.Count(n => n.PartLabel == "Bottom"));

        // Uncovered segment in 3-side runs rejects TvPerimeter
        var uncoveredPerimeter = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 10,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.Left },
                new SegmentRun { Start = 2, Count = 4, Edge = EdgePreset.Top },
                new SegmentRun { Start = 7, Count = 3, Edge = EdgePreset.Right },
            ],
        };
        Assert.Equal(DeviceShapeKind.LedStrip, DeviceGeometryBuilder.Build(uncoveredPerimeter).Shape);

        // Three runs on only two distinct opposing sides resolve to DualLightBars, not TvPerimeter
        var threeRunsTwoSides = new DeviceConfig
        {
            Sku = "UNKNOWN1",
            Transport = TransportKind.Lan,
            SegmentCount = 6,
            Runs =
            [
                new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.Left },
                new SegmentRun { Start = 2, Count = 2, Edge = EdgePreset.Left },
                new SegmentRun { Start = 4, Count = 2, Edge = EdgePreset.Right },
            ],
        };
        Assert.Equal(DeviceShapeKind.DualLightBars, DeviceGeometryBuilder.Build(threeRunsTwoSides).Shape);
    }

    [Fact]
    public void ApplyFlip_FlagFallbackAndInvalidBijection_UpdatesFlagsAndResolvesDeterministically()
    {
        var device = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble, SegmentCount = 12 };
        var layout = DeviceGeometryBuilder.Build(device);
        var cal = device.Calibration;

        Assert.Throws<ArgumentNullException>(() => cal.ApplyFlipHorizontal(null!));
        Assert.Throws<ArgumentNullException>(() => cal.ApplyFlipVertical(null!));

        // Flag-based horizontal flip toggles FlipHorizontal and clears any invalid VisualToHardware
        cal.VisualToHardware = [0, 0, 1];
        var flippedH = cal.ApplyFlipHorizontal(layout);
        Assert.Null(cal.VisualToHardware);
        Assert.True(cal.FlipHorizontal);
        Assert.False(cal.FlipVertical);
        Assert.Equal([6, 7, 8, 9, 10, 11, 0, 1, 2, 3, 4, 5], flippedH);

        // Flag-based vertical flip toggles FlipVertical without clearing FlipHorizontal
        var flippedBoth = cal.ApplyFlipVertical(layout);
        Assert.True(cal.FlipHorizontal);
        Assert.True(cal.FlipVertical);
        Assert.Equal([11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0], flippedBoth);

        // Toggling both back restores identity
        cal.ApplyFlipHorizontal(layout);
        var backToIdentity = cal.ApplyFlipVertical(layout);
        Assert.False(cal.FlipHorizontal);
        Assert.False(cal.FlipVertical);
        Assert.Equal(Enumerable.Range(0, 12).ToArray(), backToIdentity);
    }

    [Fact]
    public void FlipsAndReverses_DoNotMutateVisualNodeBounds()
    {
        var baseDevice = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble, SegmentCount = 12 };
        var baseLayout = DeviceGeometryBuilder.Build(baseDevice);

        var transformed = baseDevice.Clone();
        transformed.Calibration.FlipHorizontal = true;
        transformed.Calibration.FlipVertical = true;
        transformed.Calibration.Reversed = true;
        var transformedLayout = DeviceGeometryBuilder.Build(transformed);

        Assert.Equal(baseLayout.Nodes, transformedLayout.Nodes);
    }

    [Fact]
    public void DualLightBars_CalibrationTransforms_RemapDeterministically()
    {
        var device = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble, SegmentCount = 12 };
        var layout = DeviceGeometryBuilder.Build(device);
        var cal = device.Calibration;

        // Identity
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], cal.ResolveVisualToHardware(layout));

        // FlipHorizontal swaps Left Bar <-> Right Bar preserving top-to-bottom within each bar
        cal.FlipHorizontal = true;
        Assert.Equal([6, 7, 8, 9, 10, 11, 0, 1, 2, 3, 4, 5], cal.ResolveVisualToHardware(layout));

        // FlipVertical also reverses top <-> bottom within each bar (equals 180° rotation)
        cal.FlipVertical = true;
        var bothFlips = cal.ResolveVisualToHardware(layout);
        Assert.Equal([11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0], bothFlips);

        var rot180 = new SegmentCalibration { Orientation = DeviceOrientation.Rotated180 };
        Assert.Equal(bothFlips, rot180.ResolveVisualToHardware(layout));

        // Resolved mapping is always a valid bijection
        Assert.True(SegmentCalibration.IsValidBijection(bothFlips, 12));
    }

    [Fact]
    public void Rotate90_CyclesOrientationAndGeometryCleanly_BeforeAndAfterInteractiveCalibration()
    {
        var device = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble, SegmentCount = 12 };

        // Before interactive calibration (flag-based)
        var step0 = device.Calibration.ResolveVisualToHardware(DeviceGeometryBuilder.Build(device));
        Assert.Equal(DeviceOrientation.Default, device.Calibration.Orientation);

        device.Calibration.ApplyRotate90(DeviceGeometryBuilder.Build(device));
        Assert.Equal(DeviceOrientation.Rotated90, device.Calibration.Orientation);
        var horizLayout = DeviceGeometryBuilder.Build(device);
        Assert.Equal(["Top Bar", "Bottom Bar"], horizLayout.PartHeaders);

        device.Calibration.ApplyRotate90(horizLayout);
        Assert.Equal(DeviceOrientation.Rotated180, device.Calibration.Orientation);

        device.Calibration.ApplyRotate90(DeviceGeometryBuilder.Build(device));
        Assert.Equal(DeviceOrientation.Rotated270, device.Calibration.Orientation);

        device.Calibration.ApplyRotate90(DeviceGeometryBuilder.Build(device));
        Assert.Equal(DeviceOrientation.Default, device.Calibration.Orientation);
        Assert.Equal(step0, device.Calibration.ResolveVisualToHardware(DeviceGeometryBuilder.Build(device)));

        // After interactive calibration (explicit VisualToHardware permutation)
        List<int> custom = [11, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 0];
        device.Calibration.VisualToHardware = [.. custom];

        for (var i = 0; i < 4; i++)
        {
            var layout = DeviceGeometryBuilder.Build(device);
            var map = device.Calibration.ApplyRotate90(layout);
            AssertValidBijection(map, 12);
        }

        Assert.Equal(DeviceOrientation.Default, device.Calibration.Orientation);
        Assert.Equal(custom, device.Calibration.ResolveVisualToHardware(DeviceGeometryBuilder.Build(device)));
    }

    [Fact]
    public void QuickTransforms_WorkAfterInteractiveCalibration_AndAlwaysYieldBijections()
    {
        var device = new DeviceConfig { Sku = "H6199", Transport = TransportKind.Ble, SegmentCount = 15 };
        var layout = DeviceGeometryBuilder.Build(device);

        // Non-trivial custom permutation from interactive calibration
        var custom = Enumerable.Range(0, 15).Reverse().ToList();
        (custom[0], custom[4]) = (custom[4], custom[0]);
        device.Calibration.VisualToHardware = [.. custom];

        var flippedH = device.Calibration.ApplyFlipHorizontal(layout);
        AssertValidBijection(flippedH, 15);
        // Flipping twice returns to custom
        var flippedH2 = device.Calibration.ApplyFlipHorizontal(layout);
        Assert.Equal(custom, flippedH2);

        var flippedV = device.Calibration.ApplyFlipVertical(layout);
        AssertValidBijection(flippedV, 15);
        var flippedV2 = device.Calibration.ApplyFlipVertical(layout);
        Assert.Equal(custom, flippedV2);

        var reversed = device.Calibration.ApplyReverse(layout);
        AssertValidBijection(reversed, 15);
        var reversed2 = device.Calibration.ApplyReverse(layout);
        Assert.Equal(custom, reversed2);
    }

    [Fact]
    public void InvalidVisualToHardware_FallsBackGracefullyToTransforms()
    {
        var device = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble, SegmentCount = 12 };
        var layout = DeviceGeometryBuilder.Build(device);

        // Wrong length + duplicate values
        device.Calibration.Reversed = true;
        device.Calibration.VisualToHardware = [0, 0, 1];
        var resolved = device.Calibration.ResolveVisualToHardware(layout);
        AssertValidBijection(resolved, 12);
        Assert.Equal(Enumerable.Range(0, 12).Reverse().ToArray(), resolved);

        // Out-of-range value with matching length
        device.Calibration.VisualToHardware = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 99];
        resolved = device.Calibration.ResolveVisualToHardware(layout);
        AssertValidBijection(resolved, 12);
        Assert.Equal(Enumerable.Range(0, 12).Reverse().ToArray(), resolved);
    }

    [Fact]
    public void SegmentRegions_AndResolveVisualZones_OverlayAndClampPerVisualSegment()
    {
        var device = new DeviceConfig
        {
            Sku = "H6054",
            SegmentCount = 6,
            Runs = [LayoutBuilder.EdgeRun(EdgePreset.Left, 6)],
            SegmentRegions =
            [
                new SegmentRegionMapping { SegmentIndex = 2, Area = new RectN(0.5, 0.25, 0.8, 0.5) }, // W clamps to 0.5
                new SegmentRegionMapping { SegmentIndex = 99, Area = RectN.Full }, // ignored
            ],
        };

        var zones = LayoutBuilder.ResolveVisualZones(device);
        Assert.Equal(6, zones.Length);
        Assert.Equal(new RectN(0, 0, 0.2, 1.0 / 6.0), zones[0]);
        Assert.Equal(new RectN(0.5, 0.25, 0.5, 0.5), zones[2]);

        var clone = device.Clone();
        clone.SegmentRegions[0].Area = new RectN(0.1, 0.1, 0.1, 0.1);
        clone.Calibration.VisualToHardware = [5, 4, 3, 2, 1, 0];
        Assert.Equal(new RectN(0.5, 0.25, 0.8, 0.5), device.SegmentRegions[0].Area);
        Assert.Null(device.Calibration.VisualToHardware);
    }

    [Fact]
    public void ResolveVisualZones_WithOverlapAndEdgeInset_HandlesMultiSegmentAndOverrides()
    {
        Assert.Throws<ArgumentNullException>(() => LayoutBuilder.ResolveVisualZones(null!));

        var run = new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Top, Depth = 0.2 };
        var device = new DeviceConfig
        {
            Sku = "H6054",
            SegmentCount = 4,
            Runs = [run],
        };

        // Default and explicit zero parameters produce identical zones matching ZoneAt(i, 0, 0)
        var defaultZones = LayoutBuilder.ResolveVisualZones(device);
        var zeroZones = LayoutBuilder.ResolveVisualZones(device, overlap: 0, edgeInset: 0);
        Assert.Equal(defaultZones, zeroZones);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(run.ZoneAt(i, overlap: 0, edgeInset: 0), defaultZones[i]);
        }

        // Non-zero overlap and edgeInset forward to SegmentRun.ZoneAt(int, double, double)
        const double overlap = 0.25;
        const double edgeInset = 0.05;
        var insetZones = LayoutBuilder.ResolveVisualZones(device, overlap, edgeInset);
        Assert.Equal(4, insetZones.Length);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(run.ZoneAt(i, overlap, edgeInset), insetZones[i]);
        }

        // SegmentRegions overrides still take precedence and clamp even with non-zero overlap/edgeInset
        device.SegmentRegions =
        [
            new SegmentRegionMapping { SegmentIndex = 1, Area = new RectN(0.6, 0.2, 0.8, 0.4) },
        ];
        var overriddenZones = LayoutBuilder.ResolveVisualZones(device, overlap, edgeInset);
        Assert.Equal(run.ZoneAt(0, overlap, edgeInset), overriddenZones[0]);
        Assert.Equal(new RectN(0.6, 0.2, 0.4, 0.4), overriddenZones[1]);
        Assert.Equal(run.ZoneAt(2, overlap, edgeInset), overriddenZones[2]);
        Assert.Equal(run.ZoneAt(3, overlap, edgeInset), overriddenZones[3]);
    }

    [Fact]
    public void ResolveVisualZones_WithOverlapAndEdgeInset_HandlesSingleSegmentAndOverride()
    {
        var run = new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen };
        var device = new DeviceConfig
        {
            Sku = "H6008",
            SegmentCount = 1,
            Runs = [run],
        };

        var defaultZones = LayoutBuilder.ResolveVisualZones(device);
        var zeroZones = LayoutBuilder.ResolveVisualZones(device, overlap: 0, edgeInset: 0);
        Assert.Equal(defaultZones, zeroZones);
        Assert.Equal(run.ZoneAt(0, overlap: 0, edgeInset: 0), Assert.Single(defaultZones));

        const double overlap = 0.2;
        const double edgeInset = 0.05;
        var insetZones = LayoutBuilder.ResolveVisualZones(device, overlap, edgeInset);
        var singleInset = Assert.Single(insetZones)!.Value;
        Assert.Equal(run.ZoneAt(0, overlap, edgeInset), singleInset);
        Assert.Equal(0.05, singleInset.X, 6);
        Assert.Equal(0.05, singleInset.Y, 6);
        Assert.Equal(0.9, singleInset.W, 6);
        Assert.Equal(0.9, singleInset.H, 6);

        // Single-segment SegmentIndex == 0 override takes precedence and clamps
        device.SegmentRegions =
        [
            new SegmentRegionMapping { SegmentIndex = 0, Area = new RectN(0.75, 0.75, 0.5, 0.5) },
        ];
        var overriddenZones = LayoutBuilder.ResolveVisualZones(device, overlap, edgeInset);
        Assert.Equal(new RectN(0.75, 0.75, 0.25, 0.25), Assert.Single(overriddenZones));
    }

    [Fact]
    public void ConfigStore_PreservesV1Compatibility_AndNormalizesCalibrationAndRegions()
    {
        // Legacy v1 JSON lacking "calibration" and "segmentRegions"
        const string legacyV1Json = """
        {
          "schemaVersion": 1,
          "devices": [
            {
              "name": "Living room bars",
              "sku": "H6054",
              "transport": "Ble",
              "segmentCount": 12,
              "runs": [
                { "start": 0, "count": 6, "edge": "Left" },
                { "start": 6, "count": 6, "edge": "Right" }
              ]
            }
          ]
        }
        """;

        var dir = Directory.CreateTempSubdirectory("sparkie-v1-test").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, legacyV1Json);
            var loaded = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            var dev = Assert.Single(loaded.Devices);
            Assert.NotNull(dev.Calibration);
            Assert.Equal(DeviceOrientation.Default, dev.Calibration.Orientation);
            Assert.False(dev.Calibration.FlipHorizontal);
            Assert.False(dev.Calibration.FlipVertical);
            Assert.False(dev.Calibration.Reversed);
            Assert.Null(dev.Calibration.VisualToHardware);
            Assert.NotNull(dev.SegmentRegions);
            Assert.Empty(dev.SegmentRegions);
            Assert.Equal(
                LayoutBuilder.BuildZones(dev.SegmentCount, dev.Runs),
                LayoutBuilder.ResolveVisualZones(dev));

            // Normalization: invalid VisualToHardware against EffectiveSegmentCount, out-of-range/duplicate regions
            dev.Transport = TransportKind.Ble;
            dev.BleMode = BleStreamMode.Segments;
            dev.SegmentCount = 40; // EffectiveSegmentCount = 32
            dev.Calibration.Orientation = DeviceOrientation.Rotated90;
            dev.Calibration.FlipHorizontal = true;
            dev.Calibration.VisualToHardware = Enumerable.Range(0, 40).ToList(); // invalid for EffectiveSegmentCount=32!
            dev.SegmentRegions =
            [
                new SegmentRegionMapping { SegmentIndex = -1, Area = RectN.Full },
                new SegmentRegionMapping { SegmentIndex = 40, Area = RectN.Full },
                new SegmentRegionMapping { SegmentIndex = 3, Area = new RectN(0.2, 0.2, 0.5, 0.5) },
                new SegmentRegionMapping { SegmentIndex = 3, Area = new RectN(0.6, 0.6, 0.9, 0.9) }, // last wins & clamped
            ];

            ConfigStore.Normalize(loaded);
            Assert.Null(dev.Calibration.VisualToHardware);
            Assert.Equal(DeviceOrientation.Rotated90, dev.Calibration.Orientation);
            Assert.True(dev.Calibration.FlipHorizontal);
            var reg = Assert.Single(dev.SegmentRegions);
            Assert.Equal(3, reg.SegmentIndex);
            Assert.Equal(new RectN(0.6, 0.6, 0.4, 0.4), reg.Area);

            // Round-trip valid calibration + regions
            dev.SegmentCount = 12;
            dev.Calibration.VisualToHardware = Enumerable.Range(0, 12).Reverse().ToList();
            ConfigStore.Save(loaded, path);
            var reloaded = ConfigStore.Load(path, out var reloadProblem);
            Assert.Null(reloadProblem);
            var reloadedDev = Assert.Single(reloaded.Devices);
            Assert.Equal(dev.Calibration.VisualToHardware, reloadedDev.Calibration.VisualToHardware);
            Assert.Equal(reg.Area, Assert.Single(reloadedDev.SegmentRegions).Area);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ConfigStore_OmitsIsDefaultOnSerialize_AndAcceptsLegacyIsDefaultOnDeserialize()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Name = "Desk Strip",
                    Sku = "H6054",
                    Transport = TransportKind.Lan,
                    Address = "192.168.1.50",
                    SegmentCount = 12,
                },
            ],
        };

        var serialized = ConfigStore.Serialize(config);
        Assert.DoesNotContain("\"isDefault\"", serialized, StringComparison.OrdinalIgnoreCase);

        const string legacyJson = """
        {
          "schemaVersion": 2,
          "devices": [
            {
              "name": "Legacy Light",
              "sku": "H6054",
              "transport": "Lan",
              "address": "192.168.1.50",
              "segmentCount": 12,
              "calibration": {
                "orientation": "Rotated90",
                "flipHorizontal": true,
                "flipVertical": false,
                "reversed": false,
                "visualToHardware": null,
                "isDefault": false
              }
            }
          ]
        }
        """;

        var deserialized = ConfigStore.Deserialize(legacyJson);
        var dev = Assert.Single(deserialized.Devices);
        Assert.Equal(DeviceOrientation.Rotated90, dev.Calibration.Orientation);
        Assert.True(dev.Calibration.FlipHorizontal);
        Assert.False(dev.Calibration.FlipVertical);
        Assert.False(dev.Calibration.Reversed);
        Assert.Null(dev.Calibration.VisualToHardware);
    }

    [Fact]
    public void ModelInfo_PositionalConstructor_RemainsBackwardCompatible()
    {
        var sixArg = new ModelInfo("H9999", "Custom", 10, LanStreamMode.Razer, BleStreamMode.Segments, "Notes");
        Assert.Equal(100, sixArg.RazerStartDelayMs);
        Assert.Equal(DeviceShapeKind.Auto, sixArg.Shape);
        Assert.Null(sixArg.BleSegments);

        var sevenArg = new ModelInfo("H9998", "Custom2", 1, LanStreamMode.Razer, BleStreamMode.SingleColor, "Notes", 700);
        Assert.Equal(700, sevenArg.RazerStartDelayMs);
        Assert.Equal(DeviceShapeKind.Auto, sevenArg.Shape);
    }

    [Fact]
    public void ModelCatalog_EmbeddedJson_PreservesOriginal20SkusAndLoadsNewCategories()
    {
        string[] originalSkus =
        [
            "H6046", "H6047", "H6056", "H6054", "H619A", "H612F", "H70B1", "H607C", "H6069", "H6022",
            "H6159", "H6199", "H617C", "H6053", "H6072", "H6102", "H1270", "H6127", "H615B", "H6008",
        ];
        foreach (var sku in originalSkus)
        {
            Assert.NotNull(ModelCatalog.Find(sku));
        }

        var h6056 = ModelCatalog.Find("H6056");
        Assert.NotNull(h6056);
        Assert.Null(h6056.Segments);
        Assert.Equal(DeviceShapeKind.DualLightBars, h6056.Shape);

        var h6159 = ModelCatalog.Find("H6159");
        Assert.NotNull(h6159);
        Assert.Equal(700, h6159.RazerStartDelayMs);

        var h6022 = ModelCatalog.Find("H6022");
        Assert.NotNull(h6022);
        Assert.Equal(132, h6022.Segments);
        Assert.Equal(15, h6022.BleSegments);

        string[] newSkus =
        [
            "H6061", "H6062", "H6066", "H6065", "H6067",
            "H61A0", "H61A1", "H61A2", "H61A3", "H61A4", "H61A5",
            "H61C2", "H61C3", "H61C4", "H61C5",
            "H61E1", "H61E0", "H619C", "H619E", "H618A", "H618C", "H618E",
            "H6076", "H6079", "H6078",
            "H6099", "H605C", "H605B", "H6198",
        ];
        foreach (var sku in newSkus)
        {
            var info = ModelCatalog.Find(sku);
            Assert.NotNull(info);
            Assert.True(info.Segments > 1);
            Assert.NotEqual(DeviceShapeKind.Auto, info.Shape);
        }

        // Case-insensitive and whitespace-trimmed lookup
        var trimmed = ModelCatalog.Find("  h61e1  ");
        Assert.NotNull(trimmed);
        Assert.Equal("H61E1", trimmed.Sku);
    }

    [Fact]
    public void ModelCatalog_NewSkus_ApplyDefaultsSets60FpsRazerGradientAndBleSegments()
    {
        (string Sku, int ExpectedSegments, DeviceShapeKind ExpectedShape)[] lanRazerCases =
        [
            ("H6061", 10, DeviceShapeKind.PanelCluster),
            ("H61A0", 15, DeviceShapeKind.LedStrip),
            ("H61C2", 16, DeviceShapeKind.LedStrip),
            ("H61E1", 20, DeviceShapeKind.LedStrip),
            ("H61E0", 50, DeviceShapeKind.LedStrip),
            ("H6076", 15, DeviceShapeKind.FloorLamp),
            ("H6099", 15, DeviceShapeKind.TvPerimeter),
        ];

        foreach (var (sku, expectedSegments, expectedShape) in lanRazerCases)
        {
            var device = new DeviceConfig { Sku = sku, Transport = TransportKind.Lan };
            ModelCatalog.ApplyDefaults(device);
            Assert.Equal(expectedSegments, device.SegmentCount);
            Assert.Equal(LanStreamMode.Razer, device.LanMode);
            Assert.True(device.RazerGradient);
            Assert.Equal(60, device.MaxFps);
            Assert.Equal(expectedShape, DeviceGeometryBuilder.Build(device).Shape);
        }

        // Transport-aware BleSegments on Bluetooth does not enable LAN RazerGradient or 60 FPS
        var m1Ble = new DeviceConfig { Sku = "H61E0", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(m1Ble);
        Assert.Equal(15, m1Ble.SegmentCount);
        Assert.Equal(BleStreamMode.Segments, m1Ble.BleMode);
        Assert.False(m1Ble.RazerGradient);
        Assert.Equal(30, m1Ble.MaxFps);

        var deskBle = new DeviceConfig { Sku = "H61C2", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(deskBle);
        Assert.Equal(15, deskBle.SegmentCount);
        Assert.False(deskBle.RazerGradient);
        Assert.Equal(30, deskBle.MaxFps);
    }

    [Fact]
    public void ModelCatalog_NewSkus_ProvideSegmentCountProbeGuesses()
    {
        var glideHexa = new DeviceConfig { Sku = "H6061", Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer };
        Assert.Equal(10, SegmentCountProbe.For(glideHexa).Guess);

        var m1Short = new DeviceConfig { Sku = "H61E1", Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer };
        Assert.Equal(20, SegmentCountProbe.For(m1Short).Guess);

        var m1LongLan = new DeviceConfig { Sku = "H61E0", Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer };
        Assert.Equal(50, SegmentCountProbe.For(m1LongLan).Guess);

        var m1LongBle = new DeviceConfig { Sku = "H61E0", Transport = TransportKind.Ble, BleMode = BleStreamMode.Segments };
        Assert.Equal(15, SegmentCountProbe.For(m1LongBle).Guess);

        var backlight = new DeviceConfig { Sku = "H6099", Transport = TransportKind.Lan, LanMode = LanStreamMode.Razer };
        Assert.Equal(15, SegmentCountProbe.For(backlight).Guess);
    }

    [Fact]
    public void ModelCatalog_LoadCatalog_MergesValidOverridesAndIgnoresInvalidEntries()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-catalog-override").FullName;
        try
        {
            var overridePath = Path.Combine(dir, "models.json");
            File.WriteAllText(overridePath, """
            [
              // Add a new custom model with whitespace and lowercase SKU
              {
                "sku": " h9999 ",
                "name": "Custom Gaming Bar",
                "segments": 24,
                "lanMode": "Razer",
                "bleMode": "Segments",
                "notes": "Local override entry",
                "shape": "DualLightBars",
                "bleSegments": 12
              },
              // Partially override an existing embedded SKU
              {
                "sku": "h6046",
                "segments": 30
              },
              // Invalid entries that must be ignored
              { "sku": "", "name": "Empty SKU", "segments": 10 },
              { "sku": "   ", "name": "Whitespace SKU", "segments": 10 },
              { "sku": "H6061", "segments": 0 },
              { "sku": "H6062", "segments": -5 },
              { "sku": "H6022", "bleSegments": 0 }
            ]
            """);

            var catalog = ModelCatalog.LoadCatalog(overridePath);
            Assert.Equal(ModelCatalog.All.Count + 1, catalog.Count);

            Assert.True(catalog.TryGetValue("h9999", out var custom));
            Assert.Equal("H9999", custom.Sku, ignoreCase: true);
            Assert.Equal("Custom Gaming Bar", custom.Name);
            Assert.Equal(24, custom.Segments);
            Assert.Equal(12, custom.BleSegments);
            Assert.Equal(LanStreamMode.Razer, custom.LanMode);
            Assert.Equal(BleStreamMode.Segments, custom.BleMode);
            Assert.Equal(DeviceShapeKind.DualLightBars, custom.Shape);
            Assert.Equal(100, custom.RazerStartDelayMs);

            // Partial override updated Segments while preserving existing metadata
            Assert.True(catalog.TryGetValue("H6046", out var overridden));
            Assert.Equal(30, overridden.Segments);
            Assert.Equal("RGBIC Gaming Light Bars", overridden.Name);
            Assert.Equal(DeviceShapeKind.DualLightBars, overridden.Shape);

            // Invalid override entries did not corrupt existing embedded SKUs
            Assert.Equal(10, catalog["H6061"].Segments);
            Assert.Equal(12, catalog["H6062"].Segments);
            Assert.Equal(15, catalog["H6022"].BleSegments);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ModelCatalog_LoadCatalog_FallsBackSilentlyWhenOverrideMissingOrCorrupt()
    {
        var dir = Directory.CreateTempSubdirectory("sparkie-catalog-corrupt").FullName;
        try
        {
            var missingPath = Path.Combine(dir, "does-not-exist.json");
            var fromMissing = ModelCatalog.LoadCatalog(missingPath);
            Assert.Equal(49, fromMissing.Count);
            Assert.Equal(20, fromMissing["H6046"].Segments);

            var corruptPath = Path.Combine(dir, "models.json");
            File.WriteAllText(corruptPath, "{ this is not valid json !!!");
            var fromCorrupt = ModelCatalog.LoadCatalog(corruptPath);
            Assert.Equal(49, fromCorrupt.Count);
            Assert.Equal(20, fromCorrupt["H6046"].Segments);
            Assert.Equal(50, fromCorrupt["H61E0"].Segments);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static void AssertValidNormalizedNonOverlappingNodes(DevicePhysicalLayout layout)
    {
        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            Assert.Equal(i, node.VisualIndex);
            Assert.True(node.Bounds.X >= -1e-9 && node.Bounds.Y >= -1e-9, $"Node {i} out of [0,1]: {node.Bounds}");
            Assert.True(node.Bounds.W > 0 && node.Bounds.H > 0, $"Node {i} non-positive size: {node.Bounds}");
            Assert.True(node.Bounds.Right <= 1.000001 && node.Bounds.Bottom <= 1.000001, $"Node {i} exceeds 1: {node.Bounds}");

            for (var j = i + 1; j < layout.Nodes.Count; j++)
            {
                var other = layout.Nodes[j].Bounds;
                var overlapX = Math.Min(node.Bounds.Right, other.Right) - Math.Max(node.Bounds.X, other.X);
                var overlapY = Math.Min(node.Bounds.Bottom, other.Bottom) - Math.Max(node.Bounds.Y, other.Y);
                var overlaps = overlapX > 1e-6 && overlapY > 1e-6;
                Assert.False(overlaps, $"Nodes {i} ({node.Bounds}) and {j} ({other}) overlap");
            }
        }
    }

    private static void AssertValidBijection(int[] map, int n)
    {
        Assert.Equal(n, map.Length);
        Assert.True(SegmentCalibration.IsValidBijection(map, n), $"Not a bijection of 0..{n - 1}: [{string.Join(",", map)}]");
    }
}

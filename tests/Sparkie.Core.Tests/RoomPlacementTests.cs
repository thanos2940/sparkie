using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class RoomPlacementTests
{
    [Fact]
    public void Legacy_config_without_room_transform_fields_loads_cleanly_with_schema_version_1()
    {
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "devices": [
                {
                  "id": "strip-1",
                  "name": "Monitor Strip",
                  "sku": "H6199",
                  "segmentCount": 15,
                  "runs": [
                    { "startSegment": 0, "count": 15, "edge": "Top", "from": 0, "to": 1, "depth": 0.2 }
                  ]
                }
              ]
            }
            """;

        var config = ConfigStore.Deserialize(legacyJson);
        ConfigStore.Normalize(config);

        Assert.Equal(1, config.SchemaVersion);
        var device = Assert.Single(config.Devices);
        Assert.False(device.HasRoomTransform);
        Assert.Null(device.CanvasX);
        Assert.Null(device.CanvasY);
        Assert.Null(device.CanvasScale);
        Assert.Null(device.CanvasRotationDeg);
        Assert.Null(RoomTransform.FromDevice(device));

        // Re-serializing a legacy device omits null room transform properties.
        var roundTripped = ConfigStore.Serialize(config);
        Assert.DoesNotContain("canvasX", roundTripped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("canvasScale", roundTripped, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeviceConfig_Clone_and_ConfigStore_preserve_and_clamp_room_transform_fields()
    {
        var original = new DeviceConfig
        {
            Id = "bar-left",
            Name = "Left Light Bar",
            Sku = "H6056",
            SegmentCount = 6,
            CanvasX = -0.18,
            CanvasY = 0.52,
            CanvasScale = 1.25,
            CanvasRotationDeg = -15.5,
        };

        var cloned = original.Clone();
        Assert.True(cloned.HasRoomTransform);
        Assert.Equal(original.CanvasX, cloned.CanvasX);
        Assert.Equal(original.CanvasY, cloned.CanvasY);
        Assert.Equal(original.CanvasScale, cloned.CanvasScale);
        Assert.Equal(original.CanvasRotationDeg, cloned.CanvasRotationDeg);

        // Mutating clone does not affect original.
        cloned.CanvasX = 0.9;
        Assert.Equal(-0.18, original.CanvasX);

        // Out-of-bounds and non-finite values are clamped by Normalize.
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "clamped",
                    Name = "Clamped",
                    SegmentCount = 4,
                    CanvasX = 9.9,
                    CanvasY = -5.0,
                    CanvasScale = 10.0,
                    CanvasRotationDeg = 450.0,
                },
            ],
        };

        ConfigStore.Normalize(config);
        var normalized = Assert.Single(config.Devices);
        Assert.Equal(RoomTransform.MaxCanvasX, normalized.CanvasX);
        Assert.Equal(RoomTransform.MinCanvasY, normalized.CanvasY);
        Assert.Equal(RoomTransform.MaxScale, normalized.CanvasScale);
        Assert.Equal(90.0, normalized.CanvasRotationDeg);

        // Round-trip through JSON preserves exact values.
        var reloaded = ConfigStore.Deserialize(ConfigStore.Serialize(config));
        ConfigStore.Normalize(reloaded);
        var reloadedDevice = Assert.Single(reloaded.Devices);
        Assert.Equal(normalized.CanvasX, reloadedDevice.CanvasX);
        Assert.Equal(normalized.CanvasY, reloadedDevice.CanvasY);
        Assert.Equal(normalized.CanvasScale, reloadedDevice.CanvasScale);
        Assert.Equal(normalized.CanvasRotationDeg, reloadedDevice.CanvasRotationDeg);
    }

    [Fact]
    public void LayoutHistory_undo_and_redo_revert_and_reapply_room_transform_changes()
    {
        var device = new DeviceConfig
        {
            Id = "lamp-1",
            Name = "Desk Lamp",
            Sku = "H6052",
            SegmentCount = 6,
        };

        var history = new LayoutHistory();
        history.Reset(device);
        Assert.False(history.CanUndo);

        // Step 1: place light in room space.
        new RoomTransform(-0.2, 0.8, 0.9, 25.0).ApplyTo(device);
        Assert.True(history.Observe(device));
        Assert.True(history.CanUndo);

        // Step 2: move and rotate again.
        new RoomTransform(1.15, 0.4, 1.3, -45.0).ApplyTo(device);
        Assert.True(history.Observe(device));

        // Undo back to step 1.
        Assert.True(history.Undo(device));
        Assert.Equal(-0.2, device.CanvasX);
        Assert.Equal(0.8, device.CanvasY);
        Assert.Equal(0.9, device.CanvasScale);
        Assert.Equal(25.0, device.CanvasRotationDeg);

        // Undo back to unset (legacy).
        Assert.True(history.Undo(device));
        Assert.False(device.HasRoomTransform);
        Assert.Null(device.CanvasX);
        Assert.Null(device.CanvasRotationDeg);

        // Redo back to step 1 and step 2.
        Assert.True(history.Redo(device));
        Assert.Equal(-0.2, device.CanvasX);
        Assert.True(history.Redo(device));
        Assert.Equal(1.15, device.CanvasX);
        Assert.Equal(-45.0, device.CanvasRotationDeg);
    }

    [Fact]
    public void ProjectSegmentRegions_maps_placed_lights_to_expected_screen_edges_and_respects_rotation()
    {
        // A vertical strip placed to the left of the monitor should project onto the left edge (x == 0).
        var leftBar = new DeviceConfig
        {
            Id = "left-bar",
            Name = "Left Bar",
            SegmentCount = 4,
            Calibration = new SegmentCalibration { Orientation = DeviceOrientation.Vertical },
            CanvasX = -0.15,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 0.0,
        };

        var leftRegions = RoomPlacement.ProjectSegmentRegions(leftBar, 16.0 / 9.0);
        Assert.Equal(4, leftRegions.Count);
        foreach (var mapping in leftRegions)
        {
            Assert.Equal(0.0, mapping.Area.X, precision: 4);
            Assert.InRange(mapping.Area.Y, 0.0, 1.0 - mapping.Area.H);
        }

        // A desk lamp placed bottom-right should project onto the bottom-right corner.
        var lamp = new DeviceConfig
        {
            Id = "desk-lamp",
            Name = "Desk Lamp",
            Sku = "H6008",
            SegmentCount = 1,
            CanvasX = 1.2,
            CanvasY = 1.2,
            CanvasScale = 0.8,
            CanvasRotationDeg = 0.0,
        };

        var lampRegions = RoomPlacement.ProjectSegmentRegions(lamp, 16.0 / 9.0);
        var lampMapping = Assert.Single(lampRegions);
        Assert.Equal(1.0, lampMapping.Area.Right, precision: 4);
        Assert.Equal(1.0, lampMapping.Area.Bottom, precision: 4);

        // Rotating a horizontal strip by 90 degrees turns horizontal spread into vertical spread.
        var strip = new DeviceConfig
        {
            Id = "strip",
            Name = "Strip",
            SegmentCount = 5,
            CanvasX = 0.5,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 90.0,
        };

        var rotated = RoomPlacement.ProjectSegmentRegions(strip, 16.0 / 9.0);
        Assert.Equal(5, rotated.Count);
        var firstCenterY = rotated[0].Area.Y + (rotated[0].Area.H * 0.5);
        var lastCenterY = rotated[^1].Area.Y + (rotated[^1].Area.H * 0.5);
        Assert.True(Math.Abs(lastCenterY - firstCenterY) > 0.25, "90-degree rotated strip should span vertically.");
    }

    [Fact]
    public void RoomTransform_FlipX_and_FlipY_mirror_MapLocalPoint_ProjectSegmentRegions_Config_and_LayoutHistory()
    {
        var strip = new DeviceConfig
        {
            Id = "flip-strip",
            Name = "Flip Strip",
            SegmentCount = 4,
            CanvasX = 0.5,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 0.0,
        };

        var layout = DeviceGeometryBuilder.Build(strip);
        var unflippedRegions = RoomPlacement.ProjectSegmentRegions(strip, 16.0 / 9.0);
        var unflippedPt = RoomPlacement.MapLocalPoint(layout, new RoomTransform(0.5, 0.5, 1.0, 0.0), 0.1, 0.2);

        // Flip horizontally: segment order mirrors left <-> right.
        var flipH = new RoomTransform(0.5, 0.5, 1.0, 0.0, FlipX: true, FlipY: false);
        var flippedHPt = RoomPlacement.MapLocalPoint(layout, flipH, 0.1, 0.2);
        Assert.Equal(1.0 - unflippedPt.X, flippedHPt.X, precision: 5);
        Assert.Equal(unflippedPt.Y, flippedHPt.Y, precision: 5);

        flipH.ApplyTo(strip);
        Assert.True(strip.CanvasFlipX);
        Assert.Null(strip.CanvasFlipY);
        var flippedHRegions = RoomPlacement.ProjectSegmentRegions(strip, 16.0 / 9.0);
        Assert.Equal(unflippedRegions[0].Area.X, flippedHRegions[^1].Area.X, precision: 4);
        Assert.Equal(unflippedRegions[^1].Area.X, flippedHRegions[0].Area.X, precision: 4);

        // Flip vertically on a vertical bar: segment order mirrors top <-> bottom.
        var bar = new DeviceConfig
        {
            Id = "flip-bar",
            Name = "Flip Bar",
            SegmentCount = 4,
            Calibration = new SegmentCalibration { Orientation = DeviceOrientation.Vertical },
            CanvasX = 0.5,
            CanvasY = 0.5,
            CanvasScale = 1.0,
            CanvasRotationDeg = 0.0,
        };
        var barUnflipped = RoomPlacement.ProjectSegmentRegions(bar, 16.0 / 9.0);
        new RoomTransform(0.5, 0.5, 1.0, 0.0, FlipX: false, FlipY: true).ApplyTo(bar);
        var barFlippedV = RoomPlacement.ProjectSegmentRegions(bar, 16.0 / 9.0);
        Assert.Equal(barUnflipped[0].Area.Y, barFlippedV[^1].Area.Y, precision: 4);
        Assert.Equal(barUnflipped[^1].Area.Y, barFlippedV[0].Area.Y, precision: 4);

        // Clone, JSON round-trip, and LayoutHistory preserve flip flags.
        var clone = strip.Clone();
        Assert.True(clone.CanvasFlipX);
        Assert.Null(clone.CanvasFlipY);

        var cfg = new AppConfig { Devices = [strip] };
        ConfigStore.Normalize(cfg);
        var reloaded = ConfigStore.Deserialize(ConfigStore.Serialize(cfg));
        ConfigStore.Normalize(reloaded);
        var reloadedStrip = Assert.Single(reloaded.Devices);
        Assert.True(reloadedStrip.CanvasFlipX);
        Assert.Null(reloadedStrip.CanvasFlipY);

        var history = new LayoutHistory();
        history.Reset(strip);
        new RoomTransform(0.5, 0.5, 1.0, 0.0, FlipX: true, FlipY: true).ApplyTo(strip);
        Assert.True(history.Observe(strip));
        Assert.True(strip.CanvasFlipY);

        Assert.True(history.Undo(strip));
        Assert.True(strip.CanvasFlipX);
        Assert.Null(strip.CanvasFlipY);

        Assert.True(history.Redo(strip));
        Assert.True(strip.CanvasFlipY);
    }
}

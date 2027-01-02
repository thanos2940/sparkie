using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Sparkie.App.Controls;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;
using CoreGradientStop = Sparkie.Core.Lighting.GradientStop;

namespace Sparkie.App.Tests;

public sealed class SpatialScenePreviewTests
{
    [Fact]
    public void Backdrop_encoding_and_ToRgb_stay_within_one_step_of_reference_Srgb_FromLinear()
    {
        const int width = 48;
        const int height = 28;
        const int pixelCount = width * height;

        var coords = new Vector2[pixelCount];
        for (var y = 0; y < height; y++)
        {
            var ny = ((y + 0.5f) / height * 1.6f) - 0.3f;
            for (var x = 0; x < width; x++)
            {
                var nx = ((x + 0.5f) / width * 1.6f) - 0.3f;
                coords[(y * width) + x] = new Vector2(nx, ny);
            }
        }

        var linear = new Vector3[pixelCount];
        var fastPixels = new byte[pixelCount * 4];
        var refPixels = new byte[pixelCount * 4];
        float[] brightnesses = [0.05f, 0.45f, 0.85f, 1.0f];

        foreach (var scene in LightingScenes.All)
        {
            scene.RenderSpatial(linear, coords, 1.75, 0.65f);

            foreach (var brightness in brightnesses)
            {
                SpatialScenePreview.EncodeBackdropPixels(linear, fastPixels, brightness);

                var alphaScale = 0.30f * (0.45f + (0.55f * brightness));
                var expectedAlpha = (byte)Math.Clamp((int)MathF.Round(alphaScale * 255f), 0, 255);
                var premul = expectedAlpha / 255f;

                for (var i = 0; i < pixelCount; i++)
                {
                    var c = linear[i];
                    var refR = Srgb.FromLinear(c.X * brightness);
                    var refG = Srgb.FromLinear(c.Y * brightness);
                    var refB = Srgb.FromLinear(c.Z * brightness);

                    var offset = i * 4;
                    refPixels[offset] = (byte)(refB * premul);
                    refPixels[offset + 1] = (byte)(refG * premul);
                    refPixels[offset + 2] = (byte)(refR * premul);
                    refPixels[offset + 3] = expectedAlpha;

                    Assert.InRange(Math.Abs(fastPixels[offset] - refPixels[offset]), 0, 1);
                    Assert.InRange(Math.Abs(fastPixels[offset + 1] - refPixels[offset + 1]), 0, 1);
                    Assert.InRange(Math.Abs(fastPixels[offset + 2] - refPixels[offset + 2]), 0, 1);
                    Assert.Equal(expectedAlpha, fastPixels[offset + 3]);

                    var fastRgb = SpatialScenePreview.ToRgb(c, brightness);
                    Assert.InRange(Math.Abs(fastRgb.R - refR), 0, 1);
                    Assert.InRange(Math.Abs(fastRgb.G - refG), 0, 1);
                    Assert.InRange(Math.Abs(fastRgb.B - refB), 0, 1);
                }
            }
        }
    }

    [Fact]
    public void Backdrop_copy_matches_for_tightly_packed_and_padded_strides()
    {
        const int width = 48;
        const int height = 28;
        const int rowBytes = width * 4;
        const int paddingBytes = 16;
        const int paddedRowBytes = rowBytes + paddingBytes;

        var source = new byte[rowBytes * height];
        for (var i = 0; i < source.Length; i++)
        {
            source[i] = (byte)((i * 37 + 13) & 0xFF);
        }

        var tightDest = Marshal.AllocHGlobal(rowBytes * height);
        var paddedDest = Marshal.AllocHGlobal(paddedRowBytes * height);
        try
        {
            var sentinel = new byte[paddedRowBytes * height];
            Array.Fill(sentinel, (byte)0xAA);
            Marshal.Copy(sentinel, 0, paddedDest, sentinel.Length);

            // Tightly packed: single bulk Marshal.Copy path.
            SpatialScenePreview.CopyBackdropPixels(source, tightDest, width, height, rowBytes);
            var tightReadback = new byte[rowBytes * height];
            Marshal.Copy(tightDest, tightReadback, 0, tightReadback.Length);
            Assert.Equal(source, tightReadback);

            // Padded stride: row-by-row Marshal.Copy fallback.
            SpatialScenePreview.CopyBackdropPixels(source, paddedDest, width, height, paddedRowBytes);
            var paddedReadback = new byte[paddedRowBytes * height];
            Marshal.Copy(paddedDest, paddedReadback, 0, paddedReadback.Length);

            for (var y = 0; y < height; y++)
            {
                var srcRow = source.AsSpan(y * rowBytes, rowBytes);
                var dstRow = paddedReadback.AsSpan(y * paddedRowBytes, rowBytes);
                Assert.True(srcRow.SequenceEqual(dstRow), $"Row {y} did not match in padded stride copy.");

                var padSpan = paddedReadback.AsSpan((y * paddedRowBytes) + rowBytes, paddingBytes);
                for (var p = 0; p < paddingBytes; p++)
                {
                    Assert.Equal((byte)0xAA, padSpan[p]);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(tightDest);
            Marshal.FreeHGlobal(paddedDest);
        }
    }

    [Fact]
    public void Physical_coord_cache_reuses_entries_invalidates_on_key_changes_and_guards_out_of_range_indices()
    {
        var preview = new SpatialScenePreview();
        var layout = DeviceGeometryBuilder.Build(new DeviceConfig
        {
            Id = "strip-1",
            Name = "Desk Strip",
            Sku = "H619A",
            SegmentCount = 16,
        });

        var transform = new RoomTransform(0.5, 0.85, 1.1, 30.0);
        const double aspect = 16.0 / 9.0;

        // First call builds the cache entry and matches RoomPlacement.MapLocalPoint.
        var first = preview.GetOrBuildPhysicalCoords(0, layout, transform, segmentCount: 16, screenAspect: aspect);
        Assert.Equal(1, preview.PhysicalCoordCacheBuildCountForTesting);
        Assert.Equal(16, first.Length);
        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            var (expectedX, expectedY) = RoomPlacement.MapLocalPoint(
                layout,
                transform,
                node.Bounds.X + (node.Bounds.W * 0.5),
                node.Bounds.Y + (node.Bounds.H * 0.5),
                aspect);
            Assert.Equal((float)expectedX, first[node.VisualIndex].X);
            Assert.Equal((float)expectedY, first[node.VisualIndex].Y);
        }

        // Identical key hits cache with zero rebuilds and reuses the array.
        var second = preview.GetOrBuildPhysicalCoords(0, layout, transform, segmentCount: 16, screenAspect: aspect);
        Assert.Same(first, second);
        Assert.Equal(1, preview.PhysicalCoordCacheBuildCountForTesting);

        // Equivalent unclamped transform that clamps to the same value also hits cache.
        var equivalentTransform = new RoomTransform(0.5, 0.85, 1.1, 390.0);
        var third = preview.GetOrBuildPhysicalCoords(0, layout, equivalentTransform, segmentCount: 16, screenAspect: aspect);
        Assert.Same(first, third);
        Assert.Equal(1, preview.PhysicalCoordCacheBuildCountForTesting);

        // Changing RoomTransform invalidates and rebuilds.
        var movedTransform = transform with { RotationDeg = 45.0 };
        _ = preview.GetOrBuildPhysicalCoords(0, layout, movedTransform, segmentCount: 16, screenAspect: aspect);
        Assert.Equal(2, preview.PhysicalCoordCacheBuildCountForTesting);

        // Changing segmentCount invalidates and rebuilds.
        var resized = preview.GetOrBuildPhysicalCoords(0, layout, movedTransform, segmentCount: 20, screenAspect: aspect);
        Assert.Equal(3, preview.PhysicalCoordCacheBuildCountForTesting);
        Assert.Equal(20, resized.Length);

        // Changing screenAspect invalidates and rebuilds.
        _ = preview.GetOrBuildPhysicalCoords(0, layout, movedTransform, segmentCount: 20, screenAspect: 21.0 / 9.0);
        Assert.Equal(4, preview.PhysicalCoordCacheBuildCountForTesting);

        // Changing layout (including out-of-range VisualIndex nodes) invalidates, rebuilds, and preserves fallback coordinates.
        var outOfRangeLayout = new DevicePhysicalLayout(
            DeviceShapeKind.LedStrip,
            2.0,
            [
                new SegmentNode(-1, new RectN(0.0, 0.0, 0.2, 1.0), SegmentPrimitive.RoundedRect, "OOB Low"),
                new SegmentNode(1, new RectN(0.25, 0.25, 0.5, 0.5), SegmentPrimitive.RoundedRect, "Valid"),
                new SegmentNode(99, new RectN(0.8, 0.0, 0.2, 1.0), SegmentPrimitive.RoundedRect, "OOB High"),
            ],
            []);

        var guarded = preview.GetOrBuildPhysicalCoords(0, outOfRangeLayout, movedTransform, segmentCount: 4, screenAspect: 21.0 / 9.0);
        Assert.Equal(5, preview.PhysicalCoordCacheBuildCountForTesting);
        Assert.Equal(4, guarded.Length);
        var fallback = new Vector2((float)movedTransform.X, (float)movedTransform.Y);
        Assert.Equal(fallback, guarded[0]);
        Assert.Equal(fallback, guarded[2]);
        Assert.Equal(fallback, guarded[3]);

        var (validX, validY) = RoomPlacement.MapLocalPoint(outOfRangeLayout, movedTransform, 0.5, 0.5, 21.0 / 9.0);
        Assert.Equal(new Vector2((float)validX, (float)validY), guarded[1]);
    }

    [AvaloniaFact]
    public void Spatial_scene_preview_caches_layer_coords_across_renders_invalidates_on_changes_and_clears_on_detach()
    {
        var placedLayout = DeviceGeometryBuilder.Build(new DeviceConfig
        {
            Id = "tv",
            Name = "TV Backlight",
            Sku = "H6199",
            SegmentCount = 12,
        });
        var unplacedLayout = DeviceGeometryBuilder.Build(new DeviceConfig
        {
            Id = "bars",
            Name = "Flow Bars",
            Sku = "H6056",
            SegmentCount = 12,
        });

        var placedLayer = new PreviewLayer(
            "tv",
            "TV Backlight",
            new RectN?[12],
            null,
            Enabled: true,
            RoomTransform: new RoomTransform(0.5, 0.5, 1.0, 15.0),
            PhysicalLayout: placedLayout);
        var unplacedLayer = new PreviewLayer(
            "bars",
            "Flow Bars",
            new RectN?[12],
            null,
            Enabled: true,
            RoomTransform: null,
            PhysicalLayout: unplacedLayout);

        var preview = new SpatialScenePreview
        {
            Width = 420,
            Height = 240,
            AspectRatio = 16.0 / 9.0,
            SceneId = "aurora",
            SpatialScenes = true,
            IsActive = false,
            Layers = [placedLayer, unplacedLayer],
        };

        var window = new Window
        {
            Width = 500,
            Height = 320,
            Content = preview,
        };

        try
        {
            window.Show();
            UiHarness.Pump();

            Assert.Equal(2, preview.PhysicalCoordCacheCountForTesting);
            var buildsAfterInitialRender = preview.PhysicalCoordCacheBuildCountForTesting;
            Assert.Equal(2, buildsAfterInitialRender);

            // Repeated renders with unchanged layers/bounds reuse the cache with zero rebuilds.
            for (var i = 0; i < 5; i++)
            {
                preview.DirectionDegrees = i * 30.0;
                preview.InvalidateVisual();
                UiHarness.Pump();
            }

            Assert.Equal(buildsAfterInitialRender, preview.PhysicalCoordCacheBuildCountForTesting);

            // Changing AspectRatio changes monitor screenAspect and invalidates cached entries.
            preview.AspectRatio = 21.0 / 9.0;
            UiHarness.Pump();
            var buildsAfterAspectChange = preview.PhysicalCoordCacheBuildCountForTesting;
            Assert.True(buildsAfterAspectChange > buildsAfterInitialRender);

            // Updating a layer's RoomTransform invalidates only that layer.
            preview.Layers = [placedLayer with { RoomTransform = new RoomTransform(0.6, 0.4, 1.2, 45.0) }, unplacedLayer];
            UiHarness.Pump();
            Assert.Equal(buildsAfterAspectChange + 1, preview.PhysicalCoordCacheBuildCountForTesting);

            // Shrinking Layers trims the cache.
            preview.Layers = [unplacedLayer];
            UiHarness.Pump();
            Assert.Equal(1, preview.PhysicalCoordCacheCountForTesting);

            // Detaching from the visual tree clears the coordinate cache.
            window.Content = null;
            UiHarness.Pump();
            Assert.Equal(0, preview.PhysicalCoordCacheCountForTesting);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void PreviewLightingState_equality_and_hashcode_compare_gradient_stops_by_value()
    {
        var stopsA = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(255, 107, 74)),
            new CoreGradientStop(1.0, new Rgb(49, 46, 129)));
        var stopsB = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(255, 107, 74)),
            new CoreGradientStop(1.0, new Rgb(49, 46, 129)));

        var stateA = new PreviewLightingState(
            LightingMode.Gradient,
            new Rgb(255, 168, 92),
            "aurora",
            0.85f,
            true,
            0f,
            stopsA,
            GradientSpatial: true,
            GradientAngleDegrees: 45f);
        var stateB = new PreviewLightingState(
            LightingMode.Gradient,
            new Rgb(255, 168, 92),
            "aurora",
            0.85f,
            true,
            0f,
            stopsB,
            GradientSpatial: true,
            GradientAngleDegrees: 45f);

        Assert.Equal(stateA, stateB);
        Assert.True(stateA == stateB);
        Assert.Equal(stateA.GetHashCode(), stateB.GetHashCode());

        // Default and Empty ImmutableArray are treated equivalently.
        var defaultStops = stateA with { GradientStops = default };
        var emptyStops = stateA with { GradientStops = ImmutableArray<CoreGradientStop>.Empty };
        Assert.Equal(defaultStops, emptyStops);
        Assert.Equal(defaultStops.GetHashCode(), emptyStops.GetHashCode());

        // Changes to stop colour, stop position, stop count, spatial flag, or angle break equality.
        var diffColor = stateA with
        {
            GradientStops = ImmutableArray.Create(
                new CoreGradientStop(0.0, new Rgb(0, 255, 0)),
                new CoreGradientStop(1.0, new Rgb(49, 46, 129))),
        };
        var diffPosition = stateA with
        {
            GradientStops = ImmutableArray.Create(
                new CoreGradientStop(0.2, new Rgb(255, 107, 74)),
                new CoreGradientStop(1.0, new Rgb(49, 46, 129))),
        };
        var diffCount = stateA with
        {
            GradientStops = ImmutableArray.Create(
                new CoreGradientStop(0.0, new Rgb(255, 107, 74)),
                new CoreGradientStop(0.5, new Rgb(224, 68, 138)),
                new CoreGradientStop(1.0, new Rgb(49, 46, 129))),
        };
        var diffSpatial = stateA with { GradientSpatial = false };
        var diffAngle = stateA with { GradientAngleDegrees = 180f };

        Assert.NotEqual(stateA, diffColor);
        Assert.NotEqual(stateA, diffPosition);
        Assert.NotEqual(stateA, diffCount);
        Assert.NotEqual(stateA, diffSpatial);
        Assert.NotEqual(stateA, diffAngle);
    }

    [AvaloniaFact]
    public void Static_gradient_preview_renders_spatial_and_linear_without_timer_ticks()
    {
        var strip = new DeviceConfig { Id = "strip", Name = "Desk Strip", Sku = "H619A", SegmentCount = 12 };
        var layer = new PreviewLayer(
            strip.Id,
            strip.Name,
            LayoutBuilder.ResolveVisualZones(strip),
            Colors: null,
            Enabled: true,
            RoomTransform: new RoomTransform(0.5, 0.25, 1.0, 0),
            PhysicalLayout: DeviceGeometryBuilder.Build(strip));

        var stops = new[]
        {
            new CoreGradientStop(0.0, new Rgb(255, 40, 20)),
            new CoreGradientStop(1.0, new Rgb(20, 60, 255)),
        };

        var preview = new SpatialScenePreview
        {
            Width = 420,
            Height = 220,
            Layers = [layer],
            IsGradientMode = true,
            GradientStops = stops,
            SpatialScenes = true,
            DirectionDegrees = 0,
            BrightnessPercent = 100,
            IsActive = true,
        };

        var window = new Window { Width = 460, Height = 260, Content = preview };
        try
        {
            window.Show();
            UiHarness.Pump();

            // Static gradient mode must keep the 25 FPS animation timer stopped even while IsActive is true.
            Assert.False(preview.IsAnimationRunningForTesting);

            // Toggling back to animated scene mode starts the timer; returning to gradient mode stops it again.
            preview.IsGradientMode = false;
            UiHarness.Pump();
            Assert.True(preview.IsAnimationRunningForTesting);

            preview.IsGradientMode = true;
            UiHarness.Pump();
            Assert.False(preview.IsAnimationRunningForTesting);

            var frame0 = RenderPixels(preview, 420, 220);

            // Rotating flow direction from 0° to 180° flips the spatial gradient projection.
            preview.DirectionDegrees = 180;
            var frame180 = RenderPixels(preview, 420, 220);
            Assert.True(SumRgbDiff(frame0, frame180, 420, 0, 420, 0, 220) > 2000,
                "Expected spatial gradient rendering to change when DirectionDegrees rotates from 0° to 180°.");

            // Switching SpatialScenes off switches to per-device linear rendering and removes the spatial backdrop.
            preview.SpatialScenes = false;
            var frameLinear = RenderPixels(preview, 420, 220);
            Assert.True(SumRgbDiff(frame180, frameLinear, 420, 0, 420, 0, 220) > 2000,
                "Expected per-device linear gradient rendering to differ from spatial projection.");
            Assert.False(preview.IsAnimationRunningForTesting);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Non_targeted_gradient_layers_render_configured_gradient_colors_in_physical_and_zone_fallback_when_live_colors_absent()
    {
        var targeted = new DeviceConfig { Id = "targeted", Name = "Left Bar", Sku = "H6056", SegmentCount = 6 };
        var physicalOther = new DeviceConfig { Id = "other-phys", Name = "Right Strip", Sku = "H619A", SegmentCount = 8 };

        var warmStops = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(255, 60, 20)),
            new CoreGradientStop(1.0, new Rgb(255, 220, 20)));
        var coolStops = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(20, 240, 220)),
            new CoreGradientStop(1.0, new Rgb(30, 80, 255)));

        var targetedLayer = new PreviewLayer(
            targeted.Id,
            targeted.Name,
            LayoutBuilder.ResolveVisualZones(targeted),
            Colors: null,
            Enabled: true,
            RoomTransform: new RoomTransform(0.18, 0.5, 1.0, 0),
            PhysicalLayout: DeviceGeometryBuilder.Build(targeted),
            LightingState: new PreviewLightingState(LightingMode.Scene, new Rgb(255, 255, 255), "aurora", 0.85f, true, 0f));

        // 1. Physical layout non-targeted gradient layer (Colors == null, live sync stopped).
        var physicalWarmLayer = new PreviewLayer(
            physicalOther.Id,
            physicalOther.Name,
            LayoutBuilder.ResolveVisualZones(physicalOther),
            Colors: null,
            Enabled: true,
            RoomTransform: new RoomTransform(0.82, 0.5, 1.0, 0),
            PhysicalLayout: DeviceGeometryBuilder.Build(physicalOther),
            LightingState: new PreviewLightingState(
                LightingMode.Gradient,
                new Rgb(255, 255, 255),
                "aurora",
                1.0f,
                true,
                0f,
                warmStops,
                GradientSpatial: true,
                GradientAngleDegrees: 0f));

        var physicalIdleLayer = physicalWarmLayer with { LightingState = null };
        var physicalCoolLayer = physicalWarmLayer with
        {
            LightingState = physicalWarmLayer.LightingState!.Value with { GradientStops = coolStops },
        };

        // 2. Zone fallback non-targeted gradient layer (PhysicalLayout == null, Colors == null).
        RectN?[] fallbackZones =
        [
            new RectN(0.65, 0.25, 0.12, 0.15),
            new RectN(0.78, 0.45, 0.12, 0.15),
            new RectN(0.65, 0.65, 0.12, 0.15),
            new RectN(0.78, 0.75, 0.12, 0.15),
        ];

        var zoneWarmLayer = new PreviewLayer(
            "other-zone",
            "Zone Strip",
            fallbackZones,
            Colors: null,
            Enabled: true,
            RoomTransform: null,
            PhysicalLayout: null,
            LightingState: new PreviewLightingState(
                LightingMode.Gradient,
                new Rgb(255, 255, 255),
                "aurora",
                1.0f,
                true,
                0f,
                warmStops,
                GradientSpatial: false,
                GradientAngleDegrees: 0f));

        var zoneIdleLayer = zoneWarmLayer with { LightingState = null };
        var zoneCoolLayer = zoneWarmLayer with
        {
            LightingState = zoneWarmLayer.LightingState!.Value with { GradientStops = coolStops },
        };

        var preview = new SpatialScenePreview
        {
            Width = 480,
            Height = 220,
            HighlightIds = ["targeted"],
            SceneId = "aurora",
            SpatialScenes = false,
            BrightnessPercent = 100,
            IsActive = false,
        };

        var window = new Window { Width = 520, Height = 260, Content = preview };
        try
        {
            window.Show();
            UiHarness.Pump();

            // Physical fallback verification.
            preview.Layers = [targetedLayer, physicalIdleLayer];
            var physIdlePixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, physicalWarmLayer];
            var physWarmPixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, physicalCoolLayer];
            var physCoolPixels = RenderPixels(preview, 480, 220);

            var physWarmVsIdle = SumRgbDiff(physIdlePixels, physWarmPixels, 480, 250, 470, 20, 200);
            var physWarmVsCool = SumRgbDiff(physWarmPixels, physCoolPixels, 480, 250, 470, 20, 200);
            Assert.True(physWarmVsIdle > 500, $"Expected physical non-targeted gradient to differ from idle grey, got diff={physWarmVsIdle}.");
            Assert.True(physWarmVsCool > 500, $"Expected physical non-targeted gradient stops to change rendered colours, got diff={physWarmVsCool}.");

            // Zone fallback verification.
            preview.Layers = [targetedLayer, zoneIdleLayer];
            var zoneIdlePixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, zoneWarmLayer];
            var zoneWarmPixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, zoneCoolLayer];
            var zoneCoolPixels = RenderPixels(preview, 480, 220);

            var zoneWarmVsIdle = SumRgbDiff(zoneIdlePixels, zoneWarmPixels, 480, 250, 470, 20, 200);
            var zoneWarmVsCool = SumRgbDiff(zoneWarmPixels, zoneCoolPixels, 480, 250, 470, 20, 200);
            Assert.True(zoneWarmVsIdle > 200, $"Expected zone fallback non-targeted gradient to differ from idle grey, got diff={zoneWarmVsIdle}.");
            Assert.True(zoneWarmVsCool > 200, $"Expected zone fallback non-targeted gradient stops to change rendered colours, got diff={zoneWarmVsCool}.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Spatial_scene_preview_supports_keyboard_rotation_and_focus_visible_ring()
    {
        var preview = new SpatialScenePreview
        {
            Width = 420,
            Height = 200,
            SpatialScenes = true,
            DirectionDegrees = 10,
            IsActive = false,
        };
        var window = new Window { Width = 440, Height = 220, Content = preview };
        try
        {
            window.Show();
            UiHarness.Pump();

            Assert.True(preview.Focusable);

            // Pointer focus does not trigger :focus-visible.
            preview.Focus(NavigationMethod.Pointer);
            UiHarness.Pump();
            Assert.DoesNotContain(":focus-visible", preview.Classes);

            // Keyboard Tab focus triggers :focus-visible and paints a visible focus ring along the border.
            TopLevel.GetTopLevel(preview)?.FocusManager?.Focus(null);
            UiHarness.Pump();
            var unfocusedPixels = RenderPixels(preview, 420, 200);

            preview.Focus(NavigationMethod.Tab);
            UiHarness.Pump();
            Assert.Contains(":focus-visible", preview.Classes);
            var focusedPixels = RenderPixels(preview, 420, 200);
            var borderDiff = SumRgbDiff(unfocusedPixels, focusedPixels, 420, 0, 420, 0, 6);
            Assert.True(borderDiff > 500, $"Expected visible :focus-visible ring along top edge, got diff={borderDiff}.");

            // Right/Left adjust by 5 deg; Shift+Right/Left adjust by 15 deg; Home resets to 0 deg.
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            UiHarness.Pump();
            Assert.Equal(15, preview.DirectionDegrees);

            window.KeyPress(Key.Left, RawInputModifiers.Shift, PhysicalKey.ArrowLeft, null);
            UiHarness.Pump();
            Assert.Equal(0, preview.DirectionDegrees);

            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            UiHarness.Pump();
            Assert.Equal(355, preview.DirectionDegrees);

            window.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, null);
            UiHarness.Pump();
            Assert.Equal(10, preview.DirectionDegrees);

            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            UiHarness.Pump();
            Assert.Equal(0, preview.DirectionDegrees);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [Fact]
    public void PreviewLightingState_equality_and_hashcode_compare_hardware_metric_fields()
    {
        var rampA = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(26, 189, 255)),
            new CoreGradientStop(1.0, new Rgb(239, 68, 68)));
        var rampB = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(26, 189, 255)),
            new CoreGradientStop(1.0, new Rgb(239, 68, 68)));

        var stateA = new PreviewLightingState(
            LightingMode.HardwareMetric,
            new Rgb(255, 168, 92),
            "aurora",
            0.85f,
            true,
            0f,
            HardwareDisplayStyle: HardwareDisplayStyle.WholeLight,
            HardwareReading: 64.0,
            HardwareLowThreshold: 40.0,
            HardwareHighThreshold: 85.0,
            HardwareColorRamp: rampA,
            HardwareCriticalPulse: true);
        var stateB = new PreviewLightingState(
            LightingMode.HardwareMetric,
            new Rgb(255, 168, 92),
            "aurora",
            0.85f,
            true,
            0f,
            HardwareDisplayStyle: HardwareDisplayStyle.WholeLight,
            HardwareReading: 64.0,
            HardwareLowThreshold: 40.0,
            HardwareHighThreshold: 85.0,
            HardwareColorRamp: rampB,
            HardwareCriticalPulse: true);

        Assert.Equal(stateA, stateB);
        Assert.Equal(stateA.GetHashCode(), stateB.GetHashCode());

        var nanA = stateA with { HardwareReading = double.NaN };
        var nanB = stateB with { HardwareReading = double.NaN };
        Assert.Equal(nanA, nanB);
        Assert.Equal(nanA.GetHashCode(), nanB.GetHashCode());

        Assert.NotEqual(stateA, stateA with { HardwareDisplayStyle = HardwareDisplayStyle.LevelGauge });
        Assert.NotEqual(stateA, stateA with { HardwareReading = 75.0 });
        Assert.NotEqual(stateA, stateA with { HardwareLowThreshold = 30.0 });
        Assert.NotEqual(stateA, stateA with { HardwareHighThreshold = 95.0 });
        Assert.NotEqual(stateA, stateA with { HardwareCriticalPulse = false });
        Assert.NotEqual(stateA, stateA with
        {
            HardwareColorRamp = ImmutableArray.Create(
                new CoreGradientStop(0.0, new Rgb(0, 255, 0)),
                new CoreGradientStop(1.0, new Rgb(239, 68, 68))),
        });
    }

    [AvaloniaFact]
    public void Non_targeted_hardware_metric_layers_render_ramp_colors_in_physical_and_zone_fallback_when_live_colors_absent()
    {
        var targeted = new DeviceConfig { Id = "targeted", Name = "Left Bar", Sku = "H6056", SegmentCount = 6 };
        var physicalOther = new DeviceConfig { Id = "other-phys", Name = "Desk Strip", Sku = "H619A", SegmentCount = 8 };

        var thermalRamp = ImmutableArray.Create(
            new CoreGradientStop(0.0, new Rgb(26, 189, 255)),
            new CoreGradientStop(1.0, new Rgb(239, 68, 68)));

        var targetedLayer = new PreviewLayer(
            targeted.Id,
            targeted.Name,
            LayoutBuilder.ResolveVisualZones(targeted),
            Colors: null,
            Enabled: true,
            RoomTransform: new RoomTransform(0.18, 0.5, 1.0, 0),
            PhysicalLayout: DeviceGeometryBuilder.Build(targeted),
            LightingState: new PreviewLightingState(LightingMode.Scene, new Rgb(255, 255, 255), "aurora", 0.85f, true, 0f));

        var physicalCoolLayer = new PreviewLayer(
            physicalOther.Id,
            physicalOther.Name,
            LayoutBuilder.ResolveVisualZones(physicalOther),
            Colors: null,
            Enabled: true,
            RoomTransform: new RoomTransform(0.82, 0.5, 1.0, 0),
            PhysicalLayout: DeviceGeometryBuilder.Build(physicalOther),
            LightingState: new PreviewLightingState(
                LightingMode.HardwareMetric,
                new Rgb(255, 255, 255),
                "aurora",
                1.0f,
                true,
                0f,
                HardwareDisplayStyle: HardwareDisplayStyle.WholeLight,
                HardwareReading: 40.0,
                HardwareLowThreshold: 40.0,
                HardwareHighThreshold: 85.0,
                HardwareColorRamp: thermalRamp,
                HardwareCriticalPulse: false));

        var physicalIdleLayer = physicalCoolLayer with { LightingState = null };
        var physicalHotLayer = physicalCoolLayer with
        {
            LightingState = physicalCoolLayer.LightingState!.Value with { HardwareReading = 85.0 },
        };

        RectN?[] fallbackZones =
        [
            new RectN(0.65, 0.25, 0.12, 0.15),
            new RectN(0.78, 0.45, 0.12, 0.15),
            new RectN(0.65, 0.65, 0.12, 0.15),
            new RectN(0.78, 0.75, 0.12, 0.15),
        ];

        var zoneCoolLayer = new PreviewLayer(
            "other-zone",
            "Zone Strip",
            fallbackZones,
            Colors: null,
            Enabled: true,
            RoomTransform: null,
            PhysicalLayout: null,
            LightingState: new PreviewLightingState(
                LightingMode.HardwareMetric,
                new Rgb(255, 255, 255),
                "aurora",
                1.0f,
                true,
                0f,
                HardwareDisplayStyle: HardwareDisplayStyle.WholeLight,
                HardwareReading: 40.0,
                HardwareLowThreshold: 40.0,
                HardwareHighThreshold: 85.0,
                HardwareColorRamp: thermalRamp,
                HardwareCriticalPulse: false));

        var zoneIdleLayer = zoneCoolLayer with { LightingState = null };
        var zoneHotLayer = zoneCoolLayer with
        {
            LightingState = zoneCoolLayer.LightingState!.Value with { HardwareReading = 85.0 },
        };

        var preview = new SpatialScenePreview
        {
            Width = 480,
            Height = 220,
            HighlightIds = ["targeted"],
            SceneId = "aurora",
            SpatialScenes = false,
            BrightnessPercent = 100,
            IsActive = false,
        };

        var window = new Window { Width = 520, Height = 260, Content = preview };
        try
        {
            window.Show();
            UiHarness.Pump();

            // Physical fallback verification.
            preview.Layers = [targetedLayer, physicalIdleLayer];
            var physIdlePixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, physicalCoolLayer];
            var physCoolPixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, physicalHotLayer];
            var physHotPixels = RenderPixels(preview, 480, 220);

            var physCoolVsIdle = SumRgbDiff(physIdlePixels, physCoolPixels, 480, 250, 470, 20, 200);
            var physCoolVsHot = SumRgbDiff(physCoolPixels, physHotPixels, 480, 250, 470, 20, 200);
            Assert.True(physCoolVsIdle > 500, $"Expected physical non-targeted HardwareMetric layer to differ from idle grey, got diff={physCoolVsIdle}.");
            Assert.True(physCoolVsHot > 500, $"Expected physical non-targeted HardwareMetric reading to change rendered colours, got diff={physCoolVsHot}.");

            // Zone fallback verification.
            preview.Layers = [targetedLayer, zoneIdleLayer];
            var zoneIdlePixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, zoneCoolLayer];
            var zoneCoolPixels = RenderPixels(preview, 480, 220);

            preview.Layers = [targetedLayer, zoneHotLayer];
            var zoneHotPixels = RenderPixels(preview, 480, 220);

            var zoneCoolVsIdle = SumRgbDiff(zoneIdlePixels, zoneCoolPixels, 480, 250, 470, 20, 200);
            var zoneCoolVsHot = SumRgbDiff(zoneCoolPixels, zoneHotPixels, 480, 250, 470, 20, 200);
            Assert.True(zoneCoolVsIdle > 200, $"Expected zone fallback HardwareMetric layer to differ from idle grey, got diff={zoneCoolVsIdle}.");
            Assert.True(zoneCoolVsHot > 200, $"Expected zone fallback HardwareMetric reading to change rendered colours, got diff={zoneCoolVsHot}.");
        }
        finally
        {
            window.Close();
        }
    }

    private static byte[] RenderPixels(SpatialScenePreview preview, int width, int height)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Avalonia.Vector(96, 96));
        using (var ctx = bitmap.CreateDrawingContext())
        {
            preview.Render(ctx);
        }

        var stride = width * 4;
        var buffer = new byte[stride * height];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), buffer.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        return buffer;
    }

    private static long SumRgbDiff(byte[] a, byte[] b, int width, int x0, int x1, int y0, int y1)
    {
        long sum = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = ((y * width) + x) * 4;
                sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            }
        }

        return sum;
    }
}

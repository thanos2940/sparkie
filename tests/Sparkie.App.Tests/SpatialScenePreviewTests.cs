using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Sparkie.App.Controls;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;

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
}

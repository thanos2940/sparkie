using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Sparkie.App.Controls;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Headless tests and benchmarks for <see cref="ScreenPreview"/> single-pass edge glow rendering.</summary>
public sealed class ScreenPreviewGlowTests
{
    private static readonly Color BackgroundColor = Color.FromRgb(0x10, 0x12, 0x18);
    private readonly ITestOutputHelper _output;

    public ScreenPreviewGlowTests(ITestOutputHelper output) => _output = output;

    [AvaloniaFact]
    public void Edge_glow_renders_expected_colors_around_each_edge()
    {
        var layers = new[]
        {
            new PreviewLayer(
                "edges",
                "Edge strip",
                [
                    new RectN(0.0, 0.25, 0.10, 0.50), // Left -> Red
                    new RectN(0.90, 0.25, 0.10, 0.50), // Right -> Green
                    new RectN(0.25, 0.0, 0.50, 0.10), // Top -> Blue
                    new RectN(0.25, 0.90, 0.50, 0.10), // Bottom -> Yellow
                ],
                [
                    new Rgb(255, 20, 20),
                    new Rgb(20, 255, 20),
                    new Rgb(20, 40, 255),
                    new Rgb(255, 230, 20),
                ],
                Enabled: true),
        };

        var (preview, window) = CreatePreviewWindow(layers);
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");

            // Sample 14px outside each monitor edge (outside the 4px bezel, inside the 40px glow margin).
            var leftPx = ReadPixel(frame, (int)(screen.Left - 14), (int)screen.Center.Y);
            var rightPx = ReadPixel(frame, (int)(screen.Right + 14), (int)screen.Center.Y);
            var topPx = ReadPixel(frame, (int)screen.Center.X, (int)(screen.Top - 14));
            var bottomPx = ReadPixel(frame, (int)screen.Center.X, (int)(screen.Bottom + 14));

            Assert.True(leftPx.R > BackgroundColor.R + 40 && leftPx.R > leftPx.G + 30 && leftPx.R > leftPx.B + 30, $"Expected red glow on left, got {leftPx}");
            Assert.True(rightPx.G > BackgroundColor.G + 40 && rightPx.G > rightPx.R + 30 && rightPx.G > rightPx.B + 30, $"Expected green glow on right, got {rightPx}");
            Assert.True(topPx.B > BackgroundColor.B + 40 && topPx.B > topPx.R + 30 && topPx.B > topPx.G + 30, $"Expected blue glow on top, got {topPx}");
            Assert.True(bottomPx.R > BackgroundColor.R + 40 && bottomPx.G > BackgroundColor.G + 35 && bottomPx.R > bottomPx.B + 30, $"Expected yellow glow on bottom, got {bottomPx}");
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Full_screen_zone_renders_glow_around_all_four_edges()
    {
        var layers = new[]
        {
            new PreviewLayer(
                "lamp",
                "Ambient lamp",
                [RectN.Full],
                [new Rgb(0, 220, 255)],
                Enabled: true),
        };

        var (preview, window) = CreatePreviewWindow(layers);
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");

            var samples = new[]
            {
                ("left", ReadPixel(frame, (int)(screen.Left - 14), (int)screen.Center.Y)),
                ("right", ReadPixel(frame, (int)(screen.Right + 14), (int)screen.Center.Y)),
                ("top", ReadPixel(frame, (int)screen.Center.X, (int)(screen.Top - 14))),
                ("bottom", ReadPixel(frame, (int)screen.Center.X, (int)(screen.Bottom + 14))),
            };

            foreach (var (edgeName, px) in samples)
            {
                Assert.True(
                    px.G > BackgroundColor.G + 30 && px.B > BackgroundColor.B + 40 && px.B > px.R + 30,
                    $"Expected cyan glow on {edgeName} edge for full-screen zone, got {px}");
            }
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Dark_segments_below_threshold_skip_glow_rendering_and_bitmap_allocation()
    {
        var layers = new[]
        {
            new PreviewLayer(
                "dark",
                "Dark strip",
                [
                    new RectN(0.0, 0.0, 0.15, 0.50),
                    new RectN(0.85, 0.0, 0.15, 0.50),
                    RectN.Full,
                ],
                [
                    new Rgb(0, 0, 0),
                    new Rgb(5, 5, 5),
                    new Rgb(4, 2, 5),
                ],
                Enabled: true),
        };

        var (preview, window) = CreatePreviewWindow(layers);
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            Assert.Equal(0, preview.LastGlowDrawCallCountForTesting);
            Assert.False(preview.HasGlowBitmapForTesting);

            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
            var leftPx = ReadPixel(frame, (int)(screen.Left - 14), (int)screen.Center.Y);
            Assert.Equal(BackgroundColor.R, leftPx.R);
            Assert.Equal(BackgroundColor.G, leftPx.G);
            Assert.Equal(BackgroundColor.B, leftPx.B);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Center_zone_outside_edge_reach_skips_glow_rendering()
    {
        var layers = new[]
        {
            new PreviewLayer(
                "center",
                "Center zone",
                [new RectN(0.40, 0.40, 0.20, 0.20)],
                [new Rgb(255, 80, 200)],
                Enabled: true),
        };

        var (preview, window) = CreatePreviewWindow(layers);
        try
        {
            Assert.Equal(0, preview.LastGlowDrawCallCountForTesting);
            Assert.False(preview.HasGlowBitmapForTesting);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Detaching_from_visual_tree_disposes_glow_bitmap_and_allows_reattach()
    {
        var (preview, window) = CreatePreviewWindow(Build15SegmentPerimeterLayers());
        try
        {
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            // Detach from visual tree: _glowBitmap must be disposed and cleared.
            window.Content = null;
            UiHarness.Pump();
            Assert.False(preview.HasGlowBitmapForTesting);

            // Re-attach and render: _glowBitmap is cleanly recreated without ObjectDisposedException.
            window.Content = preview;
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Resizing_across_extreme_bounds_clamps_safely_without_throwing()
    {
        var (preview, window) = CreatePreviewWindow(Build326SegmentMultiDeviceLayers());
        try
        {
            var sizes = new[]
            {
                new Size(96, 96),
                new Size(140, 420),
                new Size(900, 140),
                new Size(640, 400),
            };

            foreach (var size in sizes)
            {
                window.Width = size.Width;
                window.Height = size.Height;
                preview.Width = size.Width;
                preview.Height = size.Height;
                preview.InvalidateVisual();
                UiHarness.Pump();
                Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
            }
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Multi_device_glow_benchmark_uses_constant_draw_call_and_bounded_frame_time()
    {
        var layers15 = Build15SegmentPerimeterLayers();
        var layers326 = Build326SegmentMultiDeviceLayers();

        // Measure glow-focused frames (ShowZones = false) so timing reflects DrawGlow scaling directly.
        var (ms15, calls15, frame15) = RenderAndTime(layers15, showZones: false, frames: 30);
        var (ms326, calls326, frame326) = RenderAndTime(layers326, showZones: false, frames: 30);

        using (frame15)
        using (frame326)
        {
            var tag = Environment.GetEnvironmentVariable("SPARKIE_GLOW_TAG");
            if (!string.IsNullOrEmpty(tag))
            {
                frame15.Save($"/tmp/glow-{tag}-15seg.png", PngBitmapEncoderOptions.Default);
                frame326.Save($"/tmp/glow-{tag}-326seg.png", PngBitmapEncoderOptions.Default);
            }
        }

        _output.WriteLine($"Glow-only 15-segment avg: {ms15:F3} ms/frame ({calls15} draw call) | 326-segment avg: {ms326:F3} ms/frame ({calls326} draw call)");

        Assert.Equal(1, calls15);
        Assert.Equal(1, calls326);

        // Generous deterministic ceiling to avoid CI flakiness while catching regressions back to per-segment BoxShadows.
        Assert.True(ms326 < 100.0, $"Expected 326-segment glow frame time to stay bounded (< 100 ms), measured {ms326:F3} ms.");
    }

    [AvaloniaFact]
    public void Unchanged_layers_reuse_cached_glow_bitmap_across_frame_average_color_and_zone_updates()
    {
        var layers = Build15SegmentPerimeterLayers();
        var (preview, window) = CreatePreviewWindow(layers, showZones: false);
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
            var initialRecomputes = preview.GlowRecomputeCountForTesting;
            Assert.True(initialRecomputes >= 1);

            using var baselineFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
            var baselineBytes = CopyPixels(baselineFrame);
            var baselineLeft = ReadPixel(baselineFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
            var baselineTop = ReadPixel(baselineFrame, (int)screen.Center.X, (int)(screen.Top - 14));

            // Updating AverageGlowColor in edge-glow mode should not recompute the edge glow bitmap.
            preview.AverageGlowColor = new Rgb(40, 200, 120);
            UiHarness.Pump();
            Assert.Equal(initialRecomputes, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using (var afterAvgFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                Assert.Equal(baselineBytes, CopyPixels(afterAvgFrame));
            }

            // Updating Frame should not recompute the edge glow bitmap, and glow pixels outside the screen stay identical.
            preview.Frame = CreateSolidFrame(16, 9, new Rgb(30, 90, 210), sequence: 1);
            UiHarness.Pump();
            Assert.Equal(initialRecomputes, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            preview.Frame = CreateSolidFrame(16, 9, new Rgb(210, 80, 40), sequence: 2);
            UiHarness.Pump();
            Assert.Equal(initialRecomputes, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using (var afterLiveFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                Assert.Equal(baselineLeft, ReadPixel(afterLiveFrame, (int)(screen.Left - 14), (int)screen.Center.Y));
                Assert.Equal(baselineTop, ReadPixel(afterLiveFrame, (int)screen.Center.X, (int)(screen.Top - 14)));
            }

            // Toggling ShowZones should not recompute the edge glow bitmap.
            preview.ShowZones = true;
            UiHarness.Pump();
            Assert.Equal(initialRecomputes, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            // Clearing Frame and restoring ShowZones = false should match the baseline frame byte-for-byte.
            preview.Frame = null;
            preview.ShowZones = false;
            UiHarness.Pump();
            Assert.Equal(initialRecomputes, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using var restoredFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
            Assert.Equal(baselineBytes, CopyPixels(restoredFrame));
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Glow_cache_invalidates_on_color_mutation_enabled_toggle_and_dark_transition()
    {
        var zones = new List<RectN?> { new RectN(0.0, 0.25, 0.10, 0.50) };
        var colors = new List<Rgb> { new Rgb(255, 20, 20) };
        var layers = new[] { new PreviewLayer("left", "Left strip", zones, colors, Enabled: true) };

        var (preview, window) = CreatePreviewWindow(layers, showZones: false);
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            var countAfterInit = preview.GlowRecomputeCountForTesting;
            Assert.True(countAfterInit >= 1);

            using (var redFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var px = ReadPixel(redFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                Assert.True(px.R > px.B + 30, $"Expected red glow initially, got {px}");
            }

            // In-place color mutation on the same list/layer instance must invalidate the cache.
            colors[0] = new Rgb(20, 40, 255);
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.Equal(countAfterInit + 1, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using (var blueFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var px = ReadPixel(blueFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                Assert.True(px.B > px.R + 30, $"Expected blue glow after in-place color mutation, got {px}");
            }

            // Transitioning from glowing to dark must clear _glowCacheHasImage so no stale glow draws.
            colors[0] = new Rgb(0, 0, 0);
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.Equal(0, preview.LastGlowDrawCallCountForTesting);

            using (var darkFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var px = ReadPixel(darkFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                Assert.Equal(BackgroundColor, px);
            }

            // Re-lighting and toggling Enabled = false -> true must invalidate and update pixels.
            var countBeforeEnableToggle = preview.GlowRecomputeCountForTesting;
            preview.Layers = [new PreviewLayer("left", "Left strip", zones, [new Rgb(20, 255, 20)], Enabled: true)];
            UiHarness.Pump();
            Assert.Equal(countBeforeEnableToggle + 1, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using (var greenFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var px = ReadPixel(greenFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                Assert.True(px.G > px.R + 30, $"Expected green glow when enabled, got {px}");
            }

            preview.Layers = [new PreviewLayer("left", "Left strip", zones, [new Rgb(20, 255, 20)], Enabled: false)];
            UiHarness.Pump();
            Assert.Equal(0, preview.LastGlowDrawCallCountForTesting);

            using (var disabledFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var px = ReadPixel(disabledFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                Assert.Equal(BackgroundColor, px);
            }

            var countBeforeReenable = preview.GlowRecomputeCountForTesting;
            preview.Layers = [new PreviewLayer("left", "Left strip", zones, [new Rgb(20, 255, 20)], Enabled: true)];
            UiHarness.Pump();
            Assert.Equal(countBeforeReenable + 1, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Glow_cache_invalidates_on_zone_move_content_area_resize_mode_toggles_and_detach()
    {
        var zones = new List<RectN?> { new RectN(0.0, 0.25, 0.10, 0.50) };
        var colors = new List<Rgb> { new Rgb(255, 30, 30) };
        var layers = new[] { new PreviewLayer("strip", "Strip", zones, colors, Enabled: true) };

        var (preview, window) = CreatePreviewWindow(layers, showZones: false);
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            var recomputes = preview.GlowRecomputeCountForTesting;

            // Moving a zone in-place from left edge to right edge must invalidate and move the glow.
            zones[0] = new RectN(0.90, 0.25, 0.10, 0.50);
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.Equal(recomputes + 1, preview.GlowRecomputeCountForTesting);
            recomputes = preview.GlowRecomputeCountForTesting;

            using (var movedFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var leftPx = ReadPixel(movedFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                var rightPx = ReadPixel(movedFrame, (int)(screen.Right + 14), (int)screen.Center.Y);
                Assert.Equal(BackgroundColor, leftPx);
                Assert.True(rightPx.R > BackgroundColor.R + 40, $"Expected red glow on right edge after zone move, got {rightPx}");
            }

            // Changing ContentArea must invalidate the cache.
            preview.ContentArea = new RectN(0.0, 0.15, 1.0, 0.70);
            UiHarness.Pump();
            Assert.Equal(recomputes + 1, preview.GlowRecomputeCountForTesting);
            recomputes = preview.GlowRecomputeCountForTesting;

            // Resizing bounds must invalidate the cache.
            window.Width = 760;
            window.Height = 460;
            preview.Width = 760;
            preview.Height = 460;
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.True(preview.GlowRecomputeCountForTesting > recomputes);
            recomputes = preview.GlowRecomputeCountForTesting;

            // Toggling ShowGlow off and back on must invalidate and recompute.
            preview.ShowGlow = false;
            UiHarness.Pump();
            preview.ShowGlow = true;
            UiHarness.Pump();
            Assert.Equal(recomputes + 1, preview.GlowRecomputeCountForTesting);
            recomputes = preview.GlowRecomputeCountForTesting;

            // Toggling ShowAverageGlow on and back off must invalidate and recompute.
            preview.ShowAverageGlow = true;
            UiHarness.Pump();
            preview.ShowAverageGlow = false;
            UiHarness.Pump();
            Assert.Equal(recomputes + 1, preview.GlowRecomputeCountForTesting);
            recomputes = preview.GlowRecomputeCountForTesting;

            // Detaching from and reattaching to the visual tree must invalidate and recreate _glowBitmap.
            window.Content = null;
            UiHarness.Pump();
            Assert.False(preview.HasGlowBitmapForTesting);

            window.Content = preview;
            preview.InvalidateVisual();
            UiHarness.Pump();
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(recomputes + 1, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Empty_glow_states_cache_without_allocating_bitmap_on_repeated_redraws()
    {
        var layers = new[]
        {
            new PreviewLayer(
                "dark-and-center",
                "Dark and center",
                [new RectN(0.0, 0.0, 0.10, 0.50), new RectN(0.40, 0.40, 0.20, 0.20)],
                [new Rgb(5, 5, 5), new Rgb(255, 80, 200)],
                Enabled: true),
        };

        var (preview, window) = CreatePreviewWindow(layers, showZones: false);
        try
        {
            Assert.False(preview.HasGlowBitmapForTesting);
            Assert.Equal(0, preview.LastGlowDrawCallCountForTesting);
            Assert.Equal(0, preview.GlowRecomputeCountForTesting);

            for (var i = 0; i < 5; i++)
            {
                preview.Frame = CreateSolidFrame(16, 9, new Rgb((byte)(20 + (i * 20)), 40, 80), sequence: i + 1);
                UiHarness.Pump();
            }

            Assert.False(preview.HasGlowBitmapForTesting);
            Assert.Equal(0, preview.LastGlowDrawCallCountForTesting);
            Assert.Equal(0, preview.GlowRecomputeCountForTesting);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void New_layers_list_with_identical_edge_colors_hits_glow_cache()
    {
        var initialLayers = Build15SegmentPerimeterLayers();
        var (preview, window) = CreatePreviewWindow(initialLayers, showZones: false);
        try
        {
            var initialRecomputes = preview.GlowRecomputeCountForTesting;
            Assert.True(initialRecomputes >= 1);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            // Replace Layers with a brand-new List<PreviewLayer> containing identical edge zones/colors plus a disabled extra light.
            var cloned = new List<PreviewLayer>
            {
                new(
                    initialLayers[0].Id,
                    initialLayers[0].Name,
                    [.. initialLayers[0].Zones],
                    [.. initialLayers[0].Colors!],
                    Enabled: true),
                new("disabled-bulb", "Disabled Bulb", [RectN.Full], [new Rgb(255, 128, 0)], Enabled: false),
            };
            preview.Layers = cloned;
            UiHarness.Pump();

            Assert.Equal(initialRecomputes, preview.GlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void Average_glow_mode_uses_cached_low_res_bitmap_and_invalidates_on_color_change()
    {
        var preview = new ScreenPreview
        {
            Width = 640,
            Height = 400,
            ShowGlow = true,
            ShowZones = false,
            ShowAverageGlow = true,
            AverageGlowColor = new Rgb(255, 60, 20),
        };
        var window = new Window
        {
            Width = 640,
            Height = 400,
            Background = new SolidColorBrush(BackgroundColor),
            Content = preview,
        };
        window.Show();
        UiHarness.Pump();
        try
        {
            Assert.True(preview.TryGetScreenRect(out var screen, out _));
            Assert.True(preview.HasGlowBitmapForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);
            var recomputes = preview.AverageGlowRecomputeCountForTesting;
            Assert.Equal(1, recomputes);

            using (var redFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                var leftPx = ReadPixel(redFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
                var rightPx = ReadPixel(redFrame, (int)(screen.Right + 14), (int)screen.Center.Y);
                Assert.True(leftPx.R > BackgroundColor.R + 40 && leftPx.R > leftPx.B + 30, $"Expected orange-red average glow on left, got {leftPx}");
                Assert.True(rightPx.R > BackgroundColor.R + 40 && rightPx.R > rightPx.B + 30, $"Expected orange-red average glow on right, got {rightPx}");
            }

            // Repeated redraws with the same AverageGlowColor must reuse the cached low-res bitmap.
            for (var i = 0; i < 4; i++)
            {
                preview.Frame = CreateSolidFrame(16, 9, new Rgb((byte)(20 + (i * 30)), 80, 140), sequence: i + 1);
                UiHarness.Pump();
            }

            Assert.Equal(recomputes, preview.AverageGlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            // Changing AverageGlowColor must recompute once and update the glow color.
            preview.AverageGlowColor = new Rgb(20, 80, 255);
            UiHarness.Pump();
            Assert.Equal(recomputes + 1, preview.AverageGlowRecomputeCountForTesting);
            Assert.Equal(1, preview.LastGlowDrawCallCountForTesting);

            using var blueFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
            var bluePx = ReadPixel(blueFrame, (int)(screen.Left - 14), (int)screen.Center.Y);
            Assert.True(bluePx.B > BackgroundColor.B + 40 && bluePx.B > bluePx.R + 30, $"Expected blue average glow after change, got {bluePx}");
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    [AvaloniaFact]
    public void DeviceShapeView_steady_state_render_allocates_zero_bytes_with_selection_and_masks()
    {
        var layout = Sparkie.Core.Layout.DeviceGeometryBuilder.Build(new Sparkie.Core.Devices.DeviceConfig
        {
            Id = "bars",
            Name = "Flow Pro",
            Sku = "H6054",
            SegmentCount = 12,
        });

        var colors = Enumerable.Range(0, 12).Select(i => new Rgb((byte)(40 + (i * 15)), 120, 220)).ToArray();

        // Measure steady-state DeviceShapeView.Render (DualLightBars backdrop + selected segments mask + solid pens)
        // without Skia's per-call text/dashed-pen backend allocations.
        var view = new DeviceShapeView
        {
            Width = 320,
            Height = 200,
            Layout = layout,
            Colors = colors,
            SelectedSegments = [0, 1, 2],
            ShowLabels = false,
            ShowFirstSegmentMarker = false,
        };
        var window = new Window { Width = 320, Height = 200, Content = view };
        try
        {
            window.Show();
            UiHarness.Pump();

            using var rtb = new RenderTargetBitmap(new PixelSize(320, 200));
            using var dc = rtb.CreateDrawingContext();

            // Warm up brush cache, reusable bool[] masks, and JIT.
            for (var i = 0; i < 60; i++)
            {
                view.Render(dc);
            }

            const int frames = 100;
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < frames; i++)
            {
                view.Render(dc);
            }

            var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            _output.WriteLine($"DeviceShapeView steady-state render: {alloc} B across {frames} frames ({alloc / frames} B/frame)");
            Assert.Equal(0L, alloc / frames);

            // Also verify ExcludedSegments and UnplacedSegments masks render cleanly without throwing.
            view.ExcludedSegments = [11];
            view.UnplacedSegments = [10];
            view.Render(dc);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    private static (ScreenPreview Preview, Window Window) CreatePreviewWindow(
        IReadOnlyList<PreviewLayer> layers,
        bool showZones = true)
    {
        var preview = new ScreenPreview
        {
            Width = 640,
            Height = 400,
            ShowGlow = true,
            ShowZones = showZones,
            Layers = layers,
        };
        var window = new Window
        {
            Width = 640,
            Height = 400,
            Background = new SolidColorBrush(BackgroundColor),
            Content = preview,
        };
        window.Show();
        UiHarness.Pump();
        return (preview, window);
    }

    private static (double AvgMs, int DrawCalls, WriteableBitmap LastFrame) RenderAndTime(
        IReadOnlyList<PreviewLayer> layers,
        bool showZones,
        int frames)
    {
        var (preview, window) = CreatePreviewWindow(layers, showZones);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                preview.InvalidateVisual();
                UiHarness.Pump();
            }

            var sw = Stopwatch.StartNew();
            for (var i = 0; i < frames; i++)
            {
                preview.InvalidateVisual();
                UiHarness.Pump();
            }

            sw.Stop();
            var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
            return (sw.Elapsed.TotalMilliseconds / frames, preview.LastGlowDrawCallCountForTesting, frame);
        }
        finally
        {
            window.Close();
            UiHarness.Pump();
        }
    }

    private static Color ReadPixel(WriteableBitmap bitmap, int x, int y)
    {
        using var locked = bitmap.Lock();
        var clampedX = Math.Clamp(x, 0, bitmap.PixelSize.Width - 1);
        var clampedY = Math.Clamp(y, 0, bitmap.PixelSize.Height - 1);
        var offset = (clampedY * locked.RowBytes) + (clampedX * 4);
        var bytes = new byte[4];
        Marshal.Copy(locked.Address + offset, bytes, 0, 4);
        return bitmap.Format == Avalonia.Platform.PixelFormat.Rgba8888
            ? Color.FromArgb(bytes[3], bytes[0], bytes[1], bytes[2])
            : Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
    }

    private static byte[] CopyPixels(WriteableBitmap bitmap)
    {
        using var locked = bitmap.Lock();
        var buffer = new byte[locked.RowBytes * bitmap.PixelSize.Height];
        Marshal.Copy(locked.Address, buffer, 0, buffer.Length);
        return buffer;
    }

    private static ScreenFrame CreateSolidFrame(int width, int height, Rgb color, long sequence)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = color.B;
            bgra[i + 1] = color.G;
            bgra[i + 2] = color.R;
            bgra[i + 3] = 255;
        }

        return new ScreenFrame(width, height, bgra, sequence);
    }

    private static IReadOnlyList<PreviewLayer> Build15SegmentPerimeterLayers()
    {
        // 15-segment TV perimeter (H6199): 3 left, 5 top, 3 right, 4 bottom.
        var zones = new List<RectN?>(15);
        var colors = new List<Rgb>(15);
        for (var i = 0; i < 3; i++)
        {
            zones.Add(new RectN(0.0, i / 3.0, 0.12, 1.0 / 3.0));
            colors.Add(new Rgb(255, (byte)(40 + (i * 50)), 30));
        }

        for (var i = 0; i < 5; i++)
        {
            zones.Add(new RectN(i / 5.0, 0.0, 1.0 / 5.0, 0.12));
            colors.Add(new Rgb(30, (byte)(120 + (i * 25)), 255));
        }

        for (var i = 0; i < 3; i++)
        {
            zones.Add(new RectN(0.88, i / 3.0, 0.12, 1.0 / 3.0));
            colors.Add(new Rgb(40, 255, (byte)(60 + (i * 60))));
        }

        for (var i = 0; i < 4; i++)
        {
            zones.Add(new RectN(i / 4.0, 0.88, 1.0 / 4.0, 0.12));
            colors.Add(new Rgb(255, (byte)(200 - (i * 30)), 40));
        }

        return [new PreviewLayer("h6199", "TV backlight", zones, colors, Enabled: true)];
    }

    private static IReadOnlyList<PreviewLayer> Build326SegmentMultiDeviceLayers()
    {
        // H607C Floor Lamp 2 (174) + H6022 Table Lamp 2 (132) + H6046 Gaming Light Bars (20) = 326 segments.
        var floorZones = new List<RectN?>(174);
        var floorColors = new List<Rgb>(174);
        for (var i = 0; i < 174; i++)
        {
            floorZones.Add(new RectN(0.0, i / 174.0, 0.10, 1.0 / 174.0));
            floorColors.Add(Rgb.FromHsv((i * 0.17) % 1.0, 0.9, 0.95));
        }

        var tableZones = new List<RectN?>(132);
        var tableColors = new List<Rgb>(132);
        for (var i = 0; i < 132; i++)
        {
            tableZones.Add(new RectN(0.90, i / 132.0, 0.10, 1.0 / 132.0));
            tableColors.Add(Rgb.FromHsv(((i * 0.23) + 0.3) % 1.0, 0.9, 0.95));
        }

        var barZones = new List<RectN?>(20);
        var barColors = new List<Rgb>(20);
        for (var i = 0; i < 10; i++)
        {
            barZones.Add(new RectN(i / 10.0, 0.0, 0.10, 0.10));
            barColors.Add(Rgb.FromHsv((i * 0.19) % 1.0, 0.85, 0.95));
        }

        for (var i = 0; i < 10; i++)
        {
            barZones.Add(new RectN(i / 10.0, 0.90, 0.10, 0.10));
            barColors.Add(Rgb.FromHsv(((i * 0.29) + 0.5) % 1.0, 0.85, 0.95));
        }

        return
        [
            new PreviewLayer("h607c", "Floor Lamp 2", floorZones, floorColors, Enabled: true),
            new PreviewLayer("h6022", "Table Lamp 2", tableZones, tableColors, Enabled: true),
            new PreviewLayer("h6046", "Gaming Light Bars", barZones, barColors, Enabled: true),
        ];
    }
}

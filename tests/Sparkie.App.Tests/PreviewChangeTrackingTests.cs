using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class PreviewChangeTrackingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task MainViewModel_ThirtyIdenticalSnapshots_FiresFrameLayersAndVisualColorsOnce()
    {
        var config = CreateTwoDeviceConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        // Start sync so ApplyLatestSnapshot accepts snapshots, then detach engine events so we control all 30 ticks deterministically.
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        await ui.Host.Engine.StopAsync();

        // Clear preview state before the 30-snapshot run.
        ui.Main.Preview.Frame = null;
        UiHarness.Pump();

        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        var uploadsBefore = preview.BitmapUploadCount;

        var frameChanged = 0;
        var layersChanged = 0;
        var visualColorsChanged = 0;
        ui.Main.Preview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PreviewState.Frame))
            {
                frameChanged++;
            }
            else if (e.PropertyName == nameof(PreviewState.Layers))
            {
                layersChanged++;
            }
        };
        ui.Main.VisualColorsChanged += () => visualColorsChanged++;

        var multiColors = new[] { new Rgb(200, 40, 20), new Rgb(20, 200, 40), new Rgb(40, 20, 200), new Rgb(220, 220, 40) };
        var singleColor = new[] { new Rgb(180, 120, 60) };
        var devices = new[]
        {
            new DeviceSnapshot("strip1", "Strip", [], multiColors, OutputState.Running, "Running", 30, 30, multiColors),
            new DeviceSnapshot("bulb1", "Lamp", [], singleColor, OutputState.Running, "Running", 30, 30, singleColor),
        };

        var initialFrame = CreateFrame(160, 90, new Rgb(50, 100, 150), sequence: 1);

        // Tick 1: initial frame + initial colors.
        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(
            initialFrame,
            RectN.Full,
            devices,
            30,
            30,
            0.5,
            "Desktop Duplication · Display 1 · 1920×1080 → 160×90",
            null,
            null,
            new Rgb(50, 100, 150)));
        UiHarness.Pump();

        Assert.Equal(1, frameChanged);
        Assert.Equal(1, layersChanged);
        Assert.Equal(1, visualColorsChanged);
        Assert.Equal(1, preview.BitmapUploadCount - uploadsBefore);

        var initialLayers = ui.Main.Preview.Layers;
        var initialBulbColors = initialLayers[1].Colors;
        Assert.NotNull(initialBulbColors);

        // Remaining 29 identical snapshots (unchanged screen => Frame == null, same VisualColors).
        for (var i = 0; i < 29; i++)
        {
            ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(
                null,
                RectN.Full,
                devices,
                0,
                30,
                0.2,
                "Desktop Duplication · Display 1 · 1920×1080 → 160×90",
                null,
                null,
                new Rgb(50, 100, 150)));
            UiHarness.Pump();
        }

        Assert.Equal(1, frameChanged);
        Assert.Equal(1, layersChanged);
        Assert.Equal(1, visualColorsChanged);
        Assert.Equal(1, preview.BitmapUploadCount - uploadsBefore);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.Same(initialBulbColors, MainViewModel.ColorsForZones(singleColor, initialBulbColors.Count, initialBulbColors));
    }

    [AvaloniaFact]
    public async Task MainViewModel_OnSnapshot_CoalescesPendingFrameWhenUnchangedSnapshotArrivesBeforeDrain()
    {
        var config = CreateTwoDeviceConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        await ui.Main.StartSyncAsync();
        await ui.Host.Engine.StopAsync();
        ui.Main.Preview.Frame = null;
        UiHarness.Pump();

        var colors = new[] { new Rgb(10, 20, 30), new Rgb(40, 50, 60), new Rgb(70, 80, 90), new Rgb(100, 110, 120) };
        var devices = new[]
        {
            new DeviceSnapshot("strip1", "Strip", [], colors, OutputState.Running, "Running", 30, 30, colors),
        };

        var pendingFrame = CreateFrame(160, 90, new Rgb(255, 0, 128), sequence: 7);

        // Queue a frame-bearing snapshot followed immediately by a Frame == null unchanged snapshot before UI drains.
        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(pendingFrame, RectN.Full, devices, 30, 30, 0.5, "DXGI", null));
        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(null, RectN.Full, devices, 0, 30, 0.2, "DXGI", null));

        // Now drain the UI dispatcher: Preview.Frame must receive pendingFrame and not drop it.
        UiHarness.Pump();
        Assert.Same(pendingFrame, ui.Main.Preview.Frame);

        // Queue a newer frame followed by a CaptureError snapshot before drain: error must displace the pending frame.
        var newerFrame = CreateFrame(160, 90, new Rgb(0, 255, 0), sequence: 8);
        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(newerFrame, RectN.Full, devices, 30, 30, 0.5, "DXGI", null));
        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(null, RectN.Full, devices, 0, 0, 0, "DXGI", "Capture lost"));
        UiHarness.Pump();

        Assert.Null(ui.Main.Preview.Frame);
    }

    [AvaloniaFact]
    public void ScreenPreview_DetachAndReattach_RestoresBitmapWithoutNewFrame_AndSkipsRedundantUpload()
    {
        var frame = CreateFrame(160, 90, new Rgb(30, 180, 90), sequence: 1);
        var preview = new ScreenPreview
        {
            Width = 320,
            Height = 180,
            Frame = frame,
        };
        var host = new Border { Child = preview };
        var window = new Window { Width = 400, Height = 260, Content = host };
        window.Show();
        UiHarness.Pump();

        Assert.True(preview.HasBitmap);
        Assert.Equal(1, preview.BitmapUploadCount);

        // Detach from visual tree: bitmap is disposed.
        host.Child = null;
        UiHarness.Pump();
        Assert.False(preview.HasBitmap);
        Assert.Equal(1, preview.BitmapUploadCount);

        // Reattach while Frame stays unchanged: OnAttachedToVisualTree restores _bitmap immediately without a new frame.
        host.Child = preview;
        UiHarness.Pump();
        Assert.True(preview.HasBitmap);
        Assert.Equal(2, preview.BitmapUploadCount);
        Assert.Same(frame, preview.Frame);

        window.Close();
    }

    [AvaloniaFact]
    public async Task Benchmark_ThirtyTicks_SettledSolidColor_ZeroSteadyStateLayerRebuildsOrBitmapUploads()
    {
        var config = CreateTwoDeviceConfig();
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Lighting.SolidColor = new Rgb(255, 140, 40);

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        await ui.Main.StartSyncAsync();
        await ui.Host.Engine.StopAsync();
        UiHarness.Pump();

        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        var uploadsBefore = preview.BitmapUploadCount;
        var layersChanged = 0;
        var visualColorsChanged = 0;
        ui.Main.Preview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PreviewState.Layers))
            {
                layersChanged++;
            }
        };
        ui.Main.VisualColorsChanged += () => visualColorsChanged++;

        var settledStrip = new[] { new Rgb(255, 140, 40), new Rgb(255, 140, 40), new Rgb(255, 140, 40), new Rgb(255, 140, 40) };
        var settledLamp = new[] { new Rgb(255, 140, 40) };
        var devices = new[]
        {
            new DeviceSnapshot("strip1", "Strip", [], settledStrip, OutputState.Running, "Running", 0, 0, settledStrip),
            new DeviceSnapshot("bulb1", "Lamp", [], settledLamp, OutputState.Running, "Running", 0, 0, settledLamp),
        };

        for (var i = 0; i < 30; i++)
        {
            ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(null, RectN.Full, devices, 0, 30, 0.1, "Solid colour", null));
            UiHarness.Pump();
        }

        Assert.Equal(1, layersChanged);
        Assert.Equal(1, visualColorsChanged);
        Assert.Equal(0, preview.BitmapUploadCount - uploadsBefore);
    }

    [AvaloniaFact]
    public async Task Switching_pages_restores_preview_immediately_without_blank_bitmap()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        await ui.Main.StartSyncAsync();

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.Preview.Frame is not null, Timeout));
        var preview1 = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        Assert.True(preview1.HasBitmap);

        // Switch away to Lights and back to Sync.
        ui.ShowPage(AppPage.Lights);
        Assert.False(ui.Host.Engine.PreviewFrames);

        ui.ShowPage(AppPage.Sync);
        Assert.True(ui.Host.Engine.PreviewFrames);
        var preview2 = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        Assert.True(preview2.HasBitmap);

        await ui.Main.StopSyncAsync();
    }

    [AvaloniaFact]
    public async Task Settings_sliders_and_room_brightness_during_active_sync_skip_layer_rebuilds_and_preserve_live_colors()
    {
        var config = CreateTwoDeviceConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Desk";

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        await ui.Host.Engine.StopAsync();
        UiHarness.Pump();

        var multiColors = new[] { new Rgb(200, 40, 20), new Rgb(20, 200, 40), new Rgb(40, 20, 200), new Rgb(220, 220, 40) };
        var singleColor = new[] { new Rgb(180, 120, 60) };
        var devices = new[]
        {
            new DeviceSnapshot("strip1", "Strip", [], multiColors, OutputState.Running, "Running", 30, 30, multiColors),
            new DeviceSnapshot("bulb1", "Lamp", [], singleColor, OutputState.Running, "Running", 30, 30, singleColor),
        };
        var frame = CreateFrame(160, 90, new Rgb(50, 100, 150), sequence: 1);

        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(frame, RectN.Full, devices, 30, 30, 0.5, "DXGI", null));
        UiHarness.Pump();

        var initialLayers = ui.Main.Preview.Layers;
        Assert.All(initialLayers, l => Assert.NotNull(l.Colors));

        var layersChanged = 0;
        var colorWipes = 0;
        ui.Main.Preview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PreviewState.Layers))
            {
                layersChanged++;
                if (ui.Main.Preview.Layers.Any(l => l.Colors is null))
                {
                    colorWipes++;
                }
            }
        };

        for (var i = 0; i < 20; i++)
        {
            ui.Main.SettingsPage.SaturationPercent = 100 + i;
            ui.Main.SettingsPage.BrightnessPercent = 80 + (i % 15);
            ui.Main.SetRoomBrightness("Desk", 50 + i);
            ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(null, RectN.Full, devices, 0, 30, 0.2, "DXGI", null));
            UiHarness.Pump();
        }

        Assert.Equal(0, layersChanged);
        Assert.Equal(0, colorWipes);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.All(ui.Main.Preview.Layers, l => Assert.NotNull(l.Colors));
        Assert.True(ui.Main.HasPendingSave);
        Assert.True(ui.Main.IsSavePending);

        await ui.Main.StopSyncAsync();
    }

    [AvaloniaFact]
    public async Task Geometry_edits_during_active_sync_rebuild_layers_immediately_and_StopSync_clears_live_colors()
    {
        var config = CreateTwoDeviceConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        await ui.Host.Engine.StopAsync();
        UiHarness.Pump();

        var multiColors = new[] { new Rgb(200, 40, 20), new Rgb(20, 200, 40), new Rgb(40, 20, 200), new Rgb(220, 220, 40) };
        var singleColor = new[] { new Rgb(180, 120, 60) };
        var devices = new[]
        {
            new DeviceSnapshot("strip1", "Strip", [], multiColors, OutputState.Running, "Running", 30, 30, multiColors),
            new DeviceSnapshot("bulb1", "Lamp", [], singleColor, OutputState.Running, "Running", 30, 30, singleColor),
        };
        var frame = CreateFrame(160, 90, new Rgb(50, 100, 150), sequence: 1);

        ui.Main.DeliverSnapshotForTesting(new EngineSnapshot(frame, RectN.Full, devices, 30, 30, 0.5, "DXGI", null));
        UiHarness.Pump();

        var strip = ui.Main.Devices[0];
        var layersBeforeRename = ui.Main.Preview.Layers;
        var stripColorsBeforeRename = layersBeforeRename[0].Colors;
        var bulbColorsBeforeRename = layersBeforeRename[1].Colors;
        Assert.NotNull(stripColorsBeforeRename);
        Assert.NotNull(bulbColorsBeforeRename);

        // Non-zone-count layer rebuild (rename) during active sync rebuilds layers and preserves live colors.
        strip.Name = "Renamed Strip";
        Assert.NotSame(layersBeforeRename, ui.Main.Preview.Layers);
        Assert.Equal("Renamed Strip", ui.Main.Preview.Layers[0].Name);
        Assert.Same(stripColorsBeforeRename, ui.Main.Preview.Layers[0].Colors);
        Assert.Same(bulbColorsBeforeRename, ui.Main.Preview.Layers[1].Colors);

        // Geometry edit that changes zone count during active sync rebuilds layers immediately,
        // falls back to null colors for the resized device, and preserves live colors for unchanged devices.
        var layersBeforeResize = ui.Main.Preview.Layers;
        strip.SegmentCount = 6;
        Assert.NotSame(layersBeforeResize, ui.Main.Preview.Layers);
        Assert.Equal(6, ui.Main.Preview.Layers[0].Zones.Count);
        Assert.Null(ui.Main.Preview.Layers[0].Colors);
        Assert.Same(bulbColorsBeforeRename, ui.Main.Preview.Layers[1].Colors);

        // StopSyncAsync must clear all live PreviewLayer.Colors back to null.
        await ui.Main.StopSyncAsync();
        Assert.False(ui.Main.IsSyncing);
        Assert.All(ui.Main.Preview.Layers, l => Assert.Null(l.Colors));
    }

    private static AppConfig CreateTwoDeviceConfig()
    {
        var config = new AppConfig();
        config.Devices.Add(new DeviceConfig
        {
            Id = "strip1",
            Name = "Strip",
            Sku = "H6199",
            Transport = TransportKind.Lan,
            Address = "LAN",
            SegmentCount = 4,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Top }],
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "bulb1",
            Name = "Lamp",
            Sku = "H6008",
            Transport = TransportKind.Lan,
            Address = "LAN",
            LanMode = LanStreamMode.ColorWc,
            SegmentCount = 1,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.Left }],
        });
        return config;
    }

    private static ScreenFrame CreateFrame(int width, int height, Rgb color, long sequence)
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
}

using System.ComponentModel;
using Avalonia.Headless.XUnit;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class DeviceChangeScopeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static AppConfig CreateMultiRoomConfig()
    {
        var config = new AppConfig();
        (string name, string sku, int segs, string room, TransportKind transport)[] specs =
        [
            ("Flow Pro", "H6054", 12, "Desk", TransportKind.Lan),
            ("T1 Strip", "H6199", 15, "Desk", TransportKind.Ble),
            ("Desk Bulb", "H6008", 1, "Living", TransportKind.Ble),
            ("Wall Strip", "H617C", 15, "Living", TransportKind.Ble),
            ("Table Lamp 2", "H6022", 16, "Bedroom", TransportKind.Lan),
            ("Neon Rope", "H61D5", 13, "Bedroom", TransportKind.Lan),
        ];

        for (var i = 0; i < specs.Length; i++)
        {
            var (name, sku, segs, room, transport) = specs[i];
            config.Devices.Add(new DeviceConfig
            {
                Id = $"dev-{i + 1}",
                Name = name,
                Sku = sku,
                SegmentCount = segs,
                Room = room,
                Transport = transport,
                Address = i == 0 ? "LAN" : (transport == TransportKind.Lan ? $"192.168.1.{10 + i}" : $"AA:BB:CC:DD:EE:0{i + 1}"),
                Enabled = true,
                SortOrder = i,
            });
        }

        return config;
    }

    [AvaloniaFact]
    public async Task Scalar_sliders_do_not_rebuild_layouts_or_broadcast_to_rooms_and_tray_but_queue_save()
    {
        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        var device = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = device;
        ui.Main.LayoutPage.SelectedDevice = device;
        UiHarness.Pump();

        using var tray = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });

        // Capture initial object references before any scalar slider edits.
        var initialLayers = ui.Main.Preview.Layers;
        var initialLightsLayout = ui.Main.LightsPage.SelectedDeviceLayout;
        var initialLayoutPageLayout = ui.Main.LayoutPage.DeviceLayout;
        var initialPhysicalLayout = device.PhysicalLayout;
        var initialVisualToHardware = device.VisualToHardware;

        Assert.NotNull(initialLayers);
        Assert.NotNull(initialLightsLayout);
        Assert.NotNull(initialLayoutPageLayout);

        var trayEvents = new List<string?>();
        var roomGroupEvents = new List<string?>();
        var allEvents = new List<(string Source, string? Property)>();

        void Track(string source, INotifyPropertyChanged target) =>
            target.PropertyChanged += (_, e) => allEvents.Add((source, e.PropertyName));

        Track("Main", ui.Main);
        Track("LightsPage", ui.Main.LightsPage);
        Track("LayoutPage", ui.Main.LayoutPage);
        Track("AmbientPage", ui.Main.AmbientPage);
        Track("Preview", ui.Main.Preview);
        foreach (var d in ui.Main.Devices)
        {
            Track($"Device:{d.Id}", d);
        }

        foreach (var rg in ui.Main.RoomGroups)
        {
            Track($"MainRoom:{rg.Key}", rg);
            rg.PropertyChanged += (_, e) => roomGroupEvents.Add(e.PropertyName);
        }

        foreach (var rg in ui.Main.LightsPage.FilteredRoomGroups)
        {
            Track($"LightsRoom:{rg.Key}", rg);
            rg.PropertyChanged += (_, e) => roomGroupEvents.Add(e.PropertyName);
        }

        Track("Tray", tray);
        tray.PropertyChanged += (_, e) => trayEvents.Add(e.PropertyName);

        (string Name, Action MutateFirst, Action MutateDrag)[] scalarUpdates =
        [
            ("BrightnessPercent", () => device.BrightnessPercent = 65, () => device.BrightnessPercent = 64),
            ("RelativeBrightnessPercent", () => device.RelativeBrightnessPercent = 40, () => device.RelativeBrightnessPercent = 41),
            ("RedGainPercent", () => device.RedGainPercent = 85, () => device.RedGainPercent = 84),
            ("GreenGainPercent", () => device.GreenGainPercent = 90, () => device.GreenGainPercent = 89),
            ("BlueGainPercent", () => device.BlueGainPercent = 75, () => device.BlueGainPercent = 74),
            ("ColorTemperatureK", () => device.ColorTemperatureK = 4500, () => device.ColorTemperatureK = 4600),
            ("Gamma", () => device.Gamma = 1.4, () => device.Gamma = 1.45),
        ];

        // Rooms show the average brightness of their lights, so a light's brightness may refresh that one value and nothing else.
        void AssertOnlyRoomAverage(bool changesBrightness)
        {
            if (changesBrightness)
            {
                Assert.All(roomGroupEvents, p => Assert.Equal(nameof(DeviceRoomGroupViewModel.BrightnessPercent), p));
            }
            else
            {
                Assert.Empty(roomGroupEvents);
            }
        }

        foreach (var (name, mutateFirst, mutateDrag) in scalarUpdates)
        {
            ui.Main.FlushSave();
            Assert.False(ui.Main.HasPendingSave);

            trayEvents.Clear();
            roomGroupEvents.Clear();

            mutateFirst();

            Assert.True(ui.Main.HasPendingSave, $"{name} should schedule an auto-save.");
            Assert.True(ui.Main.IsSavePending, $"{name} should mark IsSavePending true.");
            Assert.Same(initialLayers, ui.Main.Preview.Layers);
            Assert.Same(initialLightsLayout, ui.Main.LightsPage.SelectedDeviceLayout);
            Assert.Same(initialLayoutPageLayout, ui.Main.LayoutPage.DeviceLayout);
            Assert.Same(initialPhysicalLayout, device.PhysicalLayout);
            Assert.Same(initialVisualToHardware, device.VisualToHardware);
            Assert.Empty(trayEvents);
            AssertOnlyRoomAverage(name == "BrightnessPercent");

            // Steady-state drag tick while save is already pending must fire <= 3 PropertyChanged events total.
            allEvents.Clear();
            trayEvents.Clear();
            roomGroupEvents.Clear();

            mutateDrag();

            Assert.True(ui.Main.HasPendingSave);
            Assert.Same(initialLayers, ui.Main.Preview.Layers);
            Assert.Same(initialLightsLayout, ui.Main.LightsPage.SelectedDeviceLayout);
            Assert.Same(initialLayoutPageLayout, ui.Main.LayoutPage.DeviceLayout);
            Assert.Same(initialPhysicalLayout, device.PhysicalLayout);
            Assert.Same(initialVisualToHardware, device.VisualToHardware);
            Assert.Empty(trayEvents);
            AssertOnlyRoomAverage(name == "BrightnessPercent");
            Assert.True(
                allEvents.Count <= 3,
                $"{name} drag tick fired {allEvents.Count} PropertyChanged events (expected <= 3): " +
                string.Join(", ", allEvents.Select(e => $"{e.Source}.{e.Property}")));
        }

        // ResetColorCalibration and RestoreColorCalibration also stay within ConfigOnly and preserve cached geometry.
        ui.Main.FlushSave();
        trayEvents.Clear();
        roomGroupEvents.Clear();

        device.ResetColorCalibration();

        Assert.True(ui.Main.HasPendingSave);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.Same(initialLightsLayout, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.Same(initialLayoutPageLayout, ui.Main.LayoutPage.DeviceLayout);
        Assert.Same(initialPhysicalLayout, device.PhysicalLayout);
        Assert.Same(initialVisualToHardware, device.VisualToHardware);
        Assert.Empty(trayEvents);
        AssertOnlyRoomAverage(changesBrightness: true);

        ui.Main.FlushSave();
        trayEvents.Clear();
        roomGroupEvents.Clear();

        device.RestoreColorCalibration(0.8, 0.25f, 0.9, 0.95, 0.85, 5200, 1.2f);

        Assert.True(ui.Main.HasPendingSave);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.Same(initialLightsLayout, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.Same(initialLayoutPageLayout, ui.Main.LayoutPage.DeviceLayout);
        Assert.Same(initialPhysicalLayout, device.PhysicalLayout);
        Assert.Same(initialVisualToHardware, device.VisualToHardware);
        Assert.Empty(trayEvents);
        AssertOnlyRoomAverage(changesBrightness: true);
    }

    [AvaloniaFact]
    public async Task Engine_only_device_parameters_do_not_rebuild_layouts_or_broadcast_to_rooms_and_tray()
    {
        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        var device = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = device;
        ui.Main.LayoutPage.SelectedDevice = device;
        UiHarness.Pump();

        using var tray = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });

        var initialLayers = ui.Main.Preview.Layers;
        var initialLightsLayout = ui.Main.LightsPage.SelectedDeviceLayout;
        var initialLayoutPageLayout = ui.Main.LayoutPage.DeviceLayout;

        var trayEvents = 0;
        tray.PropertyChanged += (_, _) => trayEvents++;

        device.RazerGradient = !device.RazerGradient;
        device.RazerStartDelayMs = 250;
        device.BleEncryption = Choices.Find(Choices.Encryption, BleEncryptionMode.On);
        device.BlePacketsPerSecond = 25;
        device.MaxFps = 45;
        device.TurnOnWhenSyncStarts = !device.TurnOnWhenSyncStarts;

        Assert.True(ui.Main.HasPendingSave);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.Same(initialLightsLayout, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.Same(initialLayoutPageLayout, ui.Main.LayoutPage.DeviceLayout);
        Assert.Equal(0, trayEvents);
    }

    [AvaloniaFact]
    public async Task Non_scalar_mutations_still_update_rooms_preview_layers_layout_history_and_tray()
    {
        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        var device = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = device;
        ui.Main.LayoutPage.SelectedDevice = device;
        UiHarness.Pump();

        using var tray = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });

        // 1. Room update -> updates RoomGroups and LightsPage.FilteredRoomGroups without replacing geometry.
        var layersBeforeRoom = ui.Main.Preview.Layers;
        device.Room = "Studio";
        Assert.Contains(ui.Main.RoomGroups, g => g.Name == "Studio" && g.Devices.Contains(device));
        Assert.Contains(ui.Main.LightsPage.FilteredRoomGroups, g => g.Name == "Studio" && g.Devices.Contains(device));
        Assert.Same(layersBeforeRoom, ui.Main.Preview.Layers);

        // 2. Name update -> updates Preview.Layers label and AmbientPage target label.
        var layersBeforeName = ui.Main.Preview.Layers;
        device.Name = "Studio Bars";
        Assert.NotSame(layersBeforeName, ui.Main.Preview.Layers);
        Assert.Contains(ui.Main.Preview.Layers, l => l.Id == device.Id && l.Name == "Studio Bars");
        Assert.Contains(ui.Main.AmbientPage.Targets, t => ReferenceEquals(t.Device, device) && t.Label == "Studio Bars");

        // 3. Enabled update -> updates Preview.Layers, room group state, and lighting status.
        var layersBeforeEnabled = ui.Main.Preview.Layers;
        var studioGroup = ui.Main.RoomGroups.Single(g => g.Name == "Studio");
        Assert.True(studioGroup.IsAllEnabled);
        device.Enabled = false;
        Assert.NotSame(layersBeforeEnabled, ui.Main.Preview.Layers);
        Assert.False(studioGroup.IsAllEnabled);
        device.Enabled = true;

        // 4. SegmentCount update -> updates Preview.Layers, SelectedDeviceLayout, LayoutPage.DeviceLayout, and resets layout undo history.
        ui.Main.LayoutPage.FlipHorizontalCommand.Execute(null);
        Assert.True(ui.Main.LayoutPage.CanUndo);
        var layersBeforeSegs = ui.Main.Preview.Layers;
        var lightsLayoutBeforeSegs = ui.Main.LightsPage.SelectedDeviceLayout;
        var layoutPageBeforeSegs = ui.Main.LayoutPage.DeviceLayout;

        device.SegmentCount = 10;

        Assert.NotSame(layersBeforeSegs, ui.Main.Preview.Layers);
        Assert.NotSame(lightsLayoutBeforeSegs, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.NotSame(layoutPageBeforeSegs, ui.Main.LayoutPage.DeviceLayout);
        Assert.Equal(10, ui.Main.LayoutPage.DeviceLayout!.Nodes.Count);
        Assert.False(ui.Main.LayoutPage.CanUndo);

        // 5. SetLightingModeOverride / ClearLightingOverride -> updates TrayFlyoutViewModel and AmbientPage without rebuilding geometry.
        var layersBeforeOverride = ui.Main.Preview.Layers;
        var trayNotified = false;
        tray.PropertyChanged += (_, _) => trayNotified = true;

        device.SetLightingModeOverride(LightingMode.SolidColor);

        Assert.True(trayNotified);
        Assert.True(tray.IsMixedMode);
        Assert.True(ui.Main.HasAnyLightingOverrides);
        Assert.True(ui.Main.AmbientPage.HasAnyOverrides);
        Assert.Same(layersBeforeOverride, ui.Main.Preview.Layers);

        device.ClearLightingOverride();

        Assert.False(tray.IsMixedMode);
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(ui.Main.AmbientPage.HasAnyOverrides);
    }

    [AvaloniaFact]
    public async Task Live_calibration_still_submits_updated_color_on_scalar_slider_changes()
    {
        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        var device = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = device;
        ui.Main.LayoutPage.SelectedDevice = device;
        UiHarness.Pump();

        await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Light.RazerFrames.IsEmpty, Timeout));

        var layersBefore = ui.Main.Preview.Layers;
        var lightsLayoutBefore = ui.Main.LightsPage.SelectedDeviceLayout;
        var layoutBefore = ui.Main.LayoutPage.DeviceLayout;

        var baselineFrame = ui.Light.RazerFrames.Last()[0];
        var frameCountBefore = ui.Light.RazerFrames.Count;

        device.BrightnessPercent = 35;

        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Light.RazerFrames.Count > frameCountBefore && ui.Light.RazerFrames.Last()[0] != baselineFrame,
            Timeout));
        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Same(lightsLayoutBefore, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.Same(layoutBefore, ui.Main.LayoutPage.DeviceLayout);

        ui.Main.LightsPage.Calibration?.CancelCommand.Execute(null);
        UiHarness.Pump();
    }

    [AvaloniaFact]
    public async Task Active_device_test_still_restarts_timer_and_refreshes_on_scalar_slider_changes()
    {
        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        var device = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = device;
        ui.Main.LayoutPage.SelectedDevice = device;
        UiHarness.Pump();

        await ui.Main.LightsPage.TestCommand.ExecuteAsync("White");
        Assert.Same(device, ui.Main.TestingDevice);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Light.RazerFrames.IsEmpty, Timeout));

        var layersBefore = ui.Main.Preview.Layers;
        var lightsLayoutBefore = ui.Main.LightsPage.SelectedDeviceLayout;
        var layoutBefore = ui.Main.LayoutPage.DeviceLayout;

        var framesBefore = ui.Light.RazerFrames.Count;

        device.BrightnessPercent = 50;

        Assert.True(ui.Main.HasPendingTestUpdate);
        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Same(lightsLayoutBefore, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.Same(layoutBefore, ui.Main.LayoutPage.DeviceLayout);

        Assert.True(await UiHarness.WaitUntilAsync(
            () => !ui.Main.HasPendingTestUpdate && ui.Light.RazerFrames.Count > framesBefore,
            Timeout));

        await ui.Main.LightsPage.TestCommand.ExecuteAsync("Off");
    }

    [AvaloniaFact]
    public async Task Legacy_DeviceViewModel_constructor_and_NotifyDeviceChanged_default_scope_remain_compatible()
    {
        var callbackCount = 0;
        var standalone = new DeviceViewModel(new DeviceConfig { Name = "Lamp" }, _ => callbackCount++);
        standalone.BrightnessPercent = 50;
        Assert.Equal(1, callbackCount);

        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        var device = ui.Main.Devices[0];
        ui.Main.LightsPage.SelectedDevice = device;
        ui.Main.LayoutPage.SelectedDevice = device;
        UiHarness.Pump();

        var layersBefore = ui.Main.Preview.Layers;
        var lightsLayoutBefore = ui.Main.LightsPage.SelectedDeviceLayout;
        var layoutBefore = ui.Main.LayoutPage.DeviceLayout;

        ui.Main.NotifyDeviceChanged(device);

        Assert.NotSame(layersBefore, ui.Main.Preview.Layers);
        Assert.NotSame(lightsLayoutBefore, ui.Main.LightsPage.SelectedDeviceLayout);
        Assert.NotSame(layoutBefore, ui.Main.LayoutPage.DeviceLayout);
    }

    [AvaloniaFact]
    public async Task Settings_sliders_presets_and_room_brightness_skip_layer_rebuilds_preserve_save_tracking_and_deduplicate_preset_notifications()
    {
        await using var ui = UiHarness.Create(CreateMultiRoomConfig());
        UiHarness.Pump();

        var settings = ui.Main.SettingsPage;
        var initialLayers = ui.Main.Preview.Layers;
        Assert.NotNull(initialLayers);

        var presetProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(SettingsPageViewModel.ActivePreset),
            nameof(SettingsPageViewModel.IsMoviePreset),
            nameof(SettingsPageViewModel.IsGamePreset),
            nameof(SettingsPageViewModel.IsRelaxPreset),
            nameof(SettingsPageViewModel.IsAccuratePreset),
        };
        var presetEvents = new List<string>();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null && presetProperties.Contains(e.PropertyName))
            {
                presetEvents.Add(e.PropertyName);
            }
        };

        // Start from a known preset.
        settings.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        Assert.Equal(SyncPresetKind.Movie, settings.ActivePreset);
        Assert.True(settings.IsMoviePreset);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);
        Assert.True(ui.Main.IsSavePending);

        // Transitioning Movie -> Custom notifies all 5 preset properties once.
        ui.Main.FlushSave();
        presetEvents.Clear();
        settings.SaturationPercent = 130;
        Assert.Equal(SyncPresetKind.Custom, settings.ActivePreset);
        Assert.False(settings.IsMoviePreset);
        Assert.Equal(5, presetEvents.Count);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);
        Assert.True(ui.Main.IsSavePending);

        // Subsequent drag ticks while staying Custom fire zero preset notifications and zero layer rebuilds.
        ui.Main.FlushSave();
        presetEvents.Clear();
        settings.SaturationPercent = 131;
        settings.SaturationPercent = 132;
        settings.ReactionSpeed = 60;
        settings.BrightnessPercent = 90;
        settings.RelativeBrightnessPercent = 25;
        settings.IgnoreSmallChanges = 3;
        Assert.Empty(presetEvents);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);
        Assert.True(ui.Main.IsSavePending);

        // ResetColor, UndoColorReset, and ExtraLanAddresses also skip layer rebuilds and queue saves.
        ui.Main.FlushSave();
        settings.ResetColorCommand.Execute(null);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);

        ui.Main.FlushSave();
        settings.UndoColorResetCommand.Execute(null);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);

        ui.Main.FlushSave();
        settings.ExtraLanAddresses = "192.168.1.99";
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);

        // Returning to Movie from Custom notifies preset indicators again.
        settings.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        settings.SaturationPercent = 140;
        Assert.Equal(SyncPresetKind.Custom, settings.ActivePreset);
        presetEvents.Clear();
        settings.SaturationPercent = 125;
        Assert.Equal(SyncPresetKind.Movie, settings.ActivePreset);
        Assert.True(settings.IsMoviePreset);
        Assert.Equal(5, presetEvents.Count);

        // SetRoomBrightness skips layer rebuilds, updates room devices, and queues save.
        ui.Main.FlushSave();
        ui.Main.SetRoomBrightness("Desk", 55);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
        Assert.True(ui.Main.HasPendingSave);
        Assert.True(ui.Main.IsSavePending);
        Assert.All(
            ui.Main.Devices.Where(d => d.Room == "Desk"),
            d => Assert.Equal(55, d.BrightnessPercent));

        // SetDevicesBrightness ignores devices not owned by MainViewModel.
        var foreign = new DeviceViewModel(new DeviceConfig { Name = "Foreign", Brightness = 1.0 }, _ => { });
        ui.Main.FlushSave();
        ui.Main.SetDevicesBrightness([foreign], 20);
        Assert.Equal(100, foreign.BrightnessPercent);
        Assert.False(ui.Main.HasPendingSave);
        Assert.Same(initialLayers, ui.Main.Preview.Layers);
    }
}

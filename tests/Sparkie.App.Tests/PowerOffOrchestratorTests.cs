using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Protocol;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class PowerOffOrchestratorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static AppConfig ThreeLightsConfig() => new()
    {
        Devices =
        [
            new DeviceConfig
            {
                Id = "desk-strip",
                Name = "Desk Strip",
                Sku = "H6199",
                Transport = TransportKind.Lan,
                Address = "LAN",
                LanMode = LanStreamMode.Razer,
                RazerStartDelayMs = 0,
                Room = "Desk",
                Enabled = true,
            },
            new DeviceConfig
            {
                Id = "monitor-backlight",
                Name = "Monitor Backlight",
                Sku = "H6056",
                Transport = TransportKind.Lan,
                Address = "LAN",
                LanMode = LanStreamMode.Razer,
                RazerStartDelayMs = 0,
                Room = "Desk",
                Enabled = true,
            },
            new DeviceConfig
            {
                Id = "corner-lamp",
                Name = "Corner Lamp",
                Sku = "H6076",
                Transport = TransportKind.Ble,
                Address = "A4:C1:38:00:00:99",
                Room = "Living Room",
                Enabled = true,
            },
        ],
    };

    [AvaloniaFact]
    public async Task Power_off_timeout_sets_inline_problem_text_shows_banner_and_retries_only_failed_device()
    {
        await using var ui = UiHarness.Create(ThreeLightsConfig());
        ui.Main.PowerOffTimeout = TimeSpan.FromMilliseconds(120);

        var failCornerLamp = true;
        ui.Bluetooth.OnConnectAsync = (address, ct) =>
        {
            if (failCornerLamp && string.Equals(address, "A4:C1:38:00:00:99", StringComparison.OrdinalIgnoreCase))
            {
                return Task.Delay(System.Threading.Timeout.Infinite, ct);
            }

            return Task.CompletedTask;
        };

        var navPowerOff = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "NavPowerOffAllButton");
        Assert.True(navPowerOff.IsEnabled);
        Assert.Same(ui.Main.PowerOffAllLightsCommand, navPowerOff.Command);

        await ui.Main.PowerOffAllLightsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var deskStrip = ui.Main.Devices[0];
        var monitorBacklight = ui.Main.Devices[1];
        var cornerLamp = ui.Main.Devices[2];

        // Desk Strip & Monitor Backlight succeeded cleanly; Corner Lamp shows inline timeout error.
        Assert.False(deskStrip.HasProblem);
        Assert.False(monitorBacklight.HasProblem);
        Assert.True(cornerLamp.HasPowerOffError);
        Assert.True(cornerLamp.HasProblem);
        Assert.True(cornerLamp.IsProblemError);
        Assert.Contains("Couldn't power off: timed out", cornerLamp.ProblemText);

        // Global banner shows the failed light with Retry, View log, and Dismiss actions.
        Assert.True(ui.Main.HasBanner);
        Assert.True(ui.Main.IsBannerError);
        Assert.True(ui.Main.CanRetryNotice);
        Assert.Equal("Retry", ui.Main.NoticeRetryText);
        Assert.True(ui.Main.ShowNoticeLogAction);
        Assert.NotNull(ui.Main.Notice);
        Assert.Contains("Corner Lamp", ui.Main.Notice);
        Assert.Contains("Bluetooth timed out", ui.Main.Notice);

        var banner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "GlobalBanner");
        Assert.True(banner.IsVisible);
        ui.Screenshot("power-off-timeout-banner");

        // Record LAN turn-off count before Retry to verify Retry ONLY retries Corner Lamp.
        var lanTurnOffsBeforeRetry = ui.Light.TurnValues.Count(v => !v);
        failCornerLamp = false;

        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(cornerLamp.HasPowerOffError);
        Assert.False(cornerLamp.HasProblem);
        Assert.False(ui.Main.HasBanner);
        Assert.Equal(lanTurnOffsBeforeRetry, ui.Light.TurnValues.Count(v => !v));
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Bluetooth.Frames.Any(f => f.SequenceEqual(GoveeBle.Power(false))),
            Timeout));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Powering_off_last_active_light_stops_sync_and_shows_idle_headline()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "only-light",
                    Name = "Desk Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    LanMode = LanStreamMode.Razer,
                    RazerStartDelayMs = 0,
                    Enabled = true,
                },
            ],
        };

        await using var ui = UiHarness.Create(config);
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();

        try
        {
            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

            var light = ui.Main.Devices[0];
            Assert.False(ui.Main.HasPendingSave);
            await light.PowerOffCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.True(light.Enabled);
            Assert.False(ui.Main.HasPendingSave);
            Assert.False(ui.Main.IsSyncing);
            Assert.False(ui.Host.Engine.IsRunning);
            Assert.Equal("Off — your lights are back to normal", ui.Main.SyncHeadline);
            Assert.Equal("Off · your lights are back to normal", ui.Main.TrayHeadline);
            Assert.DoesNotContain("No lights to send to", ui.Main.SyncHeadline);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), Timeout));

            // Restarting sync immediately after powering off the last light resumes frame delivery with no notice banner.
            var framesBeforeRestart = ui.Light.RazerFrames.Count;
            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Light.RazerFrames.Count > framesBeforeRestart, Timeout));
            UiHarness.Pump();

            Assert.False(ui.Main.HasBanner);
            Assert.False(ui.Main.HasNotice);
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Powering_off_last_active_room_preserves_enabled_and_restarts_sync_cleanly()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "desk-strip",
                    Name = "Desk Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    LanMode = LanStreamMode.Razer,
                    RazerStartDelayMs = 0,
                    Room = "Desk",
                    Enabled = true,
                },
                new DeviceConfig
                {
                    Id = "desk-lamp",
                    Name = "Desk Lamp",
                    Sku = "H6056",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    LanMode = LanStreamMode.Razer,
                    RazerStartDelayMs = 0,
                    Room = "Desk",
                    Enabled = true,
                },
            ],
        };

        await using var ui = UiHarness.Create(config);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

        var deskGroup = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffToolTip);

        ui.Main.FlushSave();
        Assert.False(ui.Main.HasPendingSave);
        await deskGroup.PowerOffRoomCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.All(ui.Main.Devices, d => Assert.True(d.Enabled));
        Assert.False(ui.Main.HasPendingSave);
        Assert.False(ui.Main.IsSyncing);

        var framesBeforeRestart = ui.Light.RazerFrames.Count;
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Light.RazerFrames.Count > framesBeforeRestart, Timeout));
        UiHarness.Pump();

        Assert.False(ui.Main.HasBanner);
        Assert.False(ui.Main.HasNotice);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Power_off_tooltips_clarify_disabling_only_for_subset_during_active_sync()
    {
        await using var ui = UiHarness.Create(ThreeLightsConfig());
        var deskStrip = ui.Main.Devices[0];
        var monitorBacklight = ui.Main.Devices[1];
        var cornerLamp = ui.Main.Devices[2];
        var deskGroup = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        var livingRoomGroup = ui.Main.RoomGroups.Single(g => g.Name == "Living Room");

        // While idle, tooltips do not claim the light will be disabled in Sparkie.
        Assert.Equal("Power off Corner Lamp", cornerLamp.PowerOffToolTip);
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffToolTip);
        Assert.Equal("Power off all lights in Living Room", livingRoomGroup.PowerOffToolTip);

        // Start sync with multiple active lights/rooms: subset tooltips clarify disabling in Sparkie.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));
        UiHarness.Pump();

        Assert.Equal("Power off Corner Lamp and turn it off in Sparkie", cornerLamp.PowerOffToolTip);
        Assert.Equal("Power off Desk Strip and turn it off in Sparkie", deskStrip.PowerOffToolTip);
        Assert.Equal("Power off all lights in Desk and turn them off in Sparkie", deskGroup.PowerOffToolTip);
        Assert.Equal("Power off all lights in Living Room and turn them off in Sparkie", livingRoomGroup.PowerOffToolTip);

        // Powering off one lamp disables only that lamp while Desk keeps syncing uninterrupted.
        await cornerLamp.PowerOffCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(cornerLamp.Enabled);
        Assert.True(deskStrip.Enabled);
        Assert.True(monitorBacklight.Enabled);
        Assert.True(ui.Main.IsSyncing);

        // Now Desk is the only active room: powering off Desk stops sync without disabling it, so its tooltip reflects that.
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffToolTip);
        // Individual lights within Desk still leave the other Desk light syncing.
        Assert.Equal("Power off Desk Strip and turn it off in Sparkie", deskStrip.PowerOffToolTip);

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();

        Assert.Equal("Power off Desk Strip", deskStrip.PowerOffToolTip);
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffToolTip);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task PowerOffAllLights_holds_IsBusy_across_idle_power_off_and_per_light_power_off_keeps_other_lights_enabled()
    {
        await using var ui = UiHarness.Create(ThreeLightsConfig());
        var bleGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Bluetooth.OnConnectAsync = async (address, ct) =>
        {
            if (string.Equals(address, "A4:C1:38:00:00:99", StringComparison.OrdinalIgnoreCase))
            {
                bleEntered.TrySetResult();
                await bleGate.Task.WaitAsync(ct);
            }
        };

        // 1. Targeted per-light power-off on Corner Lamp disables Corner Lamp & its room while leaving Desk Strip enabled.
        var deskStrip = ui.Main.Devices[0];
        var cornerLamp = ui.Main.Devices[2];
        var livingRoomGroup = ui.Main.RoomGroups.Single(g => g.Name == "Living Room");
        var deskGroup = ui.Main.RoomGroups.Single(g => g.Name == "Desk");

        var singleTask = cornerLamp.PowerOffCommand.ExecuteAsync(null);
        await bleEntered.Task.WaitAsync(Timeout);
        UiHarness.Pump();

        Assert.True(cornerLamp.IsPoweringOff);
        Assert.False(cornerLamp.CanPowerOff);
        Assert.False(livingRoomGroup.CanPowerOffRoom);
        Assert.False(ui.Main.IsBusy);
        Assert.True(deskStrip.CanPowerOff);
        Assert.True(deskGroup.CanPowerOffRoom);

        bleGate.SetResult();
        await singleTask;
        UiHarness.Pump();

        Assert.False(cornerLamp.IsPoweringOff);
        Assert.True(cornerLamp.CanPowerOff);
        Assert.True(livingRoomGroup.CanPowerOffRoom);

        // 2. Global PowerOffAllLightsAsync holds IsBusy = true across idle BLE power-off.
        bleGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var allTask = ui.Main.PowerOffAllLightsCommand.ExecuteAsync(null);
        await bleEntered.Task.WaitAsync(Timeout);
        UiHarness.Pump();

        Assert.True(ui.Main.IsBusy);
        Assert.False(ui.Main.CanPowerOffAllLights);
        Assert.False(deskStrip.CanPowerOff);
        Assert.False(cornerLamp.CanPowerOff);
        Assert.False(deskGroup.CanPowerOffRoom);
        Assert.False(livingRoomGroup.CanPowerOffRoom);

        var navButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NavPowerOffAllButton");
        Assert.False(navButton.IsEnabled);

        bleGate.SetResult();
        await allTask;
        UiHarness.Pump();

        Assert.False(ui.Main.IsBusy);
        Assert.True(ui.Main.CanPowerOffAllLights);
        Assert.True(navButton.IsEnabled);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task All_power_off_buttons_and_native_tray_item_disable_when_no_addressable_lights_exist()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "no-addr",
                    Name = "Unconfigured Light",
                    Transport = TransportKind.Lan,
                    Address = "",
                    Room = "Office",
                    Enabled = true,
                },
            ],
        };

        await using var ui = UiHarness.Create(config);
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();

        try
        {
            var navPowerOff = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NavPowerOffAllButton");
            var flyoutPowerOffAll = flyoutView.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PowerOffAllLightsButton");
            var flyoutDevicePowerOff = flyoutView.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("powerOffIcon") && ReferenceEquals(b.DataContext, ui.Main.Devices[0]));
            var flyoutRoomPowerOff = flyoutView.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("roomPowerOff"));

            Assert.False(ui.Main.HasAddressableLights);
            Assert.False(ui.Main.CanPowerOffAllLights);
            Assert.False(navPowerOff.IsEnabled);
            Assert.False(flyoutPowerOffAll.IsEnabled);
            Assert.False(flyoutDevicePowerOff.IsEnabled);
            Assert.False(flyoutRoomPowerOff.IsEnabled);

            // Check SyncPage LightCardControl & RoomGroupHeader
            ui.ShowPage(AppPage.Sync);
            var cardPowerOff = ui.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("powerOffIcon") && !b.Classes.Contains("roomPowerOff"));
            Assert.False(cardPowerOff.IsEnabled);

            // Check DevicesPage detail Power off button
            ui.ShowPage(AppPage.Lights);
            var detailPowerOff = ui.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("testOption") && b.Command == ui.Main.Devices[0].PowerOffCommand);
            Assert.False(detailPowerOff.IsEnabled);

            // Check native tray menu item sync
            var tray = new TrayIcon();
            var syncItem = new NativeMenuItem("Start sync");
            var powerOffAllItem = new NativeMenuItem("Power off all lights") { IsEnabled = true };
            var writes = App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem: null, powerOffAllItem);
            Assert.True(writes >= 1);
            Assert.False(powerOffAllItem.IsEnabled);
            Assert.True(App.IsTrayProperty(nameof(MainViewModel.CanPowerOffAllLights)));

            // Entering a valid address enables all power-off buttons and tray menu item.
            ui.Main.Devices[0].Address = "127.0.0.1";
            UiHarness.Pump();

            Assert.True(ui.Main.HasAddressableLights);
            Assert.True(ui.Main.CanPowerOffAllLights);
            Assert.True(navPowerOff.IsEnabled);
            Assert.True(flyoutPowerOffAll.IsEnabled);
            Assert.True(flyoutDevicePowerOff.IsEnabled);
            Assert.True(flyoutRoomPowerOff.IsEnabled);
            Assert.True(detailPowerOff.IsEnabled);

            App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem: null, powerOffAllItem);
            Assert.True(powerOffAllItem.IsEnabled);
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task SyncPage_uses_Stop_lighting_label_and_tooltip_distinguishing_software_stop_from_hardware_power_off()
    {
        await using var ui = UiHarness.Create(ThreeLightsConfig());
        ui.ShowPage(AppPage.Ambient);
        ui.Main.AmbientPage.Scenes[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientOnlyActive, Timeout));

        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        var stopLighting = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "StopLightingButton");
        Assert.True(stopLighting.IsVisible);
        Assert.Equal("Stop lighting", stopLighting.Content);
        var tip = ToolTip.GetTip(stopLighting) as string;
        Assert.NotNull(tip);
        Assert.Contains("normal mode", tip, StringComparison.OrdinalIgnoreCase);
        ui.Screenshot("sync-page-stop-lighting");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task CanPowerOffAllLights_is_false_while_single_device_power_off_is_in_flight()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "ble-1", Name = "Slow Bulb", Transport = TransportKind.Ble, Address = "A4:C1:38:CC:00:01", Enabled = true },
                new DeviceConfig { Id = "lan-1", Name = "Desk Strip", Transport = TransportKind.Lan, Address = "LAN", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.DisposeDelay = TimeSpan.FromMilliseconds(400);

        Assert.True(ui.Main.CanPowerOffAllLights);
        Assert.False(ui.Main.IsPoweringOffAny);

        var singlePowerOff = ui.Main.PowerOffLightAsync(ui.Main.Devices[0], TestContext.Current.CancellationToken);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.Devices[0].IsPoweringOff, TimeSpan.FromSeconds(5)),
            "Expected single device to enter IsPoweringOff.");
        Assert.True(ui.Main.IsPoweringOffAny);
        Assert.False(ui.Main.CanPowerOffAllLights);

        await singlePowerOff;
        Assert.False(ui.Main.IsPoweringOffAny);
        Assert.True(ui.Main.CanPowerOffAllLights);
    }

    [AvaloniaFact]
    public async Task Stale_power_off_failure_entries_prune_when_device_changes_address_or_is_removed()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "ble-a", Name = "Bulb A", Transport = TransportKind.Ble, Address = "A4:C1:38:CC:01:01", Enabled = false },
                new DeviceConfig { Id = "ble-b", Name = "Bulb B", Transport = TransportKind.Ble, Address = "A4:C1:38:CC:01:02", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.Main.PowerOffTimeout = TimeSpan.FromMilliseconds(150);
        ui.Bluetooth.OnConnectAsync = (_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct);

        await ui.Main.PowerOffAllLightsAsync(TestContext.Current.CancellationToken);

        Assert.True(ui.Main.Devices[0].HasPowerOffError);
        Assert.True(ui.Main.Devices[1].HasPowerOffError);
        Assert.True(ui.Main.HasNotice);
        Assert.Contains("Bulb A", ui.Main.Notice!);
        Assert.Contains("Bulb B", ui.Main.Notice!);

        // Changing Bulb A's address prunes its stale failure entry and clears its inline error.
        ui.Main.Devices[0].Address = "A4:C1:38:CC:01:99";
        UiHarness.Pump();
        Assert.False(ui.Main.Devices[0].HasPowerOffError);
        Assert.True(ui.Main.Devices[1].HasPowerOffError);
        Assert.True(ui.Main.HasNotice);
        Assert.DoesNotContain("Bulb A", ui.Main.Notice!);
        Assert.Contains("Bulb B", ui.Main.Notice!);

        // Removing Bulb B prunes the remaining stale failure entry and clears the banner.
        await ui.Main.RemoveDeviceAsync(ui.Main.Devices[1]);
        UiHarness.Pump();
        Assert.False(ui.Main.HasNotice);
    }
}

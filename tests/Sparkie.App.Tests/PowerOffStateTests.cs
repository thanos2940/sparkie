using System.IO;
using Avalonia.Automation;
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

public sealed class PowerOffStateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static (Window Window, TrayFlyoutView View, TrayFlyoutViewModel Vm) ShowFlyout(UiHarness ui)
    {
        var vm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var view = new TrayFlyoutView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 380,
            Height = 760,
        };
        window.Show();
        UiHarness.Pump();
        return (window, view, vm);
    }

    [AvaloniaFact]
    public async Task Power_off_commands_disable_when_no_valid_address_exists_and_expose_disabled_tooltips()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "unaddr-1", Name = "Floor Lamp", Room = "Living Room", Transport = TransportKind.Lan, Address = "", Enabled = true },
            ],
        };

        await using var ui = UiHarness.Create(config);
        var (flyoutWindow, flyoutView, flyoutVm) = ShowFlyout(ui);
        try
        {
            var lamp = ui.Main.Devices[0];
            var room = Assert.Single(ui.Main.RoomGroups);

            Assert.False(lamp.HasValidAddress);
            Assert.False(lamp.CanPowerOff);
            Assert.False(lamp.PowerOffCommand.CanExecute(null));
            Assert.Equal("Add an address to power off Floor Lamp", lamp.PowerOffToolTip);

            Assert.False(room.HasAddressedDevice);
            Assert.False(room.CanPowerOffRoom);
            Assert.False(room.PowerOffRoomCommand.CanExecute(null));
            Assert.Equal("Add an address to power off all lights in Living Room", room.PowerOffToolTip);

            Assert.False(ui.Main.HasAddressedDevices);
            Assert.False(ui.Main.CanPowerOffAllLights);
            Assert.False(ui.Main.PowerOffAllLightsCommand.CanExecute(null));
            Assert.False(flyoutVm.PowerOffAllLightsCommand.CanExecute(null));
            Assert.Equal("Add a light with a valid address to power off lights", flyoutVm.PowerOffAllLightsToolTip);

            // Check UI buttons on Live sync page and Tray flyout.
            ui.ShowPage(AppPage.Sync);
            var cardPowerOff = ui.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("powerOffIcon") && ReferenceEquals(b.DataContext, lamp));
            Assert.False(cardPowerOff.IsEnabled);
            Assert.False(cardPowerOff.IsEffectivelyEnabled);
            Assert.Equal("Add an address to power off Floor Lamp", ToolTip.GetTip(cardPowerOff));

            var roomPowerOff = ui.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("roomPowerOff") && ReferenceEquals(b.DataContext, room));
            Assert.False(roomPowerOff.IsEnabled);
            Assert.False(roomPowerOff.IsEffectivelyEnabled);
            Assert.Equal("Add an address to power off all lights in Living Room", ToolTip.GetTip(roomPowerOff));

            var trayAllButton = flyoutView.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "PowerOffAllLightsButton");
            Assert.False(trayAllButton.IsEnabled);
            Assert.False(trayAllButton.IsEffectivelyEnabled);

            // Entering a valid IP enables all three commands.
            lamp.Address = "127.0.0.1";
            UiHarness.Pump();

            Assert.True(lamp.HasValidAddress);
            Assert.True(lamp.PowerOffCommand.CanExecute(null));
            Assert.True(room.PowerOffRoomCommand.CanExecute(null));
            Assert.True(flyoutVm.PowerOffAllLightsCommand.CanExecute(null));
            Assert.True(cardPowerOff.IsEnabled);
            Assert.True(roomPowerOff.IsEnabled);
            Assert.True(trayAllButton.IsEnabled);

            // Removing all devices disables tray PowerOffAllLightsCommand again.
            await ui.Main.RemoveDeviceAsync(lamp);
            UiHarness.Pump();
            Assert.Empty(ui.Main.Devices);
            Assert.False(flyoutVm.PowerOffAllLightsCommand.CanExecute(null));
            Assert.False(trayAllButton.IsEnabled);
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Power_off_gates_reentrancy_per_device_while_unrelated_lights_remain_responsive()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "lan-1", Name = "TV Backlight", Room = "Living Room", Transport = TransportKind.Lan, Address = "LAN", Enabled = true },
                new DeviceConfig { Id = "ble-1", Name = "Desk Strip", Room = "Bedroom", Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", Enabled = true },
            ],
        };

        await using var ui = UiHarness.Create(config);
        var (flyoutWindow, _, flyoutVm) = ShowFlyout(ui);
        try
        {
            var lanDevice = ui.Main.Devices[0];
            var bleDevice = ui.Main.Devices[1];
            var livingRoom = ui.Main.RoomGroups.Single(g => g.Name == "Living Room");
            var bedroom = ui.Main.RoomGroups.Single(g => g.Name == "Bedroom");

            var bleStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bleConnectCalls = 0;

            ui.Bluetooth.OnConnectAsync = async (address, ct) =>
            {
                if (address.Contains("11:22:33", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref bleConnectCalls);
                    bleStarted.TrySetResult();
                    await releaseBle.Task.WaitAsync(ct);
                }
            };

            // Kick off slow BLE power-off.
            var bleTask = bleDevice.PowerOffCommand.ExecuteAsync(null);
            await bleStarted.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            UiHarness.Pump();

            // BLE light and its room header are pending and disabled; tray Power off all lights is disabled.
            Assert.True(bleDevice.IsPoweringOff);
            Assert.False(bleDevice.PowerOffCommand.CanExecute(null));
            Assert.True(bedroom.IsPoweringOff);
            Assert.False(bedroom.PowerOffRoomCommand.CanExecute(null));
            Assert.False(flyoutVm.PowerOffAllLightsCommand.CanExecute(null));
            Assert.Equal("Powering off…", flyoutVm.PowerOffAllLightsText);

            // Duplicate direct call on the same BLE light is ignored.
            await ui.Main.PowerOffLightAsync(bleDevice, TestContext.Current.CancellationToken);
            Assert.Equal(1, Volatile.Read(ref bleConnectCalls));

            // Unrelated Wi-Fi light and its room remain responsive and complete immediately.
            Assert.False(lanDevice.IsPoweringOff);
            Assert.True(lanDevice.PowerOffCommand.CanExecute(null));
            Assert.True(livingRoom.PowerOffRoomCommand.CanExecute(null));

            await lanDevice.PowerOffCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), Timeout));
            Assert.False(lanDevice.IsPoweringOff);
            Assert.True(bleDevice.IsPoweringOff);

            // Release the slow BLE light -> pending state clears cleanly.
            releaseBle.TrySetResult();
            await bleTask;
            UiHarness.Pump();

            Assert.False(bleDevice.IsPoweringOff);
            Assert.True(bleDevice.PowerOffCommand.CanExecute(null));
            Assert.False(bedroom.IsPoweringOff);
            Assert.True(bedroom.PowerOffRoomCommand.CanExecute(null));
            Assert.True(flyoutVm.PowerOffAllLightsCommand.CanExecute(null));
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Idle_power_off_timeout_surfaces_inline_error_banner_and_tray_strip_and_retries_only_failed_light()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "lan-1", Name = "TV Backlight", Room = "Living Room", Transport = TransportKind.Lan, Address = "LAN", Enabled = true },
                new DeviceConfig { Id = "unaddr-1", Name = "Floor Lamp", Room = "Living Room", Transport = TransportKind.Lan, Address = "", Enabled = false },
                new DeviceConfig { Id = "ble-1", Name = "Desk Strip", Room = "Bedroom", Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.Main.IdlePowerOffTimeout = TimeSpan.FromMilliseconds(120);

        var (flyoutWindow, flyoutView, flyoutVm) = ShowFlyout(ui);
        try
        {
            var lanDevice = ui.Main.Devices[0];
            var bleDevice = ui.Main.Devices[2];

            var failBle = true;
            ui.Bluetooth.OnConnectAsync = async (_, ct) =>
            {
                if (failBle)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            };

            // Power off all lights while idle: LAN succeeds, BLE times out (even though BLE Enabled == false).
            await ui.Main.PowerOffAllLightsCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), Timeout));
            var lanTurnOffCountBeforeRetry = ui.Light.TurnValues.Count(v => !v);

            // Failed BLE light has inline error text even though Enabled is false.
            Assert.False(bleDevice.Enabled);
            Assert.True(bleDevice.HasPowerOffError);
            Assert.Contains("Couldn't power off: timed out", bleDevice.PowerOffErrorText);
            Assert.False(lanDevice.HasPowerOffError);

            // MainWindow shows error banner with Retry, View log, and Dismiss.
            Assert.True(ui.Main.HasBanner);
            Assert.True(ui.Main.HasNotice);
            Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
            Assert.Contains("Desk Strip", ui.Main.Notice);
            Assert.Contains("timed out", ui.Main.Notice, StringComparison.OrdinalIgnoreCase);
            Assert.True(ui.Main.CanRetryNotice);
            Assert.Equal("Retry", ui.Main.NoticeRetryText);
            Assert.True(ui.Main.ShowNoticeLogAction);

            // TrayFlyoutView shows compact failure strip with Retry button.
            Assert.True(flyoutVm.HasPowerOffFailure);
            Assert.True(flyoutVm.CanRetryPowerOffFailures);
            var trayFailureBanner = flyoutView.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Name == "TrayPowerOffFailureBanner");
            Assert.True(trayFailureBanner.IsVisible);
            Assert.Contains(UiHarness.VisibleTexts(flyoutView), t => t.Contains("Couldn't power off: timed out", StringComparison.Ordinal));

            // Capture screenshots showing banner, pending spinner, unaddressed guard, inline error, and tray failure strip.
            if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
            {
                ui.ShowPage(AppPage.Sync);
                lanDevice.IsPoweringOff = true;
                UiHarness.Pump();
                var syncPage = ui.Window.GetVisualDescendants().OfType<SyncPage>().Single();
                var syncScroll = syncPage.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (syncScroll is not null)
                {
                    syncScroll.Offset = new Avalonia.Vector(0, 620);
                    UiHarness.Pump();
                }

                ui.Screenshot("power-off-live-sync-states");
                lanDevice.IsPoweringOff = false;
                UiHarness.Pump();

                UiHarness.Screenshot(flyoutWindow, "power-off-tray-failure-strip");
            }

            // Allow BLE to succeed and click Retry from the tray failure strip -> retries ONLY Desk Strip.
            failBle = false;
            await flyoutVm.RetryPowerOffFailuresCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.False(bleDevice.HasPowerOffError);
            Assert.Equal(string.Empty, bleDevice.PowerOffErrorText);
            Assert.False(ui.Main.HasBanner);
            Assert.False(flyoutVm.HasPowerOffFailure);
            Assert.False(trayFailureBanner.IsVisible);
            Assert.Equal(lanTurnOffCountBeforeRetry, ui.Light.TurnValues.Count(v => !v));
            Assert.Contains(ui.Bluetooth.Frames, f => f.SequenceEqual(GoveeBle.Power(false)));
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Active_sync_power_off_failure_propagates_to_device_banner_and_tray_and_retries_from_banner()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "lan-1", Name = "TV Backlight", Room = "Living Room", Transport = TransportKind.Lan, Address = "LAN", Enabled = true },
                new DeviceConfig { Id = "ble-1", Name = "Desk Strip", Room = "Bedroom", Transport = TransportKind.Ble, Address = "A4:C1:38:11:22:33", Enabled = true },
            ],
        };

        await using var ui = UiHarness.Create(config);
        var powerOffFrame = GoveeBle.Power(false);
        var failPowerOffWrite = true;

        ui.Bluetooth.OnWriteAsync = (_, data, _) =>
        {
            if (failPowerOffWrite && data.Span.SequenceEqual(powerOffFrame))
            {
                return Task.FromException(new IOException("GATT write failed"));
            }

            return Task.CompletedTask;
        };

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

        // Power off the active BLE light -> active-sync failure surfaces on device and MainWindow banner.
        var bleDevice = ui.Main.Devices[1];
        await bleDevice.PowerOffCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(bleDevice.Enabled);
        Assert.True(bleDevice.IsSessionPoweredOff);
        Assert.True(bleDevice.HasPowerOffError);
        Assert.Contains("GATT write failed", bleDevice.PowerOffErrorText);
        Assert.True(ui.Main.HasBanner);
        Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
        Assert.Contains("Desk Strip", ui.Main.Notice);
        Assert.True(ui.Main.CanRetryNotice);

        // Retry from MainWindow banner succeeds and clears both inline error and banner.
        failPowerOffWrite = false;
        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(bleDevice.HasPowerOffError);
        Assert.False(ui.Main.HasBanner);
        Assert.Contains(ui.Bluetooth.Frames, f => f.SequenceEqual(powerOffFrame));
        Assert.Empty(ui.BindingErrors);
    }
}

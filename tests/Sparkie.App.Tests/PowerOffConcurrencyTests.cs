using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class PowerOffConcurrencyTests
{
    private static readonly TimeSpan SyncStartTimeout = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public async Task PowerOffAllLightsAsync_overlaps_four_idle_lan_lights_during_1200ms_active_ble_teardown()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "ble-active", Name = "Active BLE", Transport = TransportKind.Ble, Address = "A4:C1:38:AA:BB:01", Enabled = true },
                new DeviceConfig { Id = "lan-idle-1", Name = "Idle LAN 1", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-1", Enabled = false },
                new DeviceConfig { Id = "lan-idle-2", Name = "Idle LAN 2", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-2", Enabled = false },
                new DeviceConfig { Id = "lan-idle-3", Name = "Idle LAN 3", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-3", Enabled = false },
                new DeviceConfig { Id = "lan-idle-4", Name = "Idle LAN 4", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-4", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.DisposeDelay = TimeSpan.FromMilliseconds(1200);

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Host.Engine.Outputs.Count == 1 && ui.Bluetooth.Writes > 0, SyncStartTimeout),
            "Active BLE output did not start streaming.");

        var sw = Stopwatch.StartNew();
        var powerOffTask = ui.Main.PowerOffAllLightsAsync(TestContext.Current.CancellationToken);

        Assert.True(
            SpinWait.SpinUntil(() => ui.Light.TurnValues.Count(v => !v) >= 4, 1000),
            $"Expected 4 idle LAN power-off datagrams; got {ui.Light.TurnValues.Count(v => !v)}");
        var idleLanElapsedMs = sw.Elapsed.TotalMilliseconds;

        Assert.True(idleLanElapsedMs < 150, $"Idle LAN power-off took {idleLanElapsedMs:F1} ms (expected < 150 ms during 1200 ms active BLE teardown).");
        Assert.False(powerOffTask.IsCompleted, "Expected active BLE teardown to still be running when idle LAN lights finished.");

        await powerOffTask;
        Assert.True(sw.ElapsedMilliseconds >= 1000, $"Expected active BLE teardown to block ~1200 ms, took {sw.ElapsedMilliseconds} ms.");
    }

    [AvaloniaFact]
    public async Task PowerOffDevicesAsync_overlaps_four_idle_lan_lights_during_1200ms_active_ble_teardown()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "ble-active", Name = "Active BLE", Room = "Living", Transport = TransportKind.Ble, Address = "A4:C1:38:AA:BB:02", Enabled = true },
                new DeviceConfig { Id = "lan-idle-1", Name = "Idle LAN 1", Room = "Living", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-1", Enabled = false },
                new DeviceConfig { Id = "lan-idle-2", Name = "Idle LAN 2", Room = "Living", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-2", Enabled = false },
                new DeviceConfig { Id = "lan-idle-3", Name = "Idle LAN 3", Room = "Living", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-3", Enabled = false },
                new DeviceConfig { Id = "lan-idle-4", Name = "Idle LAN 4", Room = "Living", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "LAN-4", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.Bluetooth.DisposeDelay = TimeSpan.FromMilliseconds(1200);

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Host.Engine.Outputs.Count == 1 && ui.Bluetooth.Writes > 0, SyncStartTimeout),
            "Active BLE output did not start streaming.");

        var sw = Stopwatch.StartNew();
        var powerOffTask = ui.Main.PowerOffRoomAsync("Living", TestContext.Current.CancellationToken);

        Assert.True(
            SpinWait.SpinUntil(() => ui.Light.TurnValues.Count(v => !v) >= 4, 1000),
            $"Expected 4 idle LAN power-off datagrams; got {ui.Light.TurnValues.Count(v => !v)}");
        var idleLanElapsedMs = sw.Elapsed.TotalMilliseconds;

        Assert.True(idleLanElapsedMs < 150, $"Idle LAN power-off took {idleLanElapsedMs:F1} ms (expected < 150 ms during 1200 ms active BLE teardown).");
        Assert.False(powerOffTask.IsCompleted, "Expected active BLE teardown to still be running when idle LAN lights finished.");

        await powerOffTask;
        Assert.True(sw.ElapsedMilliseconds >= 1000, $"Expected active BLE teardown to block ~1200 ms, took {sw.ElapsedMilliseconds} ms.");
    }

    [AvaloniaFact]
    public async Task PowerOffAllLightsAsync_does_not_double_command_active_lan_light_or_matching_endpoint_alias()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "lan-active", Name = "Active LAN", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "AA:BB:CC:DD:EE:FF:00:01", LanMode = LanStreamMode.Razer, RazerStartDelayMs = 0, Enabled = true },
                new DeviceConfig { Id = "lan-dup-ip", Name = "Alias Same IP", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "AA:BB:CC:DD:EE:FF:00:99", Enabled = false },
                new DeviceConfig { Id = "lan-dup-id", Name = "Alias Same Id", Transport = TransportKind.Lan, Address = "127.0.0.2", LanDeviceId = "AA:BB:CC:DD:EE:FF:00:01", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, SyncStartTimeout),
            "Active LAN output did not start streaming.");

        await ui.Main.PowerOffAllLightsAsync(TestContext.Current.CancellationToken);

        Assert.True(SpinWait.SpinUntil(() => ui.Light.TurnValues.Contains(false), 2000));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, ui.Light.TurnValues.Count(v => !v));
    }

    [AvaloniaFact]
    public async Task PowerOffDevicesAsync_does_not_double_command_active_lan_light_or_matching_endpoint_alias()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "lan-active", Name = "Active LAN", Room = "Desk", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "AA:BB:CC:DD:EE:FF:00:01", LanMode = LanStreamMode.Razer, RazerStartDelayMs = 0, Enabled = true },
                new DeviceConfig { Id = "lan-dup-ip", Name = "Alias Same IP", Room = "Desk", Transport = TransportKind.Lan, Address = "LAN", LanDeviceId = "AA:BB:CC:DD:EE:FF:00:99", Enabled = false },
                new DeviceConfig { Id = "lan-dup-id", Name = "Alias Same Id", Room = "Desk", Transport = TransportKind.Lan, Address = "127.0.0.2", LanDeviceId = "AA:BB:CC:DD:EE:FF:00:01", Enabled = false },
            ],
        };

        await using var ui = UiHarness.Create(config);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, SyncStartTimeout),
            "Active LAN output did not start streaming.");

        await ui.Main.PowerOffRoomAsync("Desk", TestContext.Current.CancellationToken);

        Assert.True(SpinWait.SpinUntil(() => ui.Light.TurnValues.Contains(false), 2000));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, ui.Light.TurnValues.Count(v => !v));
    }
}

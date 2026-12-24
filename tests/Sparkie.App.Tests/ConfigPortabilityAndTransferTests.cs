using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public class ConfigPortabilityAndTransferTests
{
    [AvaloniaFact]
    public async Task Settings_ExportAndImport_BacksUpConfig_LiveReloadsAllPages_AndUpdatesSyncEngine()
    {
        var initial = new AppConfig
        {
            ExtraLanAddresses = ["192.168.1.10"],
            StartSyncOnLaunch = false,
            Devices =
            [
                new DeviceConfig
                {
                    Id = "initial-light",
                    Name = "Initial Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    SegmentCount = 10,
                    Runs = [new SegmentRun { Start = 0, Count = 10, Edge = EdgePreset.Top }],
                },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);

        // Make an unsaved edit and verify Export flushes it and writes a valid JSON snapshot.
        ui.Main.SettingsPage.StartSyncOnLaunch = true;
        Assert.True(ui.Main.HasPendingSave);

        var exportPath = Path.Combine(ui.Directory, "exported-settings.json");
        ui.Main.SettingsPage.PickExportPathAsync = () => Task.FromResult<string?>(exportPath);
        await ui.Main.SettingsPage.ExportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasPendingSave);
        Assert.True(File.Exists(exportPath));
        Assert.True(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.True(ConfigStore.TryLoadForImport(exportPath, out var exported, out _));
        Assert.True(exported!.StartSyncOnLaunch);

        // Start a device test so we can verify Import cancels it before replacing Devices.
        var originalDevice = Assert.Single(ui.Main.Devices);
        await ui.Main.RunTestAsync(originalDevice, TestPattern.Red);
        Assert.Equal(originalDevice, ui.Main.TestingDevice);

        // Start syncing to verify live reload pushes updated config into the running engine.
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        // Prepare a different config file to import.
        var importPath = Path.Combine(ui.Directory, "import-source.json");
        var importedConfig = new AppConfig
        {
            StartSyncOnLaunch = false,
            ExtraLanAddresses = ["10.0.0.42", "10.0.0.43"],
            Color = new ColorSettings { Saturation = 1.65, Brightness = 0.8 },
            Lighting = new LightingSettings { Mode = LightingMode.ScreenSync, Brightness = 0.75 },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "imported-1",
                    Name = "Desk Left",
                    Room = "Office",
                    Sku = "H6056",
                    Transport = TransportKind.Lan,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left }],
                },
                new DeviceConfig
                {
                    Id = "imported-2",
                    Name = "Desk Right",
                    Room = "Office",
                    Sku = "H6056",
                    Transport = TransportKind.Lan,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Right }],
                },
            ],
        };
        ConfigStore.Save(importedConfig, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        // Active test was cancelled cleanly before replacing Devices.
        Assert.Null(ui.Main.TestingDevice);

        // Backup file was created with the previous config.
        var backupPath = ui.ConfigPath + ".bak";
        Assert.True(File.Exists(backupPath));
        var backup = ConfigStore.Load(backupPath, out var backupProblem);
        Assert.Null(backupProblem);
        Assert.Equal("initial-light", Assert.Single(backup.Devices).Id);

        // Host.Config, LAN scan targets, and active disk file reflect the imported config.
        Assert.Equal(2, ui.Host.Config.Devices.Count);
        Assert.Equal([IPAddress.Parse("10.0.0.42"), IPAddress.Parse("10.0.0.43")], ui.Host.Lan.ExtraScanTargets);
        Assert.Equal(2, ConfigStore.Load(ui.ConfigPath, out _).Devices.Count);

        // MainViewModel and child page ViewModels live-reloaded.
        Assert.Equal(["imported-1", "imported-2"], ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.True(ui.Main.HasRoomGroups);
        Assert.False(ui.Main.SettingsPage.StartSyncOnLaunch);
        Assert.Equal(165, ui.Main.SettingsPage.SaturationPercent);
        Assert.Contains("10.0.0.42", ui.Main.SettingsPage.ExtraLanAddresses, StringComparison.Ordinal);
        Assert.Equal("imported-1", ui.Main.LightsPage.SelectedDevice?.Id);
        Assert.Equal("imported-1", ui.Main.LayoutPage.SelectedDevice?.Id);
        Assert.Contains(ui.Main.AmbientPage.Targets, t => t.IsRoom && t.RoomName == "Office");
        Assert.True(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.Contains(".bak", ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.Ordinal);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_InvalidImport_ShowsInlineError_AndLeavesActiveConfigAndDiskUntouched()
    {
        var initial = new AppConfig
        {
            ExtraLanAddresses = ["192.168.1.99"],
            Devices =
            [
                new DeviceConfig
                {
                    Id = "keep-me",
                    Name = "Keep Me",
                    Address = "127.0.0.1",
                    SegmentCount = 5,
                },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);

        var originalDiskText = File.ReadAllText(ui.ConfigPath);
        var badPath = Path.Combine(ui.Directory, "corrupt.json");
        File.WriteAllText(badPath, "{ definitely not json");

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(badPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Equal("keep-me", Assert.Single(ui.Main.Devices).Id);
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.False(File.Exists(ui.ConfigPath + ".bak"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_PortableModeIndicator_RendersInAboutCard_WithExportImportButtons()
    {
        await using var ui = UiHarness.Create(
            new AppConfig(),
            configSource: ConfigDirectorySource.PortableMarker);

        ui.ShowPage(AppPage.Settings);
        ui.ScrollToEnd();

        Assert.True(ui.Main.SettingsPage.IsPortableConfig);
        Assert.True(ui.Main.SettingsPage.IsCustomConfigDirectory);
        Assert.Equal("Portable mode", ui.Main.SettingsPage.ConfigModeBadgeText);

        var visibleTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Portable mode", visibleTexts);
        Assert.Contains(visibleTexts, t => t.Contains("sparkie.portable", StringComparison.OrdinalIgnoreCase));

        var buttons = ui.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => b.Content?.ToString())
            .ToList();
        Assert.Contains("Open settings folder", buttons);
        Assert.Contains("Export settings…", buttons);
        Assert.Contains("Import settings…", buttons);

        ui.Screenshot("settings-about-portable-export-import");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_Import_WiresPerLightPowerOff_WhileSyncingAndIdle()
    {
        var timeout = TimeSpan.FromSeconds(15);
        var initial = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "initial-light",
                    Name = "Initial Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Top }],
                },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);

        var importPath = Path.Combine(ui.Directory, "import-power-off.json");
        var importedConfig = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "reloaded-1",
                    Name = "Desk Left",
                    Sku = "H6056",
                    Transport = TransportKind.Lan,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Left }],
                },
                new DeviceConfig
                {
                    Id = "reloaded-2",
                    Name = "Desk Right",
                    Sku = "H6056",
                    Transport = TransportKind.Lan,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Right }],
                },
            ],
        };
        ConfigStore.Save(importedConfig, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Equal(["reloaded-1", "reloaded-2"], ui.Main.Devices.Select(d => d.Id).ToArray());
        var first = ui.Main.Devices[0];
        var second = ui.Main.Devices[1];

        // Power off a reloaded light while syncing: disables it and sends hardware power-off.
        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, timeout));

        var turnOffBeforeSyncPowerOff = ui.Light.TurnValues.Count(v => !v);
        await first.PowerOffCommand.ExecuteAsync(null);
        Assert.False(first.Enabled);
        Assert.True(second.Enabled);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Count(v => !v) > turnOffBeforeSyncPowerOff, timeout));

        // Stop sync, then power off a reloaded light while idle: keeps Enabled true and sends hardware power-off.
        await ui.Main.StopSyncAsync();
        Assert.False(ui.Main.IsSyncing);

        var turnOffBeforeIdlePowerOff = ui.Light.TurnValues.Count(v => !v);
        await second.PowerOffCommand.ExecuteAsync(null);
        Assert.True(second.Enabled);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Count(v => !v) > turnOffBeforeIdlePowerOff, timeout));

        Assert.Empty(ui.BindingErrors);
    }
}

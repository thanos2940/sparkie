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

        // Picking a file stages the preview without modifying active settings or disk yet.
        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        Assert.Contains("import-source.json", ui.Main.SettingsPage.PendingImportTitle, StringComparison.Ordinal);
        Assert.Single(ui.Main.Devices);
        Assert.Equal("initial-light", ui.Main.Devices[0].Id);
        Assert.Empty(Directory.GetFiles(ui.Directory, "config.backup-*.json"));

        // Confirming replaces settings, creates a timestamped backup, live-reloads all pages, and offers Undo.
        await ui.Main.SettingsPage.ConfirmImportCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingImport);

        // Active test was cancelled cleanly before replacing Devices.
        Assert.Null(ui.Main.TestingDevice);

        // Timestamped backup file was created with the previous config.
        var backupFiles = Directory.GetFiles(ui.Directory, "config.backup-*.json");
        var backupPath = Assert.Single(backupFiles);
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
        Assert.True(ui.Main.SettingsPage.CanUndoImport);
        Assert.True(ui.Main.SettingsPage.ShowImportUndoBanner);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.Contains("import-source.json", ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.Ordinal);
        Assert.DoesNotContain(ui.Directory, ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ImportPreview_ShowsSummaryWithoutModifyingDisk_AndCancelLeavesStateUntouched()
    {
        var initial = new AppConfig
        {
            Capture = new Sparkie.Core.Capture.CaptureSettings
            {
                TargetKind = Sparkie.Core.Capture.CaptureTargetKind.Display,
                TargetFps = 60,
            },
            Devices =
            [
                new DeviceConfig { Id = "l1", Name = "TV Strip", Room = "Living Room", Address = "127.0.0.1", SegmentCount = 10 },
                new DeviceConfig { Id = "l2", Name = "Desk Bar", Room = "Office", Address = "127.0.0.1", SegmentCount = 6 },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);
        ui.ScrollToEnd();

        var originalDiskText = File.ReadAllText(ui.ConfigPath);
        var importPath = Path.Combine(ui.Directory, "living-room-backup.json");
        ConfigStore.Save(new AppConfig
        {
            Capture = new Sparkie.Core.Capture.CaptureSettings
            {
                TargetKind = Sparkie.Core.Capture.CaptureTargetKind.Window,
                TargetFps = 45,
            },
            Devices =
            [
                new DeviceConfig { Id = "new-1", Name = "Lamp", Room = "Living Room", Address = "127.0.0.1", SegmentCount = 1 },
            ],
        }, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();

        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        Assert.Equal("Replace current settings with living-room-backup.json?", ui.Main.SettingsPage.PendingImportTitle);
        Assert.Equal("Current: 2 lights, 2 rooms, Display capture (60 FPS)", ui.Main.SettingsPage.PendingImportCurrentSummary);
        Assert.Equal("Incoming: 1 light, 1 room, Window capture (45 FPS)", ui.Main.SettingsPage.PendingImportIncomingSummary);
        Assert.DoesNotContain(ui.Directory, ui.Main.SettingsPage.PendingImportTitle, StringComparison.OrdinalIgnoreCase);

        // Disk and active config remain completely untouched until confirmed.
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.Equal(["l1", "l2"], ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.Empty(Directory.GetFiles(ui.Directory, "config.backup-*.json"));

        var visibleTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Replace current settings with living-room-backup.json?", visibleTexts);
        Assert.Contains("Current: 2 lights, 2 rooms, Display capture (60 FPS)", visibleTexts);
        Assert.Contains("Incoming: 1 light, 1 room, Window capture (45 FPS)", visibleTexts);

        var buttons = ui.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => b.Content?.ToString())
            .ToList();
        Assert.Contains("Replace settings", buttons);
        Assert.Contains("Cancel", buttons);

        ui.Screenshot("settings-import-confirm-banner");

        // Clicking Cancel dismisses the staged preview and leaves everything untouched.
        ui.Main.SettingsPage.CancelImportCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingImport);
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.Equal(["l1", "l2"], ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.Empty(Directory.GetFiles(ui.Directory, "config.backup-*.json"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ImportUndo_RestoresPreviousConfigAcrossAllPages_AndDismissHidesBanner()
    {
        var initial = new AppConfig
        {
            ExtraLanAddresses = ["192.168.1.50"],
            Capture = new Sparkie.Core.Capture.CaptureSettings { TargetFps = 60 },
            Color = new ColorSettings { Saturation = 1.25 },
            Devices =
            [
                new DeviceConfig { Id = "orig-1", Name = "Original Strip", Room = "Bedroom", Address = "127.0.0.1", SegmentCount = 10 },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);

        var importPath = Path.Combine(ui.Directory, "office-setup.json");
        ConfigStore.Save(new AppConfig
        {
            ExtraLanAddresses = ["10.0.0.99"],
            Capture = new Sparkie.Core.Capture.CaptureSettings { TargetFps = 30 },
            Color = new ColorSettings { Saturation = 1.80 },
            Devices =
            [
                new DeviceConfig { Id = "office-1", Name = "Office Lamp", Room = "Office", Address = "127.0.0.1", SegmentCount = 4 },
                new DeviceConfig { Id = "office-2", Name = "Office Bar", Room = "Office", Address = "127.0.0.1", SegmentCount = 6 },
            ],
        }, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        await ui.Main.SettingsPage.ConfirmImportCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();

        Assert.True(ui.Main.SettingsPage.ShowImportUndoBanner);
        Assert.Equal(["office-1", "office-2"], ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.Equal(30, ui.Main.SettingsPage.TargetFps);

        var undoButtons = ui.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => b.Content?.ToString())
            .ToList();
        Assert.Contains("Undo import", undoButtons);
        Assert.Contains("Dismiss", undoButtons);

        ui.Screenshot("settings-import-undo-banner");

        // Clicking Undo import restores the exact pre-import configuration and reloads all pages.
        await ui.Main.SettingsPage.UndoImportCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.CanUndoImport);
        Assert.False(ui.Main.SettingsPage.ShowImportUndoBanner);
        Assert.True(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.True(ui.Main.SettingsPage.ShowPlainConfigTransferStatus);
        Assert.Contains("office-setup.json", ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.Ordinal);
        Assert.DoesNotContain(ui.Directory, ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(["orig-1"], ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.Equal(60, ui.Main.SettingsPage.TargetFps);
        Assert.Equal(125, ui.Main.SettingsPage.SaturationPercent);
        Assert.Contains("192.168.1.50", ui.Main.SettingsPage.ExtraLanAddresses, StringComparison.Ordinal);
        Assert.Equal([IPAddress.Parse("192.168.1.50")], ui.Host.Lan.ExtraScanTargets);
        Assert.Equal("orig-1", ui.Main.LightsPage.SelectedDevice?.Id);
        Assert.Equal("orig-1", ui.Main.LayoutPage.SelectedDevice?.Id);
        Assert.Contains(ui.Main.AmbientPage.Targets, t => t.IsRoom && t.RoomName == "Bedroom");
        Assert.Equal("orig-1", Assert.Single(ConfigStore.Load(ui.ConfigPath, out _).Devices).Id);

        // Verify Dismiss clears the undo banner when clicked after a subsequent import.
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        await ui.Main.SettingsPage.ConfirmImportCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.SettingsPage.ShowImportUndoBanner);

        ui.Main.SettingsPage.DismissImportUndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.SettingsPage.CanUndoImport);
        Assert.False(ui.Main.SettingsPage.ShowImportUndoBanner);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ConsecutiveImports_CreateDistinctTimestampedBackups_AndRetainFiveMostRecent()
    {
        var initial = new AppConfig
        {
            Devices = [new DeviceConfig { Id = "seed-0", Name = "Seed 0", Address = "127.0.0.1", SegmentCount = 4 }],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);

        // Perform 2 consecutive imports first and verify 2 distinct backup files exist.
        for (var i = 1; i <= 2; i++)
        {
            var path = Path.Combine(ui.Directory, $"preset-{i}.json");
            ConfigStore.Save(new AppConfig
            {
                Devices = [new DeviceConfig { Id = $"seed-{i}", Name = $"Seed {i}", Address = "127.0.0.1", SegmentCount = 4 }],
            }, path);

            ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(path);
            await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
            await ui.Main.SettingsPage.ConfirmImportCommand.ExecuteAsync(null);
        }

        var twoBackups = Directory.GetFiles(ui.Directory, "config.backup-*.json");
        Assert.Equal(2, twoBackups.Length);
        var twoBackupIds = twoBackups
            .Select(p => Assert.Single(ConfigStore.Load(p, out _).Devices).Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["seed-0", "seed-1"], twoBackupIds);

        // Perform 5 more consecutive imports (7 total) and verify only the 5 most recent backups are kept.
        for (var i = 3; i <= 7; i++)
        {
            var path = Path.Combine(ui.Directory, $"preset-{i}.json");
            ConfigStore.Save(new AppConfig
            {
                Devices = [new DeviceConfig { Id = $"seed-{i}", Name = $"Seed {i}", Address = "127.0.0.1", SegmentCount = 4 }],
            }, path);

            ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(path);
            await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
            await ui.Main.SettingsPage.ConfirmImportCommand.ExecuteAsync(null);
        }

        var retainedBackups = Directory.GetFiles(ui.Directory, "config.backup-*.json");
        Assert.Equal(Services.AppHost.MaxImportBackups, retainedBackups.Length);
        var retainedIds = retainedBackups
            .Select(p => Assert.Single(ConfigStore.Load(p, out _).Devices).Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["seed-2", "seed-3", "seed-4", "seed-5", "seed-6"], retainedIds);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_StartingNewImport_ClearsPreviousStagedPreview()
    {
        await using var ui = UiHarness.Create(new AppConfig());
        ui.ShowPage(AppPage.Settings);

        var firstPath = Path.Combine(ui.Directory, "first.json");
        ConfigStore.Save(new AppConfig
        {
            Devices = [new DeviceConfig { Id = "first-light", Name = "First", Address = "127.0.0.1", SegmentCount = 2 }],
        }, firstPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(firstPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        Assert.Contains("first.json", ui.Main.SettingsPage.PendingImportTitle, StringComparison.Ordinal);

        // Starting a new import and cancelling the file dialog clears the prior staged preview.
        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(null);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        Assert.False(ui.Main.SettingsPage.HasPendingImport);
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

        Assert.False(ui.Main.SettingsPage.HasPendingImport);
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Equal("keep-me", Assert.Single(ui.Main.Devices).Id);
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.Empty(Directory.GetFiles(ui.Directory, "config.backup-*.json"));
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
}

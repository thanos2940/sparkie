using System.Net;
using System.Net.Sockets;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public class ConfigPortabilityAndTransferTests
{
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(5);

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

        // Start syncing to verify live reload pushes updated config into the running engine.
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        // Start a device test so we can verify Import cancels it only on confirmation (not while staged).
        var originalDevice = Assert.Single(ui.Main.Devices);
        await ui.Main.RunTestAsync(originalDevice, TestPattern.Red);
        Assert.Equal(originalDevice, ui.Main.TestingDevice);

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

        var originalDiskText = File.ReadAllText(ui.ConfigPath);
        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        // Picking a valid file stages inline confirmation without modifying disk or live state yet.
        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        Assert.Contains("import-source.json", ui.Main.SettingsPage.PendingImportTitle!, StringComparison.Ordinal);
        Assert.Contains("1 light → 2 lights (Office)", ui.Main.SettingsPage.PendingImportLightsSummary!, StringComparison.Ordinal);
        Assert.Equal(originalDevice, ui.Main.TestingDevice);
        Assert.Equal("initial-light", Assert.Single(ui.Main.Devices).Id);
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.False(File.Exists(ui.ConfigPath + ".bak"));

        // Confirm replacing settings.
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingImport);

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
        Assert.True(ui.Main.SettingsPage.CanRestoreBackup);
        Assert.True(ui.Main.SettingsPage.ShowStatusRestoreButton);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.Contains(".bak", ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.Ordinal);

        // Per-light PowerOffCommand stays wired after import without restarting Sparkie.
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        var importedDevice = ui.Main.Devices[0];
        Assert.True(importedDevice.Enabled);
        await importedDevice.PowerOffCommand.ExecuteAsync(null);
        Assert.True(importedDevice.Enabled);
        Assert.True(importedDevice.IsSessionPoweredOff);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), AsyncTimeout),
            "Expected per-light PowerOffCommand after import to send hardware power-off.");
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
        Assert.False(ui.Main.SettingsPage.CanRestoreBackup);
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Equal("keep-me", Assert.Single(ui.Main.Devices).Id);
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.False(File.Exists(ui.ConfigPath + ".bak"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ImportCancel_DismissesConfirmation_AndLeavesConfigAndSyncUntouched()
    {
        var provider = new FakeWgcCaptureProvider();
        var initial = new AppConfig
        {
            Capture = new CaptureSettings { TargetKind = CaptureTargetKind.Display, Backend = CaptureBackendKind.Auto },
            Devices =
            [
                new DeviceConfig { Id = "light-1", Name = "Desk Left", Address = "LAN", SegmentCount = 6 },
                new DeviceConfig { Id = "light-2", Name = "Desk Right", Address = "LAN", SegmentCount = 6 },
            ],
        };

        await using var ui = UiHarness.Create(initial, captureProvider: provider);

        // Pre-seed a valid backup file so we also verify the action bar Restore button alongside the confirmation banner.
        ConfigStore.Save(initial, ui.ConfigPath + ".bak");
        ui.Main.SettingsPage.ReloadFromConfig();

        ui.ShowPage(AppPage.Settings);
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        var originalDiskText = File.ReadAllText(ui.ConfigPath);
        var originalBackupText = File.ReadAllText(ui.ConfigPath + ".bak");

        var candidatePath = Path.Combine(ui.Directory, "desk-setup-v2.json");
        var candidate = new AppConfig
        {
            Capture = new CaptureSettings { TargetKind = CaptureTargetKind.Window, Backend = CaptureBackendKind.WindowsGraphicsCapture },
            Devices =
            [
                new DeviceConfig { Id = "cand-1", Name = "Bar 1", Room = "Office", Address = "127.0.0.1", SegmentCount = 6 },
                new DeviceConfig { Id = "cand-2", Name = "Bar 2", Room = "Office", Address = "127.0.0.1", SegmentCount = 6 },
                new DeviceConfig { Id = "cand-3", Name = "Strip", Room = "Desk", Address = "127.0.0.1", SegmentCount = 10 },
            ],
        };
        ConfigStore.Save(candidate, candidatePath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(candidatePath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();
        UiHarness.Pump();

        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        Assert.True(ui.Main.SettingsPage.ShowActionBarRestoreButton);
        Assert.Equal("Replace current settings with desk-setup-v2.json?", ui.Main.SettingsPage.PendingImportTitle);
        Assert.Equal("Lights: 2 lights → 3 lights (Office, Desk)", ui.Main.SettingsPage.PendingImportLightsSummary);
        Assert.Equal("Screen capture: Display (Auto) → Window (Windows Graphics Capture)", ui.Main.SettingsPage.PendingImportCaptureSummary);

        ui.Screenshot("settings-about-import-confirm");

        ui.Main.SettingsPage.CancelPendingImportCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingImport);
        Assert.True(ui.Main.IsSyncing);
        Assert.Equal(["light-1", "light-2"], ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.Equal(originalBackupText, File.ReadAllText(ui.ConfigPath + ".bak"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_RestorePreviousSettings_ReloadsBackup_KeepsPowerOffAndCaptureSynced()
    {
        var provider = new FakeWgcCaptureProvider();
        var initial = new AppConfig
        {
            ExtraLanAddresses = ["192.168.1.50"],
            Capture = new CaptureSettings
            {
                TargetKind = CaptureTargetKind.Display,
                Backend = CaptureBackendKind.DesktopDuplication,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "original-strip",
                    Name = "Original Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    SegmentCount = 10,
                    Runs = [new SegmentRun { Start = 0, Count = 10, Edge = EdgePreset.Top }],
                },
            ],
        };

        await using var ui = UiHarness.Create(initial, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var importPath = Path.Combine(ui.Directory, "window-profile.json");
        var imported = new AppConfig
        {
            ExtraLanAddresses = ["10.0.0.99"],
            Capture = new CaptureSettings
            {
                TargetKind = CaptureTargetKind.Window,
                Backend = CaptureBackendKind.WindowsGraphicsCapture,
                WindowHandle = 101,
                WindowTitle = "Cyberpunk 2077",
                WindowProcessName = "Cyberpunk2077.exe",
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "imported-bar",
                    Name = "Imported Bar",
                    Room = "Studio",
                    Sku = "H6056",
                    Transport = TransportKind.Lan,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                },
            ],
        };
        ConfigStore.Save(imported, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();
        UiHarness.Pump();

        Assert.True(ui.Main.SettingsPage.CanRestoreBackup);
        Assert.True(ui.Main.SettingsPage.ShowStatusRestoreButton);
        Assert.True(ui.Main.SettingsPage.IsWindowTarget);
        Assert.Equal("imported-bar", Assert.Single(ui.Main.Devices).Id);

        ui.Screenshot("settings-about-post-import-restore");

        // Step 1: Clicking Restore stages inline confirmation with preview and hides duplicate action-bar restore button.
        var preRestoreDiskText = File.ReadAllText(ui.ConfigPath);
        await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();
        UiHarness.Pump();

        Assert.True(ui.Main.SettingsPage.HasPendingRestore);
        Assert.True(ui.Main.SettingsPage.HasPendingTransfer);
        Assert.False(ui.Main.SettingsPage.HasPendingImport);
        Assert.False(ui.Main.SettingsPage.ShowActionBarRestoreButton);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.Contains("config.json.bak", ui.Main.SettingsPage.PendingImportTitle!, StringComparison.Ordinal);
        Assert.Equal("Lights: 1 light → 1 light", ui.Main.SettingsPage.PendingImportLightsSummary);
        Assert.Equal("Screen capture: Window (Windows Graphics Capture) → Display (Desktop Duplication)", ui.Main.SettingsPage.PendingImportCaptureSummary);
        Assert.Equal("Restore settings", ui.Main.SettingsPage.PendingTransferConfirmText);
        Assert.Equal("imported-bar", Assert.Single(ui.Main.Devices).Id);
        Assert.Equal(preRestoreDiskText, File.ReadAllText(ui.ConfigPath));

        ui.Screenshot("settings-about-restore-confirm");

        // Step 2: Confirm restoring previous settings from config.json.bak.
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingRestore);
        Assert.False(ui.Main.SettingsPage.HasPendingTransfer);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.True(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Contains("restored", ui.Main.SettingsPage.ConfigTransferStatus!, StringComparison.OrdinalIgnoreCase);

        // Active config, disk file, LAN scan targets, devices, and capture settings all match the backup.
        Assert.Equal("original-strip", Assert.Single(ui.Host.Config.Devices).Id);
        Assert.Equal("original-strip", Assert.Single(ConfigStore.Load(ui.ConfigPath, out _).Devices).Id);
        Assert.Equal([IPAddress.Parse("192.168.1.50")], ui.Host.Lan.ExtraScanTargets);
        Assert.Equal("original-strip", Assert.Single(ui.Main.Devices).Id);
        Assert.True(ui.Main.SettingsPage.IsDisplayTarget);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, ui.Main.SettingsPage.Backend.Value);
        Assert.Contains(ui.Main.SettingsPage.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Contains(ui.Main.SettingsPage.Backends, b => b.Value == CaptureBackendKind.Gdi);

        // Rollback swap: config.json.bak now holds the pre-restore active config so the restore can be reversed.
        var rollbackBackup = ConfigStore.Load(ui.ConfigPath + ".bak", out var rollbackProblem);
        Assert.Null(rollbackProblem);
        Assert.Equal("imported-bar", Assert.Single(rollbackBackup.Devices).Id);
        Assert.True(ui.Main.SettingsPage.CanRestoreBackup);
        Assert.True(ui.Main.SettingsPage.ShowActionBarRestoreButton);

        // Per-light PowerOffCommand stays wired after backup restore (sends hardware power-off even when idle).
        var restoredDevice = Assert.Single(ui.Main.Devices);
        await restoredDevice.PowerOffCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), AsyncTimeout),
            "Expected per-light PowerOffCommand after backup restore to send hardware power-off.");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ImportAcrossDisplayAndWindowTargets_SyncsBackendsSavedDisplayBackendAndWindowRefresh()
    {
        var provider = new FakeWgcCaptureProvider();
        var initial = new AppConfig
        {
            Capture = new CaptureSettings
            {
                TargetKind = CaptureTargetKind.Display,
                Backend = CaptureBackendKind.Gdi,
            },
        };

        await using var ui = UiHarness.Create(initial, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsDisplayTarget);
        Assert.Equal(CaptureBackendKind.Gdi, settings.Backend.Value);
        Assert.Equal(0, provider.GetWindowsCalls);

        // 1. Display -> Window import: Backends filters to Window-compatible choices and refreshes windows.
        var windowConfigPath = Path.Combine(ui.Directory, "window-mode.json");
        var windowConfig = new AppConfig
        {
            Capture = new CaptureSettings
            {
                TargetKind = CaptureTargetKind.Window,
                Backend = CaptureBackendKind.WindowsGraphicsCapture,
                WindowHandle = 101,
                WindowTitle = "Cyberpunk 2077",
                WindowProcessName = "Cyberpunk2077.exe",
            },
        };
        ConfigStore.Save(windowConfig, windowConfigPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(windowConfigPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);

        Assert.True(
            await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 101), AsyncTimeout),
            "Timed out waiting for async window refresh after importing Window-mode config.");
        UiHarness.Pump();

        Assert.True(settings.IsWindowTarget);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);
        Assert.DoesNotContain(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.DoesNotContain(settings.Backends, b => b.Value == CaptureBackendKind.Gdi);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.WindowsGraphicsCapture);
        Assert.True(provider.GetWindowsCalls >= 1);

        // Switching back to Display mode restores full Display backends and resets to Auto (not stale Gdi from pre-import).
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Auto);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Gdi);
        Assert.Equal(CaptureBackendKind.Auto, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.Auto, ui.Host.Config.Capture.Backend);

        // 2. Window -> Display import: Backends restores Display choices and does NOT scan windows.
        settings.IsWindowTarget = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => settings.HasWindows, AsyncTimeout));
        UiHarness.Pump();

        var callsBeforeDisplayImport = provider.GetWindowsCalls;
        var displayConfigPath = Path.Combine(ui.Directory, "display-mode.json");
        var displayConfig = new AppConfig
        {
            Capture = new CaptureSettings
            {
                TargetKind = CaptureTargetKind.Display,
                Backend = CaptureBackendKind.DesktopDuplication,
            },
        };
        ConfigStore.Save(displayConfig, displayConfigPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(displayConfigPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Gdi);
        Assert.Equal(callsBeforeDisplayImport, provider.GetWindowsCalls);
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
    public async Task Settings_Import_WiresPowerOffDelegateOnReloadedDevices()
    {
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

        var importPath = Path.Combine(ui.Directory, "import-poweroff.json");
        var importedConfig = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "reloaded-light",
                    Name = "Reloaded Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                    Runs = [new SegmentRun { Start = 0, Count = 6, Edge = EdgePreset.Top }],
                },
            ],
        };
        ConfigStore.Save(importedConfig, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var reloadedDevice = Assert.Single(ui.Main.Devices);
        Assert.Equal("reloaded-light", reloadedDevice.Id);

        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, TimeSpan.FromSeconds(5)));

        await reloadedDevice.PowerOffCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(reloadedDevice.Enabled);
        Assert.False(ui.Main.IsSyncing);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), TimeSpan.FromSeconds(5)));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_Import_ClearsConfigLoadWarningBanner_WhilePreservingOtherActiveBanners()
    {
        const string loadWarning = "Couldn't read settings file; defaults were loaded.";

        // Case 1: Only ConfigLoad banner is active — importing a valid config dismisses it completely.
        await using (var ui = UiHarness.Create(new AppConfig(), configResolutionWarning: loadWarning))
        {
            ui.ShowPage(AppPage.Settings);
            Assert.True(ui.Main.HasBanner);
            Assert.Equal(loadWarning, ui.Main.Notice);

            var importPath = Path.Combine(ui.Directory, "recovered.json");
            ConfigStore.Save(new AppConfig(), importPath);

            ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
            await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
            Assert.True(ui.Main.SettingsPage.HasPendingImport);
            await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.False(ui.Main.HasBanner);
            Assert.Null(ui.Main.Notice);
            Assert.Empty(ui.BindingErrors);
        }

        // Case 2: Both LanListen and ConfigLoad banners are active — importing clears ConfigLoad but preserves LanListen.
        using var occupier = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupier.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        occupier.Bind(new IPEndPoint(IPAddress.Any, 0));
        var contestedPort = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using (var ui = UiHarness.Create(
            new AppConfig(),
            listenPort: contestedPort,
            listenRetryInterval: TimeSpan.FromSeconds(5),
            configResolutionWarning: loadWarning))
        {
            ui.ShowPage(AppPage.Settings);
            Assert.True(ui.Main.HasBanner);
            Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
            Assert.Equal([NoticeKind.ConfigLoad], ui.Main.QueuedBanners.Select(q => q.Kind).ToArray());

            var importPath = Path.Combine(ui.Directory, "recovered-with-lan-warning.json");
            ConfigStore.Save(new AppConfig(), importPath);

            ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
            await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
            Assert.True(ui.Main.SettingsPage.HasPendingImport);
            await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.True(ui.Main.HasBanner);
            Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
            Assert.False(ui.Main.HasQueuedBanners);
            Assert.Empty(ui.Main.QueuedBanners);
            Assert.Empty(ui.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task Settings_ImportDisplayConfigFromWindowMode_ResyncsBackends_ResetsSavedBackend_AndSkipsWindowScan()
    {
        var provider = new FakeImportCaptureProvider();
        var initial = new AppConfig();
        initial.Capture.TargetKind = CaptureTargetKind.Window;
        initial.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        initial.Capture.WindowHandle = 101;
        initial.Capture.WindowTitle = "Cyberpunk 2077";
        initial.Capture.WindowProcessName = "Cyberpunk2077.exe";

        await using var ui = UiHarness.Create(initial, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.ShowAdvancedCapture = true;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 102), TimeSpan.FromSeconds(5)),
            "Timed out waiting for startup Window-mode scan.");
        UiHarness.Pump();

        var callsBeforeImport = provider.GetWindowsCalls;
        Assert.True(callsBeforeImport >= 1);
        Assert.Equal(
            [CaptureBackendKind.WindowsGraphicsCapture, CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges],
            settings.Backends.Select(b => b.Value).ToArray());
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);

        var importPath = Path.Combine(ui.Directory, "display-import.json");
        var importedConfig = new AppConfig();
        importedConfig.Capture.TargetKind = CaptureTargetKind.Display;
        importedConfig.Capture.Backend = CaptureBackendKind.DesktopDuplication;
        ConfigStore.Save(importedConfig, importPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        Assert.True(settings.HasPendingImport);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.False(settings.IsWindowTarget);
        Assert.Equal(CaptureTargetKind.Display, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(
            [
                CaptureBackendKind.Auto,
                CaptureBackendKind.DesktopDuplication,
                CaptureBackendKind.WindowsGraphicsCapture,
                CaptureBackendKind.Gdi,
                CaptureBackendKind.TestRainbow,
                CaptureBackendKind.TestEdges,
            ],
            settings.Backends.Select(b => b.Value).ToArray());
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, ui.Host.Config.Capture.Backend);
        var backendCombo = FindComboByAutomationName(ui.Window, "Capture method");
        Assert.NotNull(backendCombo);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, ((Choice<CaptureBackendKind>?)backendCombo.SelectedItem)?.Value);
        Assert.False(ui.Main.HasPendingSave);

        // Importing a Display config must not trigger GetWindows() and must re-seed Windows.
        Assert.Equal(callsBeforeImport, provider.GetWindowsCalls);
        Assert.False(settings.HasWindows);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ImportWindowConfigFromDisplayMode_ScopesBackends_ResetsSavedDisplayBackend_AndScansWindows()
    {
        var provider = new FakeImportCaptureProvider();
        var initial = new AppConfig();
        initial.Capture.TargetKind = CaptureTargetKind.Display;
        initial.Capture.Backend = CaptureBackendKind.DesktopDuplication;

        await using var ui = UiHarness.Create(initial, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.ShowAdvancedCapture = true;
        UiHarness.Pump();

        Assert.Equal(0, provider.GetWindowsCalls);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);

        var importPath = Path.Combine(ui.Directory, "window-import.json");
        var importedConfig = new AppConfig();
        importedConfig.Capture.TargetKind = CaptureTargetKind.Window;
        importedConfig.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        importedConfig.Capture.WindowHandle = 102;
        importedConfig.Capture.WindowTitle = "Visual Studio Code — sparkie";
        importedConfig.Capture.WindowProcessName = "Code.exe";
        ConfigStore.Save(importedConfig, importPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        Assert.True(settings.HasPendingImport);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => provider.GetWindowsCalls == 1 && settings.Windows.Any(w => w.Value?.Handle == 101), TimeSpan.FromSeconds(5)),
            "Timed out waiting for async window refresh after importing Window config.");
        UiHarness.Pump();

        Assert.True(settings.IsWindowTarget);
        Assert.False(settings.IsDisplayTarget);
        Assert.Equal(CaptureTargetKind.Window, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(
            [CaptureBackendKind.WindowsGraphicsCapture, CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges],
            settings.Backends.Select(b => b.Value).ToArray());
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ui.Host.Config.Capture.Backend);
        var backendCombo = FindComboByAutomationName(ui.Window, "Capture method");
        Assert.NotNull(backendCombo);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ((Choice<CaptureBackendKind>?)backendCombo.SelectedItem)?.Value);
        Assert.False(ui.Main.HasPendingSave);
        Assert.Equal(1, provider.GetWindowsCalls);
        Assert.Equal(102, settings.Window.Value?.Handle);

        // Switching to Display after importing a Window config with no DisplayBackend must restore Auto (not pre-import DesktopDuplication).
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.Equal(CaptureBackendKind.Auto, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.Auto, ui.Host.Config.Capture.Backend);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_ImportDisplayConfigDuringInFlightWindowRefresh_CancelsStaleScan()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scanStarted = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        using var scanFinished = new ManualResetEventSlim(false);

        var provider = new FakeImportCaptureProvider
        {
            OnGetWindows = () =>
            {
                scanStarted.Set();
                releaseScan.Wait(TimeSpan.FromSeconds(5), ct);
                scanFinished.Set();
            },
        };

        var initial = new AppConfig();
        initial.Capture.TargetKind = CaptureTargetKind.Window;
        initial.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;

        await using var ui = UiHarness.Create(initial, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.True(scanStarted.Wait(TimeSpan.FromSeconds(5), ct), "Startup Window scan did not start.");

        var importPath = Path.Combine(ui.Directory, "display-during-scan.json");
        var importedConfig = new AppConfig();
        importedConfig.Capture.TargetKind = CaptureTargetKind.Display;
        importedConfig.Capture.Backend = CaptureBackendKind.Auto;
        ConfigStore.Save(importedConfig, importPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        Assert.True(settings.HasPendingImport);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        releaseScan.Set();
        Assert.True(scanFinished.Wait(TimeSpan.FromSeconds(5), ct), "In-flight Window scan did not finish.");

        await Task.Delay(50, ct);
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.Equal(CaptureBackendKind.Auto, settings.Backend.Value);
        Assert.Equal(1, provider.GetWindowsCalls);
        Assert.False(settings.HasWindows);
        Assert.Empty(ui.BindingErrors);
    }

    private static ComboBox? FindComboByAutomationName(Control root, string name) =>
        root.GetVisualDescendants()
            .OfType<ComboBox>()
            .FirstOrDefault(c => string.Equals(AutomationProperties.GetName(c), name, StringComparison.Ordinal));

    private sealed class FakeImportCaptureProvider : IScreenCaptureProvider
    {
        private readonly List<WindowDescriptor> _windows =
        [
            new(101, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440),
            new(102, "Visual Studio Code — sparkie", "Code.exe", 1920, 1080),
        ];

        private int _getWindowsCalls;

        public int GetWindowsCalls => Volatile.Read(ref _getWindowsCalls);

        public Action? OnGetWindows { get; set; }

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
        [
            CaptureBackendKind.Auto,
            CaptureBackendKind.DesktopDuplication,
            CaptureBackendKind.WindowsGraphicsCapture,
            CaptureBackendKind.Gdi,
            CaptureBackendKind.TestRainbow,
            CaptureBackendKind.TestEdges,
        ];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
        [
            new(@"\\.\DISPLAY1", "Display 1", 3440, 1440, true),
        ];

        public IReadOnlyList<WindowDescriptor> GetWindows()
        {
            Interlocked.Increment(ref _getWindowsCalls);
            OnGetWindows?.Invoke();
            return _windows.ToList();
        }

        public IScreenCapture Create(CaptureSettings settings) => new TestPatternCapture(TestPatternKind.Edges);
    }

    private sealed class FakeWgcCaptureProvider : IScreenCaptureProvider
    {
        private int _getWindowsCalls;

        public int GetWindowsCalls => Volatile.Read(ref _getWindowsCalls);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
        [
            CaptureBackendKind.Auto,
            CaptureBackendKind.DesktopDuplication,
            CaptureBackendKind.WindowsGraphicsCapture,
            CaptureBackendKind.Gdi,
            CaptureBackendKind.TestRainbow,
            CaptureBackendKind.TestEdges,
        ];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
        [
            new(@"\\.\DISPLAY1", "Display 1", 2560, 1440, true),
        ];

        public IReadOnlyList<WindowDescriptor> GetWindows()
        {
            Interlocked.Increment(ref _getWindowsCalls);
            return
            [
                new(101, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440),
                new(102, "Visual Studio Code", "Code.exe", 1920, 1080),
            ];
        }

        public IScreenCapture Create(CaptureSettings settings) =>
            new PortableCaptureProvider().Create(new CaptureSettings
            {
                Backend = CaptureBackendKind.TestRainbow,
                SampleWidth = settings.SampleWidth,
                TargetFps = settings.TargetFps,
            });
    }

    [AvaloniaFact]
    public async Task Settings_NavigationAwayAndBack_RebindsFilePickersToActiveView_AndPreservesTestStubs()
    {
        await using var ui = UiHarness.Create(new AppConfig());

        // First visit to Settings binds both picker delegates to the attached SettingsPage instance.
        ui.ShowPage(AppPage.Settings);
        var firstPage = Assert.Single(ui.Window.GetVisualDescendants().OfType<SettingsPage>());
        Assert.NotNull(ui.Main.SettingsPage.PickExportPathAsync);
        Assert.NotNull(ui.Main.SettingsPage.PickImportPathAsync);
        Assert.Same(firstPage, ui.Main.SettingsPage.PickExportPathAsync!.Target);
        Assert.Same(firstPage, ui.Main.SettingsPage.PickImportPathAsync!.Target);

        // Navigating away detaches the page and clears its picker delegates.
        ui.ShowPage(AppPage.Lights);
        Assert.Empty(ui.Window.GetVisualDescendants().OfType<SettingsPage>());
        Assert.Null(ui.Main.SettingsPage.PickExportPathAsync);
        Assert.Null(ui.Main.SettingsPage.PickImportPathAsync);

        // Returning to Settings constructs a new SettingsPage and rebinds both delegates to it.
        ui.ShowPage(AppPage.Settings);
        var secondPage = Assert.Single(ui.Window.GetVisualDescendants().OfType<SettingsPage>());
        Assert.NotSame(firstPage, secondPage);
        Assert.NotNull(ui.Main.SettingsPage.PickExportPathAsync);
        Assert.NotNull(ui.Main.SettingsPage.PickImportPathAsync);
        Assert.Same(secondPage, ui.Main.SettingsPage.PickExportPathAsync!.Target);
        Assert.Same(secondPage, ui.Main.SettingsPage.PickImportPathAsync!.Target);

        // When the storage provider is unavailable (as in headless mode), commands report an error instead of failing silently.
        await ui.Main.SettingsPage.ExportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Contains("save dialog", ui.Main.SettingsPage.ConfigTransferError!, StringComparison.OrdinalIgnoreCase);

        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Contains("file dialog", ui.Main.SettingsPage.ConfigTransferError!, StringComparison.OrdinalIgnoreCase);

        // Injected test stubs are preserved across leaving and returning to Settings.
        var exportPath = Path.Combine(ui.Directory, "rebound-export.json");
        Func<Task<string?>> exportStub = () => Task.FromResult<string?>(exportPath);
        Func<Task<string?>> importStub = () => Task.FromResult<string?>(null);
        ui.Main.SettingsPage.PickExportPathAsync = exportStub;
        ui.Main.SettingsPage.PickImportPathAsync = importStub;

        ui.ShowPage(AppPage.Lights);
        Assert.Same(exportStub, ui.Main.SettingsPage.PickExportPathAsync);
        Assert.Same(importStub, ui.Main.SettingsPage.PickImportPathAsync);

        ui.ShowPage(AppPage.Settings);
        Assert.Same(exportStub, ui.Main.SettingsPage.PickExportPathAsync);
        Assert.Same(importStub, ui.Main.SettingsPage.PickImportPathAsync);

        await ui.Main.SettingsPage.ExportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(File.Exists(exportPath));
        Assert.True(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_RestoreCancel_DismissesConfirmation_RestoresActionBarButton_AndLeavesConfigUntouched()
    {
        var initial = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "active-strip", Name = "Active Strip", Address = "LAN", SegmentCount = 10 },
            ],
        };
        var backup = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "backup-bar-1", Name = "Backup Bar 1", Room = "Desk", Address = "LAN", SegmentCount = 6 },
                new DeviceConfig { Id = "backup-bar-2", Name = "Backup Bar 2", Room = "Desk", Address = "LAN", SegmentCount = 6 },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ConfigStore.Save(backup, ui.ConfigPath + ".bak");
        ui.Main.SettingsPage.ReloadFromConfig();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.CanRestoreBackup, AsyncTimeout),
            "Timed out waiting for async backup detection.");

        ui.ShowPage(AppPage.Settings);
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        var originalDiskText = File.ReadAllText(ui.ConfigPath);
        var originalBackupText = File.ReadAllText(ui.ConfigPath + ".bak");

        await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(ui.Main.SettingsPage.HasPendingRestore);
        Assert.True(ui.Main.SettingsPage.HasPendingTransfer);
        Assert.False(ui.Main.SettingsPage.ShowActionBarRestoreButton);
        Assert.Equal("Lights: 1 light → 2 lights (Desk)", ui.Main.SettingsPage.PendingImportLightsSummary);

        ui.Main.SettingsPage.CancelPendingImportCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingRestore);
        Assert.False(ui.Main.SettingsPage.HasPendingTransfer);
        Assert.True(ui.Main.SettingsPage.ShowActionBarRestoreButton);
        Assert.True(ui.Main.IsSyncing);
        Assert.Equal("active-strip", Assert.Single(ui.Main.Devices).Id);
        Assert.Equal(originalDiskText, File.ReadAllText(ui.ConfigPath));
        Assert.Equal(originalBackupText, File.ReadAllText(ui.ConfigPath + ".bak"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_RestoreRollbackSwap_FlushesPendingEdits_AllowsUndo_AndPreservesBackupOnSaveFailure()
    {
        var initial = new AppConfig
        {
            StartSyncOnLaunch = false,
            Devices =
            [
                new DeviceConfig { Id = "active-v1", Name = "Active V1", Address = "LAN", SegmentCount = 10 },
            ],
        };
        var backup = new AppConfig
        {
            StartSyncOnLaunch = false,
            Devices =
            [
                new DeviceConfig { Id = "backup-v0", Name = "Backup V0", Address = "LAN", SegmentCount = 6 },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ConfigStore.Save(backup, ui.ConfigPath + ".bak");
        ui.Main.SettingsPage.ReloadFromConfig();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.CanRestoreBackup, AsyncTimeout),
            "Timed out waiting for async backup detection.");

        ui.ShowPage(AppPage.Settings);

        // Make an unsaved edit before restoring; confirmation must flush it so the rollback backup preserves it.
        ui.Main.SettingsPage.StartSyncOnLaunch = true;
        Assert.True(ui.Main.HasPendingSave);

        await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
        Assert.True(ui.Main.SettingsPage.HasPendingRestore);
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasPendingSave);
        Assert.Equal("backup-v0", Assert.Single(ui.Main.Devices).Id);
        Assert.False(ui.Main.SettingsPage.StartSyncOnLaunch);

        var swappedBackup = ConfigStore.Load(ui.ConfigPath + ".bak", out var swapProblem);
        Assert.Null(swapProblem);
        Assert.Equal("active-v1", Assert.Single(swappedBackup.Devices).Id);
        Assert.True(swappedBackup.StartSyncOnLaunch);

        // A second restore reverses the first restore and brings back the flushed edits.
        await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Equal("active-v1", Assert.Single(ui.Main.Devices).Id);
        Assert.True(ui.Main.SettingsPage.StartSyncOnLaunch);
        Assert.Equal("backup-v0", Assert.Single(ConfigStore.Load(ui.ConfigPath + ".bak", out _).Devices).Id);

        // If ConfigStore.Save fails during restore, the rollback temp file is cleaned up and original backup stays intact.
        var originalBackupText = File.ReadAllText(ui.ConfigPath + ".bak");
        var tempBlocker = ui.ConfigPath + ".tmp";
        Directory.CreateDirectory(tempBlocker);
        try
        {
            await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
            Assert.True(ui.Main.SettingsPage.HasPendingRestore);
            await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.False(ui.Main.SettingsPage.HasPendingRestore);
            Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
            Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
            Assert.Equal("active-v1", Assert.Single(ui.Main.Devices).Id);
            Assert.Equal(originalBackupText, File.ReadAllText(ui.ConfigPath + ".bak"));
            Assert.False(File.Exists(ui.ConfigPath + ".bak.rollback.tmp"));
        }
        finally
        {
            Directory.Delete(tempBlocker, recursive: true);
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_RestoreBackupMissingOrCorruptedBetweenStageAndConfirm_ClearsConfirmation_AndShowsError()
    {
        var initial = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "keep-active", Name = "Keep Active", Address = "LAN", SegmentCount = 10 },
            ],
        };
        var backup = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "old-backup", Name = "Old Backup", Address = "LAN", SegmentCount = 6 },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        var backupPath = ui.ConfigPath + ".bak";
        ConfigStore.Save(backup, backupPath);
        ui.Main.SettingsPage.ReloadFromConfig();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.CanRestoreBackup, AsyncTimeout));

        ui.ShowPage(AppPage.Settings);

        // Case 1: Backup deleted between staging and confirmation.
        await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
        Assert.True(ui.Main.SettingsPage.HasPendingRestore);
        File.Delete(backupPath);

        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingRestore);
        Assert.False(ui.Main.SettingsPage.HasPendingTransfer);
        Assert.False(ui.Main.SettingsPage.CanRestoreBackup);
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.Contains("No previous settings backup", ui.Main.SettingsPage.ConfigTransferError!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("keep-active", Assert.Single(ui.Main.Devices).Id);

        // Case 2: Backup corrupted between staging and confirmation.
        ConfigStore.Save(backup, backupPath);
        await ui.Main.SettingsPage.RestoreBackupSettingsCommand.ExecuteAsync(null);
        Assert.True(ui.Main.SettingsPage.HasPendingRestore);
        File.WriteAllText(backupPath, "{ corrupted backup");

        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasPendingRestore);
        Assert.False(ui.Main.SettingsPage.HasPendingTransfer);
        Assert.False(ui.Main.SettingsPage.CanRestoreBackup);
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.Contains("invalid", ui.Main.SettingsPage.ConfigTransferError!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("keep-active", Assert.Single(ui.Main.Devices).Id);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_AsyncBackupDetection_UpdatesOnUiThread_AndIgnoresDisposedViewModel()
    {
        var initial = new AppConfig();
        await using var ui = UiHarness.Create(initial);
        Assert.False(ui.Main.SettingsPage.CanRestoreBackup);

        // Creating a valid backup and reloading updates CanRestoreBackup asynchronously.
        ConfigStore.Save(initial, ui.ConfigPath + ".bak");
        ui.Main.SettingsPage.ReloadFromConfig();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.CanRestoreBackup, AsyncTimeout),
            "Expected ReloadFromConfig to detect valid backup asynchronously.");

        // Removing the backup and reloading clears CanRestoreBackup asynchronously.
        File.Delete(ui.ConfigPath + ".bak");
        ui.Main.SettingsPage.ReloadFromConfig();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !ui.Main.SettingsPage.CanRestoreBackup, AsyncTimeout),
            "Expected ReloadFromConfig to clear CanRestoreBackup asynchronously after backup deletion.");

        // Disposing SettingsPageViewModel ignores any in-flight backup availability callback.
        ConfigStore.Save(initial, ui.ConfigPath + ".bak");
        using var standalone = new SettingsPageViewModel(ui.Main);
        standalone.Dispose();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        UiHarness.Pump();
        Assert.False(standalone.CanRestoreBackup);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_TransferStatusAndErrorBanners_HaveDismissButtons_AndDismissCleanly()
    {
        var initial = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "light-a", Name = "Light A", Address = "LAN", SegmentCount = 10 },
            ],
        };
        var imported = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "light-b", Name = "Light B", Address = "LAN", SegmentCount = 6 },
            ],
        };

        await using var ui = UiHarness.Create(initial);
        ui.ShowPage(AppPage.Settings);

        var importPath = Path.Combine(ui.Directory, "dismiss-test-import.json");
        ConfigStore.Save(imported, importPath);

        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        await ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();
        UiHarness.Pump();

        var page = Assert.Single(ui.Window.GetVisualDescendants().OfType<SettingsPage>());
        var statusBanner = page.FindControl<Border>("ConfigTransferStatusBanner")!;
        var dismissStatusButton = page.FindControl<Button>("DismissConfigTransferStatusButton")!;
        Assert.True(statusBanner.IsVisible);
        Assert.True(dismissStatusButton.IsVisible);
        Assert.True(ui.Main.SettingsPage.ShowStatusRestoreButton);
        Assert.False(ui.Main.SettingsPage.ShowActionBarRestoreButton);

        ui.Screenshot("settings-about-status-banner-dismiss");

        // Dismissing the status banner hides it and restores the action-bar Restore button.
        ui.Main.SettingsPage.DismissConfigTransferStatusCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasConfigTransferStatus);
        Assert.False(statusBanner.IsVisible);
        Assert.False(ui.Main.SettingsPage.ShowStatusRestoreButton);
        Assert.True(ui.Main.SettingsPage.ShowActionBarRestoreButton);

        // Trigger a transfer error and verify ConfigTransferErrorBanner renders with a working Dismiss button.
        var badPath = Path.Combine(ui.Directory, "bad-import.json");
        File.WriteAllText(badPath, "{ not valid json");
        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(badPath);
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();
        ui.ScrollToEnd();
        UiHarness.Pump();

        var errorBanner = page.FindControl<Border>("ConfigTransferErrorBanner")!;
        var dismissErrorButton = page.FindControl<Button>("DismissConfigTransferErrorButton")!;
        Assert.True(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.True(errorBanner.IsVisible);
        Assert.True(dismissErrorButton.IsVisible);

        ui.Screenshot("settings-about-error-banner-dismiss");

        ui.Main.SettingsPage.DismissConfigTransferErrorCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.False(errorBanner.IsVisible);
        Assert.Empty(ui.BindingErrors);
    }
}

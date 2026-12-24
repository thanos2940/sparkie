using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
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
        UiHarness.Pump();

        var reloadedDevice = Assert.Single(ui.Main.Devices);
        Assert.Equal("reloaded-light", reloadedDevice.Id);

        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, TimeSpan.FromSeconds(5)));

        await reloadedDevice.PowerOffCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(reloadedDevice.Enabled);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), TimeSpan.FromSeconds(5)));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_Import_SyncsCaptureBackendsAndWindowRefreshAcrossTargetKinds()
    {
        var provider = new FakeCaptureProvider();
        var initial = new AppConfig();
        initial.Capture.TargetKind = CaptureTargetKind.Display;
        initial.Capture.Backend = CaptureBackendKind.DesktopDuplication;

        await using var ui = UiHarness.Create(initial, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.ShowAdvancedCapture = true;
        UiHarness.Pump();

        Assert.Equal(CaptureTargetKind.Display, settings.TargetKind);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Equal(0, provider.GetWindowsCalls);

        // Import a Window-mode config and verify Backends, Backend, _savedDisplayBackend, and window refresh.
        var windowImportPath = Path.Combine(ui.Directory, "import-window.json");
        var windowConfig = new AppConfig();
        windowConfig.Capture.TargetKind = CaptureTargetKind.Window;
        windowConfig.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        windowConfig.Capture.WindowHandle = 201;
        windowConfig.Capture.WindowTitle = "Game Window";
        windowConfig.Capture.WindowProcessName = "game.exe";
        ConfigStore.Save(windowConfig, windowImportPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(windowImportPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Equal(CaptureTargetKind.Window, settings.TargetKind);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ui.Host.Config.Capture.Backend);
        Assert.Equal(
            [CaptureBackendKind.WindowsGraphicsCapture, CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges],
            settings.Backends.Select(b => b.Value).ToArray());
        Assert.True(
            await UiHarness.WaitUntilAsync(() => provider.GetWindowsCalls >= 1 && settings.HasWindows, TimeSpan.FromSeconds(5)),
            "Expected window refresh after importing a Window-mode config.");

        // Switching to Display after a Window-mode import should use Auto (not pre-import DesktopDuplication).
        settings.TargetKind = CaptureTargetKind.Display;
        UiHarness.Pump();
        Assert.Equal(CaptureBackendKind.Auto, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.Auto, ui.Host.Config.Capture.Backend);

        // Switch back to Window mode, then import a Display-mode config with Gdi.
        settings.TargetKind = CaptureTargetKind.Window;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => provider.GetWindowsCalls >= 2, TimeSpan.FromSeconds(5)),
            "Expected window refresh after switching back to Window mode.");

        var callsBeforeDisplayImport = provider.GetWindowsCalls;
        var displayImportPath = Path.Combine(ui.Directory, "import-display.json");
        var displayConfig = new AppConfig();
        displayConfig.Capture.TargetKind = CaptureTargetKind.Display;
        displayConfig.Capture.Backend = CaptureBackendKind.Gdi;
        ConfigStore.Save(displayConfig, displayImportPath);

        settings.PickImportPathAsync = () => Task.FromResult<string?>(displayImportPath);
        await settings.ImportSettingsCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Equal(CaptureTargetKind.Display, settings.TargetKind);
        Assert.Equal(CaptureBackendKind.Gdi, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.Gdi, ui.Host.Config.Capture.Backend);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Auto);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Gdi);
        Assert.Equal(callsBeforeDisplayImport, provider.GetWindowsCalls);

        // Switching Display -> Window -> Display should preserve the imported Gdi display backend.
        settings.TargetKind = CaptureTargetKind.Window;
        UiHarness.Pump();
        settings.TargetKind = CaptureTargetKind.Display;
        UiHarness.Pump();
        Assert.Equal(CaptureBackendKind.Gdi, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.Gdi, ui.Host.Config.Capture.Backend);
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
            UiHarness.Pump();

            Assert.True(ui.Main.HasBanner);
            Assert.Equal(ui.Host.Lan.ListenWarning, ui.Main.Notice);
            Assert.False(ui.Main.HasQueuedBanners);
            Assert.Empty(ui.Main.QueuedBanners);
            Assert.Empty(ui.BindingErrors);
        }
    }

    private sealed class FakeCaptureProvider : IScreenCaptureProvider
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
                new(201, "Game Window", "game.exe", 1920, 1080),
                new(202, "Browser", "browser.exe", 1280, 720),
            ];
        }

        public IScreenCapture Create(CaptureSettings settings) =>
            new TestPatternCapture(TestPatternKind.Edges);
    }
}

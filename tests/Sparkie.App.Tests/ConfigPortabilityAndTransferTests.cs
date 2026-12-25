using System.Net;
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

        // Switching to Display after importing a Window config must use the reset _savedDisplayBackend (not pre-import DesktopDuplication).
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ui.Host.Config.Capture.Backend);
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
}

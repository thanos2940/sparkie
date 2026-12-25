using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Capture;
using Sparkie.Core.Config;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WindowCaptureSettingsUiTests
{
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(5);

    [AvaloniaFact]
    public async Task SettingsPage_SwitchesBetweenDisplayAndWindowCapture_AndSelectsWgc()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetKind = CaptureTargetKind.Display;
        config.Capture.LetterboxDetection = true;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsDisplayTarget);
        Assert.False(settings.IsWindowTarget);

        // Display-mode startup must not invoke GetWindows() synchronously or eagerly.
        Assert.Equal(0, provider.GetWindowsCalls);
        Assert.NotEmpty(settings.Windows);
        Assert.False(settings.HasWindows);

        var displayCombo = FindComboByAutomationName(ui.Window, "Display");
        var windowCombo = FindComboByAutomationName(ui.Window, "Window");
        Assert.NotNull(displayCombo);
        Assert.NotNull(windowCombo);
        Assert.True(displayCombo.IsEffectivelyVisible);
        Assert.False(windowCombo.IsEffectivelyVisible);

        ui.Screenshot("settings-display-mode");

        // Switch to Window capture source: loads windows asynchronously and auto-selects first window.
        settings.IsWindowTarget = true;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => settings.HasWindows && ui.Host.Config.Capture.WindowHandle == 101, AsyncTimeout),
            "Timed out waiting for async window refresh after switching to Window mode.");

        Assert.Equal(1, provider.GetWindowsCalls);
        Assert.False(settings.IsDisplayTarget);
        Assert.True(settings.IsWindowTarget);
        Assert.False(displayCombo.IsEffectivelyVisible);
        Assert.True(windowCombo.IsEffectivelyVisible);
        Assert.Equal(CaptureTargetKind.Window, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(101, ui.Host.Config.Capture.WindowHandle);
        Assert.Equal("Cyberpunk2077.exe", ui.Host.Config.Capture.WindowProcessName);
        Assert.Equal("Cyberpunk 2077", ui.Host.Config.Capture.WindowTitle);
        Assert.Equal(101, (windowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Value?.Handle);

        // Expand advanced capture and select Windows Graphics Capture (GPU).
        settings.ShowAdvancedCapture = true;
        var wgcChoice = Assert.Single(settings.Backends, b => b.Value == CaptureBackendKind.WindowsGraphicsCapture);
        settings.Backend = wgcChoice;
        UiHarness.Pump();

        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ui.Host.Config.Capture.Backend);
        var backendCombo = FindComboByAutomationName(ui.Window, "Capture method");
        Assert.NotNull(backendCombo);
        Assert.Equal(wgcChoice, backendCombo.SelectedItem);
        Assert.NotNull(backendCombo.SelectionBoxItem);
        ui.Screenshot("settings-window-mode");

        // Select a second window and verify CaptureSettings updates.
        var vscodeChoice = Assert.Single(settings.Windows, w => w.Value?.Handle == 102);
        settings.Window = vscodeChoice;
        UiHarness.Pump();

        Assert.Equal(102, ui.Host.Config.Capture.WindowHandle);
        Assert.Equal("Code.exe", ui.Host.Config.Capture.WindowProcessName);
        Assert.Equal("Visual Studio Code — sparkie", ui.Host.Config.Capture.WindowTitle);

        // Refresh picks up newly opened windows asynchronously.
        provider.AddWindow(new WindowDescriptor(104, "VLC media player", "vlc.exe", 1920, 1080));
        settings.RefreshWindowsCommand.Execute(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 104), AsyncTimeout),
            "Timed out waiting for async RefreshWindows to discover newly opened window.");
        Assert.Contains(settings.Windows, w => w.Value?.Handle == 104);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_DisplayModeStartup_SeedsSavedWindow_WithoutScanningWindows()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;
        config.Capture.WindowHandle = 0;
        config.Capture.WindowTitle = "Cyberpunk 2077";
        config.Capture.WindowProcessName = "Cyberpunk2077.exe";

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.Equal(0, provider.GetWindowsCalls);
        Assert.True(settings.HasWindows);
        Assert.Contains("Cyberpunk 2077", settings.Window.Label);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task LiveSync_CaptureSourceBar_IsVisibleWhenStopped_SwitchesTargetsAndUpdatesPreviewInPlace()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = UiTests.DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.Window.Width = 1280;
        ui.Window.Height = 800;
        ui.ShowPage(AppPage.Sync);

        var settings = ui.Main.SettingsPage;
        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.SyncPage.ShowDetails);

        var bar = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "CaptureSourceBar");
        var displayCombo = FindComboByAutomationName(ui.Window, "Capture display");
        var windowCombo = FindComboByAutomationName(ui.Window, "Capture window");
        Assert.NotNull(displayCombo);
        Assert.NotNull(windowCombo);
        Assert.True(bar.IsEffectivelyVisible);
        Assert.True(displayCombo.IsEffectivelyVisible);
        Assert.False(windowCombo.IsEffectivelyVisible);
        Assert.Contains("Capture source", ui.VisibleTexts());
        Assert.Contains("Capture settings", ui.VisibleTexts());

        // Single compact row: Sync settings and Live preview cards stay above the fold at 1280x800.
        var barBounds = WindowRect(ui.Window, bar);
        Assert.True(barBounds.Height < 80, $"Expected compact single-row bar, got height {barBounds.Height:F1}px.");
        var settingsCard = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Sync settings").GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card")));
        var previewCard = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Live preview").GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card")));
        Assert.True(settingsCard.Bottom <= 800, $"Sync settings card extends below 800px: {settingsCard}");
        Assert.True(previewCard.Bottom <= 800, $"Live preview card extends below 800px: {previewCard}");

        ui.Screenshot("live-sync-capture-bar-display");

        // Switch to Window mode directly on Live sync and verify CaptureSettings + caption update without leaving Sync.
        settings.IsWindowTarget = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 101), AsyncTimeout));
        UiHarness.Pump();

        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.False(displayCombo.IsEffectivelyVisible);
        Assert.True(windowCombo.IsEffectivelyVisible);
        Assert.True(windowCombo.IsEnabled);
        Assert.Equal(CaptureTargetKind.Window, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(101, ui.Host.Config.Capture.WindowHandle);
        Assert.Contains("Using Windows Graphics Capture", ui.VisibleTexts());

        ui.Screenshot("live-sync-capture-bar-window");

        // Start sync and pick a different window in place; verify engine recreates capture and live preview updates.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.Preview.Frame is not null && provider.CreatedTargets.Count > 0, TimeSpan.FromSeconds(10)));

        var createdBefore = provider.CreatedTargets.Count;
        var vscodeChoice = Assert.Single(settings.Windows, w => w.Value?.Handle == 102);
        settings.Window = vscodeChoice;
        UiHarness.Pump();

        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.Equal(102, ui.Host.Config.Capture.WindowHandle);
        Assert.True(await UiHarness.WaitUntilAsync(
            () => provider.CreatedTargets.Skip(createdBefore).Any(c => c.TargetKind == CaptureTargetKind.Window && c.WindowHandle == 102),
            TimeSpan.FromSeconds(10)));

        await ui.Main.StopSyncAsync();

        // Also verify narrow width (1000px) fits without running off the window.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        var narrowBarRect = WindowRect(ui.Window, bar);
        Assert.True(narrowBarRect.Right <= 1000, $"Capture source bar runs off 1000px window: {narrowBarRect}");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_ScopesCaptureMethodsInWindowMode_AndPreservesDisplayBackend()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.DesktopDuplication;
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.ShowAdvancedCapture = true;
        UiHarness.Pump();

        // Display mode shows all supported backends and preserves DesktopDuplication.
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Auto);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Gdi);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);
        Assert.DoesNotContain(ui.VisibleTexts(), t => t.Contains("Window mode always uses Windows Graphics Capture", StringComparison.Ordinal));

        // Switching to Window mode scopes Backends to WGC + test patterns and shows the plain note.
        settings.IsWindowTarget = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 101), AsyncTimeout));
        UiHarness.Pump();

        Assert.Equal(
            [CaptureBackendKind.WindowsGraphicsCapture, CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges],
            settings.Backends.Select(b => b.Value).ToArray());
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ui.Host.Config.Capture.Backend);
        var backendCombo = FindComboByAutomationName(ui.Window, "Capture method");
        Assert.NotNull(backendCombo);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ((Choice<CaptureBackendKind>?)backendCombo.SelectedItem)?.Value);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Window mode always uses Windows Graphics Capture", StringComparison.Ordinal));

        // Even if the user tries a test pattern in Window mode and exits it, Display backend stays preserved.
        settings.Backend = Assert.Single(settings.Backends, b => b.Value == CaptureBackendKind.TestEdges);
        UiHarness.Pump();
        Assert.True(settings.IsTestPattern);
        settings.UseLiveScreenCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);

        // Returning to Display mode restores DesktopDuplication and all display backends.
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.Gdi);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, ui.Host.Config.Capture.Backend);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task TestPattern_ShowsBannerAndDisablesSourceControls_OnBothLiveSyncAndSettings()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = UiTests.DemoConfig();
        config.Capture.Backend = CaptureBackendKind.TestEdges;
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsTestPattern);

        // Live sync: test-pattern banner with Use live screen is visible and source controls are disabled.
        ui.ShowPage(AppPage.Sync);
        var syncUseLive = FindButtonByAutomationName(ui.Window, "Use live screen");
        Assert.NotNull(syncUseLive);
        Assert.True(syncUseLive.IsEffectivelyVisible);
        Assert.False(FindRadioByAutomationName(ui.Window, "Display capture source")!.IsEffectivelyEnabled);
        Assert.False(FindRadioByAutomationName(ui.Window, "Window capture source")!.IsEffectivelyEnabled);
        Assert.False(FindComboByAutomationName(ui.Window, "Capture display")!.IsEffectivelyEnabled);
        Assert.False(FindComboByAutomationName(ui.Window, "Capture window")!.IsEffectivelyEnabled);
        Assert.False(FindButtonByAutomationName(ui.Window, "Refresh capture source")!.IsEffectivelyEnabled);
        ui.Screenshot("sync-test-pattern-override");

        // Settings: test-pattern banner is visible and source controls + letterbox toggle are disabled.
        ui.ShowPage(AppPage.Settings);
        var settingsUseLive = FindButtonByAutomationName(ui.Window, "Use live screen");
        Assert.NotNull(settingsUseLive);
        Assert.True(settingsUseLive.IsEffectivelyVisible);
        Assert.False(FindRadioByAutomationName(ui.Window, "Display capture source")!.IsEffectivelyEnabled);
        Assert.False(FindRadioByAutomationName(ui.Window, "Window capture source")!.IsEffectivelyEnabled);
        Assert.False(FindComboByAutomationName(ui.Window, "Display")!.IsEffectivelyEnabled);
        Assert.False(FindButtonByAutomationName(ui.Window, "Refresh displays")!.IsEffectivelyEnabled);
        Assert.False(FindComboByAutomationName(ui.Window, "Window")!.IsEffectivelyEnabled);
        Assert.False(FindButtonByAutomationName(ui.Window, "Refresh windows")!.IsEffectivelyEnabled);
        var letterboxToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => Equals(t.OnContent, "Ignore black bars (letterbox)"));
        Assert.False(letterboxToggle.IsEffectivelyEnabled);

        // Clicking Use live screen from Live sync resumes live capture and re-enables controls on both pages.
        ui.ShowPage(AppPage.Sync);
        syncUseLive = FindButtonByAutomationName(ui.Window, "Use live screen");
        Assert.NotNull(syncUseLive);
        syncUseLive.Command!.Execute(null);
        UiHarness.Pump();

        Assert.False(settings.IsTestPattern);
        Assert.False(syncUseLive.IsEffectivelyVisible);
        Assert.True(FindRadioByAutomationName(ui.Window, "Display capture source")!.IsEffectivelyEnabled);
        Assert.True(FindRadioByAutomationName(ui.Window, "Window capture source")!.IsEffectivelyEnabled);
        Assert.True(FindComboByAutomationName(ui.Window, "Capture display")!.IsEffectivelyEnabled);
        Assert.True(FindButtonByAutomationName(ui.Window, "Refresh capture source")!.IsEffectivelyEnabled);

        ui.ShowPage(AppPage.Settings);
        letterboxToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => Equals(t.OnContent, "Ignore black bars (letterbox)"));
        Assert.True(letterboxToggle.IsEffectivelyEnabled);
        Assert.True(FindRadioByAutomationName(ui.Window, "Display capture source")!.IsEffectivelyEnabled);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_PersistsDisplayBackendAcrossWindowModeRestart()
    {
        foreach (var expectedDisplayBackend in new[]
                 {
                     CaptureBackendKind.Auto,
                     CaptureBackendKind.DesktopDuplication,
                     CaptureBackendKind.Gdi,
                     CaptureBackendKind.WindowsGraphicsCapture,
                 })
        {
            var initialProvider = new FakeWgcCaptureProvider();
            var initialConfig = new AppConfig();
            initialConfig.Capture.Backend = expectedDisplayBackend;
            initialConfig.Capture.TargetKind = CaptureTargetKind.Display;

            string persistedJson;
            await using (var firstSession = UiHarness.Create(initialConfig, captureProvider: initialProvider))
            {
                firstSession.ShowPage(AppPage.Settings);
                var settings = firstSession.Main.SettingsPage;

                settings.IsWindowTarget = true;
                Assert.True(await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 101), AsyncTimeout));
                UiHarness.Pump();

                Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, firstSession.Host.Config.Capture.Backend);
                Assert.Equal(expectedDisplayBackend, firstSession.Host.Config.Capture.DisplayBackend);

                persistedJson = ConfigStore.Serialize(firstSession.Host.Config);
                Assert.Empty(firstSession.BindingErrors);
            }

            // Simulate a restart in Window mode from the serialized config.
            var restartedConfig = ConfigStore.Deserialize(persistedJson);
            ConfigStore.Normalize(restartedConfig);

            var restartedProvider = new FakeWgcCaptureProvider();
            await using var secondSession = UiHarness.Create(restartedConfig, captureProvider: restartedProvider);
            secondSession.ShowPage(AppPage.Settings);

            var restartedSettings = secondSession.Main.SettingsPage;
            Assert.True(restartedSettings.IsWindowTarget);
            Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, restartedSettings.Backend.Value);
            Assert.Equal(expectedDisplayBackend, secondSession.Host.Config.Capture.DisplayBackend);

            restartedSettings.IsDisplayTarget = true;
            UiHarness.Pump();

            Assert.True(restartedSettings.IsDisplayTarget);
            Assert.Equal(expectedDisplayBackend, restartedSettings.Backend.Value);
            Assert.Equal(expectedDisplayBackend, secondSession.Host.Config.Capture.Backend);
            Assert.Equal(expectedDisplayBackend, secondSession.Host.Config.Capture.DisplayBackend);
            Assert.Empty(secondSession.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task SettingsPage_LegacyWindowModeRestart_FallsBackToAutoOnReturnToDisplay()
    {
        var provider = new FakeWgcCaptureProvider();
        var legacyConfig = new AppConfig();
        legacyConfig.Capture.TargetKind = CaptureTargetKind.Window;
        legacyConfig.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        legacyConfig.Capture.DisplayBackend = null;

        await using var ui = UiHarness.Create(legacyConfig, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsWindowTarget);
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);

        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.Equal(CaptureBackendKind.Auto, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.Auto, ui.Host.Config.Capture.Backend);
        Assert.Equal(CaptureBackendKind.Auto, ui.Host.Config.Capture.DisplayBackend);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_WindowModeRestart_WithUnsupportedDisplayBackend_FallsBackToFirstSupportedBackend()
    {
        var provider = new PortableCaptureProvider();
        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Window;
        config.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        config.Capture.DisplayBackend = CaptureBackendKind.DesktopDuplication;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.Equal(CaptureBackendKind.TestRainbow, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.TestRainbow, ui.Host.Config.Capture.Backend);
        Assert.Equal(CaptureBackendKind.TestRainbow, ui.Host.Config.Capture.DisplayBackend);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_ReloadFromConfig_RestoresPersistedDisplayBackendAndSyncsBackends()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;
        config.Capture.Backend = CaptureBackendKind.Auto;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.ShowAdvancedCapture = true;
        UiHarness.Pump();

        // Simulate importing/reloading a Window-mode config with a persisted DesktopDuplication DisplayBackend.
        ui.Host.Config.Capture.TargetKind = CaptureTargetKind.Window;
        ui.Host.Config.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        ui.Host.Config.Capture.DisplayBackend = CaptureBackendKind.DesktopDuplication;
        settings.ReloadFromConfig();
        UiHarness.Pump();

        Assert.True(settings.IsWindowTarget);
        Assert.Equal(
            [CaptureBackendKind.WindowsGraphicsCapture, CaptureBackendKind.TestRainbow, CaptureBackendKind.TestEdges],
            settings.Backends.Select(b => b.Value).ToArray());
        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, settings.Backend.Value);

        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.Contains(settings.Backends, b => b.Value == CaptureBackendKind.DesktopDuplication);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, settings.Backend.Value);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, ui.Host.Config.Capture.Backend);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, ui.Host.Config.Capture.DisplayBackend);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_WindowModeStartup_LoadsWindowsAsynchronouslyOffUiThread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scanStarted = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        var uiThreadId = Environment.CurrentManagedThreadId;
        var scanThreadId = 0;

        var provider = new FakeWgcCaptureProvider
        {
            OnGetWindows = () =>
            {
                Volatile.Write(ref scanThreadId, Environment.CurrentManagedThreadId);
                scanStarted.Set();
                releaseScan.Wait(AsyncTimeout, ct);
            },
        };

        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Window;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        // Construction returned without waiting for the blocked background scan.
        Assert.True(scanStarted.Wait(AsyncTimeout, ct), "Background startup window scan did not start.");
        Assert.NotEqual(uiThreadId, Volatile.Read(ref scanThreadId));

        releaseScan.Set();
        var settings = ui.Main.SettingsPage;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 101), AsyncTimeout),
            "Timed out waiting for startup Window-mode refresh.");
        Assert.Equal(1, provider.GetWindowsCalls);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Navigation_AutoRefreshesMonitorsAndWindows_OnSettingsAndSyncWindowMode()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = UiTests.DemoConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;
        config.Capture.Backend = CaptureBackendKind.Auto;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Sync);

        // Open a new window and plug in a second monitor while on Sync.
        provider.Monitors.Add(new MonitorDescriptor(@"\\.\DISPLAY2", "Display 2", 2560, 1440, false));
        provider.AddWindow(new WindowDescriptor(105, "Baldur's Gate 3", "bg3.exe", 2560, 1440));

        // Navigating to Settings in Display mode refreshes monitors without scanning windows.
        ui.ShowPage(AppPage.Settings);
        Assert.Contains(ui.Main.SettingsPage.Monitors, m => m.Value == @"\\.\DISPLAY2");
        Assert.Equal(0, provider.GetWindowsCalls);

        // Switching to Window mode scans asynchronously and discovers 105.
        ui.Main.SettingsPage.IsWindowTarget = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.Windows.Any(w => w.Value?.Handle == 105), AsyncTimeout));
        Assert.Contains(ui.Main.SettingsPage.Windows, w => w.Value?.Handle == 105);

        // Leave to Lights, open another window, then return to Settings -> auto-refreshes windows.
        ui.ShowPage(AppPage.Lights);
        provider.AddWindow(new WindowDescriptor(106, "Firefox — 4K HDR", "firefox.exe", 1920, 1080));

        ui.ShowPage(AppPage.Settings);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.Windows.Any(w => w.Value?.Handle == 106), AsyncTimeout));
        Assert.Contains(ui.Main.SettingsPage.Windows, w => w.Value?.Handle == 106);

        // Leave to Lights, open another window, then return to Sync -> auto-refreshes windows.
        ui.ShowPage(AppPage.Lights);
        provider.AddWindow(new WindowDescriptor(107, "OBS Studio", "obs64.exe", 1920, 1080));

        ui.ShowPage(AppPage.Sync);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.Windows.Any(w => w.Value?.Handle == 107), AsyncTimeout));
        Assert.Contains(ui.Main.SettingsPage.Windows, w => w.Value?.Handle == 107);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task EmptyWindowState_ShowsGuidanceAndSwitchToDisplayRecovery_OnSettingsAndLiveSync()
    {
        var provider = new FakeWgcCaptureProvider();
        provider.ClearWindows();
        var config = UiTests.DemoConfig();
        config.Capture.TargetKind = CaptureTargetKind.Window;
        config.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        Assert.True(await UiHarness.WaitUntilAsync(() => settings.ShowWindowEmptyState, AsyncTimeout));
        Assert.False(settings.HasWindows);
        Assert.True(settings.ShowWindowEmptyState);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Minimized windows", StringComparison.Ordinal));
        Assert.Contains("Switch to Display", ui.VisibleTexts());

        ui.Screenshot("settings-window-empty-state");

        // Same guidance and recovery action on Live sync.
        ui.ShowPage(AppPage.Sync);
        Assert.True(settings.ShowWindowEmptyState);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Minimized windows", StringComparison.Ordinal));
        Assert.Contains("Switch to Display", ui.VisibleTexts());

        ui.Screenshot("live-sync-window-empty-state");

        // One-click Switch to Display recovers to Display mode.
        settings.SwitchToDisplayCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(settings.IsDisplayTarget);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.Equal(CaptureTargetKind.Display, ui.Host.Config.Capture.TargetKind);

        // Switching back to Window mode and clicking Refresh after a window opens auto-selects it.
        settings.IsWindowTarget = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => settings.ShowWindowEmptyState, AsyncTimeout));
        provider.AddWindow(new WindowDescriptor(201, "Hades II", "Hades2.exe", 1920, 1080));
        settings.RefreshWindowsCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => settings.HasWindows && ui.Host.Config.Capture.WindowHandle == 201, AsyncTimeout));
        Assert.False(settings.ShowWindowEmptyState);
        Assert.Equal("Hades II", ui.Host.Config.Capture.WindowTitle);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_SwitchBackToDisplayBeforeAsyncRefreshCompletes_SkipsAutoSelect()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scanStarted = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        using var scanFinished = new ManualResetEventSlim(false);

        var provider = new FakeWgcCaptureProvider
        {
            OnGetWindows = () =>
            {
                scanStarted.Set();
                releaseScan.Wait(AsyncTimeout, ct);
                scanFinished.Set();
            },
        };

        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.IsWindowTarget = true;
        Assert.True(scanStarted.Wait(AsyncTimeout, ct), "Window scan did not start.");

        // Switch back to Display before the background scan finishes.
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        releaseScan.Set();
        Assert.True(scanFinished.Wait(AsyncTimeout, ct), "Window scan did not finish.");

        // Pump UI queue and verify the stale callback did not auto-select a window.
        await Task.Delay(50, ct);
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.Equal(CaptureTargetKind.Display, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(0, ui.Host.Config.Capture.WindowHandle);
        Assert.Null(ui.Host.Config.Capture.WindowTitle);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_OverlappingRefreshWindows_CoalescesSingleFlight_AndAppliesLatest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var firstStarted = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);

        var callNumber = 0;
        var active = 0;
        var maxConcurrent = 0;

        var provider = new FakeWgcCaptureProvider();
        provider.OnGetWindows = () =>
        {
            var concurrent = Interlocked.Increment(ref active);
            InterlockedMax(ref maxConcurrent, concurrent);
            try
            {
                if (Interlocked.Increment(ref callNumber) == 1)
                {
                    firstStarted.Set();
                    releaseFirst.Wait(AsyncTimeout, ct);
                }
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        };

        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.IsWindowTarget = true;
        Assert.True(firstStarted.Wait(AsyncTimeout, ct), "First window scan did not start.");

        // Add a new window and fire multiple overlapping Refresh requests while scan 1 is blocked.
        provider.AddWindow(new WindowDescriptor(105, "OBS Studio", "obs64.exe", 1920, 1080));
        for (var i = 0; i < 5; i++)
        {
            settings.RefreshWindowsCommand.Execute(null);
        }

        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
        Assert.Equal(1, provider.GetWindowsCalls);

        releaseFirst.Set();

        Assert.True(
            await UiHarness.WaitUntilAsync(() => settings.Windows.Any(w => w.Value?.Handle == 105), AsyncTimeout),
            "Timed out waiting for coalesced follow-up refresh to apply latest windows.");

        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
        Assert.Equal(2, provider.GetWindowsCalls);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SettingsPage_DisposeDuringInFlightRefresh_DiscardsLateResultsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scanStarted = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        using var scanFinished = new ManualResetEventSlim(false);

        var provider = new FakeWgcCaptureProvider
        {
            OnGetWindows = () =>
            {
                scanStarted.Set();
                releaseScan.Wait(AsyncTimeout, ct);
                scanFinished.Set();
            },
        };

        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.IsWindowTarget = true;
        Assert.True(scanStarted.Wait(AsyncTimeout, ct), "Window scan did not start.");

        // Dispose SettingsPageViewModel while the background scan is still running.
        settings.Dispose();
        releaseScan.Set();
        Assert.True(scanFinished.Wait(AsyncTimeout, ct), "Window scan did not finish.");

        await Task.Delay(50, ct);
        UiHarness.Pump();

        // Late results must be discarded and further Refresh commands must be ignored.
        Assert.False(settings.HasWindows);
        Assert.False(settings.IsRefreshingWindows);
        Assert.Equal(0, ui.Host.Config.Capture.WindowHandle);
        settings.RefreshWindowsCommand.Execute(null);
        Assert.Equal(1, provider.GetWindowsCalls);
    }

    [AvaloniaFact]
    public async Task WindowModeSwitch_ShowsScanningFeedback_WithoutFlashingEmptyBannerOrLayoutShift_OnLiveSyncAndSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scanStarted = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);

        var provider = new FakeWgcCaptureProvider
        {
            OnGetWindows = () =>
            {
                scanStarted.Set();
                releaseScan.Wait(AsyncTimeout, ct);
            },
        };

        var config = UiTests.DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.Window.Width = 1280;
        ui.Window.Height = 800;
        ui.ShowPage(AppPage.Sync);

        var settings = ui.Main.SettingsPage;
        var sawEmptyState = false;
        settings.PropertyChanged += (_, _) =>
        {
            if (settings.ShowWindowEmptyState)
            {
                sawEmptyState = true;
            }
        };

        var bar = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "CaptureSourceBar");
        var displayBarRect = WindowRect(ui.Window, bar);
        var syncEmptyBanner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncWindowEmptyState");
        var syncRefreshButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SyncCaptureRefreshButton");
        var syncWindowCombo = FindComboByAutomationName(ui.Window, "Capture window");
        Assert.NotNull(syncWindowCombo);

        // Switch from Display to Window while enumeration is blocked.
        settings.IsWindowTarget = true;
        UiHarness.Pump();
        Assert.True(scanStarted.Wait(AsyncTimeout, ct), "Window scan did not start.");

        Assert.True(settings.IsRefreshingWindows);
        Assert.False(settings.HasCompletedWindowScan);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.False(sawEmptyState);
        Assert.False(syncEmptyBanner.IsEffectivelyVisible);
        Assert.False(syncWindowCombo.IsEnabled);
        Assert.Equal("Scanning open windows...", (syncWindowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Label);
        Assert.Contains("busy", syncRefreshButton.Classes);
        Assert.Contains("Scanning...", ui.VisibleTexts());

        var scanningBarRect = WindowRect(ui.Window, bar);
        Assert.True(
            Math.Abs(scanningBarRect.Height - displayBarRect.Height) < 0.5,
            $"Expected zero vertical height change during scanning: display={displayBarRect.Height:F1}px, scanning={scanningBarRect.Height:F1}px.");

        ui.Screenshot("live-sync-window-scanning");

        // Navigate to Settings while scan is still running: banner stays hidden and controls show scanning feedback.
        ui.ShowPage(AppPage.Settings);
        var settingsEmptyBanner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SettingsWindowEmptyState");
        var settingsRefreshButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SettingsWindowRefreshButton");
        var settingsWindowCombo = FindComboByAutomationName(ui.Window, "Window");
        Assert.NotNull(settingsWindowCombo);

        Assert.True(settings.IsRefreshingWindows);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.False(settingsEmptyBanner.IsEffectivelyVisible);
        Assert.False(settingsWindowCombo.IsEnabled);
        Assert.Equal("Scanning open windows...", (settingsWindowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Label);
        Assert.Contains("busy", settingsRefreshButton.Classes);
        Assert.Equal("Scanning...", settingsRefreshButton.Content);

        ui.Screenshot("settings-window-scanning");

        // Complete the scan with populated windows: picker enables, auto-selects first window, never flashed empty state.
        releaseScan.Set();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !settings.IsRefreshingWindows && settings.HasCompletedWindowScan && settings.HasWindows, AsyncTimeout),
            "Timed out waiting for window scan to complete.");
        UiHarness.Pump();

        Assert.False(sawEmptyState);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.False(settingsEmptyBanner.IsEffectivelyVisible);
        Assert.True(settingsWindowCombo.IsEnabled);
        Assert.Equal(101, ui.Host.Config.Capture.WindowHandle);
        Assert.Equal(101, (settingsWindowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Value?.Handle);
        Assert.DoesNotContain("busy", settingsRefreshButton.Classes);
        Assert.Equal("Refresh", settingsRefreshButton.Content);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task WindowModeSwitch_CompletedEmptyScan_TransitionsCleanlyFromScanningToEmptyState_AndRetryShowsScanning()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scan1Started = new ManualResetEventSlim(false);
        using var releaseScan1 = new ManualResetEventSlim(false);
        using var scan2Started = new ManualResetEventSlim(false);
        using var releaseScan2 = new ManualResetEventSlim(false);
        var callCount = 0;

        var provider = new FakeWgcCaptureProvider();
        provider.ClearWindows();
        provider.OnGetWindows = () =>
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                scan1Started.Set();
                releaseScan1.Wait(AsyncTimeout, ct);
            }
            else if (call == 2)
            {
                scan2Started.Set();
                releaseScan2.Wait(AsyncTimeout, ct);
            }
        };

        var config = UiTests.DemoConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;
        config.Capture.Backend = CaptureBackendKind.Auto;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Sync);

        var settings = ui.Main.SettingsPage;
        var syncEmptyBanner = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncWindowEmptyState");
        var syncRefreshButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SyncCaptureRefreshButton");
        var syncWindowCombo = FindComboByAutomationName(ui.Window, "Capture window");
        Assert.NotNull(syncWindowCombo);

        // First switch: holds empty state false while scanning.
        settings.IsWindowTarget = true;
        UiHarness.Pump();
        Assert.True(scan1Started.Wait(AsyncTimeout, ct), "First window scan did not start.");
        Assert.True(settings.IsRefreshingWindows);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.False(syncEmptyBanner.IsEffectivelyVisible);
        Assert.Equal("Scanning open windows...", (syncWindowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Label);

        // Release empty scan: transitions cleanly to empty state banner and placeholder.
        releaseScan1.Set();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !settings.IsRefreshingWindows && settings.HasCompletedWindowScan, AsyncTimeout),
            "Timed out waiting for empty window scan to complete.");
        UiHarness.Pump();

        Assert.False(settings.HasWindows);
        Assert.True(settings.ShowWindowEmptyState);
        Assert.True(syncEmptyBanner.IsEffectivelyVisible);
        Assert.False(syncWindowCombo.IsEnabled);
        Assert.Equal("No capturable windows found", (syncWindowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Label);
        Assert.DoesNotContain("busy", syncRefreshButton.Classes);
        Assert.Contains("Switch to Display", ui.VisibleTexts());

        // Clicking Refresh from the empty state hides the banner and shows scanning feedback again.
        provider.AddWindow(new WindowDescriptor(201, "VLC media player", "vlc.exe", 1920, 1080));
        settings.RefreshWindowsCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(scan2Started.Wait(AsyncTimeout, ct), "Second window scan did not start.");

        Assert.True(settings.IsRefreshingWindows);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.False(syncEmptyBanner.IsEffectivelyVisible);
        Assert.Equal("Scanning open windows...", (syncWindowCombo.SelectedItem as Choice<WindowDescriptor?>)?.Label);
        Assert.Contains("busy", syncRefreshButton.Classes);
        Assert.Contains("Scanning...", ui.VisibleTexts());

        // Release retry scan with discovered window: picker enables and busy state clears.
        releaseScan2.Set();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !settings.IsRefreshingWindows && settings.HasWindows, AsyncTimeout),
            "Timed out waiting for retry window scan to complete.");
        UiHarness.Pump();

        Assert.False(settings.ShowWindowEmptyState);
        Assert.True(syncWindowCombo.IsEnabled);
        Assert.Contains(settings.Windows, w => w.Value?.Handle == 201);
        Assert.DoesNotContain("busy", syncRefreshButton.Classes);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task ManualRefresh_WhileWindowsListed_PreservesExistingSelectionAndShowsBusyFeedback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var refreshStarted = new ManualResetEventSlim(false);
        using var releaseRefresh = new ManualResetEventSlim(false);
        var blockNext = 0;

        var provider = new FakeWgcCaptureProvider
        {
            OnGetWindows = () =>
            {
                if (Volatile.Read(ref blockNext) == 1)
                {
                    refreshStarted.Set();
                    releaseRefresh.Wait(AsyncTimeout, ct);
                }
            },
        };

        var config = UiTests.DemoConfig();
        config.Capture.TargetKind = CaptureTargetKind.Window;
        config.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Sync);

        var settings = ui.Main.SettingsPage;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !settings.IsRefreshingWindows && settings.HasWindows, AsyncTimeout),
            "Timed out waiting for initial window scan.");
        UiHarness.Pump();

        var vscodeChoice = Assert.Single(settings.Windows, w => w.Value?.Handle == 102);
        settings.Window = vscodeChoice;
        UiHarness.Pump();

        var syncRefreshButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SyncCaptureRefreshButton");
        var syncWindowCombo = FindComboByAutomationName(ui.Window, "Capture window");
        Assert.NotNull(syncWindowCombo);

        // Trigger a blocked manual refresh: existing choices and selection must stay intact.
        Volatile.Write(ref blockNext, 1);
        provider.AddWindow(new WindowDescriptor(104, "VLC media player", "vlc.exe", 1920, 1080));
        settings.RefreshActiveTargetCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(refreshStarted.Wait(AsyncTimeout, ct), "Manual refresh did not start.");

        Assert.True(settings.IsRefreshingWindows);
        Assert.True(settings.HasWindows);
        Assert.False(settings.ShowWindowEmptyState);
        Assert.True(syncWindowCombo.IsEnabled);
        Assert.Equal(3, settings.Windows.Count);
        Assert.Equal(102, settings.Window.Value?.Handle);
        Assert.Contains("busy", syncRefreshButton.Classes);
        Assert.Contains("Scanning...", ui.VisibleTexts());

        // Release manual refresh: new window appears, selection remains 102, busy clears.
        releaseRefresh.Set();
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !settings.IsRefreshingWindows && settings.Windows.Any(w => w.Value?.Handle == 104), AsyncTimeout),
            "Timed out waiting for manual refresh to finish.");
        UiHarness.Pump();

        Assert.Equal(102, settings.Window.Value?.Handle);
        Assert.DoesNotContain("busy", syncRefreshButton.Classes);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task WindowRefresh_ClearsScanningState_OnSwitchBackToDisplay_AndOnProviderException()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scanStarted = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        var throwOnNext = 0;

        var provider = new FakeWgcCaptureProvider
        {
            OnGetWindows = () =>
            {
                if (Volatile.Read(ref throwOnNext) == 1)
                {
                    throw new InvalidOperationException("Simulated enumeration error");
                }

                scanStarted.Set();
                releaseScan.Wait(AsyncTimeout, ct);
            },
        };

        var config = new AppConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.IsWindowTarget = true;
        UiHarness.Pump();
        Assert.True(scanStarted.Wait(AsyncTimeout, ct), "Window scan did not start.");
        Assert.True(settings.IsRefreshingWindows);

        // Switching back to Display clears IsRefreshingWindows immediately.
        settings.IsDisplayTarget = true;
        UiHarness.Pump();
        Assert.False(settings.IsRefreshingWindows);
        Assert.Equal("Refresh", settings.ActiveTargetRefreshButtonText);

        // Release blocked scan, then switch back to Window with provider throwing an exception.
        Volatile.Write(ref throwOnNext, 1);
        releaseScan.Set();
        await Task.Delay(50, ct);
        UiHarness.Pump();

        settings.IsWindowTarget = true;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => !settings.IsRefreshingWindows && settings.HasCompletedWindowScan, AsyncTimeout),
            "Timed out waiting for failing window scan to clear scanning state.");
        UiHarness.Pump();

        Assert.False(settings.IsRefreshingWindows);
        Assert.True(settings.HasCompletedWindowScan);
        Assert.False(settings.HasWindows);
        Assert.True(settings.ShowWindowEmptyState);
        Assert.Equal("No capturable windows found", settings.Window.Label);
        Assert.Empty(ui.BindingErrors);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    private static Avalonia.Rect WindowRect(Window window, Avalonia.Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);
    private static ComboBox? FindComboByAutomationName(Control root, string name) =>
        root.GetVisualDescendants()
            .OfType<ComboBox>()
            .FirstOrDefault(c => string.Equals(AutomationProperties.GetName(c), name, StringComparison.Ordinal));

    private static RadioButton? FindRadioByAutomationName(Control root, string name) =>
        root.GetVisualDescendants()
            .OfType<RadioButton>()
            .FirstOrDefault(r => string.Equals(AutomationProperties.GetName(r), name, StringComparison.Ordinal));

    private static Button? FindButtonByAutomationName(Control root, string name) =>
        root.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => string.Equals(AutomationProperties.GetName(b), name, StringComparison.Ordinal));

    private sealed class FakeWgcCaptureProvider : IScreenCaptureProvider
    {
        private readonly object _windowsLock = new();
        private readonly List<WindowDescriptor> _windows =
        [
            new(101, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440),
            new(102, "Visual Studio Code — sparkie", "Code.exe", 1920, 1080),
            new(103, "Spotify", "Spotify.exe", 1280, 800),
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

        public List<MonitorDescriptor> Monitors { get; } =
        [
            new(@"\\.\DISPLAY1", "Display 1", 3440, 1440, true),
        ];

        public void AddWindow(WindowDescriptor window)
        {
            lock (_windowsLock)
            {
                _windows.Add(window);
            }
        }

        public void ClearWindows()
        {
            lock (_windowsLock)
            {
                _windows.Clear();
            }
        }

        public List<CaptureSettings> CreatedTargets { get; } = [];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Monitors.ToList();

        public IReadOnlyList<WindowDescriptor> GetWindows()
        {
            Interlocked.Increment(ref _getWindowsCalls);
            OnGetWindows?.Invoke();
            lock (_windowsLock)
            {
                return _windows.ToList();
            }
        }

        public IScreenCapture Create(CaptureSettings settings)
        {
            lock (CreatedTargets)
            {
                CreatedTargets.Add(settings.Clone());
            }

            return new TestPatternCapture(TestPatternKind.Edges);
        }
    }
}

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

        var displayCombo = FindComboByAutomationName(ui.Window, "Display");
        var windowCombo = FindComboByAutomationName(ui.Window, "Window");
        Assert.NotNull(displayCombo);
        Assert.NotNull(windowCombo);
        Assert.True(displayCombo.IsEffectivelyVisible);
        Assert.False(windowCombo.IsEffectivelyVisible);

        ui.Screenshot("settings-display-mode");

        // Switch to Window capture source.
        settings.IsWindowTarget = true;
        UiHarness.Pump();

        Assert.False(settings.IsDisplayTarget);
        Assert.True(settings.IsWindowTarget);
        Assert.False(displayCombo.IsEffectivelyVisible);
        Assert.True(windowCombo.IsEffectivelyVisible);
        Assert.Equal(CaptureTargetKind.Window, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(101, ui.Host.Config.Capture.WindowHandle);
        Assert.Equal("Cyberpunk2077.exe", ui.Host.Config.Capture.WindowProcessName);
        Assert.Equal("Cyberpunk 2077", ui.Host.Config.Capture.WindowTitle);

        // Expand advanced capture and select Windows Graphics Capture (GPU).
        settings.ShowAdvancedCapture = true;
        var wgcChoice = Assert.Single(settings.Backends, b => b.Value == CaptureBackendKind.WindowsGraphicsCapture);
        settings.Backend = wgcChoice;
        UiHarness.Pump();

        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, ui.Host.Config.Capture.Backend);
        ui.Screenshot("settings-window-mode");

        // Select a second window and verify CaptureSettings updates.
        var vscodeChoice = Assert.Single(settings.Windows, w => w.Value?.Handle == 102);
        settings.Window = vscodeChoice;
        UiHarness.Pump();

        Assert.Equal(102, ui.Host.Config.Capture.WindowHandle);
        Assert.Equal("Code.exe", ui.Host.Config.Capture.WindowProcessName);
        Assert.Equal("Visual Studio Code — sparkie", ui.Host.Config.Capture.WindowTitle);

        // Refresh picks up newly opened windows.
        provider.Windows.Add(new WindowDescriptor(104, "VLC media player", "vlc.exe", 1920, 1080));
        settings.RefreshWindowsCommand.Execute(null);
        UiHarness.Pump();
        Assert.Contains(settings.Windows, w => w.Value?.Handle == 104);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task LiveSync_InlineCaptureSourceControls_SwitchDisplayAndWindow_RestartCapture_AndStaySyncedWithSettings()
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
        Assert.False(settings.IsTestPattern);

        var displayRadio = FindRadioByAutomationName(ui.Window, "Display capture source");
        var windowRadio = FindRadioByAutomationName(ui.Window, "Window capture source");
        var displayCombo = FindComboByAutomationName(ui.Window, "Display");
        var windowCombo = FindComboByAutomationName(ui.Window, "Window");
        var refreshDisplays = FindButtonByAutomationName(ui.Window, "Refresh displays");
        var refreshWindows = FindButtonByAutomationName(ui.Window, "Refresh windows");

        Assert.NotNull(displayRadio);
        Assert.NotNull(windowRadio);
        Assert.Equal("SyncCaptureSource", displayRadio.GroupName);
        Assert.Equal("SyncCaptureSource", windowRadio.GroupName);
        Assert.NotNull(displayCombo);
        Assert.NotNull(windowCombo);
        Assert.NotNull(refreshDisplays);
        Assert.NotNull(refreshWindows);

        Assert.True(displayRadio.IsChecked);
        Assert.True(displayCombo.IsEffectivelyVisible);
        Assert.False(windowCombo.IsEffectivelyVisible);
        Assert.True(displayRadio.IsEffectivelyEnabled);
        Assert.True(windowRadio.IsEffectivelyEnabled);
        Assert.True(displayCombo.IsEffectivelyEnabled);
        Assert.True(refreshDisplays.IsEffectivelyEnabled);

        // Start syncing and verify capture starts in Display mode.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => provider.CreatedSettings.Count >= 1 && ui.Main.Preview.Frame is not null, TimeSpan.FromSeconds(10)));
        Assert.Equal(CaptureTargetKind.Display, provider.CreatedSettings[^1].TargetKind);
        ui.Screenshot("sync-inline-source-display-1280x800");

        // Switch to Window mode directly on Live sync.
        var createdBeforeSwitch = provider.CreatedSettings.Count;
        windowRadio.IsChecked = true;
        UiHarness.Pump();

        Assert.True(settings.IsWindowTarget);
        Assert.False(displayCombo.IsEffectivelyVisible);
        Assert.True(windowCombo.IsEffectivelyVisible);
        Assert.True(windowCombo.IsEffectivelyEnabled);
        Assert.True(refreshWindows.IsEffectivelyEnabled);
        Assert.Contains("Using Windows Graphics Capture", ui.VisibleTexts());
        Assert.Equal(CaptureTargetKind.Window, ui.Host.Config.Capture.TargetKind);
        Assert.Equal(101, ui.Host.Config.Capture.WindowHandle);

        // Engine restarts capture with the new Window source.
        Assert.True(await UiHarness.WaitUntilAsync(
            () => provider.CreatedSettings.Count > createdBeforeSwitch &&
                  provider.CreatedSettings[^1].TargetKind == CaptureTargetKind.Window &&
                  provider.CreatedSettings[^1].WindowHandle == 101,
            TimeSpan.FromSeconds(10)));
        ui.Screenshot("sync-inline-source-window-1280x800");

        // Refresh windows from Live sync picks up a newly opened window, and selecting it restarts capture.
        provider.Windows.Add(new WindowDescriptor(104, "VLC media player", "vlc.exe", 1920, 1080));
        refreshWindows.Command!.Execute(null);
        UiHarness.Pump();
        var vlcChoice = Assert.Single(settings.Windows, w => w.Value?.Handle == 104);

        var createdBeforeVlc = provider.CreatedSettings.Count;
        windowCombo.SelectedItem = vlcChoice;
        UiHarness.Pump();

        Assert.Equal(104, ui.Host.Config.Capture.WindowHandle);
        Assert.True(await UiHarness.WaitUntilAsync(
            () => provider.CreatedSettings.Count > createdBeforeVlc &&
                  provider.CreatedSettings[^1].WindowHandle == 104,
            TimeSpan.FromSeconds(10)));

        // Switching to Settings shows the synchronized Window selection and distinct radio group name.
        ui.ShowPage(AppPage.Settings);
        var settingsWindowRadio = FindRadioByAutomationName(ui.Window, "Window capture source");
        Assert.NotNull(settingsWindowRadio);
        Assert.Equal("CaptureSource", settingsWindowRadio.GroupName);
        Assert.True(settingsWindowRadio.IsChecked);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_CaptureMethod_IsDisabledWithNoteInWindowMode_AndReenabledInDisplayOrTestPatternMode()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = UiTests.DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
        settings.ShowAdvancedCapture = true;
        UiHarness.Pump();

        var backendCombo = FindComboByAutomationName(ui.Window, "Capture method");
        Assert.NotNull(backendCombo);
        Assert.True(backendCombo.IsEffectivelyEnabled);
        Assert.DoesNotContain("Window capture always uses Windows Graphics Capture.", ui.VisibleTexts());

        // Switch to Window mode: Capture method disables and inline WGC explanation appears.
        settings.IsWindowTarget = true;
        UiHarness.Pump();

        Assert.False(settings.CanSelectCaptureBackend);
        Assert.True(settings.IsBackendForcedToWgc);
        Assert.False(backendCombo.IsEffectivelyEnabled);
        Assert.Contains("Window capture always uses Windows Graphics Capture.", ui.VisibleTexts());
        ui.Screenshot("settings-window-mode-backend-guard");

        // Enabling a test pattern overrides Window mode, so Capture method stays enabled and the WGC note hides.
        settings.Backend = Choices.Find(settings.Backends, CaptureBackendKind.TestEdges);
        UiHarness.Pump();

        Assert.True(settings.IsTestPattern);
        Assert.True(settings.CanSelectCaptureBackend);
        Assert.False(settings.IsBackendForcedToWgc);
        Assert.True(backendCombo.IsEffectivelyEnabled);
        Assert.DoesNotContain("Window capture always uses Windows Graphics Capture.", ui.VisibleTexts());

        // Returning to live screen in Window mode re-disables Capture method with the WGC note.
        settings.UseLiveScreenCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(settings.IsTestPattern);
        Assert.False(backendCombo.IsEffectivelyEnabled);
        Assert.Contains("Window capture always uses Windows Graphics Capture.", ui.VisibleTexts());

        // Switching back to Display re-enables Capture method and hides the WGC note.
        settings.IsDisplayTarget = true;
        UiHarness.Pump();

        Assert.True(backendCombo.IsEffectivelyEnabled);
        Assert.DoesNotContain("Window capture always uses Windows Graphics Capture.", ui.VisibleTexts());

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
        Assert.False(FindComboByAutomationName(ui.Window, "Display")!.IsEffectivelyEnabled);
        Assert.False(FindButtonByAutomationName(ui.Window, "Refresh displays")!.IsEffectivelyEnabled);
        Assert.False(FindComboByAutomationName(ui.Window, "Window")!.IsEffectivelyEnabled);
        Assert.False(FindButtonByAutomationName(ui.Window, "Refresh windows")!.IsEffectivelyEnabled);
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
        Assert.True(FindComboByAutomationName(ui.Window, "Display")!.IsEffectivelyEnabled);
        Assert.True(FindButtonByAutomationName(ui.Window, "Refresh displays")!.IsEffectivelyEnabled);

        ui.ShowPage(AppPage.Settings);
        letterboxToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => Equals(t.OnContent, "Ignore black bars (letterbox)"));
        Assert.True(letterboxToggle.IsEffectivelyEnabled);
        Assert.True(FindRadioByAutomationName(ui.Window, "Display capture source")!.IsEffectivelyEnabled);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task EmptyWindowList_ShowsRecoveryGuidanceAndSwitchToDisplayAction_OnBothLiveSyncAndSettings()
    {
        var provider = new FakeWgcCaptureProvider();
        provider.Windows.Clear();
        var config = UiTests.DemoConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetKind = CaptureTargetKind.Window;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsWindowTarget);
        Assert.False(settings.HasWindows);
        Assert.True(settings.ShowEmptyWindowGuidance);

        // Live sync displays recovery guidance and a working Switch to Display button.
        ui.ShowPage(AppPage.Sync);
        var syncWindowCombo = FindComboByAutomationName(ui.Window, "Window");
        var syncSwitchButton = FindButtonByAutomationName(ui.Window, "Switch to Display");
        Assert.NotNull(syncWindowCombo);
        Assert.NotNull(syncSwitchButton);
        Assert.False(syncWindowCombo.IsEffectivelyEnabled);
        Assert.True(syncSwitchButton.IsEffectivelyVisible);
        Assert.True(syncSwitchButton.IsEffectivelyEnabled);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Minimized or protected windows", StringComparison.Ordinal));
        ui.Screenshot("sync-empty-windows-guidance");

        // Settings also displays recovery guidance and Switch to Display button.
        ui.ShowPage(AppPage.Settings);
        var settingsWindowCombo = FindComboByAutomationName(ui.Window, "Window");
        var settingsSwitchButton = FindButtonByAutomationName(ui.Window, "Switch to Display");
        Assert.NotNull(settingsWindowCombo);
        Assert.NotNull(settingsSwitchButton);
        Assert.False(settingsWindowCombo.IsEffectivelyEnabled);
        Assert.True(settingsSwitchButton.IsEffectivelyVisible);
        Assert.True(settingsSwitchButton.IsEffectivelyEnabled);
        Assert.Contains(ui.VisibleTexts(), t => t.Contains("Minimized or protected windows", StringComparison.Ordinal));
        ui.Screenshot("settings-empty-windows-guidance");

        // Clicking Switch to Display switches back to Display mode and hides guidance.
        settingsSwitchButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.True(settings.IsDisplayTarget);
        Assert.False(settings.ShowEmptyWindowGuidance);
        Assert.False(settingsSwitchButton.IsEffectivelyVisible);

        // Switching back to Window mode and refreshing after a window opens auto-selects it and hides guidance.
        settings.IsWindowTarget = true;
        UiHarness.Pump();
        Assert.True(settings.ShowEmptyWindowGuidance);

        provider.Windows.Add(new WindowDescriptor(201, "Hades II", "Hades2.exe", 1920, 1080));
        settings.RefreshWindowsCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(settings.HasWindows);
        Assert.False(settings.ShowEmptyWindowGuidance);
        Assert.Equal(201, ui.Host.Config.Capture.WindowHandle);
        Assert.Equal("Hades II", ui.Host.Config.Capture.WindowTitle);

        Assert.Empty(ui.BindingErrors);
    }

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
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
        [
            CaptureBackendKind.Auto,
            CaptureBackendKind.DesktopDuplication,
            CaptureBackendKind.WindowsGraphicsCapture,
            CaptureBackendKind.Gdi,
            CaptureBackendKind.TestRainbow,
            CaptureBackendKind.TestEdges,
        ];

        public List<WindowDescriptor> Windows { get; } =
        [
            new(101, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440),
            new(102, "Visual Studio Code — sparkie", "Code.exe", 1920, 1080),
            new(103, "Spotify", "Spotify.exe", 1280, 800),
        ];

        public List<CaptureSettings> CreatedSettings { get; } = [];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 3440, 1440, true)];

        public IReadOnlyList<WindowDescriptor> GetWindows() => Windows.ToList();

        public IScreenCapture Create(CaptureSettings settings)
        {
            CreatedSettings.Add(new CaptureSettings
            {
                Backend = settings.Backend,
                TargetKind = settings.TargetKind,
                MonitorId = settings.MonitorId,
                WindowHandle = settings.WindowHandle,
                WindowProcessName = settings.WindowProcessName,
                WindowTitle = settings.WindowTitle,
            });
            return new TestPatternCapture(TestPatternKind.Edges);
        }
    }
}

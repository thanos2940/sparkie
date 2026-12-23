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

        // Refresh picks up newly opened windows.
        provider.Windows.Add(new WindowDescriptor(104, "VLC media player", "vlc.exe", 1920, 1080));
        settings.RefreshWindowsCommand.Execute(null);
        UiHarness.Pump();
        Assert.Contains(settings.Windows, w => w.Value?.Handle == 104);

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
    public async Task Navigation_AutoRefreshesMonitorsAndWindows_OnSettingsAndSyncWindowMode()
    {
        var provider = new FakeWgcCaptureProvider();
        var config = UiTests.DemoConfig();
        config.Capture.TargetKind = CaptureTargetKind.Display;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Sync);

        // Open a new window and plug in a second monitor while on Sync.
        provider.Monitors.Add(new MonitorDescriptor(@"\\.\DISPLAY2", "Display 2", 2560, 1440, false));
        provider.Windows.Add(new WindowDescriptor(105, "Baldur's Gate 3", "bg3.exe", 2560, 1440));

        // Navigating to Settings automatically refreshes both monitors and windows.
        ui.ShowPage(AppPage.Settings);
        Assert.Contains(ui.Main.SettingsPage.Monitors, m => m.Value == @"\\.\DISPLAY2");
        Assert.Contains(ui.Main.SettingsPage.Windows, w => w.Value?.Handle == 105);

        // Switch to Window mode, leave to Lights, open another window, then return to Sync -> auto-refreshes windows.
        ui.Main.SettingsPage.IsWindowTarget = true;
        UiHarness.Pump();
        ui.ShowPage(AppPage.Lights);
        provider.Windows.Add(new WindowDescriptor(106, "Firefox — 4K HDR", "firefox.exe", 1920, 1080));

        ui.ShowPage(AppPage.Sync);
        Assert.Contains(ui.Main.SettingsPage.Windows, w => w.Value?.Handle == 106);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task EmptyWindowState_ShowsGuidanceAndSwitchToDisplayRecovery_OnSettingsAndLiveSync()
    {
        var provider = new FakeWgcCaptureProvider();
        provider.Windows.Clear();
        var config = UiTests.DemoConfig();
        config.Capture.TargetKind = CaptureTargetKind.Window;

        await using var ui = UiHarness.Create(config, captureProvider: provider);
        ui.ShowPage(AppPage.Settings);

        var settings = ui.Main.SettingsPage;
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
        Assert.Empty(ui.BindingErrors);
    }

    private static Avalonia.Rect WindowRect(Window window, Avalonia.Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);

    private static ComboBox? FindComboByAutomationName(Control root, string name) =>
        root.GetVisualDescendants()
            .OfType<ComboBox>()
            .FirstOrDefault(c => string.Equals(AutomationProperties.GetName(c), name, StringComparison.Ordinal));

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

        public List<MonitorDescriptor> Monitors { get; } =
        [
            new(@"\\.\DISPLAY1", "Display 1", 3440, 1440, true),
        ];

        public List<WindowDescriptor> Windows { get; } =
        [
            new(101, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440),
            new(102, "Visual Studio Code — sparkie", "Code.exe", 1920, 1080),
            new(103, "Spotify", "Spotify.exe", 1280, 800),
        ];

        public List<CaptureSettings> CreatedTargets { get; } = [];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Monitors.ToList();

        public IReadOnlyList<WindowDescriptor> GetWindows() => Windows.ToList();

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

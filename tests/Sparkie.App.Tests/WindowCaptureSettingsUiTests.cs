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

        public List<WindowDescriptor> Windows { get; } =
        [
            new(101, "Cyberpunk 2077", "Cyberpunk2077.exe", 2560, 1440),
            new(102, "Visual Studio Code — sparkie", "Code.exe", 1920, 1080),
            new(103, "Spotify", "Spotify.exe", 1280, 800),
        ];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 3440, 1440, true)];

        public IReadOnlyList<WindowDescriptor> GetWindows() => Windows.ToList();

        public IScreenCapture Create(CaptureSettings settings) =>
            new TestPatternCapture(TestPatternKind.Edges);
    }
}

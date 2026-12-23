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
        Assert.Equal(0, ui.Host.Config.Capture.WindowHandle);
        settings.RefreshWindowsCommand.Execute(null);
        Assert.Equal(1, provider.GetWindowsCalls);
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

    private static ComboBox? FindComboByAutomationName(Control root, string name) =>
        root.GetVisualDescendants()
            .OfType<ComboBox>()
            .FirstOrDefault(c => string.Equals(AutomationProperties.GetName(c), name, StringComparison.Ordinal));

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

        public void AddWindow(WindowDescriptor window)
        {
            lock (_windowsLock)
            {
                _windows.Add(window);
            }
        }

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 3440, 1440, true)];

        public IReadOnlyList<WindowDescriptor> GetWindows()
        {
            Interlocked.Increment(ref _getWindowsCalls);
            OnGetWindows?.Invoke();
            lock (_windowsLock)
            {
                return _windows.ToList();
            }
        }

        public IScreenCapture Create(CaptureSettings settings) =>
            new TestPatternCapture(TestPatternKind.Edges);
    }
}

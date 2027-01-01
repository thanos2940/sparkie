using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public class CaptureStateUiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static AppConfig CreateConfig() => new()
    {
        Devices =
        [
            new DeviceConfig { Name = "Desk Strip", Sku = "H6199", Address = "LAN", SegmentCount = 10 },
            new DeviceConfig { Name = "Monitor Backlight", Sku = "H605C", Address = "LAN", SegmentCount = 12 },
        ],
    };

    private static ScreenFrame CreateSolidFrame(Rgb color, long seq)
    {
        const int w = 160;
        const int h = 90;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = color.B;
            bgra[i + 1] = color.G;
            bgra[i + 2] = color.R;
            bgra[i + 3] = 255;
        }

        return new ScreenFrame(w, h, bgra, seq);
    }

    [AvaloniaFact]
    public async Task Paused_capture_updates_headlines_banner_across_all_pages_preview_and_tray_and_recovers()
    {
        var capture = new ControllableCapture();
        var provider = new ControllableCaptureProvider(_ => capture);
        await using var ui = UiHarness.Create(CreateConfig(), captureProvider: provider);

        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Main.SyncHeadline == "2 lights following your screen" && ui.Main.Preview.Frame is not null,
            Timeout), $"Headline: '{ui.Main.SyncHeadline}'");

        var trayVm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var trayWindow = new TrayFlyoutWindow { DataContext = trayVm };
        trayWindow.Show();
        UiHarness.Pump();

        try
        {
            var trayToolTipNotifications = 0;
            ui.Main.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.TrayToolTipText))
                {
                    trayToolTipNotifications++;
                }
            };

            // Pause capture (e.g. target window minimized).
            capture.SetPaused("The selected window is minimised — lights are paused until it is restored.");

            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.IsCapturePaused
                    && ui.Main.HasBanner
                    && ui.Main.BannerSeverity == BannerSeverity.Warning
                    && ui.Main.Preview.Frame is null,
                Timeout), $"State={ui.Main.CaptureState}, Headline='{ui.Main.SyncHeadline}', Notice='{ui.Main.Notice}'");

            // Headlines and tray tooltip never claim active screen tracking while paused.
            Assert.Equal("Capture paused — target window is minimized", ui.Main.SyncHeadline);
            Assert.Equal("Paused · Target window is minimized", ui.Main.TrayHeadline);
            Assert.Equal("Sparkie · Capture paused", ui.Main.TrayToolTipText);
            Assert.True(trayToolTipNotifications > 0, "Expected TrayToolTipText PropertyChanged notification when capture pauses.");
            Assert.DoesNotContain("following your screen", ui.Main.SyncHeadline, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("following your screen", ui.Main.TrayHeadline, StringComparison.OrdinalIgnoreCase);

            // SyncActiveDot reflects warning state and paused accessible name.
            var syncDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncActiveDot");
            Assert.True(syncDot.IsEffectivelyVisible);
            Assert.Contains("warning", syncDot.Classes);
            Assert.DoesNotContain("error", syncDot.Classes);
            Assert.Equal("Screen sync paused", AutomationProperties.GetName(syncDot));

            // GlobalBanner shows warning style with Retry capture, Choose target, and Dismiss (no View log).
            var banner = ui.Window.FindControl<Border>("GlobalBanner");
            Assert.NotNull(banner);
            Assert.True(banner.IsEffectivelyVisible);
            Assert.Contains("warning", banner.Classes);
            Assert.True(ui.Main.CanRetryNotice);
            Assert.Equal("Retry capture", ui.Main.NoticeRetryText);
            Assert.True(ui.Main.ShowNoticeChooseTargetAction);
            Assert.False(ui.Main.ShowNoticeLogAction);

            // SyncPage does not duplicate the paused alert as bare TextBlock text.
            var infoNotice = ui.Window.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(t => t.Name == "InformationalCaptureNoticeText");
            Assert.NotNull(infoNotice);
            Assert.False(infoNotice.IsEffectivelyVisible);

            // Live preview clears frame, dims zones, and displays centered paused overlay.
            var screenPreview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().First();
            Assert.Contains("off", screenPreview.Classes);
            var overlay = ui.Window.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Name == "CaptureStatePreviewOverlay");
            Assert.NotNull(overlay);
            Assert.True(overlay.IsEffectivelyVisible);
            Assert.Contains("Capture paused", ui.VisibleTexts());
            Assert.Contains("Restore the minimized window or pick another capture source.", ui.VisibleTexts());
            var previewRetryButton = ui.Window.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.Name == "PreviewRetryCaptureButton");
            Assert.NotNull(previewRetryButton);
            Assert.True(previewRetryButton.IsEffectivelyVisible);

            // Tray flyout displays updated headline and compact warning alert strip.
            UiHarness.Pump();
            Assert.True(trayVm.ShowCaptureAlert);
            Assert.True(trayVm.IsCaptureAlertWarning);
            Assert.False(trayVm.IsCaptureAlertError);
            var trayAlert = trayWindow.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Name == "TrayCaptureAlertBar");
            Assert.NotNull(trayAlert);
            Assert.True(trayAlert.IsEffectivelyVisible);
            Assert.Contains("warning", trayAlert.Classes);

            if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
            {
                ui.Screenshot("capture-paused-sync-page");
                UiHarness.Screenshot(trayWindow, "capture-paused-tray-flyout");
            }

            // GlobalBanner remains visible across all six pages.
            foreach (var page in Enum.GetValues<AppPage>())
            {
                ui.ShowPage(page);
                Assert.True(banner.IsEffectivelyVisible, $"Expected GlobalBanner visible on {page}");
            }

            // Clicking Choose target while on Sync keeps the user on SyncPage and focuses the inline CaptureSourceBar.
            ui.ShowPage(AppPage.Sync);
            ui.Main.ChooseCaptureTargetCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
            var displayCombo = ui.Window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "SyncDisplayComboBox");
            Assert.True(displayCombo.IsFocused);

            // Clicking Choose target from a non-Sync page still navigates to Settings.
            ui.ShowPage(AppPage.Lights);
            ui.Main.ChooseCaptureTargetCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);

            // Restoring the window auto-clears the banner, restores headlines, hides overlay, and resumes preview.
            ui.ShowPage(AppPage.Sync);
            capture.SetActive();

            Assert.True(await UiHarness.WaitUntilAsync(
                () => !ui.Main.IsCaptureInterrupted
                    && !ui.Main.HasBanner
                    && ui.Main.SyncHeadline == "2 lights following your screen"
                    && ui.Main.TrayHeadline == "On · 2 lights following your screen"
                    && ui.Main.TrayToolTipText == "Sparkie · Screen sync on"
                    && ui.Main.Preview.Frame is not null,
                Timeout), $"After recovery: State={ui.Main.CaptureState}, Headline='{ui.Main.SyncHeadline}', HasBanner={ui.Main.HasBanner}");

            UiHarness.Pump();
            Assert.DoesNotContain("warning", syncDot.Classes);
            Assert.DoesNotContain("error", syncDot.Classes);
            Assert.Equal("Screen sync active", AutomationProperties.GetName(syncDot));
            var recoveredOverlay = ui.Window.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Name == "CaptureStatePreviewOverlay");
            Assert.NotNull(recoveredOverlay);
            Assert.False(recoveredOverlay.IsEffectivelyVisible);
            var recoveredPreview = ui.Window.GetVisualDescendants().OfType<ScreenPreview>().First();
            Assert.DoesNotContain("off", recoveredPreview.Classes);
            Assert.False(trayVm.ShowCaptureAlert);
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            trayWindow.Close();
            trayVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Capture_error_shows_error_banner_preview_overlay_tray_actions_and_immediate_retry()
    {
        var shouldFail = true;
        var provider = new ControllableCaptureProvider(_ =>
            Volatile.Read(ref shouldFail)
                ? new FailingCapture("Desktop duplication access lost.")
                : new ControllableCapture());

        await using var ui = UiHarness.Create(CreateConfig(), captureProvider: provider);

        var trayOpenCount = 0;
        var trayVm = new TrayFlyoutViewModel(ui.Main, () => trayOpenCount++, () => { });
        var trayWindow = new TrayFlyoutWindow { DataContext = trayVm };
        trayWindow.Show();
        UiHarness.Pump();

        try
        {
            await ui.Main.StartSyncAsync();

            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.IsCaptureError
                    && ui.Main.HasBanner
                    && ui.Main.BannerSeverity == BannerSeverity.Error,
                Timeout), $"State={ui.Main.CaptureState}, Error='{ui.Main.CaptureError}'");

            Assert.Equal("Screen capture problem — lights are paused", ui.Main.SyncHeadline);
            Assert.Equal("Error · Screen capture problem", ui.Main.TrayHeadline);
            Assert.Equal("Sparkie · Screen capture problem", ui.Main.TrayToolTipText);
            Assert.True(ui.Main.CanRetryNotice);
            Assert.Equal("Retry capture", ui.Main.NoticeRetryText);
            Assert.True(ui.Main.ShowNoticeChooseTargetAction);
            Assert.True(ui.Main.ShowNoticeLogAction);
            Assert.Null(ui.Main.Preview.Frame);

            var syncDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncActiveDot");
            Assert.True(syncDot.IsEffectivelyVisible);
            Assert.DoesNotContain("warning", syncDot.Classes);
            Assert.Contains("error", syncDot.Classes);
            Assert.Equal("Screen sync error", AutomationProperties.GetName(syncDot));

            var banner = ui.Window.FindControl<Border>("GlobalBanner");
            Assert.NotNull(banner);
            Assert.Contains("error", banner.Classes);

            var overlay = ui.Window.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Name == "CaptureStatePreviewOverlay");
            Assert.NotNull(overlay);
            Assert.True(overlay.IsEffectivelyVisible);
            Assert.Contains("Screen capture problem", ui.VisibleTexts());
            var previewRetryButton = ui.Window.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.Name == "PreviewRetryCaptureButton");
            Assert.NotNull(previewRetryButton);
            Assert.True(previewRetryButton.IsEffectivelyVisible);

            UiHarness.Pump();
            Assert.True(trayVm.ShowCaptureAlert);
            Assert.True(trayVm.IsCaptureAlertError);

            if (Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS") is { Length: > 0 })
            {
                ui.Screenshot("capture-error-sync-page");
                UiHarness.Screenshot(trayWindow, "capture-error-tray-flyout");
            }

            // View log button navigates to Log page.
            ui.Main.ViewLogFromNoticeCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(AppPage.Log, ui.Main.CurrentPage);

            // Tray Choose target navigates to Settings and opens the main window even when already on Sync.
            ui.ShowPage(AppPage.Sync);
            trayVm.ChooseCaptureTargetCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);
            Assert.Equal(1, trayOpenCount);

            // Retry capture triggers immediate capture recreation and clears error banner.
            ui.ShowPage(AppPage.Sync);
            var createsBeforeRetry = provider.CreateCount;
            Volatile.Write(ref shouldFail, false);
            await ui.Main.RetryNoticeCommand.ExecuteAsync(null);

            Assert.True(await UiHarness.WaitUntilAsync(
                () => provider.CreateCount > createsBeforeRetry
                    && !ui.Main.IsCaptureError
                    && !ui.Main.HasBanner
                    && ui.Main.TrayToolTipText == "Sparkie · Screen sync on"
                    && ui.Main.Preview.Frame is not null,
                TimeSpan.FromSeconds(2)), $"Expected immediate recovery after Retry capture; creates={provider.CreateCount}");

            UiHarness.Pump();
            Assert.DoesNotContain("warning", syncDot.Classes);
            Assert.DoesNotContain("error", syncDot.Classes);
            Assert.Equal("Screen sync active", AutomationProperties.GetName(syncDot));

            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            trayWindow.Close();
            trayVm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Informational_notice_stays_distinct_from_paused_and_ambient_only_preserves_headlines()
    {
        var capture = new ControllableCapture();
        capture.SetInformationalNotice("Protected (DRM) video is blacked out in screen captures, so the lights stay dark for it.");
        var provider = new ControllableCaptureProvider(_ => capture);

        await using var ui = UiHarness.Create(CreateConfig(), captureProvider: provider);
        await ui.Main.StartSyncAsync();

        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Main.SyncHeadline == "2 lights following your screen"
                && ui.Main.HasInformationalCaptureNotice
                && ui.Main.Preview.Frame is not null,
            Timeout), $"Headline='{ui.Main.SyncHeadline}', Notice='{ui.Main.CaptureNotice}'");

        // Informational notice must not trigger GlobalBanner or preview overlay.
        Assert.False(ui.Main.HasBanner);
        Assert.False(ui.Main.IsCaptureInterrupted);
        Assert.Equal(CaptureHealthState.Active, ui.Main.CaptureState);

        var infoNotice = ui.Window.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(t => t.Name == "InformationalCaptureNoticeText");
        Assert.NotNull(infoNotice);
        Assert.True(infoNotice.IsEffectivelyVisible);

        // Now pause capture, then switch all lights to ambient-only: ambient headline must be preserved and capture banner cleared.
        capture.SetPaused("The selected window was closed — waiting for it to reopen, or choose another target in Settings.");
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsCapturePaused && ui.Main.HasBanner, Timeout));

        await ui.Main.SetLightingModeAsync(LightingMode.SolidColor);
        UiHarness.Pump();

        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Main.IsAmbientOnlyActive
                && !ui.Main.HasBanner
                && ui.Main.SyncHeadline.StartsWith("Ambient · ", StringComparison.Ordinal)
                && ui.Main.TrayHeadline.StartsWith("Ambient · ", StringComparison.Ordinal),
            Timeout), $"Ambient headline: '{ui.Main.SyncHeadline}', HasBanner={ui.Main.HasBanner}");

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Choose_capture_target_on_sync_page_focuses_active_source_and_handles_empty_window_list()
    {
        IReadOnlyList<WindowDescriptor> windows = [];
        var provider = new ControllableCaptureProvider(_ => new ControllableCapture(), () => windows);
        await using var ui = UiHarness.Create(CreateConfig(), captureProvider: provider);

        ui.ShowPage(AppPage.Sync);
        var scrollViewer = ui.Window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "SyncScrollViewer");
        var displayCombo = ui.Window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "SyncDisplayComboBox");
        var windowCombo = ui.Window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "SyncWindowComboBox");
        var refreshButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SyncCaptureRefreshButton");

        // Display mode: scrolls to top and focuses Display ComboBox.
        scrollViewer.Offset = new Avalonia.Vector(0, 120);
        ui.Main.ChooseCaptureTargetCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.Equal(0, scrollViewer.Offset.Y);
        Assert.True(displayCombo.IsFocused);

        // Window mode with no capturable windows (CanSelectWindow == false): focuses Refresh button instead of disabled ComboBox.
        ui.Main.SettingsPage.IsWindowTarget = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Main.SettingsPage.IsRefreshingWindows && !ui.Main.SettingsPage.CanSelectWindow, Timeout));
        UiHarness.Pump();
        ui.Main.ChooseCaptureTargetCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.False(windowCombo.IsFocused);
        Assert.True(refreshButton.IsFocused);

        // Window mode with capturable windows: focuses Window ComboBox.
        windows = [new WindowDescriptor(101, "VLC Media Player", "vlc.exe", 1920, 1080)];
        ui.Main.SettingsPage.RefreshWindowsCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.SettingsPage.CanSelectWindow, Timeout));
        UiHarness.Pump();
        ui.Main.ChooseCaptureTargetCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);
        Assert.True(windowCombo.IsFocused);

        // Detaching SyncPage by navigating away unsubscribes FocusCaptureSourceRequested cleanly.
        ui.ShowPage(AppPage.Lights);
        ui.Main.SyncPage.RequestFocusCaptureSource();
        UiHarness.Pump();
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.Empty(ui.BindingErrors);
    }

    private sealed class ControllableCaptureProvider(
        Func<int, IScreenCapture> factory,
        Func<IReadOnlyList<WindowDescriptor>>? windowsFactory = null) : IScreenCaptureProvider
    {
        private int _creates;

        public int CreateCount => Volatile.Read(ref _creates);

        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
            [CaptureBackendKind.WindowsGraphicsCapture, CaptureBackendKind.TestRainbow];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor("disp-1", "Display 1", 2560, 1440, true)];

        public IReadOnlyList<WindowDescriptor> GetWindows() =>
            windowsFactory is not null
                ? windowsFactory()
                : [new WindowDescriptor(101, "VLC Media Player", "vlc.exe", 1920, 1080)];

        public IScreenCapture Create(CaptureSettings settings) =>
            factory(Interlocked.Increment(ref _creates));
    }

    private sealed class ControllableCapture : IScreenCapture
    {
        private long _seq;
        private volatile CaptureHealthState _state = CaptureHealthState.Active;
        private volatile string? _notice;

        public string Description => "Windows Graphics Capture · VLC Media Player · 1920×1080 → 160×90";

        public string? Notice => _notice;

        public CaptureHealthState HealthState => _state;

        public void SetPaused(string notice)
        {
            _notice = notice;
            _state = CaptureHealthState.Paused;
        }

        public void SetInformationalNotice(string notice)
        {
            _notice = notice;
            _state = CaptureHealthState.Active;
        }

        public void SetActive()
        {
            _notice = null;
            _state = CaptureHealthState.Active;
        }

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            if (_state == CaptureHealthState.Paused)
            {
                return null;
            }

            return CreateSolidFrame(new Rgb(255, 169, 77), Interlocked.Increment(ref _seq));
        }

        public void Dispose()
        {
        }
    }

    private sealed class FailingCapture(string errorMessage) : IScreenCapture
    {
        public string Description => "Desktop Duplication · Display 1";

        public ScreenFrame? CaptureFrame(int timeoutMs) => throw new InvalidOperationException(errorMessage);

        public void Dispose()
        {
        }
    }
}

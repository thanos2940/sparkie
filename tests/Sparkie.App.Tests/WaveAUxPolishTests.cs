using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Telemetry;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Headless UI regression tests for Pillar 3 Wave A UX cohesion & polish (P1–P3, P5–P9).</summary>
public sealed class WaveAUxPolishTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [AvaloniaFact]
    public async Task P1_SessionPowerOff_PreservesEnabled_SupportsWake_AndDistinguishesThreeSyncOnStates()
    {
        // 1. Powering off the last active light preserves Enabled and next Sync on succeeds cleanly.
        var singleConfig = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "only-light",
                    Name = "Desk Strip",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    LanMode = LanStreamMode.Razer,
                    RazerStartDelayMs = 0,
                    Enabled = true,
                },
            ],
        };

        await using (var ui = UiHarness.Create(singleConfig))
        {
            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

            var light = ui.Main.Devices[0];
            await light.PowerOffCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.True(light.Enabled);
            Assert.False(ui.Main.IsSyncing);

            // Next Sync on restarts seamlessly with zero warning banner.
            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
            Assert.False(ui.Main.HasNotice);
            await ui.Main.StopSyncAsync();
            Assert.Empty(ui.BindingErrors);
        }

        // 2. Powering off one of multiple lights marks it session-powered-off without mutating Enabled, and Wake brings it back.
        await using (var ui = UiHarness.Create(UiTests.DemoConfig()))
        {
            ui.ShowPage(AppPage.Sync);
            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

            var first = ui.Main.Devices[0];
            await first.PowerOffCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.True(first.Enabled);
            Assert.True(first.IsSessionPoweredOff);
            Assert.True(first.ShowWakeButton);
            Assert.True(ui.Main.IsSyncing);

            var snapshot = ui.Main.BuildEngineConfigSnapshot();
            Assert.False(snapshot.Devices[0].Enabled);
            Assert.True(ui.Host.Config.Devices[0].Enabled);

            await first.WakeCommand.ExecuteAsync(null);
            UiHarness.Pump();
            Assert.False(first.IsSessionPoweredOff);
            Assert.True(ui.Main.BuildEngineConfigSnapshot().Devices[0].Enabled);

            await ui.Main.StopSyncAsync();
            Assert.Empty(ui.BindingErrors);
        }

        // 3. All configured lights disabled -> Warning banner with "Turn all on & start" recovers cleanly.
        var disabledConfig = UiTests.DemoConfig();
        foreach (var d in disabledConfig.Devices)
        {
            d.Enabled = false;
        }

        await using (var ui = UiHarness.Create(disabledConfig))
        {
            ui.ShowPage(AppPage.Sync);
            await ui.Main.StartSyncAsync();
            UiHarness.Pump();

            Assert.True(ui.Main.HasNotice);
            Assert.Equal(BannerSeverity.Warning, ui.Main.BannerSeverity);
            Assert.Contains("turned off in Sparkie", ui.Main.Notice);
            Assert.True(ui.Main.ShowNoticeReenableLightsAction);

            var reenableBtn = ui.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "NoticeReenableLightsButton");
            Assert.True(reenableBtn.IsEffectivelyVisible);

            await ui.Main.ReenableAllLightsAndStartCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.All(ui.Main.Devices, d => Assert.True(d.Enabled));
            Assert.False(ui.Main.HasNotice);
            Assert.True(ui.Main.IsSyncing);

            await ui.Main.StopSyncAsync();
            Assert.Empty(ui.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task P2_FullStateUndo_DeepClonesSharedLighting_RestoresRunningState_AndCoexistsWithGlobalBanner()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        // Set up a gradient on shared lighting + a per-light scene override while stopped.
        ui.Main.AmbientPage.GradientPresets[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        var originalFirstStopColor = ui.Host.Config.Lighting.GradientStops[0].Color;

        var desk = ui.Main.Devices[2];
        desk.SetLightingModeCommand.Execute(LightingMode.Scene);
        UiHarness.Pump();

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncing);

        // Clear overrides via ToggleSync, then show a GlobalBanner notice simultaneously to verify coexistence.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        ui.Main.Notice = "Simulated warning banner";
        UiHarness.Pump();

        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(desk.HasLightingOverride);
        Assert.True(ui.Main.IsOverrideUndoVisible);

        var globalBanner = ui.Window.FindControl<Border>("GlobalBanner");
        var undoBar = ui.Window.FindControl<UndoBar>("MainUndoBar");
        Assert.NotNull(globalBanner);
        Assert.NotNull(undoBar);
        Assert.True(globalBanner.IsVisible);
        Assert.True(undoBar.IsVisible);

        // Mutating gradient stops on Host.Config.Lighting must NOT corrupt the captured undo snapshot.
        ui.Host.Config.Lighting.GradientStops[0] = new Core.Lighting.GradientStop(0.0, new Rgb(1, 2, 3));

        // Undo restores overrides, deep-cloned gradient stops, AND idle running state (WasRunning == false).
        await ui.Main.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(undoBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.Gradient, ui.Host.Config.Lighting.Mode);
        Assert.Equal(originalFirstStopColor, ui.Host.Config.Lighting.GradientStops[0].Color);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P3_UnifiedMixedProjection_AllLightsAndTray_ClearDivergingSwatchHighlights()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Lighting.SolidColor = LightingScenes.ColorSwatches[0].Color;
        config.Lighting.SolidKelvin = null;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        // Give one light a different solid colour override -> same mode (SolidColor), diverging colours.
        ui.Main.Devices[2].SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = LightingScenes.ColorSwatches[3].Color,
            SolidKelvin = null,
            Brightness = 0.85,
        });
        ui.Main.AmbientPage.NotifyState();
        UiHarness.Pump();

        Assert.True(ui.Main.AmbientPage.IsSelectedRoomMixed);
        Assert.All(ui.Main.AmbientPage.ColorSwatches, s => Assert.False(s.IsSelected));
        Assert.All(ui.Main.AmbientPage.WhiteSwatches, s => Assert.False(s.IsSelected));

        using var trayVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        Assert.True(trayVm.HasMixedEffectiveLighting);
        Assert.Equal("Mixed settings", trayVm.MixedModeSummaryText);
        Assert.All(trayVm.QuickSwatches, s => Assert.False(s.IsSelected));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P5_P6_HardwareParity_AllMenusIncludeEveryLightingMode_AndTraySupportsHardwareAndProfiles()
    {
        var telemetry = new StubTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(64, 52, 28, 41, 47, DateTimeOffset.UtcNow, "NVIDIA"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        // 1. LightCardControl per-light mode menu exposes every LightingMode enum value.
        var allModes = Enum.GetValues<LightingMode>();
        var cardModeButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("modePill"));
        var cardMenu = Assert.IsType<MenuFlyout>(cardModeButton.Flyout);
        var cardModes = cardMenu.Items.OfType<MenuItem>()
            .Select(i => i.CommandParameter)
            .OfType<LightingMode>()
            .ToHashSet();
        foreach (var mode in allModes)
        {
            Assert.Contains(mode, cardModes);
        }

        // 2. TrayFlyoutView: 5 mode tiles, Sync profile pills, Hardware summary, and complete override menu.
        using var trayVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var trayView = new TrayFlyoutView { DataContext = trayVm };
        var trayWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = trayView };
        trayWindow.Show();
        UiHarness.Pump();
        try
        {
            var profileButtons = trayView.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("trayProfilePill"))
                .ToList();
            Assert.Equal(4, profileButtons.Count);

            // Click Game profile in tray -> updates SettingsPage preset immediately.
            var gameBtn = profileButtons.Single(b => Equals(b.Content, "Game"));
            gameBtn.Command!.Execute(gameBtn.CommandParameter);
            UiHarness.Pump();
            Assert.True(ui.Main.SettingsPage.IsGamePreset);

            // Switch tray to Hardware mode -> summary text shows live reading, headline & Sync overlay reflect Hardware.
            trayVm.IsHardwareMode = true;
            await ui.Main.StartSyncAsync();
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Main.Devices[0].State == OutputState.Running, Timeout));
            UiHarness.Pump();

            Assert.True(trayVm.IsHardwareMode);
            Assert.Contains("GPU Temperature", trayVm.HardwareSummaryText);
            Assert.Contains("64°C", trayVm.HardwareSummaryText);
            Assert.Contains("GPU Temperature", ui.Main.AmbientPreviewOverlayText);
            Assert.Contains("GPU Temperature", ui.Main.SyncHeadline);

            // Check tray override MenuFlyout includes all 5 LightingMode values.
            ui.Main.Devices[0].SetLightingModeCommand.Execute(LightingMode.SolidColor);
            UiHarness.Pump();
            var trayOverrideBtn = trayView.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("overrideBadge") && b.IsVisible);
            var trayMenu = Assert.IsType<MenuFlyout>(trayOverrideBtn.Flyout);
            var trayModes = trayMenu.Items.OfType<MenuItem>()
                .Select(i => i.CommandParameter)
                .OfType<LightingMode>()
                .ToHashSet();
            foreach (var mode in allModes)
            {
                Assert.Contains(mode, trayModes);
            }

            await ui.Main.StopSyncAsync();
        }
        finally
        {
            trayWindow.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P7_HardwareTabBrowseWithUnavailableSensor_DoesNotMutateOverrides_AndRampControlsWork()
    {
        var telemetry = new StubTelemetryProvider(gpuTempSupported: false, allUnavailable: true);
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[2];
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();

        Assert.False(desk.HasLightingOverride);
        var configUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        // Opening Hardware tab when zero sensors work must not mutate overrides or write to lights.
        vm.IsHardwareMode = true;
        UiHarness.Pump();

        Assert.False(desk.HasLightingOverride);
        Assert.Equal(configUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.False(vm.HasAnyAvailableHardwareMetric);
        Assert.True(vm.IsHardwareSensorUnavailable);
        Assert.True(vm.ShowHardwareRetryButton);
        Assert.Contains("isn't sharing", vm.HardwareUnavailableNote);

        // Ramp + Add / Remove & ColorSwatchPicker bindings exist with zero binding errors.
        var addStopBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddHardwareRampStopButton");
        var removeStopBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveHardwareRampStopButton");
        var picker = ui.Window.GetVisualDescendants().OfType<ColorSwatchPicker>().Single(p => p.Name == "HardwareStopColorPicker");
        Assert.NotNull(addStopBtn);
        Assert.NotNull(removeStopBtn);
        Assert.NotNull(picker);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P8_LightsPage_RoomDraft_DefersGroupingUntilCommit_AndEscReverts()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();

        var editor = ui.Main.LightsPage.Editor;
        Assert.NotNull(editor);
        Assert.False(ui.Main.HasRoomGroups);

        // Typing into RoomDraft must NOT mutate Device.Room or create room groups yet.
        editor.RoomDraft = "De";
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomDraft);
        Assert.Equal(string.Empty, editor.Device.Room);
        Assert.False(ui.Main.HasRoomGroups);

        // Revert discards the draft cleanly.
        editor.RevertRoomDraft();
        UiHarness.Pump();
        Assert.False(editor.HasPendingRoomDraft);
        Assert.Equal(string.Empty, editor.RoomDraft);

        // Committing once creates the room group cleanly.
        editor.RoomDraft = "  Desk  ";
        Assert.True(editor.CommitRoomDraft());
        UiHarness.Pump();
        Assert.False(editor.HasPendingRoomDraft);
        Assert.Equal("Desk", editor.Device.Room);
        Assert.True(ui.Main.HasRoomGroups);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P9_SliderReset_DeleteKeyAndTipComposition_AndWrappedProblemToolTip()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        // SliderReset.Tip composes reset hint and Key.Delete resets focused slider to DefaultValue.
        var brightnessSlider = ui.Window.GetVisualDescendants().OfType<Slider>()
            .First(s => AutomationProperties.GetName(s) == "Brightness");
        var tip = ToolTip.GetTip(brightnessSlider) as string;
        Assert.NotNull(tip);
        Assert.Contains(SliderReset.ResetHintSuffix, tip, StringComparison.Ordinal);

        brightnessSlider.Value = 42;
        brightnessSlider.Focus();
        UiHarness.Pump();
        ui.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        UiHarness.Pump();
        Assert.Equal(100, brightnessSlider.Value);

        // ProblemToolTip is null when healthy and populated when a power-off error occurs.
        var device = ui.Main.Devices[0];
        Assert.Null(device.ProblemToolTip);
        device.SetPowerOffError("Couldn't power off: timed out after 10s");
        Assert.Equal("Couldn't power off: timed out after 10s", device.ProblemToolTip);
        Assert.Empty(ui.BindingErrors);
    }

    private sealed class StubTelemetryProvider(bool gpuTempSupported, bool allUnavailable = false) : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;

        public HardwareTelemetrySnapshot Current => _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            !allUnavailable && (metric != HardwareMetricKind.GpuTemperature || gpuTempSupported);

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            IsMetricSupported(metric) ? null : $"{HardwareMetricSettings.GetDisplayName(metric)} unavailable.";

        public void Publish(HardwareTelemetrySnapshot snapshot)
        {
            _current = snapshot;
            Updated?.Invoke(snapshot);
        }

        public void Dispose()
        {
        }
    }
}

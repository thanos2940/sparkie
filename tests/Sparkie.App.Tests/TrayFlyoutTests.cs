using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.Services;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Telemetry;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>The quick-controls flyout that opens from the tray icon, and where it is placed on screen.</summary>
public sealed class TrayFlyoutTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Tray_flyout_problem_text_wraps_to_two_lines_binds_tooltip_and_stays_anchored()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm };

        try
        {
            var bottomArea = new PixelRect(0, 0, 1920, 1032);
            var bottomAnchor = new TrayFlyoutAnchor(FullHd, bottomArea, Scaling: 1.0, Cursor: new PixelPoint(1750, 1060), MarginPx: 12);
            flyout.MaxHeight = (bottomArea.Height / bottomAnchor.Scaling) - 24;
            flyout.SetAnchor(bottomAnchor);
            flyout.Place(TrayFlyoutPlacement.EstimateSize(null, flyout.MaxHeight));
            flyout.Show();
            UiHarness.Pump();

            AssertAnchored(flyout, bottomAnchor);
            var heightBeforeError = flyout.Bounds.Height;

            var device = ui.Main.Devices[0];
            const string longError = "Couldn't power off: timed out after 5s waiting for device acknowledgement on LAN";
            device.SetPowerOffError(longError);
            UiHarness.Pump();

            var problemBlock = flyout.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Classes.Contains("caption") && t.Text == longError);
            Assert.True(problemBlock.IsEffectivelyVisible);
            Assert.Equal(Avalonia.Media.TextWrapping.Wrap, problemBlock.TextWrapping);
            Assert.Equal(2, problemBlock.MaxLines);
            Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, problemBlock.TextTrimming);
            Assert.Equal(device.ProblemText, ToolTip.GetTip(problemBlock));

            Assert.True(flyout.Bounds.Height > heightBeforeError, $"Expected wrapped long error to increase flyout height ({flyout.Bounds.Height} > {heightBeforeError}).");
            AssertAnchored(flyout, bottomAnchor);

            // Healthy devices keep their ProblemText blocks collapsed.
            Assert.False(ui.Main.Devices[1].HasProblem);
            var collapsedProblemBlocks = flyout.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.DataContext is DeviceViewModel d && !d.HasProblem && t.Classes.Contains("caption") && (t.Classes.Contains("warning") || t.Classes.Contains("error")))
                .ToList();
            Assert.Equal(2, collapsedProblemBlocks.Count);
            Assert.All(collapsedProblemBlocks, block =>
            {
                Assert.False(block.IsVisible);
                Assert.Equal(Avalonia.Media.TextWrapping.Wrap, block.TextWrapping);
                Assert.Equal(2, block.MaxLines);
                Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, block.TextTrimming);
            });

            UiHarness.Screenshot(flyout, "tray-flyout-long-problem-text");
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    [AvaloniaFact]
    public async Task Tray_preset_undo_from_stopped_state_restores_shared_presets_overrides_and_stopped_state()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var desk = ui.Main.Devices[2];

        var initialStops = new List<GradientStop>
        {
            new(0.0, new Rgb(10, 20, 30)),
            new(1.0, new Rgb(40, 50, 60)),
        };

        ui.Host.Config.Lighting.Mode = LightingMode.ScreenSync;
        ui.Host.Config.Lighting.SolidColor = new Rgb(12, 34, 56);
        ui.Host.Config.Lighting.SolidKelvin = 3500;
        ui.Host.Config.Lighting.GradientStops = [.. initialStops];
        ui.Host.Config.Lighting.SceneId = "fireplace";
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 180, 90),
            SolidKelvin = 2700,
            Brightness = 0.65,
        });
        ui.Main.RefreshLightingStatus();
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);

        var (window, _, vm) = ShowFlyout(ui);
        try
        {
            // 1. Solid swatch from stopped state -> starts lighting, mutates SolidColor/SolidKelvin, clears override; Undo restores all and stops lighting.
            vm.QuickSwatches[0].SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
            UiHarness.Pump();

            Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
            Assert.NotEqual(new Rgb(12, 34, 56), ui.Host.Config.Lighting.SolidColor);
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm.IsOverrideUndoVisible);
            Assert.True(ui.Main.IsOverrideUndoVisible);
            Assert.True(ui.Main.AmbientPage.IsOverrideUndoVisible);

            await vm.UndoClearedOverridesCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.False(ui.Main.IsSyncing);
            Assert.False(vm.IsOverrideUndoVisible);
            Assert.False(ui.Main.IsOverrideUndoVisible);
            Assert.False(ui.Main.AmbientPage.IsOverrideUndoVisible);
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.Equal(new Rgb(12, 34, 56), ui.Host.Config.Lighting.SolidColor);
            Assert.Equal(3500, ui.Host.Config.Lighting.SolidKelvin);
            Assert.True(desk.HasLightingOverride);
            Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);

            // 2. Gradient preset from stopped state -> starts lighting, mutates GradientStops, clears override; Undo restores stops and stops lighting.
            vm.QuickGradients[1].SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
            UiHarness.Pump();

            Assert.Equal(LightingMode.Gradient, ui.Host.Config.Lighting.Mode);
            Assert.False(LightingSettings.GradientStopsMatch(initialStops, ui.Host.Config.Lighting.GradientStops));
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm.IsOverrideUndoVisible);

            await vm.UndoClearedOverridesCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.False(ui.Main.IsSyncing);
            Assert.False(vm.IsOverrideUndoVisible);
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(LightingSettings.GradientStopsMatch(initialStops, ui.Host.Config.Lighting.GradientStops));
            Assert.True(desk.HasLightingOverride);
            Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);

            // 3. Scene preset from stopped state -> starts lighting, mutates SceneId, clears override; Undo restores SceneId and stops lighting.
            vm.QuickScenes[0].SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
            UiHarness.Pump();

            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.NotEqual("fireplace", ui.Host.Config.Lighting.SceneId);
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm.IsOverrideUndoVisible);

            await vm.UndoClearedOverridesCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.False(ui.Main.IsSyncing);
            Assert.False(vm.IsOverrideUndoVisible);
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.Equal("fireplace", ui.Host.Config.Lighting.SceneId);
            Assert.True(desk.HasLightingOverride);
            Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Idle_flyout_shows_status_power_mode_brightness_lights_and_actions()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            var texts = UiHarness.VisibleTexts(view).ToList();
            foreach (var expected in new[]
                     {
                         "Sparkie", "Off · your lights are back to normal", "Sync off",
                         "Live sync", "Solid", "Scenes", "Part", "All", "Brightness", "Lights",
                         "Open Sparkie", "Quit",
                     })
            {
                Assert.Contains(expected, texts);
            }

            foreach (var device in ui.Main.Devices)
            {
                Assert.Contains(device.Title, texts);
            }

            // No metrics in the tray: no rates, fps or delay figures.
            Assert.DoesNotContain(texts, t => t.Contains("fps", StringComparison.OrdinalIgnoreCase)
                || t.Contains("/s", StringComparison.Ordinal)
                || t.Contains("delay", StringComparison.OrdinalIgnoreCase)
                || t.Contains("latency", StringComparison.OrdinalIgnoreCase));

            var power = view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
            Assert.Same(vm.TogglePowerCommand, power.Command);
            Assert.DoesNotContain("on", power.Classes);

            // Open Sparkie uses neutral secondary styling alongside Quit (not competing amber accent).
            var openButton = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Open Sparkie"));
            Assert.DoesNotContain("accent", openButton.Classes);

            // The brightness slider is Sparkie's software brightness setting in ScreenSync mode.
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            Assert.Equal(ui.Main.SettingsPage.BrightnessPercent, slider.Value);
            slider.Value = 42;
            UiHarness.Pump();
            Assert.Equal(0.42, ui.Host.Config.Color.Brightness, 3);

            Assert.Empty(ui.Main.ScreenStripColors);
            UiHarness.Screenshot(window, "tray-flyout-idle");

            // The flyout is its own window: the Sync page still has exactly one preview.
            ui.ShowPage(AppPage.Sync);
            Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Flyout_keeps_colours_flowing_with_the_window_hidden_without_screen_copies()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();
            Assert.False(ui.Host.Engine.PreviewFrames);

            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "On · 3 lights following your screen"
                    && ui.Main.ScreenStripColors.Count > 0, Timeout),
                $"Tray status: {ui.Main.TrayHeadline}, strip: {ui.Main.ScreenStripColors.Count} colours");

            // The flyout must not ask the engine for screen copies.
            Assert.False(ui.Host.Engine.PreviewFrames);
            Assert.Contains("On · 3 lights following your screen", UiHarness.VisibleTexts(view));
            Assert.Contains("Sync on", UiHarness.VisibleTexts(view));

            // Part mode: every used light's segments, in order (12 + 15 + 1 here, under the 64 cap).
            var expected = ui.Main.Devices.Where(d => d.Enabled).Sum(d => ui.Main.GetVisualColors(d.Id)?.Count ?? 0);
            Assert.True(expected > 0);
            Assert.Equal(Math.Min(expected, MainViewModel.MaxScreenStripColors), ui.Main.ScreenStripColors.Count);
            var strip = view.GetVisualDescendants().OfType<ColorStrip>().Single();
            Assert.Same(ui.Main.ScreenStripColors, strip.Colors);

            // Each update hands the strip a different (reused) array, so it redraws.
            var first = ui.Main.ScreenStripColors;
            Assert.True(await UiHarness.WaitUntilAsync(() => !ReferenceEquals(first, ui.Main.ScreenStripColors), Timeout));
            Assert.Same(ui.Main.ScreenStripColors, strip.Colors);
            UiHarness.Screenshot(window, "tray-flyout-on");

            // All mode: one colour, the screen's average.
            ui.Main.SettingsPage.IsAllMode = true;
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.ScreenStripColors.Count == 1, Timeout));
            Assert.False(ui.Host.Engine.PreviewFrames);
            UiHarness.Screenshot(window, "tray-flyout-on-all");

            await ui.Main.StopSyncAsync();
            UiHarness.Pump();
            Assert.Empty(ui.Main.ScreenStripColors);
            Assert.Contains("Off · your lights are back to normal", UiHarness.VisibleTexts(view));
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Flyout_and_tray_metadata_adapt_between_ambient_and_screen_sync_modes()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();

            // Idle metadata.
            Assert.Equal("Start sync", ui.Main.SyncButtonText);
            Assert.Equal("Sparkie · Off", ui.Main.TrayToolTipText);

            // Start ambient lighting (solid colour).
            ui.Host.Config.Color.Brightness = 0.85;
            ui.Host.Config.Lighting.Brightness = 0.70;
            ui.Main.AmbientPage.ColorSwatches[2].SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.IsAmbientActive
                      && ui.Main.TrayHeadline.StartsWith("Ambient · 3 lights showing ", StringComparison.Ordinal)
                      && ui.Main.ScreenStripColors.Count > 0,
                Timeout),
                $"TrayHeadline: {ui.Main.TrayHeadline}, strip: {ui.Main.ScreenStripColors.Count}");
            UiHarness.Pump();

            // Never ask for screen preview frames when main window is hidden.
            Assert.False(ui.Host.Engine.PreviewFrames);

            // Mode-aware labels, native tray menu text, and tooltip.
            Assert.Equal("Switch to sync", ui.Main.PowerButtonText);
            Assert.Equal("Stop ambient", ui.Main.SyncButtonText);
            Assert.Equal("Sparkie · Ambient on", ui.Main.TrayToolTipText);
            var texts = UiHarness.VisibleTexts(view).ToList();
            Assert.Contains("Ambient on", texts);
            Assert.DoesNotContain("Part", texts);
            Assert.DoesNotContain("All", texts);

            // Brightness slider adjusts Lighting.Brightness (not Color.Brightness) during ambient lighting.
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            Assert.Equal(70, slider.Value);
            slider.Value = 45;
            UiHarness.Pump();
            Assert.Equal(0.45, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.85, ui.Host.Config.Color.Brightness, 3);

            UiHarness.Screenshot(window, "tray-flyout-ambient");

            // Switch to screen sync: Part/All reappear, labels update, and brightness slider adjusts Color.Brightness.
            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.IsScreenSyncActive && ui.Main.TrayHeadline.StartsWith("On · ", StringComparison.Ordinal),
                Timeout),
                $"TrayHeadline: {ui.Main.TrayHeadline}");
            UiHarness.Pump();

            Assert.Equal("Sync on", ui.Main.PowerButtonText);
            Assert.Equal("Stop sync", ui.Main.SyncButtonText);
            Assert.Equal("Sparkie · Screen sync on", ui.Main.TrayToolTipText);
            texts = UiHarness.VisibleTexts(view).ToList();
            Assert.Contains("Sync on", texts);
            Assert.Contains("Part", texts);
            Assert.Contains("All", texts);

            Assert.Equal(85, slider.Value);
            slider.Value = 60;
            UiHarness.Pump();
            Assert.Equal(0.60, ui.Host.Config.Color.Brightness, 3);
            Assert.Equal(0.45, ui.Host.Config.Lighting.Brightness, 3);

            // Switch back to ambient and click tray power button -> turns lights off.
            ui.Main.AmbientPage.Scenes[0].SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
            await ui.Main.ToggleLightingCommand.ExecuteAsync(null);
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal("Start sync", ui.Main.SyncButtonText);
            Assert.Equal("Sparkie · Off", ui.Main.TrayToolTipText);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Light_switch_and_mode_choice_in_the_flyout_change_the_settings()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            var switches = view.GetVisualDescendants().OfType<ToggleSwitch>().ToList();
            Assert.Equal(ui.Main.Devices.Count, switches.Count);
            Assert.All(switches, s => Assert.True(s.IsChecked));

            switches[1].IsChecked = false;
            UiHarness.Pump();
            Assert.False(ui.Main.Devices[1].Enabled);
            Assert.True(ui.Main.Devices[0].Enabled);
            Assert.False(ui.Host.Config.Devices[1].Enabled);

            ui.Main.Devices[1].Enabled = true;
            UiHarness.Pump();
            Assert.True(switches[1].IsChecked);

            var modes = view.GetVisualDescendants().OfType<RadioButton>().Where(r => r.GroupName == "TraySyncArea").ToList();
            Assert.Equal(2, modes.Count);
            var all = modes.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "All"));
            var part = modes.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Part"));
            Assert.True(part.IsChecked);

            all.IsChecked = true;
            UiHarness.Pump();
            Assert.Equal(SyncMode.All, ui.Host.Config.Color.SyncMode);
            Assert.True(ui.Main.SettingsPage.IsAllMode);
            Assert.False(part.IsChecked);

            part.IsChecked = true;
            UiHarness.Pump();
            Assert.Equal(SyncMode.Part, ui.Host.Config.Color.SyncMode);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Mode_switcher_swaps_contextual_controls_brightness_and_strip_without_screen_copies()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();

            var modeButtons = view.GetVisualDescendants().OfType<RadioButton>()
                .Where(r => r.GroupName == "TrayLightingMode").ToList();
            Assert.Equal(5, modeButtons.Count);
            var liveSyncBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Live sync"));
            var solidBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Solid"));
            var gradientBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Gradient"));
            var scenesBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Scenes"));
            var hardwareBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Hardware"));
            Assert.NotNull(gradientBtn);
            Assert.NotNull(hardwareBtn);
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");

            Assert.True(liveSyncBtn.IsChecked);

            // Start in ScreenSync: brightness edits Color.Brightness.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "On · 3 lights following your screen"
                    && ui.Main.ScreenStripColors.Count > 0, Timeout),
                $"Tray status: {ui.Main.TrayHeadline}");
            Assert.False(ui.Host.Engine.PreviewFrames);
            Assert.Equal("Sync on", vm.PowerButtonText);

            slider.Value = 70;
            UiHarness.Pump();
            Assert.Equal(0.70, ui.Host.Config.Color.Brightness, 3);
            var ambientBrightnessBefore = ui.Host.Config.Lighting.Brightness;

            // Switch to Solid: Part/All swaps to quick swatches, power label becomes Ambient on, brightness edits Lighting.Brightness.
            solidBtn.IsChecked = true;
            UiHarness.Pump();
            Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
            Assert.Equal("Ambient on", vm.PowerButtonText);
            Assert.DoesNotContain("Part", UiHarness.VisibleTexts(view));
            Assert.DoesNotContain("All", UiHarness.VisibleTexts(view));
            var swatches = view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("traySwatch") && b.IsVisible).ToList();
            Assert.Equal(vm.QuickSwatches.Count, swatches.Count);
            Assert.True(swatches.Count >= 6);

            // Clicking a quick swatch updates SolidColor and the live ColorStrip.
            var warmWhite = vm.QuickSwatches.Single(s => s.Name == "Warm White");
            warmWhite.SelectCommand.Execute(null);
            slider.Value = 55;
            UiHarness.Pump();
            Assert.Equal(0.55, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.70, ui.Host.Config.Color.Brightness, 3);
            Assert.NotEqual(ambientBrightnessBefore, ui.Host.Config.Lighting.Brightness);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.SolidColor == warmWhite.Rgb
                    && ui.Main.TrayHeadline.Contains(warmWhite.Rgb.ToHex(), StringComparison.OrdinalIgnoreCase)
                    && ui.Main.ScreenStripColors.Count > 0
                    && ui.Main.ScreenStripColors.All(c => c == ui.Main.ScreenStripColors[0] && c.R > c.B), Timeout),
                $"Tray status: {ui.Main.TrayHeadline}, strip[0]: {(ui.Main.ScreenStripColors.Count > 0 ? ui.Main.ScreenStripColors[0].ToHex() : "empty")}");
            Assert.True(warmWhite.IsSelected);
            Assert.False(ui.Host.Engine.PreviewFrames);
            UiHarness.Screenshot(window, "tray-flyout-solid");

            // Switch to Scenes: contextual row shows compact scene pills (Aurora, Sunset, Fireplace, Ocean).
            ui.Main.AmbientPage.BrightnessPercent = 85;
            scenesBtn.IsChecked = true;
            UiHarness.Pump();
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal("Ambient on", vm.PowerButtonText);
            Assert.Equal(85, slider.Value);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "Ambient · 3 lights playing Aurora"
                    && ui.Main.ScreenStripColors.Count > 1
                    && ui.Main.ScreenStripColors.Any(c => c.G > c.R + 40 || c.B > c.R + 40), Timeout),
                $"Tray status: {ui.Main.TrayHeadline}, strip: {ui.Main.ScreenStripColors.Count}");
            var visibleTexts = UiHarness.VisibleTexts(view).ToList();
            foreach (var sceneName in new[] { "Aurora", "Sunset", "Fireplace", "Ocean" })
            {
                Assert.Contains(sceneName, visibleTexts);
            }

            Assert.False(ui.Host.Engine.PreviewFrames);
            UiHarness.Screenshot(window, "tray-flyout-scene-aurora");

            // Selecting Sunset updates the active scene and brightness still targets Lighting.Brightness.
            var sunset = vm.QuickScenes.Single(s => s.Id == "sunset");
            sunset.SelectCommand.Execute(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.SceneId == "sunset"
                    && ui.Main.TrayHeadline == "Ambient · 3 lights playing Sunset", Timeout),
                $"Tray status: {ui.Main.TrayHeadline}");
            slider.Value = 62;
            UiHarness.Pump();
            Assert.Equal(0.62, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.70, ui.Host.Config.Color.Brightness, 3);

            // Switch back to Live sync: restores Part/All, Sync on, and Color.Brightness on the slider.
            liveSyncBtn.IsChecked = true;
            UiHarness.Pump();
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.Equal("Sync on", vm.PowerButtonText);
            Assert.Equal(70, slider.Value);
            Assert.Contains("Part", UiHarness.VisibleTexts(view));
            Assert.Contains("All", UiHarness.VisibleTexts(view));
            Assert.False(ui.Host.Engine.PreviewFrames);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Power_toggle_preserves_ambient_scene_mode_across_off_and_on()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "aurora";
        config.Lighting.Brightness = 0.85;

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            Assert.True(vm.IsSceneMode);
            Assert.Equal("Ambient off", vm.PowerButtonText);

            // Turn on: starts Aurora scene (not ScreenSync).
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "Ambient · 3 lights playing Aurora", Timeout),
                $"Tray status: {ui.Main.TrayHeadline}");
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal("aurora", ui.Host.Config.Lighting.SceneId);
            Assert.Equal("Ambient on", vm.PowerButtonText);

            // Turn off: keeps Scene mode and Aurora selected.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal("aurora", ui.Host.Config.Lighting.SceneId);
            Assert.Equal("Ambient off", vm.PowerButtonText);

            // Turn back on: resumes Aurora scene without switching to ScreenSync.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "Ambient · 3 lights playing Aurora", Timeout),
                $"Tray status: {ui.Main.TrayHeadline}");
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal("aurora", ui.Host.Config.Lighting.SceneId);
            Assert.Equal("Ambient on", vm.PowerButtonText);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Selecting_scenes_in_tray_while_idle_syncs_ambient_tab_and_keeps_lights_off_on_brightness_drag()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();

            Assert.False(ui.Main.IsSyncing);
            Assert.True(ui.Main.AmbientPage.IsSolidMode);
            Assert.False(ui.Main.AmbientPage.IsSceneMode);

            // Select Scenes in tray while lights are off: AmbientPage tracks Scene tab while staying idle.
            vm.IsSceneMode = true;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.True(vm.IsSceneMode);
            Assert.True(ui.Main.AmbientPage.IsSceneMode);
            Assert.False(ui.Main.AmbientPage.IsSolidMode);

            // Dragging tray brightness slider persists Lighting.Brightness and keeps lights off until power is toggled.
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            slider.Value = 64;
            UiHarness.Pump();

            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal(0.64, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(64, ui.Main.AmbientPage.BrightnessPercent);
            Assert.True(vm.IsSceneMode);
            Assert.True(ui.Main.AmbientPage.IsSceneMode);

            // Turning power on starts LightingMode.Scene at the saved brightness.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Main.IsAmbientActive, Timeout),
                $"Headline: {ui.Main.TrayHeadline}");
            UiHarness.Pump();

            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal(0.64, ui.Host.Config.Lighting.Brightness, 3);
            Assert.False(ui.Host.Engine.PreviewFrames);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Mixed_mode_flyout_shows_mixed_status_override_badges_and_clears_overrides_on_global_mode_pick()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();

            // Start ScreenSync, then override Desk Lamp to SolidColor.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));

            var desk = ui.Main.Devices[2];
            desk.SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.80,
            });
            UiHarness.Pump();

            Assert.True(vm.IsMixedMode);
            Assert.Equal("Mixed on", vm.PowerButtonText);
            Assert.Equal("2 on Live sync · 1 on Solid", vm.MixedModeSummaryText);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "Mixed · 2 lights syncing · 1 ambient", Timeout),
                "TrayHeadline: " + ui.Main.TrayHeadline);
            var mixedTexts = UiHarness.VisibleTexts(view).ToList();
            Assert.Contains("Mixed on", mixedTexts);
            Assert.Contains("2 on Live sync · 1 on Solid", mixedTexts);
            Assert.Contains("Reset all", mixedTexts);
            Assert.Contains("Solid", mixedTexts);
            Assert.False(ui.Host.Engine.PreviewFrames);
            UiHarness.Screenshot(window, "tray-flyout-mixed");

            // Stopping while mixed shows "Mixed off" and preserves overrides.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            UiHarness.Pump();
            Assert.Equal("Mixed off", vm.PowerButtonText);
            Assert.True(desk.HasLightingOverride);

            // Resuming restores "Mixed on" with overrides intact.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsMixedMode, Timeout));
            UiHarness.Pump();
            Assert.Equal("Mixed on", vm.PowerButtonText);

            // Reset all button clears all overrides and returns to shared Live sync mode.
            var resetAllBtn = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("link") && UiHarness.VisibleTexts(b).Contains("Reset all"));
            Assert.Same(vm.ResetAllOverridesCommand, resetAllBtn.Command);
            resetAllBtn.Command!.Execute(null);
            UiHarness.Pump();
            Assert.False(vm.IsMixedMode);
            Assert.True(vm.IsScreenSyncMode);
            Assert.Equal("Sync on", vm.PowerButtonText);
            Assert.False(ui.Main.HasAnyLightingOverrides);

            // Re-apply override, then pick a global mode button ("Scenes") to verify it also clears per-light overrides uniformly.
            desk.SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.80,
            });
            UiHarness.Pump();
            Assert.True(vm.IsMixedMode);

            var scenesBtn = view.GetVisualDescendants().OfType<RadioButton>()
                .Single(r => r.GroupName == "TrayLightingMode" && r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Scenes"));
            scenesBtn.IsChecked = true;
            UiHarness.Pump();

            Assert.False(vm.IsMixedMode);
            Assert.False(ui.Main.HasAnyLightingOverrides);
            Assert.All(ui.Main.Devices, d => Assert.Null(d.Model.LightingOverride));
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ResetColor_and_ApplyPreset_refresh_header_and_tray_brightness_in_same_pass()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");

            // Lower screen sync brightness to 42%.
            ui.Main.SettingsPage.BrightnessPercent = 42;
            UiHarness.Pump();
            Assert.Equal(42, ui.Main.ActiveBrightnessPercent);
            Assert.Equal(42, vm.BrightnessPercent);
            Assert.Equal(42, slider.Value);

            var mainNotifications = new List<string?>();
            var trayNotifications = new List<string?>();
            ui.Main.PropertyChanged += (_, e) => mainNotifications.Add(e.PropertyName);
            vm.PropertyChanged += (_, e) => trayNotifications.Add(e.PropertyName);

            // ApplyPreset raises OnPropertyChanged(string.Empty) -> both MainViewModel and TrayFlyoutViewModel refresh brightness.
            ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
            Assert.Contains(nameof(MainViewModel.ActiveBrightnessPercent), mainNotifications);
            Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessPercent), trayNotifications);

            mainNotifications.Clear();
            trayNotifications.Clear();

            // ResetColor is scoped to advanced tuning (preserving Brightness) while still refreshing header & tray sliders.
            ui.Main.SettingsPage.ResetColorCommand.Execute(null);
            Assert.Contains(nameof(MainViewModel.ActiveBrightnessPercent), mainNotifications);
            Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessPercent), trayNotifications);
            Assert.Equal(42, ui.Main.ActiveBrightnessPercent);
            Assert.Equal(42, vm.BrightnessPercent);
            UiHarness.Pump();
            Assert.Equal(42, slider.Value);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Open_and_quit_hand_off_to_the_app_after_asking_the_flyout_to_close()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var events = new List<string>();
        var vm = new TrayFlyoutViewModel(ui.Main, () => events.Add("open"), () => events.Add("quit"));
        vm.CloseRequested += () => events.Add("close");

        vm.OpenSparkieCommand.Execute(null);
        Assert.Equal(["close", "open"], events);

        events.Clear();
        vm.QuitCommand.Execute(null);
        Assert.Equal(["close", "quit"], events);

        // The buttons in the view run those commands.
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            var buttons = view.GetVisualDescendants().OfType<Button>().ToList();
            var open = buttons.Single(b => Equals(b.Content, "Open Sparkie"));
            var quit = buttons.Single(b => Equals(b.Content, "Quit"));
            Assert.Same(((TrayFlyoutViewModel)view.DataContext!).OpenSparkieCommand, open.Command);
            Assert.Same(((TrayFlyoutViewModel)view.DataContext!).QuitCommand, quit.Command);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Flyout_window_hides_instead_of_closing_and_tracks_its_visibility()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var opened = 0;
        var flyout = new TrayFlyoutWindow { DataContext = new TrayFlyoutViewModel(ui.Main, () => opened++, () => { }) };
        var closed = false;
        flyout.Closed += (_, _) => closed = true;
        try
        {
            Assert.Equal(WindowDecorations.BorderOnly, flyout.WindowDecorations);
            Assert.False(flyout.ShowInTaskbar);
            Assert.True(flyout.Topmost);
            Assert.False(flyout.UsesTransparency());

            // A flyout that never hid opens on the first tray click.
            Assert.True(TrayFlyoutPlacement.ShouldReopen(Environment.TickCount64, flyout.HiddenAtTicks));

            // With the main window in the tray, opening the flyout still doesn't ask for screen copies.
            ui.Main.IsWindowVisible = false;
            flyout.Show();
            UiHarness.Pump();
            Assert.True(ui.Main.IsTrayFlyoutVisible);
            Assert.False(ui.Host.Engine.PreviewFrames);
            Assert.InRange(flyout.Bounds.Width, 379, 400);
            UiHarness.Screenshot(flyout, "tray-flyout-window");

            // Escape hides it.
            flyout.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            UiHarness.Pump();
            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);
            Assert.InRange(Environment.TickCount64 - flyout.HiddenAtTicks, 0, 10_000);

            // Losing focus hides it: the platform window reports the deactivation (the headless platform doesn't move
            // activation between windows by itself, so raise it the way the OS does) and the window's own wiring hides.
            flyout.Show();
            flyout.Activate();
            UiHarness.Pump();
            Assert.True(flyout.IsVisible);
            Assert.True(ui.Main.IsTrayFlyoutVisible);
            var hiddenBefore = flyout.HiddenAtTicks;
            RaisePlatformDeactivated(flyout);
            UiHarness.Pump();
            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);
            Assert.True(flyout.HiddenAtTicks >= hiddenBefore);

            // "Open Sparkie" hides the flyout before handing off.
            flyout.Show();
            UiHarness.Pump();
            ((TrayFlyoutViewModel)flyout.DataContext!).OpenSparkieCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(1, opened);
            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);

            // Closing without the app's say-so only hides it.
            flyout.Show();
            UiHarness.Pump();
            flyout.Close();
            UiHarness.Pump();
            Assert.False(closed);
            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);

            flyout.AllowClose = true;
            flyout.Close();
            UiHarness.Pump();
            Assert.True(closed);
            Assert.False(ui.Main.IsTrayFlyoutVisible);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    [AvaloniaFact]
    public async Task Scenes_mode_shows_all_ten_scenes_with_selection_and_tooltips_and_opens_ambient_scenes_tab()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "cyberpunk";

        await using var ui = UiHarness.Create(config);
        ui.Main.CurrentPage = AppPage.Sync;
        ui.Main.AmbientPage.IsSolidMode = true;
        ui.Main.IsWindowVisible = false;

        var opened = 0;
        var vm = new TrayFlyoutViewModel(ui.Main, () => opened++, () => { });
        vm.IsSceneMode = true;
        var flyout = new TrayFlyoutWindow { DataContext = vm };
        try
        {
            flyout.Show();
            UiHarness.Pump();

            // All ten built-in scenes are exposed in the ViewModel and rendered as tray pills with tooltips.
            Assert.Equal(LightingScenes.All.Count, vm.QuickScenes.Count);
            Assert.Equal(10, vm.QuickScenes.Count);

            var pills = flyout.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(LightingScenes.All.Count, pills.Count);

            var visibleTexts = UiHarness.VisibleTexts(flyout).ToList();
            foreach (var scene in LightingScenes.All)
            {
                Assert.Contains(scene.Name, visibleTexts);
                var pill = pills.Single(p => p.DataContext is LightingSceneItemViewModel item && item.Id == scene.Id);
                Assert.Equal(scene.Description, ToolTip.GetTip(pill));
            }

            // Active scene beyond the first four (Cyberpunk) is highlighted.
            var cyberpunkPill = pills.Single(p => p.DataContext is LightingSceneItemViewModel { Id: "cyberpunk" });
            Assert.Contains("selected", cyberpunkPill.Classes);
            Assert.Single(pills, p => p.Classes.Contains("selected"));

            // Clicking a scene beyond the first four (Rainbow Flow) starts that scene without closing the flyout or enabling PreviewFrames.
            var rainbowItem = vm.QuickScenes.Single(s => s.Id == "rainbow");
            rainbowItem.SelectCommand.Execute(null);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.SceneId == "rainbow"
                    && ui.Main.TrayHeadline == "Ambient · 3 lights playing Rainbow Flow", Timeout),
                $"Tray status: {ui.Main.TrayHeadline}");
            UiHarness.Pump();

            Assert.True(flyout.IsVisible);
            Assert.False(ui.Host.Engine.PreviewFrames);
            var rainbowPill = pills.Single(p => p.DataContext is LightingSceneItemViewModel { Id: "rainbow" });
            Assert.Contains("selected", rainbowPill.Classes);
            Assert.DoesNotContain("selected", cyberpunkPill.Classes);
            UiHarness.Screenshot(flyout, "tray-flyout-all-scenes");

            // Clicking the Ambient shortcut hides the flyout, opens the main window, navigates to Ambient, and activates the Scenes tab.
            await ui.Main.StopSyncAsync();
            ui.Main.CurrentPage = AppPage.Sync;
            ui.Main.AmbientPage.IsSolidMode = true;
            UiHarness.Pump();
            Assert.False(ui.Main.AmbientPage.IsSceneMode);
            vm.IsSceneMode = true;
            UiHarness.Pump();

            var ambientLink = flyout.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.Classes.Contains("link") && b.IsEffectivelyVisible);
            Assert.Same(vm.OpenAmbientCommand, ambientLink.Command);

            ambientLink.Command!.Execute(null);
            UiHarness.Pump();

            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);
            Assert.Equal(1, opened);
            Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
            Assert.True(ui.Main.AmbientPage.IsSceneMode);
            Assert.False(ui.Host.Engine.PreviewFrames);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    [AvaloniaFact]
    public async Task Flyout_window_reanchors_on_live_size_changes_across_taskbar_edges_and_guards_hidden_or_zero_delta_moves()
    {
        var handler = new UpdateUiTests.FakeReleaseHandler();
        await using var ui = UiHarness.Create(UiTests.DemoConfig(), handler);
        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm };

        var positionChanges = 0;
        flyout.PositionChanged += (_, _) => positionChanges++;

        try
        {
            var bottomArea = new PixelRect(0, 0, 1920, 1032);
            var bottomAnchor = new TrayFlyoutAnchor(FullHd, bottomArea, Scaling: 1.0, Cursor: new PixelPoint(1750, 1060), MarginPx: 12);
            flyout.MaxHeight = (bottomArea.Height / bottomAnchor.Scaling) - 24;
            flyout.SetAnchor(bottomAnchor);
            flyout.Place(TrayFlyoutPlacement.EstimateSize(null, flyout.MaxHeight));
            flyout.Show();
            UiHarness.Pump();

            AssertAnchored(flyout, bottomAnchor);
            var heightInLiveSync = flyout.Bounds.Height;
            var yInLiveSync = flyout.Position.Y;

            // Calling Place() again with no size change is a zero-pixel delta and does not move the window.
            var movesBeforeNoOp = positionChanges;
            Assert.False(flyout.Place());
            Assert.Equal(movesBeforeNoOp, positionChanges);

            // Switch to Scenes: 10 scene pills + Ambient link make the flyout taller, so it grows upward from the bottom taskbar.
            vm.IsSceneMode = true;
            UiHarness.Pump();
            Assert.True(flyout.Bounds.Height > heightInLiveSync, $"Expected Scenes height ({flyout.Bounds.Height}) > Live sync height ({heightInLiveSync}).");
            Assert.True(flyout.Position.Y < yInLiveSync, $"Expected flyout to shift upward ({flyout.Position.Y} < {yInLiveSync}).");
            AssertAnchored(flyout, bottomAnchor);

            // Show device warning ProblemText and a ready-to-install update banner: flyout grows further and stays anchored inside the working area.
            var heightBeforeNotices = flyout.Bounds.Height;
            var yBeforeNotices = flyout.Position.Y;
            ui.Main.Devices[0].ApplyRuntime(OutputState.Unavailable, "The light isn't answering");
            await ui.Main.CheckForUpdatesAsync(silent: true);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));
            UiHarness.Pump();
            Assert.True(flyout.Bounds.Height > heightBeforeNotices, $"Expected notices to increase height ({flyout.Bounds.Height} > {heightBeforeNotices}).");
            Assert.True(flyout.Position.Y < yBeforeNotices, $"Expected notices to shift flyout upward ({flyout.Position.Y} < {yBeforeNotices}).");
            AssertAnchored(flyout, bottomAnchor);

            // Switch to Solid: flyout shrinks and re-anchors cleanly above the bottom taskbar.
            var heightWithNoticesAndScenes = flyout.Bounds.Height;
            vm.IsSolidColorMode = true;
            UiHarness.Pump();
            Assert.True(flyout.Bounds.Height < heightWithNoticesAndScenes);
            AssertAnchored(flyout, bottomAnchor);

            // Top taskbar: height changes keep the top edge pinned to workingArea.Y + margin with zero redundant moves.
            var topArea = new PixelRect(0, 48, 1920, 1032);
            var topAnchor = new TrayFlyoutAnchor(FullHd, topArea, Scaling: 1.0, Cursor: new PixelPoint(1750, 20), MarginPx: 12);
            flyout.SetAnchor(topAnchor);
            flyout.Place();
            UiHarness.Pump();
            AssertAnchored(flyout, topAnchor);
            var topMovesBefore = positionChanges;
            vm.IsSceneMode = true;
            UiHarness.Pump();
            AssertAnchored(flyout, topAnchor);
            Assert.Equal(topMovesBefore, positionChanges);

            // Left taskbar (high-DPI 1.5x): shrinking back to Solid re-anchors against left + bottom edges with 18px scaled margin.
            var bounds4k = new PixelRect(0, 0, 3840, 2160);
            var leftArea = new PixelRect(96, 0, 3744, 2160);
            var leftAnchor = new TrayFlyoutAnchor(bounds4k, leftArea, Scaling: 1.5, Cursor: new PixelPoint(40, 2000), MarginPx: 18);
            flyout.SetAnchor(leftAnchor);
            flyout.Place();
            UiHarness.Pump();
            AssertAnchored(flyout, leftAnchor);
            vm.IsSolidColorMode = true;
            UiHarness.Pump();
            AssertAnchored(flyout, leftAnchor);

            // Right taskbar: expanding to Scenes re-anchors against right + bottom edges.
            var rightArea = new PixelRect(0, 0, 1856, 1080);
            var rightAnchor = new TrayFlyoutAnchor(FullHd, rightArea, Scaling: 1.0, Cursor: new PixelPoint(1890, 1050), MarginPx: 12);
            flyout.SetAnchor(rightAnchor);
            flyout.Place();
            UiHarness.Pump();
            AssertAnchored(flyout, rightAnchor);
            vm.IsSceneMode = true;
            UiHarness.Pump();
            AssertAnchored(flyout, rightAnchor);

            // Hidden window guard: changing mode/content while hidden must not move the window.
            flyout.HideFlyout();
            UiHarness.Pump();
            var hiddenPos = flyout.Position;
            var hiddenMovesBefore = positionChanges;
            vm.IsScreenSyncMode = true;
            UiHarness.Pump();
            Assert.Equal(hiddenPos, flyout.Position);
            Assert.Equal(hiddenMovesBefore, positionChanges);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    private static void AssertAnchored(TrayFlyoutWindow flyout, TrayFlyoutAnchor anchor)
    {
        var size = flyout.FrameSize is { Width: > 0, Height: > 0 } frame ? frame : flyout.Bounds.Size;
        var flyoutPx = TrayFlyoutPlacement.ToPixels(size, anchor.Scaling);
        var expected = TrayFlyoutPlacement.Compute(anchor.Bounds, anchor.WorkingArea, flyoutPx, anchor.Cursor, anchor.MarginPx);
        Assert.Equal(expected, flyout.Position);
        AssertInside(anchor.WorkingArea, flyout.Position, flyoutPx, anchor.MarginPx);
    }

    /// <summary>
    /// Calls the window platform's Deactivated callback, the one the OS focus change goes through, so the window's own
    /// Deactivated wiring is what hides it. The callback is internal to Avalonia, hence the reflection.
    /// </summary>
    private static void RaisePlatformDeactivated(Window window)
    {
        var impl = window.PlatformImpl;
        Assert.NotNull(impl);
        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var property = impl.GetType().GetInterfaces().Append(impl.GetType())
            .SelectMany(t => t.GetProperties(Flags))
            .FirstOrDefault(p => p.PropertyType == typeof(Action) && (p.Name == "Deactivated" || p.Name.EndsWith(".Deactivated", StringComparison.Ordinal)));
        Assert.NotNull(property);
        var callback = Assert.IsType<Action>(property.GetValue(impl));
        callback();
    }

    // ---- Placement -------------------------------------------------------------------------------------------------

    [Fact]
    public void Tray_click_right_after_the_flyout_hid_does_not_reopen_it()
    {
        // The click that took focus away (and so hid the flyout) arrives a moment later: it means "close".
        const long hiddenAt = 1_000_000;
        Assert.False(TrayFlyoutPlacement.ShouldReopen(hiddenAt, hiddenAt));
        Assert.False(TrayFlyoutPlacement.ShouldReopen(hiddenAt + 1, hiddenAt));
        Assert.False(TrayFlyoutPlacement.ShouldReopen(hiddenAt + TrayFlyoutPlacement.ReopenDebounceMs - 1, hiddenAt));
        Assert.True(TrayFlyoutPlacement.ShouldReopen(hiddenAt + TrayFlyoutPlacement.ReopenDebounceMs, hiddenAt));
        Assert.True(TrayFlyoutPlacement.ShouldReopen(hiddenAt + 10_000, hiddenAt));
        Assert.Equal(300, TrayFlyoutPlacement.ReopenDebounceMs);
    }

    [Fact]
    public void Flyout_is_placed_before_it_shows_with_the_best_known_size()
    {
        // Before its first layout pass there is no frame size: the designed size is used, capped to the room.
        Assert.Equal(TrayFlyoutPlacement.DesignSize, TrayFlyoutPlacement.EstimateSize(null, 2000));
        Assert.Equal(new Size(380, 500), TrayFlyoutPlacement.EstimateSize(null, 500));
        Assert.Equal(TrayFlyoutPlacement.DesignSize, TrayFlyoutPlacement.EstimateSize(new Size(0, 0), 2000));

        // Once it has been open, its last real size is used.
        Assert.Equal(new Size(382, 612), TrayFlyoutPlacement.EstimateSize(new Size(382, 612), 2000));
        Assert.Equal(new Size(382, 400), TrayFlyoutPlacement.EstimateSize(new Size(382, 612), 400));

        // DIPs become physical pixels at the screen's scaling (rounded up so it never overlaps the taskbar).
        Assert.Equal(new PixelSize(570, 990), TrayFlyoutPlacement.ToPixels(TrayFlyoutPlacement.DesignSize, 1.5));
        Assert.Equal(new PixelSize(475, 825), TrayFlyoutPlacement.ToPixels(TrayFlyoutPlacement.DesignSize, 1.25));

        // So the very first placement already sits above the notification area.
        var area = new PixelRect(0, 0, 1920, 1032);
        var size = TrayFlyoutPlacement.ToPixels(TrayFlyoutPlacement.EstimateSize(null, (1032 / 1.0) - 24), 1.0);
        var at = TrayFlyoutPlacement.Compute(FullHd, area, size, null, 12);
        Assert.Equal(new PixelPoint(1920 - 380 - 12, 1032 - 660 - 12), at);
    }

    private static readonly PixelRect FullHd = new(0, 0, 1920, 1080);
    private static readonly PixelSize Flyout = new(380, 660);

    [Fact]
    public void Placement_bottom_taskbar_opens_above_the_notification_area()
    {
        var area = new PixelRect(0, 0, 1920, 1032);
        var at = TrayFlyoutPlacement.Compute(FullHd, area, Flyout, null, 12);
        Assert.Equal(new PixelPoint(1920 - 380 - 12, 1032 - 660 - 12), at);
        AssertInside(area, at, Flyout, 12);

        // A click on a tray icon centres it above the icon, as far as the screen allows.
        at = TrayFlyoutPlacement.Compute(FullHd, area, Flyout, new PixelPoint(1000, 1060), 12);
        Assert.Equal(new PixelPoint(1000 - 190, 1032 - 660 - 12), at);
        at = TrayFlyoutPlacement.Compute(FullHd, area, Flyout, new PixelPoint(1900, 1060), 12);
        Assert.Equal(new PixelPoint(1920 - 380 - 12, 1032 - 660 - 12), at);
        AssertInside(area, at, Flyout, 12);
    }

    [Fact]
    public void Placement_top_left_and_right_taskbars()
    {
        var top = new PixelRect(0, 48, 1920, 1032);
        var at = TrayFlyoutPlacement.Compute(FullHd, top, Flyout, null, 12);
        Assert.Equal(new PixelPoint(1920 - 380 - 12, 48 + 12), at);
        AssertInside(top, at, Flyout, 12);

        var left = new PixelRect(64, 0, 1856, 1080);
        at = TrayFlyoutPlacement.Compute(FullHd, left, Flyout, new PixelPoint(30, 1050), 12);
        Assert.Equal(new PixelPoint(64 + 12, 1080 - 660 - 12), at);
        AssertInside(left, at, Flyout, 12);

        var right = new PixelRect(0, 0, 1856, 1080);
        at = TrayFlyoutPlacement.Compute(FullHd, right, Flyout, new PixelPoint(1890, 1050), 12);
        Assert.Equal(new PixelPoint(1856 - 380 - 12, 1080 - 660 - 12), at);
        AssertInside(right, at, Flyout, 12);
    }

    [Fact]
    public void Placement_auto_hidden_taskbar_goes_by_the_click_or_defaults_to_bottom_right()
    {
        var at = TrayFlyoutPlacement.Compute(FullHd, FullHd, Flyout, null, 12);
        Assert.Equal(new PixelPoint(1920 - 380 - 12, 1080 - 660 - 12), at);

        // The pointer is at the top edge: the taskbar slid in from the top.
        at = TrayFlyoutPlacement.Compute(FullHd, FullHd, Flyout, new PixelPoint(900, 3), 12);
        Assert.Equal(new PixelPoint(900 - 190, 12), at);
        AssertInside(FullHd, at, Flyout, 12);

        // The pointer is at the left edge.
        at = TrayFlyoutPlacement.Compute(FullHd, FullHd, Flyout, new PixelPoint(2, 700), 12);
        Assert.Equal(new PixelPoint(12, 1080 - 660 - 12), at);

        // A pointer on another screen is ignored.
        at = TrayFlyoutPlacement.Compute(FullHd, FullHd, Flyout, new PixelPoint(-500, 3), 12);
        Assert.Equal(new PixelPoint(1920 - 380 - 12, 1080 - 660 - 12), at);
    }

    [Fact]
    public void Placement_scales_with_the_screen_and_works_on_screens_left_of_the_primary()
    {
        // 4K at 150%: everything is in physical pixels, margin included.
        var bounds = new PixelRect(0, 0, 3840, 2160);
        var area = new PixelRect(0, 0, 3840, 2088);
        var size = new PixelSize(570, 990);
        var at = TrayFlyoutPlacement.Compute(bounds, area, size, null, 18);
        Assert.Equal(new PixelPoint(3840 - 570 - 18, 2088 - 990 - 18), at);
        AssertInside(area, at, size, 18);

        var secondBounds = new PixelRect(-1920, 0, 1920, 1080);
        var secondArea = new PixelRect(-1920, 0, 1920, 1040);
        at = TrayFlyoutPlacement.Compute(secondBounds, secondArea, Flyout, new PixelPoint(-1919, 1060), 12);
        Assert.Equal(new PixelPoint(-1920 + 12, 1040 - 660 - 12), at);
        AssertInside(secondArea, at, Flyout, 12);
    }

    [Fact]
    public void Placement_clamps_a_flyout_taller_than_the_screen_to_the_top()
    {
        var bounds = new PixelRect(0, 0, 1024, 640);
        var area = new PixelRect(0, 0, 1024, 600);
        var at = TrayFlyoutPlacement.Compute(bounds, area, new PixelSize(380, 700), null, 12);
        Assert.Equal(new PixelPoint(1024 - 380 - 12, 12), at);

        // Every combination stays inside the working area when it fits.
        foreach (var (b, a) in new[]
                 {
                     (FullHd, new PixelRect(0, 0, 1920, 1032)), (FullHd, new PixelRect(0, 48, 1920, 1032)),
                     (FullHd, new PixelRect(64, 0, 1856, 1080)), (FullHd, new PixelRect(0, 0, 1856, 1080)), (FullHd, FullHd),
                 })
        {
            foreach (var cursor in new PixelPoint?[] { null, new(0, 0), new(1919, 1079), new(960, 540), new(5000, 5000) })
            {
                AssertInside(a, TrayFlyoutPlacement.Compute(b, a, Flyout, cursor, 12), Flyout, 12);
            }
        }
    }

    private static (Window Window, TrayFlyoutView View, TrayFlyoutViewModel ViewModel) ShowFlyout(UiHarness ui)
    {
        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var view = new TrayFlyoutView { DataContext = vm };
        var window = new Window { Content = view, Width = 380, Height = 660 };
        window.Show();
        UiHarness.Pump();
        return (window, view, vm);
    }

    private static void AssertInside(PixelRect area, PixelPoint at, PixelSize size, int margin)
    {
        Assert.True(at.X >= area.X + margin && at.Y >= area.Y + margin, $"{at} is outside {area}");
        Assert.True(at.X + size.Width <= area.Right - margin && at.Y + size.Height <= area.Bottom - margin, $"{at} + {size} is outside {area}");
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));

    [AvaloniaFact]
    public async Task Non_default_active_scene_is_shown_in_tray_with_selected_state()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "cyberpunk";

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();

            var nonDefaultIds = new[] { "cyberpunk", "forest", "candlelight", "lavender", "ember", "rainbow" };
            foreach (var sceneId in nonDefaultIds)
            {
                ui.Main.AmbientPage.SelectScene(sceneId);
                Assert.True(await UiHarness.WaitUntilAsync(
                    () => ui.Main.IsAmbientActive && string.Equals(ui.Host.Config.Lighting.SceneId, sceneId, StringComparison.OrdinalIgnoreCase),
                    Timeout));
                UiHarness.Pump();

                Assert.Equal(LightingScenes.All.Count, vm.QuickScenes.Count);
                var pills = view.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("trayPill") && b.IsVisible)
                    .ToList();
                Assert.Equal(LightingScenes.All.Count, pills.Count);

                var activeScene = LightingScenes.Find(sceneId);
                var selectedPill = Assert.Single(pills, p => p.Classes.Contains("selected"));
                Assert.Contains(activeScene.Name, UiHarness.VisibleTexts(selectedPill));
            }

            ui.Main.AmbientPage.SelectScene("ocean");
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.SceneId == "ocean", Timeout));
            UiHarness.Pump();
            var restoredPills = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsVisible)
                .ToList();
            var oceanPill = Assert.Single(restoredPills, p => p.Classes.Contains("selected"));
            Assert.Contains("Ocean", UiHarness.VisibleTexts(oceanPill));
            Assert.False(ui.Host.Engine.PreviewFrames);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task All_scenes_link_hides_flyout_and_opens_ambient_scenes_tab()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "cyberpunk";

        await using var ui = UiHarness.Create(config);
        ui.Main.CurrentPage = AppPage.Sync;
        ui.Main.AmbientPage.IsSolidMode = true;
        ui.Main.IsWindowVisible = false;

        var events = new List<string>();
        var vm = new TrayFlyoutViewModel(ui.Main, () => events.Add("open"), () => events.Add("quit"));
        vm.IsSceneMode = true;
        vm.CloseRequested += () => events.Add("close");

        var view = new TrayFlyoutView { DataContext = vm };
        var window = new Window { Content = view, Width = 380, Height = 660 };
        window.Show();
        UiHarness.Pump();
        try
        {
            var allScenesButton = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("link") && UiHarness.VisibleTexts(b).Contains("More scene controls"));
            Assert.Same(vm.OpenAmbientCommand, allScenesButton.Command);

            allScenesButton.Command!.Execute(null);
            UiHarness.Pump();

            Assert.Equal(["close", "open"], events);
            Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
            Assert.True(ui.Main.AmbientPage.IsSceneMode);
            Assert.False(ui.Host.Engine.PreviewFrames);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Tray_light_toggles_use_mode_neutral_tooltips_and_accessible_names()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            var switches = view.GetVisualDescendants().OfType<ToggleSwitch>().ToList();
            Assert.Equal(ui.Main.Devices.Count, switches.Count);
            for (var i = 0; i < switches.Count; i++)
            {
                var tip = ToolTip.GetTip(switches[i]) as string;
                var name = AutomationProperties.GetName(switches[i]);
                Assert.Equal("Use or skip this light", tip);
                Assert.Equal($"Use {ui.Main.Devices[i].Title}", name);
                Assert.DoesNotContain("syncing", tip, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("syncing", name, StringComparison.OrdinalIgnoreCase);
            }

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Per_light_brightness_sliders_in_the_flyout_update_config_and_disable_when_light_is_off()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Brightness = 1.0;
        config.Devices[1].Brightness = 0.75;
        config.Devices[2].Brightness = 0.60;
        config.Devices[2].Enabled = false;

        await using var ui = UiHarness.Create(config);
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            var globalSlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            var deviceSliders = view.GetVisualDescendants().OfType<Slider>()
                .Where(s => s.Classes.Contains("inlineBrightness"))
                .ToList();
            Assert.Equal(ui.Main.Devices.Count, deviceSliders.Count);

            for (var i = 0; i < ui.Main.Devices.Count; i++)
            {
                var device = ui.Main.Devices[i];
                var slider = deviceSliders[i];
                Assert.Equal(0, slider.Minimum);
                Assert.Equal(100, slider.Maximum);
                Assert.Equal(device.BrightnessPercent, slider.Value);
                Assert.Equal($"Brightness for {device.Title}", AutomationProperties.GetName(slider));
            }

            // Disabled light's slider is disabled while preserving its saved percentage.
            Assert.True(deviceSliders[0].IsEffectivelyEnabled);
            Assert.True(deviceSliders[1].IsEffectivelyEnabled);
            Assert.False(deviceSliders[2].IsEffectivelyEnabled);
            Assert.Equal(60, deviceSliders[2].Value);
            Assert.Contains("60%", UiHarness.VisibleTexts(view));

            UiHarness.Screenshot(window, "tray-flyout-per-light-brightness");

            // Adjusting a per-light slider persists DeviceConfig.Brightness without changing global brightness or other lights.
            var globalBefore = globalSlider.Value;
            deviceSliders[1].Value = 42;
            UiHarness.Pump();

            Assert.Equal(42, ui.Main.Devices[1].BrightnessPercent);
            Assert.Equal(0.42, ui.Host.Config.Devices[1].Brightness, 3);
            Assert.Equal(1.0, ui.Host.Config.Devices[0].Brightness, 3);
            Assert.Equal(globalBefore, globalSlider.Value);

            ui.Main.FlushSave();
            var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
            Assert.Null(problem);
            Assert.Equal(0.42, saved.Devices[1].Brightness, 3);

            // Disabling a light disables its slider while keeping its saved value, and re-enabling restores it.
            ui.Main.Devices[1].Enabled = false;
            UiHarness.Pump();
            Assert.False(deviceSliders[1].IsEffectivelyEnabled);
            Assert.Equal(42, deviceSliders[1].Value);
            Assert.Equal(0.42, ui.Host.Config.Devices[1].Brightness, 3);

            ui.Main.Devices[1].Enabled = true;
            UiHarness.Pump();
            Assert.True(deviceSliders[1].IsEffectivelyEnabled);
            Assert.Equal(42, deviceSliders[1].Value);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Scenes_mode_at_150_percent_dpi_pins_header_and_footer_with_single_scroll_viewer()
    {
        var config = FiveLightConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "aurora";

        var handler = new UpdateUiTests.FakeReleaseHandler();
        await using var ui = UiHarness.Create(config, handler);
        await ui.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));

        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        vm.IsSceneMode = true;
        var flyout = new TrayFlyoutWindow { DataContext = vm };

        try
        {
            // 1920x1080 at 150% DPI scaling with a 72px taskbar leaves 1008px working height -> 648 DIP MaxHeight.
            var area = new PixelRect(0, 0, 1920, 1008);
            var anchor = new TrayFlyoutAnchor(FullHd, area, Scaling: 1.5, Cursor: new PixelPoint(1750, 1044), MarginPx: 18);
            flyout.MaxHeight = Math.Max(200, (area.Height / anchor.Scaling) - 24);
            Assert.Equal(648, flyout.MaxHeight, 3);
            flyout.SetAnchor(anchor);
            flyout.Place(TrayFlyoutPlacement.EstimateSize(null, flyout.MaxHeight));
            flyout.Show();
            UiHarness.Pump();

            Assert.True(flyout.Bounds.Height <= 648.5, $"Expected flyout height <= 648 DIPs, got {flyout.Bounds.Height:0.##}.");
            AssertAnchored(flyout, anchor);

            // Exactly one ScrollViewer in the entire TrayFlyoutWindow visual tree (no nested ScrollViewer).
            var scrollers = flyout.GetVisualDescendants().OfType<ScrollViewer>().ToList();
            var bodyScroller = Assert.Single(scrollers);
            Assert.Empty(bodyScroller.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(bodyScroller.Extent.Height > bodyScroller.Viewport.Height + 0.5,
                $"Expected body to scroll at 648 DIP cap (extent={bodyScroller.Extent.Height:0.##}, viewport={bodyScroller.Viewport.Height:0.##}).");

            // Header and footer separators turn on when content overflows.
            var headerBorder = flyout.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "HeaderBorder");
            var footerBorder = flyout.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FooterBorder");
            Assert.Contains("scrollable", headerBorder.Classes);
            Assert.Contains("scrollable", footerBorder.Classes);

            // Pinned header and pinned footer (including update banner, Open Sparkie, Quit) stay completely inside window bounds.
            var powerButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
            var colorStrip = flyout.GetVisualDescendants().OfType<ColorStrip>().Single();
            var restartButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Restart & update"));
            var openButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Open Sparkie"));
            var quitButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Quit"));

            AssertCompletelyInsideWindow(powerButton, flyout);
            AssertCompletelyInsideWindow(colorStrip, flyout);
            AssertCompletelyInsideWindow(restartButton, flyout);
            AssertCompletelyInsideWindow(openButton, flyout);
            AssertCompletelyInsideWindow(quitButton, flyout);

            // All 10 built-in scene pills remain rendered.
            var pills = flyout.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(LightingScenes.All.Count, pills.Count);

            UiHarness.Screenshot(flyout, "tray-flyout-150dpi-pinned-top");

            // Scrolling the single body keeps header and footer pinned at identical window coordinates.
            var powerTopBefore = powerButton.TranslatePoint(default, flyout)!.Value.Y;
            var openTopBefore = openButton.TranslatePoint(default, flyout)!.Value.Y;
            var maxOffset = Math.Max(0, bodyScroller.Extent.Height - bodyScroller.Viewport.Height);
            bodyScroller.Offset = new Vector(0, maxOffset);
            UiHarness.Pump();

            Assert.Equal(powerTopBefore, powerButton.TranslatePoint(default, flyout)!.Value.Y, 1);
            Assert.Equal(openTopBefore, openButton.TranslatePoint(default, flyout)!.Value.Y, 1);
            AssertCompletelyInsideWindow(restartButton, flyout);
            AssertCompletelyInsideWindow(openButton, flyout);
            AssertCompletelyInsideWindow(quitButton, flyout);

            UiHarness.Screenshot(flyout, "tray-flyout-150dpi-pinned-scrolled");
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
            vm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Hd_1366x768_overflow_and_compact_mode_shrink_cleanly_with_pinned_footer()
    {
        var config = FiveLightConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "sunset";

        var handler = new UpdateUiTests.FakeReleaseHandler();
        await using var ui = UiHarness.Create(config, handler);
        await ui.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));

        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        vm.IsSceneMode = true;
        var flyout = new TrayFlyoutWindow { DataContext = vm };

        try
        {
            // 1366x768 laptop at 100% scaling with 48px taskbar -> 720px working height -> 696 DIP MaxHeight.
            var bounds768 = new PixelRect(0, 0, 1366, 768);
            var area768 = new PixelRect(0, 0, 1366, 720);
            var anchor768 = new TrayFlyoutAnchor(bounds768, area768, Scaling: 1.0, Cursor: new PixelPoint(1260, 744), MarginPx: 12);
            flyout.MaxHeight = Math.Max(200, (area768.Height / anchor768.Scaling) - 24);
            Assert.Equal(696, flyout.MaxHeight, 3);
            flyout.SetAnchor(anchor768);
            flyout.Place(TrayFlyoutPlacement.EstimateSize(null, flyout.MaxHeight));
            flyout.Show();
            UiHarness.Pump();

            Assert.True(flyout.Bounds.Height <= 696.5, $"Expected flyout height <= 696 DIPs, got {flyout.Bounds.Height:0.##}.");
            AssertAnchored(flyout, anchor768);

            var bodyScroller = Assert.Single(flyout.GetVisualDescendants().OfType<ScrollViewer>());
            var restartButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Restart & update"));
            var openButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Open Sparkie"));
            var quitButton = flyout.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Quit"));
            AssertCompletelyInsideWindow(restartButton, flyout);
            AssertCompletelyInsideWindow(openButton, flyout);
            AssertCompletelyInsideWindow(quitButton, flyout);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
            vm.Dispose();
        }

        // Compact mode with two lights and no update banner: flyout shrinks below MaxHeight, hides scrollbar, and re-anchors.
        var compactConfig = UiTests.DemoConfig();
        compactConfig.Devices.RemoveAt(2);
        compactConfig.Lighting.Mode = LightingMode.SolidColor;

        await using var compactUi = UiHarness.Create(compactConfig);
        var compactVm = new TrayFlyoutViewModel(compactUi.Main, () => { }, () => { });
        compactVm.IsSolidColorMode = true;
        var compactFlyout = new TrayFlyoutWindow { DataContext = compactVm };

        try
        {
            var area150 = new PixelRect(0, 0, 1920, 1008);
            var anchor150 = new TrayFlyoutAnchor(FullHd, area150, Scaling: 1.5, Cursor: new PixelPoint(1750, 1044), MarginPx: 18);
            compactFlyout.MaxHeight = Math.Max(200, (area150.Height / anchor150.Scaling) - 24);
            compactFlyout.SetAnchor(anchor150);
            compactFlyout.Place(TrayFlyoutPlacement.EstimateSize(null, compactFlyout.MaxHeight));
            compactFlyout.Show();
            UiHarness.Pump();

            Assert.True(compactFlyout.Bounds.Height < compactFlyout.MaxHeight - 20,
                $"Expected compact flyout to shrink below MaxHeight ({compactFlyout.Bounds.Height:0.##} < {compactFlyout.MaxHeight:0.##}).");
            AssertAnchored(compactFlyout, anchor150);

            var bodyScroller = Assert.Single(compactFlyout.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(bodyScroller.Extent.Height <= bodyScroller.Viewport.Height + 0.5,
                $"Expected no scroll overflow in compact mode (extent={bodyScroller.Extent.Height:0.##}, viewport={bodyScroller.Viewport.Height:0.##}).");

            var footerBorder = compactFlyout.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FooterBorder");
            Assert.DoesNotContain("scrollable", footerBorder.Classes);

            UiHarness.Screenshot(compactFlyout, "tray-flyout-compact-solid");
            AssertNoBindingErrors(compactUi);
        }
        finally
        {
            compactFlyout.AllowClose = true;
            compactFlyout.Close();
            compactVm.Dispose();
        }
    }

    private static AppConfig FiveLightConfig()
    {
        var config = UiTests.DemoConfig();
        config.Devices.Add(new DeviceConfig
        {
            Name = "Monitor Left",
            Sku = "H6056",
            Transport = TransportKind.Lan,
            Address = "192.168.1.24",
            SegmentCount = 6,
            Brightness = 0.80,
        });
        config.Devices.Add(new DeviceConfig
        {
            Name = "Monitor Right",
            Sku = "H6056",
            Transport = TransportKind.Lan,
            Address = "192.168.1.25",
            SegmentCount = 6,
            Brightness = 0.80,
        });
        return config;
    }

    private static void AssertCompletelyInsideWindow(Visual control, Window window)
    {
        Assert.True(control.IsEffectivelyVisible, $"Expected {control} to be visible.");
        var topLeft = control.TranslatePoint(new Point(0, 0), window);
        var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), window);
        Assert.NotNull(topLeft);
        Assert.NotNull(bottomRight);
        Assert.True(topLeft.Value.X >= -0.5 && topLeft.Value.Y >= -0.5,
            $"Control {control} top-left {topLeft.Value} is outside window bounds {window.Bounds}.");
        Assert.True(bottomRight.Value.X <= window.Bounds.Width + 0.5 && bottomRight.Value.Y <= window.Bounds.Height + 0.5,
            $"Control {control} bottom-right {bottomRight.Value} is outside window bounds {window.Bounds}.");
    }

    [AvaloniaFact]
    public async Task All_overridden_lights_drive_tray_mode_power_label_and_ambient_brightness()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.ScreenSync;
        config.Color.Brightness = 0.90;
        config.Lighting.Brightness = 0.55;

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

            // Override every enabled light to SolidColor while global Host.Config.Lighting.Mode stays ScreenSync.
            foreach (var device in ui.Main.Devices)
            {
                device.SetLightingOverride(new LightingSettings
                {
                    Mode = LightingMode.SolidColor,
                    SolidColor = new Rgb(255, 180, 90),
                    Brightness = 0.55,
                });
            }

            UiHarness.Pump();

            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.False(vm.IsMixedMode);
            Assert.False(vm.IsScreenSyncMode);
            Assert.True(vm.IsSolidColorMode);
            Assert.False(vm.IsSceneMode);
            Assert.Equal("Ambient on", vm.PowerButtonText);

            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            Assert.Equal(55, vm.BrightnessPercent);
            Assert.Equal(55, slider.Value);

            slider.Value = 40;
            UiHarness.Pump();
            Assert.Equal(0.40, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.90, ui.Host.Config.Color.Brightness, 3);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Tray_swatches_scenes_and_brightness_update_global_lighting_even_when_ambient_page_targets_one_light()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Lighting.Brightness = 0.70;
        config.Lighting.SolidColor = new Rgb(255, 255, 255);

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            // Target only Desk Lamp on the Ambient page.
            var deskTarget = ui.Main.AmbientPage.Targets.Single(t => ReferenceEquals(t.Device, ui.Main.Devices[2]));
            ui.Main.AmbientPage.SelectedTarget = deskTarget;
            UiHarness.Pump();
            Assert.True(ui.Main.AmbientPage.HasIndividualTarget);

            // 1. Clicking a tray swatch updates global lighting across all lights (not just Desk Lamp).
            var warmWhite = vm.QuickSwatches.Single(s => s.Name == "Warm White");
            warmWhite.SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
            UiHarness.Pump();

            Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
            Assert.Equal(warmWhite.Rgb, ui.Host.Config.Lighting.SolidColor);
            Assert.Equal(2700, ui.Host.Config.Lighting.SolidKelvin);
            Assert.All(ui.Main.Devices, d => Assert.Null(d.Model.LightingOverride));
            Assert.True(warmWhite.IsSelected);

            // A colour swatch leaves native-white mode, otherwise the lights would stay white.
            var coral = vm.QuickSwatches.Single(s => s.Name == "Coral");
            coral.SelectCommand.Execute(null);
            Assert.Null(ui.Host.Config.Lighting.SolidKelvin);
            Assert.True(coral.IsSelected);
            Assert.False(warmWhite.IsSelected);
            warmWhite.SelectCommand.Execute(null);

            // 2. Adjusting tray brightness updates global Lighting.Brightness without creating a Desk Lamp override.
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            slider.Value = 48;
            UiHarness.Pump();
            Assert.Equal(0.48, ui.Host.Config.Lighting.Brightness, 3);
            Assert.All(ui.Main.Devices, d => Assert.Null(d.Model.LightingOverride));

            // 3. Clicking a tray scene updates global Lighting.SceneId across all lights (not just Desk Lamp).
            var sunset = vm.QuickScenes.Single(s => s.Id == "sunset");
            sunset.SelectCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal("sunset", ui.Host.Config.Lighting.SceneId);
            Assert.All(ui.Main.Devices, d => Assert.Null(d.Model.LightingOverride));
            Assert.True(sunset.IsSelected);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Native_tray_toggle_from_idle_preserves_mode_and_per_light_overrides()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.ScreenSync;
        config.Devices[2].LightingOverride = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 160, 80),
            Brightness = 0.75,
        };

        await using var ui = UiHarness.Create(config);
        Assert.False(ui.Main.IsSyncing);
        Assert.NotNull(ui.Main.Devices[2].Model.LightingOverride);

        // Start from native tray menu while idle -> preserves per-light overrides and starts mixed lighting.
        await ui.Main.ToggleLightingCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
        UiHarness.Pump();

        Assert.True(ui.Main.IsMixedMode);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.NotNull(ui.Main.Devices[2].Model.LightingOverride);
        Assert.Equal(LightingMode.SolidColor, ui.Main.Devices[2].EffectiveLightingMode);

        // Stop and start again -> overrides remain intact.
        await ui.Main.ToggleLightingCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncing);
        Assert.NotNull(ui.Main.Devices[2].Model.LightingOverride);

        await ui.Main.ToggleLightingCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
        UiHarness.Pump();
        Assert.True(ui.Main.IsMixedMode);
        Assert.NotNull(ui.Main.Devices[2].Model.LightingOverride);

        await ui.Main.StopSyncAsync();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Interactive_override_badge_menu_switches_and_clears_overrides_without_hiding_tray_flyout()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Office";
        config.Devices[1].Room = "Office";
        config.Devices[2].Room = "Office";

        await using var ui = UiHarness.Create(config);
        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm };
        try
        {
            flyout.Show();
            flyout.Activate();
            UiHarness.Pump();

            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

            var desk = ui.Main.Devices[2];
            desk.SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.80,
            });
            UiHarness.Pump();

            // Room-grouped template renders an interactive override pill button with MenuFlyout.
            var badgeButton = flyout.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("overrideBadge") && b.IsEffectivelyVisible);
            Assert.Equal($"Lighting mode for {desk.Title}", AutomationProperties.GetName(badgeButton));
            var menuFlyout = Assert.IsType<MenuFlyout>(badgeButton.Flyout);

            // Opening the child MenuFlyout must prevent focus loss from hiding the parent TrayFlyoutWindow.
            menuFlyout.ShowAt(badgeButton);
            UiHarness.Pump();
            RaisePlatformDeactivated(flyout);
            UiHarness.Pump();
            Assert.True(flyout.IsVisible);

            // Switch Desk Lamp override from Solid to Scene via the menu item.
            var menuItems = menuFlyout.Items.OfType<MenuItem>().ToList();
            var sceneItem = menuItems.Single(m => Equals(m.Header, "Scene"));
            sceneItem.Command!.Execute(sceneItem.CommandParameter);
            UiHarness.Pump();
            Assert.Equal(LightingMode.Scene, desk.EffectiveLightingMode);
            Assert.True(desk.HasLightingOverride);

            // Clear override via "Follow shared mode" -> returns all lights to Live sync.
            var clearItem = menuItems.Single(m => Equals(m.Header, "Follow shared mode"));
            clearItem.Command!.Execute(clearItem.CommandParameter);
            UiHarness.Pump();
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm.IsScreenSyncMode);
            Assert.Equal("Sync on", vm.PowerButtonText);

            // Closing the child MenuFlyout restores normal deactivation hiding on TrayFlyoutWindow.
            menuFlyout.Hide();
            UiHarness.Pump();
            RaisePlatformDeactivated(flyout);
            UiHarness.Pump();
            Assert.False(flyout.IsVisible);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickScenes_is_stable_and_fires_no_PropertyChanged_on_ambient_changes_while_brightness_still_propagates()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Lighting.Brightness = 0.70;

        await using var ui = UiHarness.Create(config);
        using var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });

        var initialScenes = vm.QuickScenes;
        Assert.Equal(LightingScenes.All.Count, initialScenes.Count);

        var changedProperties = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        // Ambient brightness changes in Solid mode propagate BrightnessPercent without touching QuickScenes.
        ui.Main.AmbientPage.BrightnessPercent = 55;
        UiHarness.Pump();
        Assert.Same(initialScenes, vm.QuickScenes);
        Assert.DoesNotContain(nameof(TrayFlyoutViewModel.QuickScenes), changedProperties);
        Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessPercent), changedProperties);
        Assert.Equal(55, vm.BrightnessPercent);

        // Selecting a scene and changing brightness in Scene mode still propagates BrightnessPercent without changing QuickScenes.
        changedProperties.Clear();
        ui.Main.AmbientPage.SelectScene("cyberpunk");
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Main.IsAmbientActive && string.Equals(ui.Host.Config.Lighting.SceneId, "cyberpunk", StringComparison.OrdinalIgnoreCase),
            Timeout));
        UiHarness.Pump();

        Assert.Same(initialScenes, vm.QuickScenes);
        Assert.DoesNotContain(nameof(TrayFlyoutViewModel.QuickScenes), changedProperties);

        changedProperties.Clear();
        ui.Main.AmbientPage.BrightnessPercent = 80;
        UiHarness.Pump();

        Assert.Same(initialScenes, vm.QuickScenes);
        Assert.DoesNotContain(nameof(TrayFlyoutViewModel.QuickScenes), changedProperties);
        Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessPercent), changedProperties);
        Assert.Equal(80, vm.BrightnessPercent);
    }

    [AvaloniaFact]
    public async Task Mixed_mode_with_screen_sync_and_ambient_shows_dual_brightness_sliders_with_independent_targets()
    {
        var config = UiTests.DemoConfig();
        config.Color.Brightness = 0.85;
        config.Lighting.Brightness = 0.60;

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;
            UiHarness.Pump();

            var primarySlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            var ambientSlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "AmbientBrightnessSlider");

            // Uniform Live sync: single "Brightness" slider, ambient slider hidden.
            Assert.False(vm.ShowDualBrightnessSliders);
            Assert.Equal("Brightness", vm.BrightnessLabel);
            Assert.Equal("Brightness", AutomationProperties.GetName(primarySlider));
            Assert.Equal($"How bright the synced colours are {SliderReset.ResetHintSuffix}", ToolTip.GetTip(primarySlider));
            Assert.True(primarySlider.IsEffectivelyVisible);
            Assert.False(ambientSlider.IsEffectivelyVisible);

            // Start sync, then override Desk Lamp to Solid colour -> mixed mode shows both sliders.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));

            ui.Main.Devices[2].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.40,
            });
            UiHarness.Pump();

            Assert.True(vm.IsMixedMode);
            Assert.True(vm.ShowDualBrightnessSliders);
            Assert.Equal("Live sync brightness", vm.BrightnessLabel);
            Assert.True(primarySlider.IsEffectivelyVisible);
            Assert.True(ambientSlider.IsEffectivelyVisible);

            Assert.Equal("Live sync brightness", AutomationProperties.GetName(primarySlider));
            Assert.Equal("Ambient brightness", AutomationProperties.GetName(ambientSlider));
            Assert.Equal($"How bright the synced colours are {SliderReset.ResetHintSuffix}", ToolTip.GetTip(primarySlider));
            Assert.Equal($"How bright the ambient lighting is {SliderReset.ResetHintSuffix}", ToolTip.GetTip(ambientSlider));
            Assert.Equal(85, primarySlider.Value);
            Assert.Equal(40, ambientSlider.Value);

            var visibleTexts = UiHarness.VisibleTexts(view).ToList();
            Assert.Contains("Live sync brightness", visibleTexts);
            Assert.Contains("Ambient brightness", visibleTexts);
            Assert.Contains("85%", visibleTexts);
            Assert.Contains("40%", visibleTexts);

            UiHarness.Screenshot(window, "tray-flyout-mixed-dual-brightness");

            // Dragging Live sync brightness updates ColorSettings.Brightness only.
            primarySlider.Value = 72;
            UiHarness.Pump();
            Assert.Equal(0.72, ui.Host.Config.Color.Brightness, 3);
            Assert.Equal(0.60, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.40, ui.Main.Devices[2].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(72, vm.BrightnessPercent);
            Assert.Equal(40, vm.AmbientBrightnessPercent);

            // Setting Ambient brightness to match global LightingSettings.Brightness still updates a differing override.
            ambientSlider.Value = 60;
            UiHarness.Pump();
            Assert.Equal(0.60, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.60, ui.Main.Devices[2].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(60, vm.AmbientBrightnessPercent);

            // Dragging Ambient brightness updates both global LightingSettings.Brightness and the overridden light,
            // notifies AmbientPage even when targeting the overridden light, and leaves ColorSettings.Brightness unchanged.
            ui.Main.AmbientPage.SelectedTarget = ui.Main.AmbientPage.Targets.Single(t => ReferenceEquals(t.Device, ui.Main.Devices[2]));
            UiHarness.Pump();

            var ambientNotified = new List<string?>();
            ui.Main.AmbientPage.PropertyChanged += (_, e) => ambientNotified.Add(e.PropertyName);
            ambientSlider.Value = 35;
            UiHarness.Pump();

            Assert.Equal(0.35, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.35, ui.Main.Devices[2].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(0.72, ui.Host.Config.Color.Brightness, 3);
            Assert.Equal(35, ui.Main.AmbientPage.BrightnessPercent);
            Assert.Contains(nameof(AmbientPageViewModel.BrightnessPercent), ambientNotified);
            Assert.Equal(35, vm.AmbientBrightnessPercent);
            Assert.Equal(72, vm.BrightnessPercent);

            // External AmbientPage brightness update targeting the overridden light propagates to the tray's Ambient brightness slider.
            ui.Main.AmbientPage.BrightnessPercent = 50;
            UiHarness.Pump();
            Assert.Equal(0.50, ui.Main.Devices[2].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(50, vm.AmbientBrightnessPercent);
            Assert.Equal(50, ambientSlider.Value);
            Assert.Equal(72, primarySlider.Value);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Mixed_mode_with_solid_and_scenes_only_shows_single_ambient_brightness_slider()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Color.Brightness = 0.88;
        config.Lighting.Brightness = 0.65;
        config.Devices.Add(new DeviceConfig
        {
            Id = "disabled-ambient",
            Name = "Disabled Lamp",
            Enabled = false,
            Address = "192.168.1.90",
            LightingOverride = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 255, 255),
                Brightness = 0.10,
            },
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "blank-address-ambient",
            Name = "Unconfigured Lamp",
            Enabled = true,
            Address = "",
            LightingOverride = new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "aurora",
                Brightness = 0.95,
            },
        });

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            // Override one light to Scene at 35% while the other two active lights remain on Solid at 65%
            // -> mixed mode with zero screen sync lights and mean ambient brightness of (65 + 65 + 35) / 3 = 55%.
            ui.Main.Devices[2].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "aurora",
                Brightness = 0.35,
            });
            UiHarness.Pump();

            var primarySlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            var ambientSlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "AmbientBrightnessSlider");

            Assert.True(vm.IsMixedMode);
            Assert.False(vm.ShowDualBrightnessSliders);
            Assert.Equal("Ambient brightness", vm.BrightnessLabel);
            Assert.Equal("Ambient brightness", AutomationProperties.GetName(primarySlider));
            Assert.Equal($"How bright the ambient lighting is {SliderReset.ResetHintSuffix}", ToolTip.GetTip(primarySlider));
            Assert.True(primarySlider.IsEffectivelyVisible);
            Assert.False(ambientSlider.IsEffectivelyVisible);
            Assert.Equal(55, vm.BrightnessPercent);
            Assert.Equal(55, primarySlider.Value);
            Assert.Contains("Ambient brightness", UiHarness.VisibleTexts(view));
            Assert.DoesNotContain("Live sync brightness", UiHarness.VisibleTexts(view));

            primarySlider.Value = 44;
            UiHarness.Pump();
            Assert.Equal(0.44, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.44, ui.Main.Devices[2].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(0.10, ui.Main.Devices[3].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(0.95, ui.Main.Devices[4].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(0.88, ui.Host.Config.Color.Brightness, 3);
            Assert.False(ui.Main.IsSyncing);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Brightness_edits_while_stopped_persist_without_starting_lights_across_all_modes()
    {
        var config = UiTests.DemoConfig();
        config.Color.Brightness = 0.80;
        config.Lighting.Brightness = 0.80;
        config.Devices.Add(new DeviceConfig
        {
            Id = "disabled-lamp",
            Name = "Disabled Lamp",
            Enabled = false,
            Address = "192.168.1.99",
        });

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            var primarySlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            var ambientSlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "AmbientBrightnessSlider");

            // 1. Live sync (stopped)
            Assert.False(ui.Main.IsSyncing);
            primarySlider.Value = 52;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(0.52, ui.Host.Config.Color.Brightness, 3);

            // 2. Solid (stopped)
            vm.IsSolidColorMode = true;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            primarySlider.Value = 30;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(0.30, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(30, ui.Main.AmbientPage.BrightnessPercent);

            // 3. Scenes (stopped)
            vm.IsSceneMode = true;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            primarySlider.Value = 45;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(0.45, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(45, ui.Main.AmbientPage.BrightnessPercent);

            // 4. Mixed mode (stopped) — both sliders keep lights off and persist,
            // updating active ambient overrides while leaving ScreenSync overrides and disabled lights untouched.
            vm.IsScreenSyncMode = true;
            UiHarness.Pump();
            ui.Main.Devices[0].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.ScreenSync,
                Brightness = 0.77,
            });
            ui.Main.Devices[2].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.60,
            });
            ui.Main.Devices[3].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(120, 180, 255),
                Brightness = 0.90,
            });
            UiHarness.Pump();
            Assert.True(vm.ShowDualBrightnessSliders);
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(60, vm.AmbientBrightnessPercent);

            primarySlider.Value = 68;
            ambientSlider.Value = 25;
            UiHarness.Pump();
            Assert.False(ui.Main.IsSyncing);
            Assert.Equal(0.68, ui.Host.Config.Color.Brightness, 3);
            Assert.Equal(0.25, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(0.77, ui.Main.Devices[0].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(0.25, ui.Main.Devices[2].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(0.90, ui.Main.Devices[3].Model.LightingOverride!.Brightness, 3);
            Assert.Equal(25, ui.Main.AmbientPage.BrightnessPercent);

            ui.Main.FlushSave();
            var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
            Assert.Null(problem);
            Assert.Equal(0.68, saved.Color.Brightness, 3);
            Assert.Equal(0.25, saved.Lighting.Brightness, 3);
            Assert.Equal(0.77, saved.Devices[0].LightingOverride!.Brightness, 3);
            Assert.Equal(0.25, saved.Devices[2].LightingOverride!.Brightness, 3);
            Assert.Equal(0.90, saved.Devices[3].LightingOverride!.Brightness, 3);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Solid_mode_more_colour_controls_link_hides_flyout_and_opens_ambient_solid_tab()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.ScreenSync;
        foreach (var device in config.Devices)
        {
            device.LightingOverride = new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.70,
            };
        }

        await using var ui = UiHarness.Create(config);
        ui.Main.CurrentPage = AppPage.Sync;
        ui.Main.AmbientPage.IsSceneMode = true;
        ui.Main.IsWindowVisible = false;

        var events = new List<string>();
        var vm = new TrayFlyoutViewModel(ui.Main, () => events.Add("open"), () => events.Add("quit"));
        vm.CloseRequested += () => events.Add("close");
        var flyout = new TrayFlyoutWindow { DataContext = vm };
        try
        {
            flyout.Show();
            UiHarness.Pump();

            Assert.True(vm.IsSolidColorMode);
            Assert.True(ui.Main.AmbientPage.IsSceneMode);
            Assert.False(ui.Main.AmbientPage.IsSolidMode);

            var solidLink = flyout.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.Classes.Contains("link") && b.IsEffectivelyVisible && UiHarness.VisibleTexts(b).Contains("More colour controls"));
            Assert.Same(vm.OpenAmbientCommand, solidLink.Command);
            Assert.Equal(LightingMode.SolidColor, solidLink.CommandParameter);

            UiHarness.Screenshot(flyout, "tray-flyout-solid-link");

            solidLink.Command!.Execute(solidLink.CommandParameter);
            UiHarness.Pump();

            Assert.Equal(["close", "open"], events);
            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);
            Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
            Assert.True(ui.Main.AmbientPage.IsSolidMode);
            Assert.False(ui.Main.AmbientPage.IsSceneMode);
            Assert.False(ui.Host.Engine.PreviewFrames);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
            vm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Power_off_all_lights_stops_sync_and_sends_hardware_power_off_while_toggle_power_only_stops_sync()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            var powerOffButton = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "PowerOffAllLightsButton");
            Assert.Same(vm.PowerOffAllLightsCommand, powerOffButton.Command);
            Assert.Contains("Power off all lights", UiHarness.VisibleTexts(view));

            // Start sync, then stop via TogglePowerCommand -> must NOT send hardware power-off.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Main.IsSyncing, Timeout));
            Assert.DoesNotContain(false, ui.Light.TurnValues);
            Assert.DoesNotContain(ui.Bluetooth.Frames, f => f.SequenceEqual(Sparkie.Core.Protocol.GoveeBle.Power(false)));

            // Start sync again, then invoke PowerOffAllLightsCommand -> stops sync AND sends LAN + BLE hardware power-off.
            var framesBefore = ui.Light.RazerFrames.Count;
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Light.RazerFrames.Count > framesBefore, Timeout));

            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.False(ui.Main.IsSyncing);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Bluetooth.Frames.Any(f => f.SequenceEqual(Sparkie.Core.Protocol.GoveeBle.Power(false))),
                Timeout));
            // Enabled flags stay intact so starting sync again can power lights back on.
            Assert.True(ui.Main.Devices[0].Enabled);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Tray_per_light_power_off_disables_light_during_sync_and_sends_hardware_power_off()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            var lanDevice = ui.Main.Devices[0];
            var powerOffIcon = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("powerOffIcon") && ReferenceEquals(b.DataContext, lanDevice));
            Assert.Same(lanDevice.PowerOffCommand, powerOffIcon.Command);

            await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && !ui.Light.RazerFrames.IsEmpty, Timeout));

            await lanDevice.PowerOffCommand.ExecuteAsync(null);
            // Non-destructive session power-off preserves persisted Enabled while excluding the light for this session.
            Assert.True(lanDevice.Enabled);
            Assert.True(lanDevice.IsSessionPoweredOff);
            Assert.True(ui.Main.IsSyncing);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.TurnValues.Contains(false), Timeout));
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Power_off_all_lights_stops_active_tests_and_calibrations_before_hardware_power_off()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, _, vm) = ShowFlyout(ui);
        try
        {
            var lanDevice = ui.Main.Devices[0];
            var bleDevice = ui.Main.Devices[1];

            int LanPowerOffCount() => ui.Light.TurnValues.Count(v => !v);
            int BlePowerOffCount() => ui.Bluetooth.Frames.Count(f => f.SequenceEqual(Sparkie.Core.Protocol.GoveeBle.Power(false)));

            // 1. Standalone LAN test pattern.
            await ui.Main.RunTestAsync(lanDevice, TestPattern.Rainbow);
            Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Light.RazerFrames.IsEmpty, Timeout));
            Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);

            var lanOffBefore = LanPowerOffCount();
            var bleOffBefore = BlePowerOffCount();
            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.Null(ui.Main.TestingDevice);
            Assert.Null(ui.Host.Tests.Output);
            Assert.Null(ui.Host.Tests.DeviceId);
            Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

            // 2. Standalone BLE test pattern.
            var bleWritesBefore = ui.Bluetooth.Writes;
            await ui.Main.RunTestAsync(bleDevice, TestPattern.Red);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Bluetooth.Writes > bleWritesBefore, Timeout));
            Assert.Equal(bleDevice.Id, ui.Host.Tests.DeviceId);

            lanOffBefore = LanPowerOffCount();
            bleOffBefore = BlePowerOffCount();
            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.Null(ui.Main.TestingDevice);
            Assert.Null(ui.Host.Tests.Output);
            Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

            // 3. Segment finder on LAN light.
            ui.ShowPage(AppPage.Lights);
            ui.Main.LightsPage.SelectedDevice = lanDevice;
            UiHarness.Pump();
            await ui.Main.LightsPage.FindSegmentCountCommand.ExecuteAsync(null);
            Assert.NotNull(ui.Main.LightsPage.SegmentFinder);
            Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);

            lanOffBefore = LanPowerOffCount();
            bleOffBefore = BlePowerOffCount();
            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.Null(ui.Main.LightsPage.SegmentFinder);
            Assert.Null(ui.Main.TestingDevice);
            Assert.Null(ui.Host.Tests.Output);
            Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

            // 4. Segment calibration on LAN light.
            ui.ShowPage(AppPage.Layout);
            ui.Main.LayoutPage.SelectedDevice = lanDevice;
            UiHarness.Pump();
            await ui.Main.LayoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
            Assert.NotNull(ui.Main.LayoutPage.SegmentCalibration);
            Assert.Equal(lanDevice.Id, ui.Host.Tests.DeviceId);

            lanOffBefore = LanPowerOffCount();
            bleOffBefore = BlePowerOffCount();
            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.Null(ui.Main.LayoutPage.SegmentCalibration);
            Assert.Null(ui.Main.TestingDevice);
            Assert.Null(ui.Host.Tests.Output);
            Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

            // 5. Guided calibration on BLE light.
            ui.ShowPage(AppPage.Lights);
            ui.Main.LightsPage.SelectedDevice = bleDevice;
            UiHarness.Pump();
            bleWritesBefore = ui.Bluetooth.Writes;
            await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
            Assert.NotNull(ui.Main.LightsPage.Calibration);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Bluetooth.Writes > bleWritesBefore, Timeout));

            lanOffBefore = LanPowerOffCount();
            bleOffBefore = BlePowerOffCount();
            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.Null(ui.Main.LightsPage.Calibration);
            Assert.Null(ui.Main.TestingDevice);
            Assert.Null(ui.Host.Tests.Output);
            Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));

            // 6. Active sync test pattern clears cleanly without interrupting sync power-off.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
            await ui.Main.RunTestAsync(lanDevice, TestPattern.Red);
            Assert.Same(lanDevice, ui.Main.TestingDevice);
            Assert.Equal(TestPattern.Red, ui.Main.ActiveTestPattern);

            lanOffBefore = LanPowerOffCount();
            bleOffBefore = BlePowerOffCount();
            await vm.PowerOffAllLightsCommand.ExecuteAsync(null);
            Assert.False(ui.Main.IsSyncing);
            Assert.Null(ui.Main.TestingDevice);
            Assert.Null(ui.Main.ActiveTestPattern);
            Assert.True(lanDevice.Enabled);
            Assert.True(await UiHarness.WaitUntilAsync(() => LanPowerOffCount() > lanOffBefore, Timeout));
            Assert.True(await UiHarness.WaitUntilAsync(() => BlePowerOffCount() > bleOffBefore, Timeout));
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Gradient_mode_in_tray_shows_presets_updates_strip_and_deep_links_to_ambient_gradient_tab()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var openedMain = false;
        var vm = new TrayFlyoutViewModel(ui.Main, () => openedMain = true, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm };
        var closedByLink = false;
        vm.CloseRequested += () =>
        {
            closedByLink = true;
            flyout.Hide();
        };

        try
        {
            flyout.Show();
            UiHarness.Pump();
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;

            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

            var modeButtons = flyout.GetVisualDescendants().OfType<RadioButton>()
                .Where(r => r.GroupName == "TrayLightingMode").ToList();
            Assert.Equal(5, modeButtons.Count);
            var gradientBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Gradient"));

            // Switch to Gradient mode.
            gradientBtn.IsChecked = true;
            UiHarness.Pump();

            Assert.True(vm.IsGradientMode);
            Assert.Equal(LightingMode.Gradient, ui.Host.Config.Lighting.Mode);
            Assert.Equal("Ambient on", vm.PowerButtonText);
            Assert.Equal(LightingGradients.Presets.Count, vm.QuickGradients.Count);

            // All six built-in gradient presets are visible in the 2-column grid without clipping.
            var visibleTexts = UiHarness.VisibleTexts(flyout).ToList();
            foreach (var preset in LightingGradients.Presets)
            {
                Assert.Contains(preset.Name, visibleTexts);
            }

            // Selecting Aurora Mist updates the global gradient stops, highlights the pill, and updates the live strip.
            var aurora = vm.QuickGradients.Single(p => p.Id == "aurora-mist");
            aurora.SelectCommand.Execute(null);
            UiHarness.Pump();

            Assert.True(aurora.IsSelected);
            Assert.All(vm.QuickGradients.Where(p => p != aurora), p => Assert.False(p.IsSelected));
            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.TrayHeadline == "Ambient · 3 lights showing gradient"
                      && ui.Main.ScreenStripColors.Count > 1,
                Timeout),
                $"TrayHeadline: {ui.Main.TrayHeadline}, strip: {ui.Main.ScreenStripColors.Count}");

            // Verify 2x2 mode grid and gradient preset pills fit cleanly inside the 380px flyout.
            foreach (var btn in modeButtons)
            {
                AssertCompletelyInsideWindow(btn, flyout);
            }

            var presetButtons = flyout.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(6, presetButtons.Count);
            foreach (var pill in presetButtons)
            {
                AssertCompletelyInsideWindow(pill, flyout);
            }

            UiHarness.Screenshot(flyout, "tray-flyout-gradient");

            // Clicking "More gradient controls" hides the flyout and opens the main window on Ambient -> Gradient tab.
            var gradientLink = flyout.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("link")
                    && b.IsEffectivelyVisible
                    && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "More gradient controls"));
            Assert.Same(vm.OpenAmbientCommand, gradientLink.Command);
            Assert.Equal(LightingMode.Gradient, gradientLink.CommandParameter);

            gradientLink.Command!.Execute(gradientLink.CommandParameter);
            UiHarness.Pump();

            Assert.True(closedByLink);
            Assert.True(openedMain);
            Assert.False(flyout.IsVisible);
            Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
            Assert.True(ui.Main.AmbientPage.IsGradientMode);
            Assert.False(ui.Main.AmbientPage.IsSolidMode);
            Assert.False(ui.Main.AmbientPage.IsSceneMode);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
            vm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Tray_override_menu_includes_gradient_and_sets_per_light_gradient_override()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            var desk = ui.Main.Devices[2];
            desk.SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.80,
            });
            UiHarness.Pump();

            var badgeButton = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("overrideBadge") && b.IsEffectivelyVisible);
            var menuFlyout = Assert.IsType<MenuFlyout>(badgeButton.Flyout);
            menuFlyout.ShowAt(badgeButton);
            UiHarness.Pump();
            var menuItems = menuFlyout.Items.OfType<MenuItem>().ToList();

            var headers = menuItems.Select(m => m.Header?.ToString()).ToList();
            Assert.Contains("Screen sync", headers);
            Assert.Contains("Solid colour", headers);
            Assert.Contains("Gradient", headers);
            Assert.Contains("Scene", headers);

            var gradientItem = menuItems.Single(m => Equals(m.Header, "Gradient"));
            Assert.Equal(LightingMode.Gradient, gradientItem.CommandParameter);
            gradientItem.Command!.Execute(gradientItem.CommandParameter);
            menuFlyout.Hide();
            UiHarness.Pump();

            Assert.True(desk.HasLightingOverride);
            Assert.Equal(LightingMode.Gradient, desk.EffectiveLightingMode);
            Assert.True(vm.IsMixedMode);
            Assert.Contains("1 on Gradient", vm.MixedModeSummaryText);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Dragging_tray_ambient_brightness_debounces_engine_updates_skips_layer_rebuilds_and_updates_ambient_page()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, _, vm) = ShowFlyout(ui);
        try
        {
            ui.Main.AmbientPage.ColorSwatches[2].SelectCommand.Execute(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
            await Task.Delay(120);
            UiHarness.Pump();

            var ambientBrightnessNotifications = 0;
            ui.Main.AmbientPage.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AmbientPageViewModel.BrightnessPercent))
                {
                    ambientBrightnessNotifications++;
                }
            };

            var layersBefore = ui.Main.Preview.Layers;
            var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

            for (var pct = 21; pct <= 80; pct++)
            {
                vm.AmbientBrightnessPercent = pct;
            }

            Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
            Assert.Same(layersBefore, ui.Main.Preview.Layers);
            Assert.Equal(80.0, ui.Main.AmbientPage.BrightnessPercent);
            Assert.Equal(0.80, ui.Host.Config.Lighting.Brightness, 3);
            Assert.Equal(60, ambientBrightnessNotifications);
            Assert.True(ui.Main.HasPendingSave);

            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
            Assert.Equal(engineUpdatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);

            // When stopped: drag skips synchronous layer rebuilds and engine updates, then rebuilds static preview once after debounce.
            await ui.Main.StopSyncAsync();
            await Task.Delay(120);
            UiHarness.Pump();

            var layersStoppedBefore = ui.Main.Preview.Layers;
            var engineUpdatesStopped = ui.Host.Engine.ConfigUpdateCount;

            for (var pct = 75; pct >= 35; pct--)
            {
                vm.AmbientBrightnessPercent = pct;
            }

            Assert.Equal(engineUpdatesStopped, ui.Host.Engine.ConfigUpdateCount);
            Assert.Same(layersStoppedBefore, ui.Main.Preview.Layers);
            Assert.Equal(35.0, ui.Main.AmbientPage.BrightnessPercent);

            Assert.True(await UiHarness.WaitUntilAsync(() => !ReferenceEquals(layersStoppedBefore, ui.Main.Preview.Layers), Timeout));
            Assert.Equal(engineUpdatesStopped, ui.Host.Engine.ConfigUpdateCount);
            Assert.NotNull(ui.Main.Preview.Layers[0].LightingState);
            Assert.Equal(0.35f, ui.Main.Preview.Layers[0].LightingState!.Value.Brightness, 3);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Tray_override_clear_shows_inline_undo_banner_persists_across_reopen_and_restores_across_surfaces()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var desk = ui.Main.Devices[2];
        var tv = ui.Main.Devices[1];

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));

        // 1. Switching global mode via tray (Gradient) clears Desk Lamp override and shows inline undo banner.
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 180, 90),
            SolidKelvin = 2700,
            Brightness = 0.65,
        });
        UiHarness.Pump();

        var (window1, view1, vm1) = ShowFlyout(ui);
        try
        {
            var undoBar = view1.GetVisualDescendants().OfType<UndoBar>().Single(b => b.Name == "TrayClearedOverridesUndoBar");
            Assert.False(undoBar.IsVisible);

            vm1.IsGradientMode = true;
            UiHarness.Pump();

            Assert.Equal(LightingMode.Gradient, ui.Host.Config.Lighting.Mode);
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm1.IsOverrideUndoVisible);
            Assert.True(ui.Main.AmbientPage.IsOverrideUndoVisible);
            Assert.True(undoBar.IsVisible);
            Assert.Contains($"Cleared 1 custom override ({desk.Title}).", vm1.OverrideUndoText, StringComparison.Ordinal);

            var undoBtn = undoBar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "UndoBarActionButton");
            var dismissBtn = undoBar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "UndoBarDismissButton");
            AssertCompletelyInsideWindow(undoBar, window1);
            AssertCompletelyInsideWindow(undoBtn, window1);
            AssertCompletelyInsideWindow(dismissBtn, window1);

            UiHarness.Screenshot(window1, "tray-flyout-gradient-undo");
        }
        finally
        {
            window1.Close();
        }

        // 2. Reopening the tray flyout (new TrayFlyoutViewModel) preserves the undo banner; clicking Undo restores shared mode + override.
        var (window2, view2, vm2) = ShowFlyout(ui);
        try
        {
            Assert.True(vm2.IsOverrideUndoVisible);
            Assert.Contains($"Cleared 1 custom override ({desk.Title}).", vm2.OverrideUndoText, StringComparison.Ordinal);

            var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;
            vm2.UndoClearedOverridesCommand.Execute(null);
            UiHarness.Pump();

            Assert.False(vm2.IsOverrideUndoVisible);
            Assert.False(ui.Main.AmbientPage.IsOverrideUndoVisible);
            Assert.True(ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore);
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(desk.HasLightingOverride);
            Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
            Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
            Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);

            // 3. Quick swatch, quick gradient, quick scene, and Reset all all record undo snapshots.
            vm2.QuickSwatches[0].SelectCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm2.IsOverrideUndoVisible);
            // Undo from AmbientPageViewModel (cross-surface restore).
            ui.Main.AmbientPage.UndoClearedOverridesCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(vm2.IsOverrideUndoVisible);
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(desk.HasLightingOverride);

            vm2.QuickGradients[1].SelectCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm2.IsOverrideUndoVisible);
            vm2.UndoClearedOverridesCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(desk.HasLightingOverride);

            vm2.QuickScenes[0].SelectCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm2.IsOverrideUndoVisible);
            vm2.UndoClearedOverridesCommand.Execute(null);
            UiHarness.Pump();
            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(desk.HasLightingOverride);

            vm2.ResetAllOverridesCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(desk.HasLightingOverride);
            Assert.True(vm2.IsOverrideUndoVisible);

            // 4. Dismiss clears the snapshot.
            vm2.DismissOverrideUndoCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(vm2.IsOverrideUndoVisible);
            Assert.False(ui.Main.AmbientPage.IsOverrideUndoVisible);

            // 5. Manually creating a new per-light override clears an active undo snapshot.
            desk.SetLightingModeCommand.Execute(LightingMode.Gradient);
            UiHarness.Pump();
            vm2.ResetAllOverridesCommand.Execute(null);
            UiHarness.Pump();
            Assert.True(vm2.IsOverrideUndoVisible);

            tv.SetLightingModeCommand.Execute(LightingMode.SolidColor);
            UiHarness.Pump();
            Assert.False(vm2.IsOverrideUndoVisible);
            Assert.True(tv.HasLightingOverride);

            // 6. Removing snapshotted devices prunes/clears the active undo snapshot.
            vm2.ResetAllOverridesCommand.Execute(null);
            UiHarness.Pump();
            Assert.True(vm2.IsOverrideUndoVisible);

            await ui.Main.RemoveDeviceAsync(tv);
            UiHarness.Pump();
            Assert.False(vm2.IsOverrideUndoVisible);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window2.Close();
        }
    }

    [AvaloniaFact]
    public async Task Hidden_tray_flyout_ignores_sync_ticks_and_ambient_edits_then_catches_up_on_reopen()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.ScreenSync;
        config.Lighting.Brightness = 0.70;
        config.Lighting.SceneId = "aurora";
        config.Lighting.SolidColor = new Rgb(255, 118, 92);
        config.Lighting.SolidKelvin = null;

        await using var ui = UiHarness.Create(config);
        using var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm };

        try
        {
            // Attaching to an initially hidden TrayFlyoutWindow deactivates the view model.
            Assert.False(flyout.IsVisible);

            flyout.Show();
            UiHarness.Pump();
            Assert.True(flyout.IsVisible);
            Assert.True(ui.Main.IsTrayFlyoutVisible);

            // Hide the flyout; subsequent sync ticks and ambient slider edits must do zero work.
            flyout.HideFlyout();
            UiHarness.Pump();
            Assert.False(flyout.IsVisible);
            Assert.False(ui.Main.IsTrayFlyoutVisible);

            var updateSyncSummary = typeof(MainViewModel).GetMethod(
                "UpdateSyncSummary",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(updateSyncSummary);

            var refreshBefore = vm.RefreshSelectionsCount;
            var changedWhileHidden = new List<string?>();
            vm.PropertyChanged += OnVmPropertyChanged;
            try
            {
                // Repeated sync summary ticks while hidden.
                for (var i = 0; i < 10; i++)
                {
                    updateSyncSummary!.Invoke(ui.Main, null);
                }

                // Ambient brightness & scene speed edits while hidden.
                ui.Main.AmbientPage.BrightnessPercent = 45;
                ui.Main.AmbientPage.SceneSpeedPercent = 160;
                ui.Main.SettingsPage.BrightnessPercent = 65;

                // Mode, swatch, and scene edits while hidden.
                await ui.Main.SetLightingModeAsync(LightingMode.SolidColor, startIfStopped: true);
                Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
                var warmWhite = LightingScenes.WhiteSwatches.Single(s => s.Name == "Warm White");
                ui.Main.AmbientPage.SelectSwatch(warmWhite);
                UiHarness.Pump();

                for (var i = 0; i < 5; i++)
                {
                    updateSyncSummary!.Invoke(ui.Main, null);
                }

                Assert.Equal(refreshBefore, vm.RefreshSelectionsCount);
                Assert.Empty(changedWhileHidden);
            }
            finally
            {
                vm.PropertyChanged -= OnVmPropertyChanged;
            }

            // Reopening the flyout performs a catch-up refresh so every bound control matches latest state.
            flyout.Show();
            UiHarness.Pump();
            Assert.True(flyout.IsVisible);
            Assert.True(vm.RefreshSelectionsCount > refreshBefore);
            Assert.True(vm.IsSolidColorMode);
            Assert.Equal("Ambient on", vm.PowerButtonText);
            Assert.Equal(45, vm.BrightnessPercent);
            Assert.Equal(45, vm.AmbientBrightnessPercent);
            Assert.True(vm.QuickSwatches.Single(s => s.Name == "Warm White").IsSelected);
            Assert.Equal(1, vm.QuickSwatches.Count(s => s.IsSelected));

            // Hide again, switch to Scene mode with a different scene and brightness, then reopen.
            flyout.HideFlyout();
            UiHarness.Pump();
            var refreshBeforeScene = vm.RefreshSelectionsCount;
            changedWhileHidden.Clear();
            vm.PropertyChanged += OnVmPropertyChanged;
            try
            {
                ui.Main.AmbientPage.SelectScene("cyberpunk");
                Assert.True(await UiHarness.WaitUntilAsync(
                    () => ui.Main.IsAmbientActive && string.Equals(ui.Host.Config.Lighting.SceneId, "cyberpunk", StringComparison.OrdinalIgnoreCase),
                    Timeout));
                ui.Main.AmbientPage.BrightnessPercent = 82;
                updateSyncSummary!.Invoke(ui.Main, null);
                UiHarness.Pump();

                Assert.Equal(refreshBeforeScene, vm.RefreshSelectionsCount);
                Assert.Empty(changedWhileHidden);
            }
            finally
            {
                vm.PropertyChanged -= OnVmPropertyChanged;
            }

            flyout.Show();
            UiHarness.Pump();
            Assert.True(vm.IsSceneMode);
            Assert.Equal("Ambient on", vm.PowerButtonText);
            Assert.Equal(82, vm.BrightnessPercent);
            Assert.Equal(82, vm.AmbientBrightnessPercent);
            Assert.True(vm.QuickScenes.Single(s => s.Id == "cyberpunk").IsSelected);
            Assert.Equal(1, vm.QuickScenes.Count(s => s.IsSelected));

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);

            void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
                changedWhileHidden.Add(e.PropertyName);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    [AvaloniaFact]
    public async Task Visible_tray_flyout_filters_ambient_slider_edits_without_refreshing_selections()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "aurora";
        config.Lighting.Brightness = 0.60;
        config.Lighting.SceneSpeed = 1.0;

        await using var ui = UiHarness.Create(config);
        using var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm };

        try
        {
            await ui.Main.StartSyncAsync();
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));

            flyout.Show();
            UiHarness.Pump();
            Assert.True(flyout.IsVisible);

            var changedProperties = new List<string?>();
            vm.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

            // Brightness slider edit propagates brightness properties with 0 RefreshSelections calls.
            var refreshBeforeBrightness = vm.RefreshSelectionsCount;
            ui.Main.AmbientPage.BrightnessPercent = 75;

            Assert.Equal(refreshBeforeBrightness, vm.RefreshSelectionsCount);
            Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessPercent), changedProperties);
            Assert.Contains(nameof(TrayFlyoutViewModel.AmbientBrightnessPercent), changedProperties);
            Assert.Equal(75, vm.BrightnessPercent);
            Assert.Equal(75, vm.AmbientBrightnessPercent);

            // SceneSpeedPercent edit triggers 0 RefreshSelections calls and 0 tray property notifications.
            changedProperties.Clear();
            var refreshBeforeSpeed = vm.RefreshSelectionsCount;
            ui.Main.AmbientPage.SceneSpeedPercent = 140;

            Assert.Equal(refreshBeforeSpeed, vm.RefreshSelectionsCount);
            Assert.Empty(changedProperties);

            // Live scene selection change still triggers RefreshSelections and updates highlight immediately.
            var refreshBeforeScene = vm.RefreshSelectionsCount;
            ui.Main.AmbientPage.SelectScene("sunset");
            Assert.True(await UiHarness.WaitUntilAsync(
                () => string.Equals(ui.Host.Config.Lighting.SceneId, "sunset", StringComparison.OrdinalIgnoreCase),
                Timeout));
            UiHarness.Pump();

            Assert.True(vm.RefreshSelectionsCount > refreshBeforeScene);
            Assert.True(vm.QuickScenes.Single(s => s.Id == "sunset").IsSelected);

            await ui.Main.StopSyncAsync();
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(25)]
    public async Task RefreshSelections_allocates_zero_bytes_across_modes_and_light_counts(int lightCount)
    {
        var config = new AppConfig();
        for (var i = 0; i < lightCount; i++)
        {
            config.Devices.Add(new DeviceConfig
            {
                Id = $"light-{i}",
                Name = $"Light {i}",
                Sku = "H6056",
                Transport = TransportKind.Lan,
                Address = $"192.168.1.{10 + i}",
                Enabled = true,
            });
        }

        await using var ui = UiHarness.Create(config);
        using var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });

        foreach (var mode in new[] { LightingMode.ScreenSync, LightingMode.SolidColor, LightingMode.Gradient, LightingMode.Scene, LightingMode.HardwareMetric })
        {
            config.Lighting.Mode = mode;
            config.Lighting.SolidColor = new Rgb(255, 118, 92);
            config.Lighting.SolidKelvin = null;
            config.Lighting.SceneId = "cyberpunk";

            // Warm up JIT and settle selection state before measuring steady-state allocations.
            vm.RefreshSelections();
            vm.RefreshSelections();

            var before = GC.GetAllocatedBytesForCurrentThread();
            vm.RefreshSelections();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0, allocated);
        }
    }

    [AvaloniaFact]
    public async Task Hardware_mode_in_tray_shows_live_telemetry_switches_sensors_routes_to_ambient_and_pauses_when_hidden()
    {
        var telemetry = new FakeTrayHardwareTelemetryProvider(gpuTempSupported: true);
        telemetry.Publish(new HardwareTelemetrySnapshot(
            GpuTemperatureC: 64.0,
            GpuLoadPercent: 58.0,
            CpuLoadPercent: 32.0,
            VramUsagePercent: 47.0,
            RamUsagePercent: 61.0,
            TimestampUtc: DateTimeOffset.UtcNow,
            GpuTemperatureSource: "NVIDIA NVML"));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        var openWindowCalls = 0;
        var vm = new TrayFlyoutViewModel(ui.Main, () => openWindowCalls++, () => { });
        var view = new TrayFlyoutView { DataContext = vm };
        var flyout = new TrayFlyoutWindow { DataContext = vm, Content = view };
        try
        {
            flyout.Show();
            UiHarness.Pump();
            ui.Main.IsWindowVisible = false;
            ui.Main.IsTrayFlyoutVisible = true;

            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

            var modeButtons = flyout.GetVisualDescendants().OfType<RadioButton>()
                .Where(r => r.GroupName == "TrayLightingMode").ToList();
            Assert.Equal(5, modeButtons.Count);
            var hardwareBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Hardware"));

            // Switch all lights to Hardware mode from the tray switcher.
            hardwareBtn.IsChecked = true;
            UiHarness.Pump();

            Assert.True(vm.IsHardwareMetricMode);
            Assert.True(hardwareBtn.IsChecked);
            Assert.Equal(LightingMode.HardwareMetric, ui.Host.Config.Lighting.Mode);
            Assert.Equal("Ambient on", vm.PowerButtonText);
            Assert.Equal("GPU Temperature", vm.HardwareMetricDisplayName);
            Assert.Equal("64°C", vm.HardwareLiveValueText);
            Assert.True(vm.IsHardwareSensorLive);
            Assert.Equal("Live", vm.HardwareLiveStatusText);
            Assert.NotEqual(Avalonia.Media.Brushes.Transparent, vm.HardwareLiveSwatchBrush);

            var panel = view.FindControl<StackPanel>("TrayHardwarePanel");
            Assert.NotNull(panel);
            Assert.True(panel.IsVisible);

            var visibleTexts = UiHarness.VisibleTexts(view).ToList();
            foreach (var expected in new[] { "Hardware", "GPU Temperature", "64°C", "Live", "GPU temp", "GPU load", "CPU load", "VRAM", "RAM", "More hardware controls" })
            {
                Assert.Contains(expected, visibleTexts);
            }

            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.TrayHeadline == "Ambient · 3 lights tracking GPU Temperature", Timeout),
                $"TrayHeadline: {ui.Main.TrayHeadline}");
            UiHarness.Pump();
            UiHarness.Screenshot(flyout, "tray-flyout-hardware");

            // Click CPU load quick sensor pill: active sensor updates immediately.
            var cpuPill = vm.QuickHardwareMetrics.Single(m => m.Metric == HardwareMetricKind.CpuLoad);
            cpuPill.SelectCommand.Execute(null);
            UiHarness.Pump();

            Assert.Equal(HardwareMetricKind.CpuLoad, ui.Host.Config.Lighting.HardwareMetric.Metric);
            Assert.True(cpuPill.IsSelected);
            Assert.Equal("CPU Load", vm.HardwareMetricDisplayName);
            Assert.Equal("32%", vm.HardwareLiveValueText);
            Assert.True(await UiHarness.WaitUntilAsync(
                () => ui.Main.TrayHeadline == "Ambient · 3 lights tracking CPU Load"
                      && ui.Main.SyncHeadline == "Ambient · 3 lights tracking CPU Load", Timeout),
                $"TrayHeadline: {ui.Main.TrayHeadline}");

            // Pause telemetry updates while flyout is hidden (SetActive(false)).
            var updatesBeforeHide = vm.TelemetryUpdatesAppliedCount;
            flyout.HideFlyout();
            UiHarness.Pump();

            telemetry.Publish(new HardwareTelemetrySnapshot(70, 81, 79, 55, 64, DateTimeOffset.UtcNow, "NVIDIA NVML"));
            UiHarness.Pump();
            Assert.Equal(updatesBeforeHide, vm.TelemetryUpdatesAppliedCount);
            Assert.Equal("32%", vm.HardwareLiveValueText);

            // Re-opening refreshes to latest snapshot and resumes live telemetry updates.
            flyout.Show();
            UiHarness.Pump();
            Assert.Equal("79%", vm.HardwareLiveValueText);

            telemetry.Publish(new HardwareTelemetrySnapshot(71, 82, 83, 55, 64, DateTimeOffset.UtcNow, "NVIDIA NVML"));
            Assert.True(await UiHarness.WaitUntilAsync(() => vm.HardwareLiveValueText == "83%", Timeout));
            Assert.True(vm.TelemetryUpdatesAppliedCount > updatesBeforeHide);

            // Per-light override menu in TrayDeviceRowTemplate includes Hardware and sets LightingMode.HardwareMetric.
            await ui.Main.SetLightingModeAsync(LightingMode.ScreenSync, startIfStopped: false, clearOverrides: true);
            UiHarness.Pump();
            var targetDevice = ui.Main.Devices[0];
            targetDevice.SetLightingModeOverride(LightingMode.SolidColor);
            UiHarness.Pump();

            var overrideBadge = view.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("overrideBadge") && ReferenceEquals(b.DataContext, targetDevice));
            var menuFlyout = Assert.IsType<MenuFlyout>(overrideBadge.Flyout);
            menuFlyout.ShowAt(overrideBadge);
            UiHarness.Pump();
            var hardwareMenuItem = menuFlyout.Items.OfType<MenuItem>().Single(mi => Equals(mi.Header, "Hardware"));
            Assert.Equal(LightingMode.HardwareMetric, hardwareMenuItem.CommandParameter);
            hardwareMenuItem.Command!.Execute(hardwareMenuItem.CommandParameter);
            menuFlyout.Hide();
            UiHarness.Pump();

            Assert.Equal(LightingMode.HardwareMetric, targetDevice.EffectiveLightingMode);
            Assert.True(targetDevice.HasLightingOverride);

            // Clicking "More hardware controls" hides the flyout and opens Ambient directly on the Hardware tab.
            var moreBtn = view.FindControl<Button>("TrayMoreHardwareControlsButton");
            Assert.NotNull(moreBtn);
            moreBtn.Command!.Execute(moreBtn.CommandParameter);
            UiHarness.Pump();

            Assert.False(flyout.IsVisible);
            Assert.Equal(1, openWindowCalls);
            Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
            Assert.True(ui.Main.AmbientPage.IsHardwareMode);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            flyout.AllowClose = true;
            flyout.Close();
            vm.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Hardware_mode_in_tray_marks_unavailable_sensor_pills_disabled()
    {
        var telemetry = new FakeTrayHardwareTelemetryProvider(
            gpuTempSupported: false,
            gpuTempUnavailableReason: "GPU temperature unavailable on this adapter.");
        telemetry.Publish(new HardwareTelemetrySnapshot(
            GpuTemperatureC: null,
            GpuLoadPercent: 45.0,
            CpuLoadPercent: 28.0,
            VramUsagePercent: 39.0,
            RamUsagePercent: 52.0,
            TimestampUtc: DateTimeOffset.UtcNow));

        await using var ui = UiHarness.Create(UiTests.DemoConfig(), telemetryProvider: telemetry);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            vm.IsHardwareMetricMode = true;
            UiHarness.Pump();

            // Falls back to CPU Load because GPU temperature is unsupported.
            Assert.Equal(HardwareMetricKind.CpuLoad, ui.Host.Config.Lighting.HardwareMetric.Metric);
            Assert.Equal("28%", vm.HardwareLiveValueText);

            var gpuTempOption = vm.QuickHardwareMetrics.Single(m => m.Metric == HardwareMetricKind.GpuTemperature);
            Assert.False(gpuTempOption.IsAvailable);
            Assert.False(gpuTempOption.SelectCommand.CanExecute(null));

            var metricsList = view.FindControl<ItemsControl>("TrayHardwareMetricsList");
            Assert.NotNull(metricsList);
            var gpuTempButton = metricsList.GetVisualDescendants().OfType<Button>()
                .Single(b => ReferenceEquals(b.DataContext, gpuTempOption));
            Assert.False(gpuTempButton.IsEnabled);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    private sealed class FakeTrayHardwareTelemetryProvider(
        bool gpuTempSupported,
        string? gpuTempUnavailableReason = null) : IHardwareTelemetryProvider
    {
        private volatile HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;

        public HardwareTelemetrySnapshot Current => _current;

        public event Action<HardwareTelemetrySnapshot>? Updated;

        public bool IsMetricSupported(HardwareMetricKind metric) =>
            metric != HardwareMetricKind.GpuTemperature || gpuTempSupported;

        public string? GetUnavailableReason(HardwareMetricKind metric) =>
            metric == HardwareMetricKind.GpuTemperature && !gpuTempSupported
                ? gpuTempUnavailableReason ?? "GPU temperature unavailable."
                : null;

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

internal static class TrayFlyoutWindowTestExtensions
{
    /// <summary>The flyout uses an opaque background with the system border, not transparency-based rounding.</summary>
    public static bool UsesTransparency(this TrayFlyoutWindow window) =>
        window.Background is null
        || (window.Background is Avalonia.Media.ISolidColorBrush brush && brush.Color.A < 255)
        || window.TransparencyLevelHint.Any(l => l == WindowTransparencyLevel.Transparent);
}

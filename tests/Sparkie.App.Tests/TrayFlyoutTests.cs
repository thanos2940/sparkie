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
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>The quick-controls flyout that opens from the tray icon, and where it is placed on screen.</summary>
public sealed class TrayFlyoutTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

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
            ui.Screenshot(window, "tray-flyout-idle");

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
            ui.Screenshot(window, "tray-flyout-on");

            // All mode: one colour, the screen's average.
            ui.Main.SettingsPage.IsAllMode = true;
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.ScreenStripColors.Count == 1, Timeout));
            Assert.False(ui.Host.Engine.PreviewFrames);
            ui.Screenshot(window, "tray-flyout-on-all");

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

            ui.Screenshot(window, "tray-flyout-ambient");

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
            Assert.Equal(3, modeButtons.Count);
            var liveSyncBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Live sync"));
            var solidBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Solid"));
            var scenesBtn = modeButtons.Single(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Scenes"));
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
            ui.Screenshot(window, "tray-flyout-solid");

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
            ui.Screenshot(window, "tray-flyout-scene-aurora");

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
    public async Task Selecting_scenes_in_tray_while_idle_syncs_ambient_tab_and_starts_scene_on_brightness_drag()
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

            // Dragging tray brightness slider starts LightingMode.Scene (not SolidColor) at the chosen brightness.
            var slider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            slider.Value = 64;
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Main.IsAmbientActive, Timeout),
                $"Headline: {ui.Main.TrayHeadline}");
            UiHarness.Pump();

            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.Equal(0.64, ui.Host.Config.Lighting.Brightness, 3);
            Assert.True(vm.IsSceneMode);
            Assert.True(ui.Main.AmbientPage.IsSceneMode);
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
            Assert.Equal("Mixed mode · 1 custom light", vm.MixedModeNoticeText);
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Main.TrayHeadline == "Mixed · 2 lights syncing · 1 ambient", Timeout),
                "TrayHeadline: " + ui.Main.TrayHeadline);
            Assert.Contains("Solid", UiHarness.VisibleTexts(view));
            Assert.False(ui.Host.Engine.PreviewFrames);
            ui.Screenshot(window, "tray-flyout-mixed");

            // Picking a global mode button ("Scenes") clears per-light overrides and applies uniformly.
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
            ui.Screenshot(flyout, "tray-flyout-window");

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
    public async Task Scenes_mode_caps_quick_scenes_to_four_promotes_active_scene_and_opens_ambient_scenes_tab()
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

            // QuickScenes is capped to 4 pills and promotes the active scene (Cyberpunk) into the fourth slot.
            Assert.Equal(4, vm.QuickScenes.Count);
            Assert.Equal(["aurora", "sunset", "fireplace", "cyberpunk"], vm.QuickScenes.Select(s => s.Id));

            var pills = flyout.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(4, pills.Count);

            var visibleTexts = UiHarness.VisibleTexts(flyout).ToList();
            foreach (var scene in vm.QuickScenes)
            {
                Assert.Contains(scene.Name, visibleTexts);
                var pill = pills.Single(p => p.DataContext is LightingSceneItemViewModel item && item.Id == scene.Id);
                Assert.Equal(scene.Description, ToolTip.GetTip(pill));
            }

            // Active scene beyond the first four (Cyberpunk) is highlighted in the fourth slot.
            var cyberpunkPill = pills.Single(p => p.DataContext is LightingSceneItemViewModel { Id: "cyberpunk" });
            Assert.Contains("selected", cyberpunkPill.Classes);
            Assert.Single(pills, p => p.Classes.Contains("selected"));

            // Selecting another scene outside the first four (Rainbow Flow) promotes it into the fourth slot without closing the flyout or enabling PreviewFrames.
            ui.Main.AmbientPage.SelectScene("rainbow");
            Assert.True(
                await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.SceneId == "rainbow"
                    && ui.Main.TrayHeadline == "Ambient · 3 lights playing Rainbow Flow", Timeout),
                $"Tray status: {ui.Main.TrayHeadline}");
            UiHarness.Pump();

            Assert.True(flyout.IsVisible);
            Assert.False(ui.Host.Engine.PreviewFrames);
            Assert.Equal(4, vm.QuickScenes.Count);
            Assert.Equal("rainbow", vm.QuickScenes[3].Id);
            pills = flyout.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(4, pills.Count);
            var rainbowPill = pills.Single(p => p.DataContext is LightingSceneItemViewModel { Id: "rainbow" });
            Assert.Contains("selected", rainbowPill.Classes);
            ui.Screenshot(flyout, "tray-flyout-quick-scenes");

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

                Assert.Equal(4, vm.QuickScenes.Count);
                Assert.Equal(sceneId, vm.QuickScenes[3].Id);
                var pills = view.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("trayPill") && b.IsVisible)
                    .ToList();
                Assert.Equal(4, pills.Count);

                var activeScene = LightingScenes.Find(sceneId);
                var selectedPill = Assert.Single(pills, p => p.Classes.Contains("selected"));
                Assert.Contains(activeScene.Name, UiHarness.VisibleTexts(selectedPill));
            }

            ui.Main.AmbientPage.SelectScene("ocean");
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Config.Lighting.SceneId == "ocean", Timeout));
            UiHarness.Pump();
            Assert.Equal(["aurora", "sunset", "fireplace", "ocean"], vm.QuickScenes.Select(s => s.Id));
            var restoredPills = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill") && b.IsVisible)
                .ToList();
            Assert.Equal(4, restoredPills.Count);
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
                .Where(s => s.Name != "GlobalBrightnessSlider")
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

            ui.Screenshot(window, "tray-flyout-per-light-brightness");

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
    public async Task Mixed_mode_shows_mixed_power_labels_separate_brightness_sliders_and_reset_all_with_undo()
    {
        var config = UiTests.DemoConfig();
        config.Color.Brightness = 0.85;
        config.Lighting.Brightness = 0.60;

        await using var ui = UiHarness.Create(config);
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            // Override Desk Lamp to Fireplace scene while idle -> Mixed off.
            ui.Main.Devices[2].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "fireplace",
                Brightness = 0.60,
            });
            UiHarness.Pump();

            Assert.True(vm.IsMixedMode);
            Assert.Equal("Mixed off", vm.PowerButtonText);
            Assert.Equal("Mixed mode · 1 custom light", vm.MixedModeNoticeText);

            var visibleTexts = UiHarness.VisibleTexts(view).ToList();
            Assert.Contains("Mixed off", visibleTexts);
            Assert.Contains("Mixed mode · 1 custom light", visibleTexts);
            Assert.Contains("Sync brightness", visibleTexts);
            Assert.Contains("Ambient brightness", visibleTexts);

            // Start lighting -> Mixed on.
            await vm.TogglePowerCommand.ExecuteAsync(null);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsMixedMode, Timeout));
            UiHarness.Pump();
            Assert.Equal("Mixed on", vm.PowerButtonText);
            Assert.Contains("Mixed on", UiHarness.VisibleTexts(view));

            // Separate Sync brightness and Ambient brightness sliders update Color.Brightness and Lighting.Brightness independently.
            var syncSlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "SyncBrightnessSlider");
            var ambientSlider = view.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "AmbientBrightnessSlider");
            Assert.Equal(85, syncSlider.Value);
            Assert.Equal(60, ambientSlider.Value);

            syncSlider.Value = 72;
            UiHarness.Pump();
            Assert.Equal(0.72, ui.Host.Config.Color.Brightness, 3);
            Assert.Equal(0.60, ui.Host.Config.Lighting.Brightness, 3);

            ambientSlider.Value = 38;
            UiHarness.Pump();
            Assert.Equal(0.72, ui.Host.Config.Color.Brightness, 3);
            Assert.Equal(0.38, ui.Host.Config.Lighting.Brightness, 3);

            // Second custom light updates pluralized mixed-mode count.
            ui.Main.Devices[1].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.SolidColor,
                SolidColor = new Rgb(255, 180, 90),
                Brightness = 0.70,
            });
            UiHarness.Pump();
            Assert.Equal("Mixed mode · 2 custom lights", vm.MixedModeNoticeText);

            // Clicking "Reset all" clears overrides and surfaces inline undo; clicking "Undo" restores both overrides.
            var resetAllBtn = view.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Reset all") && b.IsEffectivelyVisible);
            resetAllBtn.Command!.Execute(null);
            UiHarness.Pump();

            Assert.False(vm.IsMixedMode);
            Assert.False(ui.Main.HasAnyLightingOverrides);
            Assert.True(vm.HasUndoModeReset);
            Assert.Equal("Cleared 2 custom light modes", vm.UndoModeResetText);

            var undoBtn = view.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Undo") && b.IsEffectivelyVisible);
            undoBtn.Command!.Execute(null);
            UiHarness.Pump();

            Assert.True(vm.IsMixedMode);
            Assert.False(vm.HasUndoModeReset);
            Assert.Equal(LightingMode.Scene, ui.Main.Devices[2].Model.LightingOverride?.Mode);
            Assert.Equal("fireplace", ui.Main.Devices[2].Model.LightingOverride?.SceneId);
            Assert.Equal(LightingMode.SolidColor, ui.Main.Devices[1].Model.LightingOverride?.Mode);

            await ui.Main.StopSyncAsync();
            UiHarness.Pump();
            Assert.Equal("Mixed off", vm.PowerButtonText);
            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Global_mode_click_with_overrides_shows_inline_undo_bar_and_restores_prior_mode_and_overrides()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var (window, view, vm) = ShowFlyout(ui);
        try
        {
            var desk = ui.Main.Devices[2];
            desk.SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "fireplace",
                Brightness = 0.65,
            });
            UiHarness.Pump();

            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(vm.IsMixedMode);

            // Clicking a global mode radio button clears overrides and shows the inline undo bar.
            var scenesBtn = view.GetVisualDescendants().OfType<RadioButton>()
                .Single(r => r.GroupName == "TrayLightingMode" && r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Scenes"));
            scenesBtn.IsChecked = true;
            UiHarness.Pump();

            Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
            Assert.False(ui.Main.HasAnyLightingOverrides);
            Assert.True(vm.HasUndoModeReset);
            Assert.Contains("Cleared 1 custom light mode", UiHarness.VisibleTexts(view));
            ui.Screenshot(window, "tray-flyout-undo-bar");

            // Clicking Undo restores the prior global mode (ScreenSync) and the cleared override.
            vm.UndoModeResetCommand.Execute(null);
            UiHarness.Pump();

            Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
            Assert.True(vm.IsMixedMode);
            Assert.False(vm.HasUndoModeReset);
            Assert.NotNull(desk.Model.LightingOverride);
            Assert.Equal(LightingMode.Scene, desk.Model.LightingOverride!.Mode);
            Assert.Equal("fireplace", desk.Model.LightingOverride.SceneId);
            Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);

            // Dismissing the undo bar clears the snapshot without changing current mode.
            vm.IsSolidColorMode = true;
            UiHarness.Pump();
            Assert.True(vm.HasUndoModeReset);
            vm.DismissUndoModeResetCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(vm.HasUndoModeReset);
            Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);

            // Editing an override in the main window while an undo snapshot is active clears the snapshot.
            desk.SetLightingModeOverride(LightingMode.ScreenSync);
            UiHarness.Pump();
            vm.IsSceneMode = true;
            UiHarness.Pump();
            Assert.True(vm.HasUndoModeReset);

            ui.Main.Devices[0].SetLightingModeOverride(LightingMode.SolidColor);
            UiHarness.Pump();
            Assert.False(vm.HasUndoModeReset);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Constrained_650dip_flyout_with_six_lights_scenes_and_update_pins_footer_without_outer_scrollviewer()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "aurora";
        for (var i = config.Devices.Count; i < 6; i++)
        {
            config.Devices.Add(new DeviceConfig
            {
                Name = $"Accent Light {i + 1}",
                Sku = "H6056",
                Transport = TransportKind.Lan,
                Address = $"127.0.0.{i + 2}",
                SegmentCount = 6,
                Enabled = true,
            });
        }

        var handler = new UpdateUiTests.FakeReleaseHandler();
        await using var ui = UiHarness.Create(config, handler);
        await ui.Main.CheckForUpdatesAsync(silent: true);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsUpdateReadyToInstall, Timeout));

        var vm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyout = new TrayFlyoutWindow { DataContext = vm, MaxHeight = 650 };
        try
        {
            flyout.Show();
            UiHarness.Pump();

            // No outer ScrollViewer wrapping TrayFlyoutView: only the inner Lights ScrollViewer exists.
            Assert.Single(flyout.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(flyout.Bounds.Height <= 650.5, $"Expected flyout height <= 650, got {flyout.Bounds.Height}.");

            var restartBtn = flyout.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Restart & update"));
            var openBtn = flyout.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Open Sparkie"));
            var quitBtn = flyout.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Quit"));

            foreach (var button in new[] { restartBtn, openBtn, quitBtn })
            {
                Assert.True(button.IsEffectivelyVisible, $"Expected {button.Content} to be visible.");
                var topLeft = button.TranslatePoint(new Point(0, 0), flyout);
                var bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), flyout);
                Assert.NotNull(topLeft);
                Assert.NotNull(bottomRight);
                Assert.True(topLeft.Value.Y >= 0 && bottomRight.Value.Y <= flyout.Bounds.Height + 0.5,
                    $"Expected {button.Content} ({topLeft.Value.Y:0.0}..{bottomRight.Value.Y:0.0}) inside flyout height {flyout.Bounds.Height:0.0}.");
            }

            ui.Screenshot(flyout, "tray-flyout-pinned-footer-650");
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
    public async Task Tray_override_badge_tooltip_is_read_only_without_click_to_change()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Office";
        config.Devices[1].Room = "Office";
        config.Devices[2].Room = "Lounge";

        await using var ui = UiHarness.Create(config);
        var (window, view, _) = ShowFlyout(ui);
        try
        {
            ui.Main.Devices[0].SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.Scene,
                SceneId = "fireplace",
            });
            UiHarness.Pump();

            var groupedBadge = view.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("badge") && b.IsEffectivelyVisible);
            var groupedTip = Assert.IsType<string>(ToolTip.GetTip(groupedBadge));
            Assert.Equal("Custom mode: Fireplace", groupedTip);
            Assert.DoesNotContain("click", groupedTip, StringComparison.OrdinalIgnoreCase);

            // Also verify flat device list badge tooltip.
            foreach (var device in ui.Main.Devices)
            {
                device.Room = string.Empty;
            }

            UiHarness.Pump();
            var flatBadge = view.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("badge") && b.IsEffectivelyVisible);
            var flatTip = Assert.IsType<string>(ToolTip.GetTip(flatBadge));
            Assert.Equal("Custom mode: Fireplace", flatTip);
            Assert.DoesNotContain("click", flatTip, StringComparison.OrdinalIgnoreCase);

            AssertNoBindingErrors(ui);
        }
        finally
        {
            window.Close();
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

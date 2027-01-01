using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class AmbientPageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Ambient_light_card_problem_text_wraps_to_two_lines_and_binds_tooltip()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var healthy = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        var desk = ui.Main.Devices[2];

        const string longPowerOffError = "Couldn't power off: timed out after 5s waiting for device acknowledgement on LAN";
        const string longUnavailableError = "Calibration output failed: Bluetooth adapter disconnected while writing segment frame";
        tv.SetPowerOffError(longPowerOffError);
        desk.ApplyRuntime(OutputState.Unavailable, longUnavailableError);
        UiHarness.Pump();

        var cardControls = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(3, cardControls.Count);

        var tvProblem = cardControls[1].GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Classes.Contains("caption") && t.Text == longPowerOffError);
        Assert.True(tvProblem.IsEffectivelyVisible);
        Assert.Equal(TextWrapping.Wrap, tvProblem.TextWrapping);
        Assert.Equal(2, tvProblem.MaxLines);
        Assert.Equal(TextTrimming.CharacterEllipsis, tvProblem.TextTrimming);
        Assert.Equal(tv.ProblemText, ToolTip.GetTip(tvProblem));

        var deskProblem = cardControls[2].GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Classes.Contains("caption") && t.Text == longUnavailableError);
        Assert.True(deskProblem.IsEffectivelyVisible);
        Assert.Equal(TextWrapping.Wrap, deskProblem.TextWrapping);
        Assert.Equal(2, deskProblem.MaxLines);
        Assert.Equal(TextTrimming.CharacterEllipsis, deskProblem.TextTrimming);
        Assert.Equal(desk.ProblemText, ToolTip.GetTip(deskProblem));

        // Healthy card keeps ProblemText collapsed and adds no visible error line.
        Assert.False(healthy.HasProblem);
        var healthyProblem = cardControls[0].GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Classes.Contains("caption") && (t.Classes.Contains("warning") || t.Classes.Contains("error")));
        Assert.False(healthyProblem.IsVisible);
        Assert.Equal(TextWrapping.Wrap, healthyProblem.TextWrapping);
        Assert.Equal(2, healthyProblem.MaxLines);

        ui.Screenshot("ambient-long-problem-text");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_all_from_stopped_state_undo_restores_shared_settings_overrides_and_stopped_state()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[2];

        ui.Host.Config.Lighting.Mode = LightingMode.ScreenSync;
        ui.Host.Config.Lighting.SolidColor = new Rgb(18, 44, 88);
        ui.Host.Config.Lighting.SolidKelvin = 4000;
        ui.Host.Config.Lighting.Brightness = 0.80;
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.Scene,
            SceneId = "sunset",
            Brightness = 0.55,
        });
        ui.Main.RefreshLightingStatus();
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.True(desk.HasLightingOverride);

        await vm.RequestAmbientAllCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
        UiHarness.Pump();

        Assert.False(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsOverrideUndoVisible);
        Assert.True(ui.Main.IsOverrideUndoVisible);

        await vm.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(vm.IsOverrideUndoVisible);
        Assert.False(ui.Main.IsOverrideUndoVisible);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Equal(new Rgb(18, 44, 88), ui.Host.Config.Lighting.SolidColor);
        Assert.Equal(4000, ui.Host.Config.Lighting.SolidKelvin);
        Assert.Equal(0.80, ui.Host.Config.Lighting.Brightness, 3);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.Scene, desk.Model.LightingOverride!.Mode);
        Assert.Equal("sunset", desk.Model.LightingOverride.SceneId);
        Assert.Equal(0.55, desk.Model.LightingOverride.Brightness, 3);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_page_renders_solid_and_scene_controls_and_drives_lights()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Ambient lighting", texts);
        Assert.Contains("Solid colour", texts);
        Assert.Contains("Scenes & effects", texts);
        Assert.Contains("White temperature", texts);
        Assert.DoesNotContain("White temperatures", texts);
        Assert.Contains("Colour presets", texts);

        var vm = ui.Main.AmbientPage;
        Assert.True(vm.IsSolidMode);
        Assert.Equal(6, vm.WhiteSwatches.Count);
        Assert.Equal(10, vm.ColorSwatches.Count);
        Assert.Equal(10, vm.Scenes.Count);

        // Ambient light cards match Sync light cards with screen-reader names and the overlaid settings-gear column.
        var lightCards = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(ui.Main.Devices.Count, lightCards.Count);
        for (var i = 0; i < lightCards.Count; i++)
        {
            var card = lightCards[i];
            var device = ui.Main.Devices[i];
            var toggle = card.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("lightCard"));
            Assert.Equal($"Use {device.Title}", AutomationProperties.GetName(toggle));
            var tip = ToolTip.GetTip(toggle) as string;
            Assert.NotNull(tip);
            Assert.DoesNotContain("syncing", tip, StringComparison.OrdinalIgnoreCase);
            var headerGrid = card.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "HeaderGrid");
            Assert.Equal(5, headerGrid.ColumnDefinitions.Count);
            var gear = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("cardIcon"));
            Assert.True(gear.IsVisible);
        }

        // Select a colour swatch -> starts ambient solid colour mode.
        vm.ColorSwatches[5].SelectCommand.Execute(null); // Ocean
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal(vm.ColorSwatches[5].Rgb, ui.Host.Config.Lighting.SolidColor);
        ui.Screenshot("ambient-solid");

        // Hex input updates colour.
        vm.HexColor = "#33CC66";
        UiHarness.Pump();
        Assert.Equal(new Rgb(0x33, 0xCC, 0x66), ui.Host.Config.Lighting.SolidColor);

        // Select a scene -> switches live to Scene mode.
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        UiHarness.Pump();
        Assert.True(vm.IsSceneMode);
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
        Assert.Equal("aurora", ui.Host.Config.Lighting.SceneId);
        ui.Screenshot("ambient-scenes");

        // Narrow window width check (1000 px) — no binding errors or clipping.
        ui.Window.Width = 1000;
        UiHarness.Pump();

        // Switching directly from Ambient to ScreenSync without stopping the engine.
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        ui.ShowPage(AppPage.Sync);
        Assert.Equal("Switch to sync", ui.Main.PowerButtonText);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Equal(LightingMode.ScreenSync, ui.Main.ActiveLightingMode);

        // Turn off via Sync power button.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.False(vm.IsAmbientActive);
        Assert.Null(ui.Main.ActiveLightingMode);
        Assert.Equal("Ambient off", vm.AmbientPowerText);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Sync_page_shows_ambient_active_state_and_switches_directly_to_screen_sync()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var syncDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncActiveDot");
        var ambientDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AmbientActiveDot");
        Assert.False(syncDot.IsVisible);
        Assert.False(ambientDot.IsVisible);

        // Start ambient solid colour (Ocean) and open SyncPage.
        ui.ShowPage(AppPage.Ambient);
        ui.Main.AmbientPage.ColorSwatches[5].SelectCommand.Execute(null); // Ocean
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Main.IsAmbientActive && ui.Main.SyncHeadline == "Ambient · 3 lights showing #2AA8F8",
            Timeout), "Headline: " + ui.Main.SyncHeadline);

        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.SolidColor, ui.Main.ActiveLightingMode);
        Assert.False(syncDot.IsVisible);
        Assert.True(ambientDot.IsVisible);

        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        Assert.DoesNotContain("on", power.Classes);
        Assert.Equal("Switch to sync", ui.Main.PowerButtonText);
        var ambientTip = ToolTip.GetTip(power) as string;
        Assert.NotNull(ambientTip);
        Assert.Contains("switch", ambientTip, StringComparison.OrdinalIgnoreCase);

        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<Sparkie.App.Controls.ScreenPreview>());
        Assert.Contains("off", preview.Classes);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Ambient · 3 lights showing #2AA8F8", texts);
        Assert.Contains("Stop lighting", texts);
        Assert.Contains("Switch to sync", texts);
        Assert.DoesNotContain("Sync off", texts);
        Assert.Contains("Ambient lighting is active", texts);
        Assert.Contains("Your lights are showing a solid colour. Switch to live sync to follow your screen.", texts);
        Assert.Contains("Switch to live sync", texts);
        Assert.DoesNotContain("Sync is off", texts);
        ui.Screenshot("sync-ambient-active");

        // Clicking Switch to sync transitions directly to ScreenSync without stopping SyncEngine.
        var engineStopped = false;
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        if (!ui.Main.IsSyncing || !ui.Host.Engine.IsRunning)
        {
            engineStopped = true;
        }

        UiHarness.Pump();
        Assert.False(engineStopped);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Equal(LightingMode.ScreenSync, ui.Main.ActiveLightingMode);
        Assert.Contains("on", power.Classes);
        Assert.Equal("Sync on", ui.Main.PowerButtonText);
        Assert.DoesNotContain("off", preview.Classes);
        Assert.True(syncDot.IsVisible);
        Assert.False(ambientDot.IsVisible);
        Assert.DoesNotContain("Ambient lighting is active", ui.VisibleTexts());

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.False(syncDot.IsVisible);
        Assert.False(ambientDot.IsVisible);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_page_colour_edits_switch_from_screen_sync_while_tab_browsing_stays_non_intrusive()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var syncDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncActiveDot");
        var ambientDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AmbientActiveDot");

        // Start screen sync.
        ui.ShowPage(AppPage.Sync);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        Assert.True(syncDot.IsVisible);
        Assert.False(ambientDot.IsVisible);

        var engineStopped = false;
        ui.Main.SyncStateChanged += () =>
        {
            if (!ui.Main.IsSyncing)
            {
                engineStopped = true;
            }
        };

        // Open AmbientPage while screen sync runs.
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();
        var vm = ui.Main.AmbientPage;
        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        Assert.DoesNotContain("on", power.Classes);
        Assert.Equal("Switch to ambient", vm.AmbientPowerText);
        Assert.Contains("Switch to ambient", ui.VisibleTexts());
        Assert.DoesNotContain("Lights off", ui.VisibleTexts());
        ui.Screenshot("ambient-while-sync-running");

        // Switching ambient tabs does not hijack active screen sync.
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.True(vm.IsSceneMode);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);

        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.True(vm.IsSolidMode);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsScreenSyncActive);

        // Adjusting ambient brightness while screen sync runs stages Lighting.Brightness without hijacking sync.
        vm.BrightnessPercent = 52;
        UiHarness.Pump();
        Assert.Equal(0.52, ui.Host.Config.Lighting.Brightness, 3);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);

        // Clicking Switch to ambient switches in place without stopping the engine.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(engineStopped);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Contains("on", power.Classes);
        Assert.False(syncDot.IsVisible);
        Assert.True(ambientDot.IsVisible);

        // Switch back to screen sync and verify Hue switches live to SolidColor without stopping the engine.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsScreenSyncActive);
        vm.Hue = 210;
        UiHarness.Pump();
        Assert.False(engineStopped);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsSolidMode);
        Assert.False(syncDot.IsVisible);
        Assert.True(ambientDot.IsVisible);

        // Switch back to screen sync and verify SaturationPercent switches live to SolidColor without stopping the engine.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsScreenSyncActive);
        vm.SaturationPercent = 80;
        UiHarness.Pump();
        Assert.False(engineStopped);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);

        // Switch back to screen sync and verify valid HexColor switches live to SolidColor without stopping the engine.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsScreenSyncActive);
        vm.HexColor = "#22AAFF";
        UiHarness.Pump();
        Assert.False(engineStopped);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(new Rgb(0x22, 0xAA, 0xFF), ui.Host.Config.Lighting.SolidColor);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Contains("on", power.Classes);
        Assert.False(syncDot.IsVisible);
        Assert.True(ambientDot.IsVisible);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_page_shows_empty_state_when_no_lights_exist_and_find_lights_navigates()
    {
        await using var ui = UiHarness.Create(new AppConfig());
        ui.ShowPage(AppPage.Ambient);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("No lights yet", texts);
        Assert.Contains("Find lights", texts);
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<ToggleButton>(), b => b.Classes.Contains("lightCard"));
        ui.Screenshot("ambient-empty");

        var findLightsButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Find lights"));
        Click(ui.Window, findLightsButton, new Point(findLightsButton.Bounds.Width / 2, findLightsButton.Bounds.Height / 2));
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_light_cards_show_problems_accessible_names_and_gear_navigation()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var cards = ui.Window.GetVisualDescendants().OfType<ToggleButton>().Where(b => b.Classes.Contains("lightCard")).ToList();
        var gears = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("cardIcon")).ToList();
        Assert.Equal(3, cards.Count);
        Assert.Equal(3, gears.Count);

        // Accessible names on cards and gears, and gear is a sibling overlaid on each card (no 38px blank gap).
        Assert.Equal("Click to use or skip this light", new LightCardControl().CardToolTip);
        for (var i = 0; i < cards.Count; i++)
        {
            var title = ui.Main.Devices[i].Title;
            Assert.Equal($"Use {title}", AutomationProperties.GetName(cards[i]));
            Assert.Equal($"Light settings for {title}", AutomationProperties.GetName(gears[i]));
            Assert.DoesNotContain(gears[i].GetVisualAncestors(), a => a is ToggleButton);
            var cardRect = WindowRect(ui.Window, cards[i]);
            var gearRect = WindowRect(ui.Window, gears[i]);
            Assert.True(cardRect.Contains(gearRect.Center), $"Gear {i} should overlay inside its card.");
        }

        // Warning and error states render ProblemText on the affected cards only.
        var desk = ui.Main.Devices[2];
        var tv = ui.Main.Devices[1];
        desk.ApplyRuntime(new DeviceSnapshot(desk.Id, desk.Title, [], [], OutputState.Running, "Streaming", 30, 30, []));
        desk.ApplyRuntime(OutputState.Connecting, "Connecting");
        tv.ApplyRuntime(OutputState.Unavailable, "Bluetooth unavailable");
        UiHarness.Pump();

        var cardControls = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(3, cardControls.Count);
        Assert.Contains("Reconnecting…", UiHarness.VisibleTexts(cardControls[2]));
        Assert.Contains("Bluetooth unavailable", UiHarness.VisibleTexts(cardControls[1]));
        Assert.DoesNotContain("Reconnecting…", UiHarness.VisibleTexts(cardControls[0]));
        ui.Screenshot("ambient-solid-problems");

        // Clicking a card's gear navigates to Lights with that device selected and does not toggle Enabled.
        Assert.True(tv.Enabled);
        Click(ui.Window, gears[1], new Point(gears[1].Bounds.Width / 2, gears[1].Bounds.Height / 2));
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.Same(tv, ui.Main.LightsPage.SelectedDevice);
        Assert.True(tv.Enabled);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_hue_updates_saturation_gradient_and_invalid_hex_reverts_on_focus_loss()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var hueSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "HueSlider");
        var satSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "SaturationSlider");

        var hueBrush = Assert.IsType<LinearGradientBrush>(hueSlider.Background);
        Assert.Equal(7, hueBrush.GradientStops.Count);

        // Changing Hue updates the Saturation track gradient in real time (even at 0% saturation).
        vm.SaturationPercent = 0;
        vm.Hue = 120;
        UiHarness.Pump();
        var greenSatBrush = Assert.IsType<LinearGradientBrush>(satSlider.Background);
        Assert.Equal(Color.FromRgb(0, 255, 0), greenSatBrush.GradientStops[^1].Color);

        vm.Hue = 240;
        UiHarness.Pump();
        var blueSatBrush = Assert.IsType<LinearGradientBrush>(satSlider.Background);
        Assert.Equal(Color.FromRgb(0, 0, 255), blueSatBrush.GradientStops[^1].Color);

        // Invalid hex shows inline error state and preserves active SolidColor, then reverts on focus loss.
        vm.ColorSwatches[5].SelectCommand.Execute(null); // Ocean #2AA8F8
        UiHarness.Pump();
        var activeColor = ui.Host.Config.Lighting.SolidColor;
        var expectedHex = activeColor.ToHex();

        var hexBox = ui.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "HexColorInput");
        vm.HexColor = "#ZZ12";
        UiHarness.Pump();

        Assert.True(vm.IsHexColorInvalid);
        Assert.Contains("invalid", hexBox.Classes);
        Assert.Contains("Invalid hex — use #RRGGBB", ui.VisibleTexts());
        Assert.Equal(activeColor, ui.Host.Config.Lighting.SolidColor);
        ui.Screenshot("ambient-invalid-hex");

        // Focus loss reverts to the active hex code and clears the error state.
        hexBox.RaiseEvent(new RoutedEventArgs(InputElement.LostFocusEvent, hexBox));
        UiHarness.Pump();

        Assert.False(vm.IsHexColorInvalid);
        Assert.DoesNotContain("invalid", hexBox.Classes);
        Assert.Equal(expectedHex, vm.HexColor);
        Assert.Contains("Use 6-digit hex, e.g. #FFA85C", ui.VisibleTexts());
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scenes_render_two_rows_of_five_above_fold_and_collapse_at_1000px()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsSceneMode = true;
        UiHarness.Pump();

        var sceneButtons = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("sceneCard")).ToList();
        Assert.Equal(10, sceneButtons.Count);

        // At 1280x840: two balanced rows of five cards, no overlaps, and Lights heading + cards stay above the fold.
        var wideRects = sceneButtons.Select(b => WindowRect(ui.Window, b)).ToList();
        var wideRows = wideRects.GroupBy(r => Math.Round(r.Top / 4.0)).OrderBy(g => g.Key).ToList();
        Assert.Equal(2, wideRows.Count);
        Assert.All(wideRows, row => Assert.Equal(5, row.Count()));
        Assert.All(wideRects, r => Assert.True(r.Right <= 1280, $"Scene card clips past 1280px: {r}"));
        AssertNoOverlaps(wideRects);

        var lightsHeading = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Classes.Contains("h2") && t.Text == "Lights");
        var lightsHeadingRect = WindowRect(ui.Window, lightsHeading);
        Assert.True(lightsHeadingRect.Bottom <= 840, $"Lights heading pushed below fold: {lightsHeadingRect}");

        var lightCards = ui.Window.GetVisualDescendants().OfType<ToggleButton>().Where(b => b.Classes.Contains("lightCard")).ToList();
        Assert.Equal(3, lightCards.Count);
        Assert.All(lightCards, c => Assert.True(WindowRect(ui.Window, c).Bottom <= 840, $"Light card pushed below fold: {WindowRect(ui.Window, c)}"));

        // At 1000px narrow width: collapses cleanly to fewer than 5 columns with zero clipping or overlap.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        ui.Screenshot("ambient-scenes-narrow");

        var narrowRects = sceneButtons.Select(b => WindowRect(ui.Window, b)).ToList();
        var narrowRows = narrowRects.GroupBy(r => Math.Round(r.Top / 4.0)).OrderBy(g => g.Key).ToList();
        Assert.True(narrowRows.Count >= 3, $"Expected scene grid to collapse at 1000px, got {narrowRows.Count} rows.");
        Assert.All(narrowRects, r => Assert.True(r.Right <= 1000, $"Scene card clips past 1000px: {r}"));
        AssertNoOverlaps(narrowRects);
        Assert.All(lightCards, c => Assert.True(WindowRect(ui.Window, c).Right <= 1000, "Light card clips past 1000px."));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scene_descriptions_have_ellipsis_tooltips_and_mode_captions_stay_single_line()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsSceneMode = true;
        UiHarness.Pump();

        var modeCaptions = ui.Window.GetVisualDescendants()
            .OfType<RadioButton>()
            .Where(r => r.Classes.Contains("segment"))
            .Select(r => r.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("caption")))
            .ToList();
        Assert.Equal(5, modeCaptions.Count);

        var sceneButtons = ui.Window.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.Classes.Contains("sceneCard"))
            .ToList();
        Assert.Equal(10, sceneButtons.Count);

        foreach (var width in new[] { 1280.0, 1000.0 })
        {
            ui.Window.Width = width;
            UiHarness.Pump();

            foreach (var caption in modeCaptions)
            {
                Assert.Single(caption.TextLayout.TextLines);
            }

            foreach (var button in sceneButtons)
            {
                var sceneVm = Assert.IsType<LightingSceneItemViewModel>(button.DataContext);
                var descBlock = button.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(t => t.Classes.Contains("caption"));

                Assert.Equal(TextTrimming.CharacterEllipsis, descBlock.TextTrimming);
                Assert.Equal(TextWrapping.Wrap, descBlock.TextWrapping);
                Assert.Equal(2, descBlock.MaxLines);
                Assert.Equal(sceneVm.Description, ToolTip.GetTip(descBlock));
                Assert.True(descBlock.TextLayout.TextLines.Count <= 2,
                    $"Scene '{sceneVm.Name}' exceeded 2 lines at {width}px.");
                Assert.DoesNotContain(descBlock.TextLayout.TextLines, line => line.HasCollapsed);
            }
        }

        Assert.Empty(ui.BindingErrors);
    }

    private static Rect WindowRect(Window window, Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);

    private static void AssertNoOverlaps(List<Rect> rects)
    {
        for (var i = 0; i < rects.Count; i++)
        {
            for (var j = i + 1; j < rects.Count; j++)
            {
                Assert.False(rects[i].Intersects(rects[j]), $"Rect {i} ({rects[i]}) overlaps rect {j} ({rects[j]}).");
            }
        }
    }

    private static void Click(Window window, Control control, Point local)
    {
        control.BringIntoView();
        UiHarness.Pump();
        var point = control.TranslatePoint(local, window) ?? throw new InvalidOperationException("Failed to translate the point to the window.");
        window.MouseDown(point, MouseButton.Left);
        UiHarness.Pump();
        window.MouseUp(point, MouseButton.Left);
        UiHarness.Pump();
    }

    [AvaloniaFact]
    public async Task Switching_ambient_tabs_does_not_interrupt_active_screen_sync()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);

        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;
        Assert.True(vm.IsSolidMode);

        // Browse to Scenes & effects tab and back to Solid colour: screen sync must keep running.
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.True(vm.IsSceneMode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);

        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.True(vm.IsSolidMode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Adjusting_hue_saturation_brightness_or_hex_while_off_auto_starts_solid_colour_lighting()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        // 1. Hue auto-starts solid colour lighting.
        Assert.False(ui.Main.IsSyncing);
        vm.Hue = 210;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        await ui.Main.StopSyncAsync();

        // 2. Saturation auto-starts solid colour lighting.
        Assert.False(ui.Main.IsSyncing);
        vm.SaturationPercent = 40;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        await ui.Main.StopSyncAsync();

        // 3. Brightness auto-starts solid colour lighting.
        Assert.False(ui.Main.IsSyncing);
        vm.BrightnessPercent = 55;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal(0.55, ui.Host.Config.Lighting.Brightness, 3);
        await ui.Main.StopSyncAsync();

        // 4. Hex colour auto-starts solid colour lighting.
        Assert.False(ui.Main.IsSyncing);
        vm.HexColor = "#22AAEE";
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal(new Rgb(0x22, 0xAA, 0xEE), ui.Host.Config.Lighting.SolidColor);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_hue_while_ambient_solid_active_debounces_engine_deduplicates_brushes_and_skips_tray_updates()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.ColorSwatches[5].SelectCommand.Execute(null); // Ocean
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.SolidColor, Timeout));

        // Let the initial ConfigChanged debounce settle before measuring the drag.
        await Task.Delay(120);
        UiHarness.Pump();

        var syncItem = new NativeMenuItem(ui.Main.SyncButtonText);
        var updateItem = new NativeMenuItem(ui.Main.TrayUpdateText) { IsVisible = ui.Main.IsUpdateReadyToInstall };
        using var tray = new TrayIcon { ToolTipText = ui.Main.TrayToolTipText };

        var trayTriggers = 0;
        var trayWrites = 0;
        void OnTrayTrigger()
        {
            trayTriggers++;
            trayWrites += App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem);
        }

        ui.Main.SyncStateChanged += OnTrayTrigger;
        ui.Main.PropertyChanged += (_, e) =>
        {
            if (App.IsTrayProperty(e.PropertyName))
            {
                OnTrayTrigger();
            }
        };

        var satTrackRebuilds = 0;
        var hueBrushRebuilds = 0;
        var tabNotifications = 0;
        var headlineNotifications = 0;
        var previewBrushNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(AmbientPageViewModel.SaturationTrackBrush):
                    satTrackRebuilds++;
                    break;
                case nameof(AmbientPageViewModel.HueBrush):
                    hueBrushRebuilds++;
                    break;
                case nameof(AmbientPageViewModel.IsSolidMode):
                case nameof(AmbientPageViewModel.IsSceneMode):
                    tabNotifications++;
                    break;
                case nameof(AmbientPageViewModel.AmbientHeadline):
                    headlineNotifications++;
                    break;
                case nameof(AmbientPageViewModel.PreviewBrush):
                    previewBrushNotifications++;
                    break;
            }
        };

        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        for (var i = 1; i <= 100; i++)
        {
            vm.Hue = i * 3.6;
        }

        // Synchronous drag assertions: zero tray updates, zero synchronous Engine.UpdateConfig calls, <= 100 brush rebuilds.
        Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.Equal(0, trayTriggers);
        Assert.Equal(0, trayWrites);
        Assert.Equal(0, tabNotifications);
        Assert.InRange(satTrackRebuilds, 1, 100);
        Assert.Equal(satTrackRebuilds, hueBrushRebuilds);
        Assert.Equal(100, headlineNotifications);
        Assert.Equal(100, previewBrushNotifications);

        // Moving to a hue that maps to the exact same pure-hue RGB (360 -> 0 is pure red) skips reallocating brushes.
        var rebuildsBeforeSamePureHue = satTrackRebuilds;
        vm.Hue = 0;
        Assert.Equal(rebuildsBeforeSamePureHue, satTrackRebuilds);
        Assert.Equal(rebuildsBeforeSamePureHue, hueBrushRebuilds);

        // Debounced 80 ms timer applies the final colour to the engine.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
        Assert.Equal(0, trayWrites);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_saturation_while_ambient_solid_active_skips_hue_brushes_engine_and_tray_updates()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.ColorSwatches[5].SelectCommand.Execute(null); // Ocean
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.SolidColor, Timeout));

        vm.SaturationPercent = 0;
        await Task.Delay(120);
        UiHarness.Pump();

        var syncItem = new NativeMenuItem(ui.Main.SyncButtonText);
        var updateItem = new NativeMenuItem(ui.Main.TrayUpdateText) { IsVisible = ui.Main.IsUpdateReadyToInstall };
        using var tray = new TrayIcon { ToolTipText = ui.Main.TrayToolTipText };

        var trayTriggers = 0;
        var trayWrites = 0;
        void OnTrayTrigger()
        {
            trayTriggers++;
            trayWrites += App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem);
        }

        ui.Main.SyncStateChanged += OnTrayTrigger;
        ui.Main.PropertyChanged += (_, e) =>
        {
            if (App.IsTrayProperty(e.PropertyName))
            {
                OnTrayTrigger();
            }
        };

        var satTrackRebuilds = 0;
        var hueBrushRebuilds = 0;
        var tabNotifications = 0;
        var headlineNotifications = 0;
        var previewBrushNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(AmbientPageViewModel.SaturationTrackBrush):
                    satTrackRebuilds++;
                    break;
                case nameof(AmbientPageViewModel.HueBrush):
                    hueBrushRebuilds++;
                    break;
                case nameof(AmbientPageViewModel.IsSolidMode):
                case nameof(AmbientPageViewModel.IsSceneMode):
                    tabNotifications++;
                    break;
                case nameof(AmbientPageViewModel.AmbientHeadline):
                    headlineNotifications++;
                    break;
                case nameof(AmbientPageViewModel.PreviewBrush):
                    previewBrushNotifications++;
                    break;
            }
        };

        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        for (var i = 1; i <= 100; i++)
        {
            vm.SaturationPercent = i;
        }

        Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.Equal(0, trayTriggers);
        Assert.Equal(0, trayWrites);
        Assert.Equal(0, satTrackRebuilds);
        Assert.Equal(0, hueBrushRebuilds);
        Assert.Equal(0, tabNotifications);
        Assert.Equal(100, headlineNotifications);
        Assert.Equal(100, previewBrushNotifications);

        // Debounced 80 ms timer applies the final colour to the engine.
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
        Assert.Equal(0, trayWrites);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Switching_from_scene_to_solid_via_sliders_hex_or_swatch_activates_immediately_and_updates_selections()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        // Start in Scene mode.
        vm.Scenes[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.Scene, Timeout));
        Assert.True(vm.IsSceneMode);
        Assert.True(vm.Scenes[0].IsSelected);
        Assert.All(vm.Scenes.Skip(1), s => Assert.False(s.IsSelected));

        var notifyStateCount = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AmbientPageViewModel.AmbientPowerText))
            {
                notifyStateCount++;
            }
        };

        // 1. Hue slider switches immediately from Scene -> SolidColor and notifies state only once.
        var updatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.Hue = 120;
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsSolidMode);
        Assert.False(vm.IsSceneMode);
        Assert.Equal(updatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.Equal(1, notifyStateCount);

        // 2. Switch back to another scene, then switch to SolidColor via SaturationPercent.
        vm.Scenes[2].SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(vm.Scenes[2].IsSelected);
        Assert.False(vm.Scenes[0].IsSelected);
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);

        updatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.SaturationPercent = 50;
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsSolidMode);
        Assert.Equal(updatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);

        // 3. Switch back to Scene, then switch to SolidColor via HexColor matching a white swatch.
        vm.Scenes[1].SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);

        updatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.HexColor = vm.WhiteSwatches[0].Rgb.ToHex();
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(vm.IsSolidMode);
        Assert.Equal(updatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.True(vm.WhiteSwatches[0].IsSelected);
        Assert.All(vm.WhiteSwatches.Skip(1), s => Assert.False(s.IsSelected));
        Assert.All(vm.ColorSwatches, s => Assert.False(s.IsSelected));

        // 4. Select a colour swatch and verify IsSelected updates across both swatch lists.
        vm.ColorSwatches[3].SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(vm.ColorSwatches[3].IsSelected);
        Assert.False(vm.WhiteSwatches[0].IsSelected);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task App_UpdateTray_skips_native_writes_when_values_are_unchanged()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var syncItem = new NativeMenuItem(ui.Main.SyncButtonText);
        var updateItem = new NativeMenuItem(ui.Main.TrayUpdateText) { IsVisible = ui.Main.IsUpdateReadyToInstall };
        using var tray = new TrayIcon { ToolTipText = ui.Main.TrayToolTipText };

        // Already in sync -> zero native writes.
        Assert.Equal(0, App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem));

        var triggerCount = 0;
        var writeCount = 0;
        ui.Main.PropertyChanged += (_, e) =>
        {
            if (App.IsTrayProperty(e.PropertyName))
            {
                triggerCount++;
                writeCount += App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem);
            }
        };

        // RefreshLightingStatus raises SyncButtonText and TrayToolTipText, but values did not change -> 0 writes.
        ui.Main.RefreshLightingStatus();
        ui.Main.RefreshLightingStatus();
        Assert.True(triggerCount >= 4);
        Assert.Equal(0, writeCount);

        // Activating ambient changes SyncButtonText and TrayToolTipText -> writes exactly those 2 changed properties.
        ui.Main.AmbientPage.ColorSwatches[5].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        Assert.Equal(ui.Main.SyncButtonText, syncItem.Header);
        Assert.Equal(ui.Main.TrayToolTipText, tray.ToolTipText);
        Assert.Equal(2, writeCount);

        // Repeated refreshes while ambient stays active perform zero additional writes.
        writeCount = 0;
        ui.Main.RefreshLightingStatus();
        Assert.Equal(0, writeCount);

        // Diverging only updateItem properties writes only those 2 fields and 0 on the next call.
        updateItem.Header = "Stale header";
        updateItem.IsVisible = !ui.Main.IsUpdateReadyToInstall;
        Assert.Equal(2, App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem));
        Assert.Equal(ui.Main.TrayUpdateText, updateItem.Header);
        Assert.Equal(ui.Main.IsUpdateReadyToInstall, updateItem.IsVisible);
        Assert.Equal(0, App.ApplyTrayUpdates(ui.Main, tray, syncItem, updateItem));

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scenes_spatial_toggle_and_flow_direction_update_config_live()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        var spatialToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.Name == "SpatialScenesToggle");
        var directionSlider = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Single(s => s.Name == "SceneDirectionSlider");

        Assert.True(vm.SpatialScenes);
        Assert.Equal("Room sync", vm.SpatialModeText);
        Assert.Equal(true, spatialToggle.IsChecked);
        Assert.True(directionSlider.IsEnabled);
        Assert.Equal(0.0, vm.SceneDirectionDegrees);
        Assert.Equal("0° →", vm.SceneDirectionText);

        // Adjusting flow direction updates LightingSettings live without stopping sync.
        vm.SceneDirectionDegrees = 90;
        UiHarness.Pump();
        Assert.Equal(90.0, ui.Host.Config.Lighting.SceneDirectionDegrees, 4);
        Assert.Equal("90° ↓", vm.SceneDirectionText);
        Assert.True(ui.Main.IsSyncing);

        vm.SceneDirectionDegrees = 180;
        UiHarness.Pump();
        Assert.Equal("180° ←", vm.SceneDirectionText);

        vm.SceneDirectionDegrees = 270;
        UiHarness.Pump();
        Assert.Equal("270° ↑", vm.SceneDirectionText);

        // Toggling off SpatialScenes switches to Per device and disables Flow direction slider.
        vm.SpatialScenes = false;
        UiHarness.Pump();
        Assert.False(ui.Host.Config.Lighting.SpatialScenes);
        Assert.Equal("Per device", vm.SpatialModeText);
        Assert.Equal(false, spatialToggle.IsChecked);
        Assert.False(directionSlider.IsEnabled);
        Assert.True(ui.Main.IsSyncing);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_spatial_scenes_toggle_updates_engine_immediately_while_syncing()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        var spatialToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.Name == "SpatialScenesToggle");
        Assert.True(vm.SpatialScenes);
        Assert.Equal(true, spatialToggle.IsChecked);

        // Toggling SpatialScenes while syncing must push Engine.UpdateConfig immediately without waiting for the 80ms ApplyDelay timer.
        var updatesBeforeOff = ui.Host.Engine.ConfigUpdateCount;
        vm.SpatialScenes = false;
        Assert.Equal(updatesBeforeOff + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.False(ui.Host.Config.Lighting.SpatialScenes);

        UiHarness.Pump();
        Assert.Equal(false, spatialToggle.IsChecked);
        Assert.Equal("Per device", vm.SpatialModeText);

        var updatesBeforeOn = ui.Host.Engine.ConfigUpdateCount;
        vm.SpatialScenes = true;
        Assert.Equal(updatesBeforeOn + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.True(ui.Host.Config.Lighting.SpatialScenes);

        UiHarness.Pump();
        Assert.Equal(true, spatialToggle.IsChecked);
        Assert.Equal("Room sync", vm.SpatialModeText);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Lighting_activation_entry_points_share_consistent_behavior_from_idle_and_active_modes()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var vm = ui.Main.AmbientPage;
        var syncStateEvents = 0;
        ui.Main.SyncStateChanged += () => syncStateEvents++;

        // 1. ToggleLightingCommand starts ScreenSync from idle and stops when active.
        Assert.False(ui.Main.IsSyncing);
        await ui.Main.ToggleLightingCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Equal(1, syncStateEvents);

        await ui.Main.ToggleLightingCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(2, syncStateEvents);

        // 2. ToggleSyncCommand starts ScreenSync from idle.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Equal(3, syncStateEvents);

        // 3. ToggleAmbientCommand switches in-place from ScreenSync to SolidColor without stopping the engine.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Equal(4, syncStateEvents);

        // 4. ToggleSyncCommand switches in-place from Ambient to ScreenSync without stopping the engine.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Equal(5, syncStateEvents);

        // 5. EnsureAmbientRunningAsync (via SelectScene) transitions in-place to Scene mode.
        vm.SelectScene("aurora");
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.Scene, Timeout));
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Host.Engine.IsRunning);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Equal(6, syncStateEvents);

        // 6. ToggleAmbientCommand stops when ambient is active, and EnsureAmbientRunningAsync restarts from idle.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncing);
        Assert.Equal(7, syncStateEvents);

        vm.SelectSwatch(vm.ColorSwatches[0].Rgb);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && ui.Main.IsAmbientActive, Timeout));
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Equal(8, syncStateEvents);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_target_selector_overrides_individual_light_without_affecting_other_lights_or_screen_sync()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        // Start live ScreenSync for all 3 lights.
        ui.ShowPage(AppPage.Sync);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));

        // Open Ambient page: target picker contains "All lights" plus each device.
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();
        var vm = ui.Main.AmbientPage;
        Assert.Equal(4, vm.Targets.Count);
        Assert.True(vm.IsTargetingAllLights);
        Assert.Equal("All lights", vm.Targets[0].Label);

        // Select Desk Lamp (index 3) and apply Warm White swatch -> overrides only Desk Lamp.
        var desk = ui.Main.Devices[2];
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();
        Assert.True(vm.HasIndividualTarget);

        var warmWhite = vm.WhiteSwatches[1];
        warmWhite.SelectCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Null(bars.Model.LightingOverride);
        Assert.Null(tv.Model.LightingOverride);
        Assert.NotNull(desk.Model.LightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride.SolidColor);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal("Solid", desk.LightingModeBadge);
        Assert.Equal("Screen sync", bars.LightingModeBadge);
        Assert.True(vm.SelectedTargetHasOverride);
        Assert.True(vm.HasAnyOverrides);

        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsMixedMode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsAmbientOnlyActive);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => ui.Main.SyncHeadline == "2 lights syncing · 1 ambient", Timeout),
            "Headline: " + ui.Main.SyncHeadline);
        ui.Screenshot("ambient-mixed-mode");

        // SyncPage keeps the live screen preview active (no ambient-only overlay) in mixed mode.
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<Sparkie.App.Controls.ScreenPreview>());
        Assert.DoesNotContain("off", preview.Classes);
        Assert.DoesNotContain("Ambient lighting is active", ui.VisibleTexts());
        ui.Screenshot("sync-mixed-mode");

        // Light card quick override commands switch and clear a single light without touching others.
        tv.SetLightingModeCommand.Execute(LightingMode.Scene);
        UiHarness.Pump();
        Assert.True(tv.HasLightingOverride);
        Assert.Equal(LightingMode.Scene, tv.EffectiveLightingMode);
        Assert.Equal("1 light syncing · 2 ambient", ui.Main.SyncHeadline);

        tv.ClearLightingOverrideCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(tv.HasLightingOverride);
        Assert.Equal(LightingMode.ScreenSync, tv.EffectiveLightingMode);

        // Selecting "All lights" and choosing a scene updates shared lights while preserving per-light overrides.
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        UiHarness.Pump();

        Assert.True(ui.Main.HasAnyLightingOverrides);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride?.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride?.SolidColor);
        Assert.Null(bars.Model.LightingOverride);
        Assert.Null(tv.Model.LightingOverride);
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
        Assert.Equal("aurora", ui.Host.Config.Lighting.SceneId);
        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.True(vm.ShowResetAllOverrides);
        Assert.Equal("Reset all (1)", vm.ResetAllOverridesText);

        // Explicit Reset all clears the remaining override.
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(ui.Main.IsMixedMode);
        Assert.All(ui.Main.Devices, d => Assert.Null(d.Model.LightingOverride));
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Spatial_scene_preview_drags_direction_snaps_cardinals_and_pauses_when_hidden_or_minimized()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        var preview = ui.Window.GetVisualDescendants().OfType<SpatialScenePreview>().Single(p => p.Name == "SpatialScenePreview");
        var directionSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "SceneDirectionSlider");

        Assert.True(preview.IsEffectivelyVisible);
        Assert.Equal("Spatial scene preview", AutomationProperties.GetName(preview));
        Assert.True(preview.IsAnimationRunningForTesting);

        // Dragging the flow vector to 45° updates ViewModel, readout, slider, and live config.
        var center = preview.CompassCenterForTesting;
        var radius = preview.CompassRadiusForTesting;
        Assert.True(radius >= 20, $"Expected visible compass radius, got {radius}.");

        var startWin = preview.TranslatePoint(preview.ArrowTipForTesting, ui.Window)!.Value;
        var diagOffset = radius * Math.Sqrt(0.5);
        var target45Win = preview.TranslatePoint(new Point(center.X + diagOffset, center.Y + diagOffset), ui.Window)!.Value;

        ui.Window.MouseDown(startWin, MouseButton.Left);
        UiHarness.Pump();
        ui.Window.MouseMove(target45Win);
        UiHarness.Pump();
        ui.Window.MouseUp(target45Win, MouseButton.Left);
        UiHarness.Pump();

        Assert.InRange(vm.SceneDirectionDegrees, 43.0, 47.0);
        Assert.Equal($"{vm.SceneDirectionDegrees:0}°", vm.SceneDirectionText);
        Assert.Equal(vm.SceneDirectionDegrees, directionSlider.Value, 3);
        Assert.Equal(vm.SceneDirectionDegrees, ui.Host.Config.Lighting.SceneDirectionDegrees, 3);
        ui.Screenshot("ambient-scenes-45deg");

        // Clicking cardinal markers snaps cleanly to 90°, 180°, 270°, and 0°.
        Click(ui.Window, preview, new Point(center.X, center.Y + radius));
        Assert.Equal(90.0, vm.SceneDirectionDegrees);
        Assert.Equal("90° ↓", vm.SceneDirectionText);

        Click(ui.Window, preview, new Point(center.X - radius, center.Y));
        Assert.Equal(180.0, vm.SceneDirectionDegrees);
        Assert.Equal("180° ←", vm.SceneDirectionText);

        Click(ui.Window, preview, new Point(center.X, center.Y - radius));
        Assert.Equal(270.0, vm.SceneDirectionDegrees);
        Assert.Equal("270° ↑", vm.SceneDirectionText);

        Click(ui.Window, preview, new Point(center.X + radius, center.Y));
        Assert.Equal(0.0, vm.SceneDirectionDegrees);
        Assert.Equal("0° →", vm.SceneDirectionText);

        // Toggling Spatial sync off switches to Per device, disables slider, and ignores canvas drags.
        vm.SpatialScenes = false;
        UiHarness.Pump();
        Assert.False(directionSlider.IsEnabled);
        ui.Screenshot("ambient-scenes-per-device");

        Click(ui.Window, preview, new Point(center.X, center.Y + radius));
        Assert.Equal(0.0, vm.SceneDirectionDegrees);

        // Minimizing the window pauses the preview timer; restoring resumes it.
        ui.Window.WindowState = WindowState.Minimized;
        UiHarness.Pump();
        Assert.False(preview.IsAnimationRunningForTesting);

        ui.Window.WindowState = WindowState.Normal;
        UiHarness.Pump();
        Assert.True(preview.IsAnimationRunningForTesting);

        // Closing to the tray hides the window; reopening it from the tray must bring the animation back.
        ui.Window.Hide();
        UiHarness.Pump();
        Assert.False(preview.IsAnimationRunningForTesting);

        ui.Window.Show();
        UiHarness.Pump();
        Assert.True(preview.IsAnimationRunningForTesting);

        // Switching to Solid colour tab hides Scenes & effects and stops the preview timer.
        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.False(preview.IsAnimationRunningForTesting);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_split_stage_reflows_at_1000px_with_unclipped_controls_and_comfortable_sliders()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsSceneMode = true;
        UiHarness.Pump();

        var preview = ui.Window.GetVisualDescendants().OfType<SpatialScenePreview>().Single(p => p.Name == "SpatialScenePreview");
        var controlsGrid = ui.Window.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "SceneControlsGrid");
        var sliders = controlsGrid.GetVisualDescendants().OfType<Slider>().ToList();
        var tiles = controlsGrid.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("sceneControlTile")).ToList();
        Assert.Equal(3, sliders.Count);
        Assert.Equal(4, tiles.Count);

        // Wide (1280px): preview sits beside the 2x2 controls grid, all controls unclipped with comfortable slider widths.
        var widePreviewRect = WindowRect(ui.Window, preview);
        var wideControlsRect = WindowRect(ui.Window, controlsGrid);
        Assert.True(widePreviewRect.Right <= wideControlsRect.Left + 1,
            $"Expected preview ({widePreviewRect}) beside controls ({wideControlsRect}) at 1280px.");
        Assert.All(tiles, t => Assert.True(WindowRect(ui.Window, t).Right <= 1280, $"Control tile clipped at 1280px: {WindowRect(ui.Window, t)}"));
        Assert.All(sliders, s => Assert.True(s.Bounds.Width >= 120, $"Slider too narrow at 1280px: {s.Bounds.Width}px"));

        // Narrow (1000px): preview stacks cleanly above the 2x2 controls grid with generous slider travel.
        ui.Window.Width = 1000;
        UiHarness.Pump();

        var narrowPreviewRect = WindowRect(ui.Window, preview);
        var narrowControlsRect = WindowRect(ui.Window, controlsGrid);
        Assert.True(narrowPreviewRect.Bottom <= narrowControlsRect.Top + 1,
            $"Expected preview ({narrowPreviewRect}) stacked above controls ({narrowControlsRect}) at 1000px.");
        Assert.True(narrowPreviewRect.Right <= 1000, $"Preview clipped at 1000px: {narrowPreviewRect}");
        Assert.All(tiles, t => Assert.True(WindowRect(ui.Window, t).Right <= 1000, $"Control tile clipped at 1000px: {WindowRect(ui.Window, t)}"));
        Assert.All(sliders, s => Assert.True(s.Bounds.Width >= 250, $"Slider too narrow when stacked at 1000px: {s.Bounds.Width}px"));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scene_cards_and_swatch_pills_keep_constant_1px_border_zero_shift_and_focus_states()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var focusRingBrush = Assert.IsAssignableFrom<IBrush>(Application.Current!.Resources["FocusRingBrush"]);
        var focusRingShadow = Assert.IsType<BoxShadows>(Application.Current.Resources["FocusRingShadow"]);

        // 1. Swatch pills in Solid colour mode: constant 1px border and zero layout shift on selection.
        var swatchButtons = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("swatchPill")).ToList();
        Assert.Equal(16, swatchButtons.Count);
        var swatchRectsBefore = swatchButtons.Select(b => WindowRect(ui.Window, b)).ToList();

        vm.ColorSwatches[2].SelectCommand.Execute(null); // Amber
        UiHarness.Pump();
        var swatchRectsAfter = swatchButtons.Select(b => WindowRect(ui.Window, b)).ToList();
        for (var i = 0; i < swatchButtons.Count; i++)
        {
            Assert.Equal(new Thickness(1), swatchButtons[i].BorderThickness);
            Assert.Equal(swatchRectsBefore[i], swatchRectsAfter[i]);
        }

        // 2. Scene cards in Scenes & effects mode: constant 1px border, zero layout shift, and focus-visible ring.
        vm.IsSceneMode = true;
        UiHarness.Pump();

        var sceneButtons = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("sceneCard")).ToList();
        Assert.Equal(10, sceneButtons.Count);
        var sceneRectsBefore = sceneButtons.Select(b => WindowRect(ui.Window, b)).ToList();

        vm.Scenes[3].SelectCommand.Execute(null); // Ocean
        UiHarness.Pump();
        var sceneRectsAfter = sceneButtons.Select(b => WindowRect(ui.Window, b)).ToList();
        for (var i = 0; i < sceneButtons.Count; i++)
        {
            Assert.Equal(new Thickness(1), sceneButtons[i].BorderThickness);
            var presenter = sceneButtons[i].GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter");
            Assert.Equal(new Thickness(1), presenter.BorderThickness);
            Assert.Equal(sceneRectsBefore[i], sceneRectsAfter[i]);
        }

        // Keyboard Tab focus on both unselected and selected scene cards applies FocusRingBrush + FocusRingShadow with constant 1px border.
        foreach (var card in new[] { sceneButtons[1], sceneButtons[3] })
        {
            TopLevel.GetTopLevel(card)?.FocusManager?.Focus(null);
            UiHarness.Pump();
            Assert.True(card.Focus(NavigationMethod.Tab));
            UiHarness.Pump();

            var presenter = card.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter");
            Assert.Equal(focusRingBrush, presenter.BorderBrush);
            Assert.Equal(focusRingShadow, presenter.BoxShadow);
            Assert.Equal(new Thickness(1), presenter.BorderThickness);
        }

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_brightness_hierarchy_and_mode_menu_deduplication()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.ScreenSync;
        config.Lighting.Brightness = 0.85;
        config.Devices[0].Brightness = 1.0;
        config.Devices[1].Brightness = 0.75;
        config.Devices[2].Brightness = 0.80;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var desk = ui.Main.Devices[2];

        // All lights targeted: Ambient brightness sliders are labeled clearly and effective readout is hidden.
        var solidEffective = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SolidEffectiveBrightnessText");
        var sceneEffective = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SceneEffectiveBrightnessText");
        Assert.False(solidEffective.IsVisible);
        Assert.False(sceneEffective.IsVisible);

        var ambientSliders = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Where(s => AutomationProperties.GetName(s) == "Ambient brightness")
            .ToList();
        Assert.Equal(4, ambientSliders.Count);

        // Targeting a single light (85% Ambient brightness x 80% Light cap = 68% effective) displays the readout.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();

        Assert.True(solidEffective.IsVisible);
        Assert.Equal("Effective: 68% (85% × 80% cap)", solidEffective.Text);
        ui.Screenshot("ambient-single-light-effective-68");

        // Changing either Ambient brightness or the light's Light cap updates the effective readout immediately.
        desk.BrightnessPercent = 50;
        UiHarness.Pump();
        Assert.Equal("Effective: 43% (85% × 50% cap)", solidEffective.Text);

        vm.BrightnessPercent = 60;
        UiHarness.Pump();
        Assert.Equal("Effective: 30% (60% × 50% cap)", solidEffective.Text);

        // Scene tab also shows the compact effective readout with the full breakdown in its tooltip.
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.True(sceneEffective.IsVisible);
        Assert.Equal("Effective: 30%", sceneEffective.Text);
        Assert.Equal("Effective: 30% (60% × 50% cap)", ToolTip.GetTip(sceneEffective));

        // Returning to All lights hides the effective output readout.
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.False(solidEffective.IsVisible);
        Assert.False(sceneEffective.IsVisible);

        // Mode menu deduplication: selecting the current global mode keeps or clears LightingOverride to null.
        var bars = ui.Main.Devices[0];
        var barsCard = ui.Window.GetVisualDescendants().OfType<LightCardControl>().First();
        var barsModeButton = Assert.Single(barsCard.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("modePill"));
        var flyout = Assert.IsType<MenuFlyout>(barsModeButton.Flyout);
        var followSharedItem = flyout.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Follow shared mode"));

        // Global mode is ScreenSync -> picking ScreenSync does NOT allocate an override.
        Assert.False(bars.HasLightingOverride);
        bars.SetLightingModeCommand.Execute(LightingMode.ScreenSync);
        UiHarness.Pump();
        Assert.Null(bars.Model.LightingOverride);
        Assert.False(bars.HasLightingOverride);
        flyout.ShowAt(barsModeButton);
        UiHarness.Pump();
        Assert.False(followSharedItem.IsVisible);
        flyout.Hide();
        UiHarness.Pump();

        // Picking SolidColor allocates an override and reveals Follow shared mode.
        bars.SetLightingModeCommand.Execute(LightingMode.SolidColor);
        UiHarness.Pump();
        Assert.NotNull(bars.Model.LightingOverride);
        Assert.True(bars.HasLightingOverride);
        flyout.ShowAt(barsModeButton);
        UiHarness.Pump();
        Assert.True(followSharedItem.IsVisible);
        flyout.Hide();
        UiHarness.Pump();

        // Picking ScreenSync (the current global mode) clears the override and hides Follow shared mode.
        bars.SetLightingModeCommand.Execute(LightingMode.ScreenSync);
        UiHarness.Pump();
        Assert.Null(bars.Model.LightingOverride);
        Assert.False(bars.HasLightingOverride);
        flyout.ShowAt(barsModeButton);
        UiHarness.Pump();
        Assert.False(followSharedItem.IsVisible);
        flyout.Hide();
        UiHarness.Pump();

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Solid_and_scene_lights_without_screen_sync_still_offer_switch_to_sync()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        await using var ui = UiHarness.Create(config);
        ui.Main.Devices[2].SetLightingModeCommand.Execute(LightingMode.SolidColor);
        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientOnlyActive, Timeout));

        // Two ambient kinds count as mixed in the tray, but the Live sync button switches them to sync, so it must say so.
        Assert.True(ui.Main.IsMixedMode);
        Assert.False(ui.Main.IsMixedActive);
        Assert.Equal("Switch to sync", ui.Main.PowerButtonText);
        Assert.StartsWith("Switch your lights from ambient", ui.Main.PowerButtonToolTip, StringComparison.Ordinal);
        Assert.Equal("Ambient on", ui.Main.AmbientPage.AmbientPowerText);

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.Equal("Sync on", ui.Main.PowerButtonText);
        Assert.False(ui.Main.Devices[2].HasLightingOverride);
        Assert.True(ui.Main.IsOverrideUndoVisible);

        // Undo restores the scene + solid override state cleanly.
        await ui.Main.UndoClearedOverridesCommand.ExecuteAsync(null);
        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.True(ui.Main.Devices[2].HasLightingOverride);
    }

    [AvaloniaFact]
    public async Task Mixed_mode_sync_page_aligns_power_action_and_sync_all_switches_with_undo()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        // Idle state: Sync off, no glow, tooltip matches start action, Sync all hidden.
        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        var syncAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SyncAllButton");
        var undoBar = ui.Window.FindControl<UndoBar>("MainUndoBar");
        Assert.NotNull(undoBar);

        Assert.Equal("Sync off", ui.Main.PowerButtonText);
        Assert.DoesNotContain("on", power.Classes);
        Assert.Contains("on", ui.Main.PowerButtonToolTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Ctrl+Shift+S", ui.Main.PowerButtonToolTip, StringComparison.Ordinal);
        Assert.False(syncAllButton.IsVisible);
        Assert.False(undoBar.IsVisible);

        // Start screen sync -> Sync on, active glow, Sync all still hidden.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();

        Assert.Equal("Sync on", ui.Main.PowerButtonText);
        Assert.Contains("on", power.Classes);
        Assert.Contains("off", ui.Main.PowerButtonToolTip, StringComparison.OrdinalIgnoreCase);
        Assert.False(syncAllButton.IsVisible);

        // Override Desk Lamp to SolidColor -> enters mixed mode.
        var desk = ui.Main.Devices[2];
        desk.SetLightingModeCommand.Execute(LightingMode.SolidColor);
        UiHarness.Pump();

        Assert.True(ui.Main.IsMixedMode);
        Assert.True(ui.Main.IsMixedActive);
        Assert.Equal("Mixed on", ui.Main.PowerButtonText);
        Assert.Contains("on", power.Classes);
        var mixedTip = ToolTip.GetTip(power) as string;
        Assert.NotNull(mixedTip);
        Assert.Contains("all active lights off", mixedTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Ctrl+Shift+S", mixedTip, StringComparison.Ordinal);
        Assert.True(syncAllButton.IsVisible);

        // Clicking Sync all switches immediately and shows the non-blocking UndoBar.
        await ui.Main.SyncPage.RequestSyncAllCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(ui.Main.IsMixedMode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal("Sync on", ui.Main.PowerButtonText);
        Assert.False(syncAllButton.IsVisible);
        Assert.True(undoBar.IsVisible);
        Assert.Contains("1 custom override", ui.Main.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(desk.Title, ui.Main.OverrideUndoText, StringComparison.Ordinal);

        // Undo restores the per-light override and mixed mode.
        await ui.Main.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(undoBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsMixedMode);
        Assert.Equal("Mixed on", ui.Main.PowerButtonText);

        // Clicking Mixed on (ToggleSyncCommand) stops all lighting and hides Sync all.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.Equal("Sync off", ui.Main.PowerButtonText);
        Assert.DoesNotContain("on", power.Classes);
        Assert.False(syncAllButton.IsVisible);
        Assert.True(desk.HasLightingOverride);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Mixed_mode_ambient_page_aligns_power_tooltip_undo_and_reset_all_overrides()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AmbientPowerButton");
        var ambientAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AmbientAllButton");
        var undoBar = ui.Window.FindControl<UndoBar>("MainUndoBar");
        var resetAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ResetAllOverridesButton");
        Assert.NotNull(undoBar);

        // Idle + All lights: Ambient off, dynamic tooltip, Ambient all & Reset all hidden.
        Assert.Equal("Ambient off", vm.AmbientPowerText);
        Assert.DoesNotContain("on", power.Classes);
        Assert.Equal("Turn ambient lighting on for all lights.", ToolTip.GetTip(power));
        Assert.False(ambientAllButton.IsVisible);
        Assert.False(undoBar.IsVisible);
        Assert.False(resetAllButton.IsVisible);

        // Start screen sync -> Switch to ambient, dynamic tooltip.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();

        Assert.Equal("Switch to ambient", vm.AmbientPowerText);
        Assert.DoesNotContain("on", power.Classes);
        Assert.Equal("Switch all lights from live screen sync to ambient lighting.", ToolTip.GetTip(power));
        Assert.False(ambientAllButton.IsVisible);
        Assert.False(resetAllButton.IsVisible);

        // Override Desk Lamp to SolidColor while All lights is selected -> mixed mode.
        var desk = ui.Main.Devices[2];
        desk.SetLightingModeCommand.Execute(LightingMode.SolidColor);
        UiHarness.Pump();

        Assert.True(ui.Main.IsMixedActive);
        Assert.True(vm.IsTargetingAllLights);
        Assert.True(vm.IsAmbientActive);
        Assert.Contains("on", power.Classes);
        Assert.Equal("Mixed on", vm.AmbientPowerText);
        Assert.Equal("Turn all active lights off and return them to normal.", ToolTip.GetTip(power));
        Assert.True(ambientAllButton.IsVisible);
        Assert.True(resetAllButton.IsVisible);
        Assert.Equal("Reset all (1)", vm.ResetAllOverridesText);

        // Browsing between Solid colour and Scenes & effects tabs in mixed mode must not clear overrides.
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsMixedMode);
        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsMixedMode);

        // Clicking Ambient all switches immediately and shows the shared UndoBar.
        await vm.RequestAmbientAllCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(desk.HasLightingOverride);
        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.True(undoBar.IsVisible);
        Assert.Contains("1 custom override", ui.Main.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(desk.Title, ui.Main.OverrideUndoText, StringComparison.Ordinal);

        // Verify narrow width (1000 px) layout has no clipping or overlap.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        Assert.True(WindowRect(ui.Window, power).Right <= 1000);
        Assert.True(WindowRect(ui.Window, undoBar).Right <= 1000);
        ui.Window.Width = 1280;
        UiHarness.Pump();

        // Undo restores the per-light override and mixed mode.
        await ui.Main.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(undoBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsMixedActive);

        // Selecting an individual light updates tooltip and hides Ambient all and Reset all.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Equal($"Switch {desk.Title} from ambient lighting back to live screen sync.", ToolTip.GetTip(power));
        Assert.False(ambientAllButton.IsVisible);
        Assert.False(resetAllButton.IsVisible);

        // Back to All lights: clicking Reset all clears all overrides and hides Reset all & Ambient all.
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.True(resetAllButton.IsVisible);
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(vm.HasAnyOverrides);
        Assert.False(resetAllButton.IsVisible);
        Assert.False(ambientAllButton.IsVisible);
        Assert.False(ui.Main.IsMixedMode);
        Assert.True(ui.Main.IsScreenSyncActive);

        // Re-enter mixed mode and verify clicking Mixed on stops all lighting.
        desk.SetLightingModeCommand.Execute(LightingMode.SolidColor);
        UiHarness.Pump();
        Assert.Equal("Mixed on", vm.AmbientPowerText);
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.Equal("Ambient off", vm.AmbientPowerText);
        Assert.DoesNotContain("on", power.Classes);
        Assert.False(ambientAllButton.IsVisible);

        // Restart into mixed mode and click Ambient all (switches immediately + offers UndoBar).
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsMixedActive, Timeout));
        UiHarness.Pump();

        await vm.RequestAmbientAllCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(undoBar.IsVisible);
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(ui.Main.IsMixedMode);
        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Equal("Turn ambient lighting off and return your lights to normal.", ToolTip.GetTip(power));
        Assert.False(ambientAllButton.IsVisible);
        Assert.False(resetAllButton.IsVisible);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Single_light_spatial_scene_edits_notify_device_lighting_mode_immediately()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];

        // 1. Editing SpatialScenes on a single light creates an override and fires NotifyLightingModeChanged immediately.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, bars));
        UiHarness.Pump();
        Assert.False(bars.HasLightingOverride);

        var barsNotified = new List<string?>();
        bars.PropertyChanged += (_, e) => barsNotified.Add(e.PropertyName);

        vm.SpatialScenes = !vm.SpatialScenes;
        UiHarness.Pump();

        Assert.True(bars.HasLightingOverride);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), barsNotified);
        Assert.Contains(nameof(DeviceViewModel.LightingModeBadge), barsNotified);
        Assert.Contains(nameof(DeviceViewModel.LightingModeToolTip), barsNotified);
        Assert.StartsWith("Custom mode:", bars.LightingModeToolTip, StringComparison.Ordinal);

        // 2. Editing SceneDirectionDegrees on a single light creates an override and fires NotifyLightingModeChanged immediately.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, tv));
        UiHarness.Pump();
        Assert.False(tv.HasLightingOverride);

        var tvNotified = new List<string?>();
        tv.PropertyChanged += (_, e) => tvNotified.Add(e.PropertyName);

        vm.SceneDirectionDegrees = 135;
        UiHarness.Pump();

        Assert.True(tv.HasLightingOverride);
        Assert.Equal(135.0, tv.Model.LightingOverride!.SceneDirectionDegrees, 3);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), tvNotified);
        Assert.Contains(nameof(DeviceViewModel.LightingModeBadge), tvNotified);
        Assert.Contains(nameof(DeviceViewModel.LightingModeToolTip), tvNotified);
        Assert.StartsWith("Custom mode:", tv.LightingModeToolTip, StringComparison.Ordinal);

        // Switching back to All lights shows Reset all (2).
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.True(vm.ShowResetAllOverrides);
        Assert.Equal("Reset all (2)", vm.ResetAllOverridesText);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_room_target_applies_color_white_scene_brightness_and_reset_in_one_batch_and_falls_back_on_rename()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "desk-bars", Name = "Desk Bars", Room = "Desk", Sku = "H6056", Transport = TransportKind.Lan, Address = "192.168.1.10", Brightness = 0.75, SegmentCount = 12 },
                new DeviceConfig { Id = "desk-strip", Name = "Monitor Strip", Room = "Desk", Sku = "H6199", Transport = TransportKind.Lan, Address = "192.168.1.11", Brightness = 0.75, SegmentCount = 15 },
                new DeviceConfig { Id = "wall-left", Name = "Wall Panel Left", Room = "Wall", Sku = "H6061", Transport = TransportKind.Lan, Address = "192.168.1.20", Brightness = 0.40, SegmentCount = 10 },
                new DeviceConfig { Id = "wall-right", Name = "Wall Panel Right", Room = "Wall", Sku = "H6061", Transport = TransportKind.Lan, Address = "192.168.1.21", Brightness = 0.40, SegmentCount = 10 },
                new DeviceConfig { Id = "corner-lamp", Name = "Corner Lamp", Room = "", Sku = "H6008", Transport = TransportKind.Ble, Address = "A4:C1:38:AB:CD:EF", Brightness = 1.0, SegmentCount = 1 },
            ],
        };
        await using var ui = UiHarness.Create(config);

        // Start live ScreenSync for all 5 lights.
        ui.ShowPage(AppPage.Sync);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));

        // Open Ambient page: Targets contains All lights, named rooms (Desk, Wall — not Ungrouped), then individual devices.
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();
        var vm = ui.Main.AmbientPage;
        Assert.Equal(
            ["All lights", "Room: Desk", "Room: Wall", "Desk Bars", "Monitor Strip", "Wall Panel Left", "Wall Panel Right", "Corner Lamp"],
            vm.Targets.Select(t => t.Label).ToArray());

        var picker = ui.Window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "TargetLightPicker");
        Assert.Equal("Apply to room or light", AutomationProperties.GetName(picker));
        var pickerTip = ToolTip.GetTip(picker) as string;
        Assert.NotNull(pickerTip);
        Assert.Contains("room", pickerTip, StringComparison.OrdinalIgnoreCase);

        var deskBars = ui.Main.Devices[0];
        var monitorStrip = ui.Main.Devices[1];
        var wallLeft = ui.Main.Devices[2];
        var wallRight = ui.Main.Devices[3];
        var cornerLamp = ui.Main.Devices[4];

        // Select Room: Desk and apply a white swatch, solid colour, and ambient brightness -> updates both Desk lights only.
        var deskTarget = Assert.Single(vm.Targets, t => t.IsRoom && t.RoomKey == "Desk");
        vm.SelectedTarget = deskTarget;
        UiHarness.Pump();
        Assert.False(vm.IsTargetingAllLights);
        Assert.True(vm.HasIndividualTarget);
        Assert.False(vm.SelectedTargetHasOverride);

        var warmWhite = vm.WhiteSwatches[1];
        warmWhite.SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, deskBars.Model.LightingOverride?.Mode);
        Assert.Equal(warmWhite.Rgb, deskBars.Model.LightingOverride?.SolidColor);
        Assert.Equal(LightingMode.SolidColor, monitorStrip.Model.LightingOverride?.Mode);
        Assert.Equal(warmWhite.Rgb, monitorStrip.Model.LightingOverride?.SolidColor);
        Assert.Null(wallLeft.Model.LightingOverride);
        Assert.Null(wallRight.Model.LightingOverride);
        Assert.Null(cornerLamp.Model.LightingOverride);

        vm.HexColor = "#FFA85C";
        vm.BrightnessPercent = 75;
        UiHarness.Pump();
        Assert.Equal(new Rgb(0xFF, 0xA8, 0x5C), deskBars.Model.LightingOverride?.SolidColor);
        Assert.Equal(new Rgb(0xFF, 0xA8, 0x5C), monitorStrip.Model.LightingOverride?.SolidColor);
        Assert.Equal(0.75, deskBars.Model.LightingOverride!.Brightness, 3);
        Assert.Equal(0.75, monitorStrip.Model.LightingOverride!.Brightness, 3);
        Assert.Equal("Desk: Showing solid colour #FFA85C at 75%", vm.AmbientHeadline);
        Assert.True(vm.SelectedTargetHasOverride);
        Assert.True(ui.Main.IsMixedMode);
        ui.Screenshot("ambient-room-target-desk");

        // Apply a scene to Room: Desk -> switches both Desk lights to Aurora in one batch.
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        UiHarness.Pump();
        Assert.Equal(LightingMode.Scene, deskBars.Model.LightingOverride?.Mode);
        Assert.Equal("aurora", deskBars.Model.LightingOverride?.SceneId);
        Assert.Equal(LightingMode.Scene, monitorStrip.Model.LightingOverride?.Mode);
        Assert.Equal("aurora", monitorStrip.Model.LightingOverride?.SceneId);
        Assert.Null(wallLeft.Model.LightingOverride);
        Assert.Null(wallRight.Model.LightingOverride);
        Assert.Equal("Desk: Playing Aurora at 75%", vm.AmbientHeadline);

        // Reset clears overrides for every light in Desk in one save pass.
        ui.Main.FlushSave();
        var saveTransitions = 0;
        ui.Main.SaveStateChanged += () => saveTransitions++;
        vm.ClearSelectedTargetOverrideCommand.Execute(null);
        UiHarness.Pump();
        Assert.Null(deskBars.Model.LightingOverride);
        Assert.Null(monitorStrip.Model.LightingOverride);
        Assert.False(vm.SelectedTargetHasOverride);
        Assert.False(ui.Main.IsMixedMode);
        Assert.Equal(1, saveTransitions);

        // Renaming Desk to Office refreshes Targets and falls back cleanly to All lights.
        deskBars.Room = "Office";
        monitorStrip.Room = "Office";
        UiHarness.Pump();
        Assert.True(vm.IsTargetingAllLights);
        Assert.Equal("All lights", vm.SelectedTarget.Label);
        Assert.Contains(vm.Targets, t => t.IsRoom && t.Label == "Room: Office");
        Assert.DoesNotContain(vm.Targets, t => t.IsRoom && t.Label == "Room: Desk");

        // Removing the last light from Office while Office is selected falls back cleanly to All lights.
        vm.SelectedTarget = Assert.Single(vm.Targets, t => t.IsRoom && t.RoomKey == "Office");
        UiHarness.Pump();
        deskBars.Room = string.Empty;
        monitorStrip.Room = string.Empty;
        UiHarness.Pump();
        Assert.True(vm.IsTargetingAllLights);
        Assert.DoesNotContain(vm.Targets, t => t.IsRoom && t.RoomKey == "Office");

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_kelvin_slider_and_white_swatches_sync_solid_kelvin_and_clear_on_rgb_edits()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var kelvinSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "KelvinSlider");
        var kelvinReadout = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "KelvinReadoutText");
        Assert.Equal(LightingSettings.MinKelvin, kelvinSlider.Minimum);
        Assert.Equal(LightingSettings.MaxKelvin, kelvinSlider.Maximum);
        Assert.Equal(50, kelvinSlider.TickFrequency);
        Assert.IsType<LinearGradientBrush>(kelvinSlider.Background);
        Assert.Equal("White temperature", AutomationProperties.GetName(kelvinSlider));

        // Initial RGB state shows muted inactive styling and "RGB active" while keeping the slider enabled.
        Assert.False(vm.IsWhiteTemperatureActive);
        Assert.Equal("RGB active", vm.KelvinText);
        Assert.Equal("RGB active", kelvinReadout.Text);
        Assert.Contains("inactive", kelvinSlider.Classes);
        Assert.Contains("inactive", kelvinReadout.Classes);
        Assert.True(kelvinSlider.IsEnabled);

        // Selecting Neutral 4500K white swatch sets SolidKelvin, syncs slider, and updates headline.
        vm.WhiteSwatches[3].SelectCommand.Execute(null); // Neutral 4500K
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        Assert.Equal(4500, ui.Host.Config.Lighting.SolidKelvin);
        Assert.Equal(4500, vm.Kelvin);
        Assert.Equal("4500K", vm.KelvinText);
        Assert.Equal("4500K", kelvinReadout.Text);
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);
        Assert.True(vm.WhiteSwatches[3].IsSelected);
        Assert.All(vm.WhiteSwatches.Where((_, idx) => idx != 3), s => Assert.False(s.IsSelected));
        Assert.Equal("Showing white 4500K at 85%", vm.AmbientHeadline);
        ui.Screenshot("ambient-kelvin-4500k");

        // Scrubbing Kelvin slider updates SolidKelvin and SolidColor via ColorTemperature.ToRgbGains.
        vm.Kelvin = 3200;
        UiHarness.Pump();
        var gains3200 = ColorTemperature.ToRgbGains(3200);
        var expected3200 = Rgb.FromUnit(gains3200.X, gains3200.Y, gains3200.Z);
        Assert.Equal(3200, ui.Host.Config.Lighting.SolidKelvin);
        Assert.Equal(expected3200, ui.Host.Config.Lighting.SolidColor);
        Assert.Equal("3200K", vm.KelvinText);
        Assert.Equal("3200K", kelvinReadout.Text);
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);
        Assert.Equal("Showing white 3200K at 85%", vm.AmbientHeadline);
        Assert.All(vm.WhiteSwatches, s => Assert.False(s.IsSelected));

        // Editing Hue clears SolidKelvin and shows inactive state + "RGB active".
        vm.Hue = 200;
        UiHarness.Pump();
        Assert.Null(ui.Host.Config.Lighting.SolidKelvin);
        Assert.False(vm.IsWhiteTemperatureActive);
        Assert.Equal("RGB active", vm.KelvinText);
        Assert.Equal("RGB active", kelvinReadout.Text);
        Assert.Contains("inactive", kelvinSlider.Classes);
        Assert.Contains("inactive", kelvinReadout.Classes);
        Assert.True(kelvinSlider.IsEnabled);

        // Re-activating Kelvin at the same cached value restores white temperature mode.
        vm.Kelvin = 3200;
        UiHarness.Pump();
        Assert.Equal(3200, ui.Host.Config.Lighting.SolidKelvin);
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.Equal("3200K", vm.KelvinText);
        Assert.Equal("3200K", kelvinReadout.Text);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);

        // Scrubbing Kelvin back to a preset (6500K) highlights Daylight 6500K.
        vm.Kelvin = 6500;
        UiHarness.Pump();
        Assert.Equal(6500, ui.Host.Config.Lighting.SolidKelvin);
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.Equal("6500K", vm.KelvinText);
        Assert.Equal("6500K", kelvinReadout.Text);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);
        Assert.True(vm.WhiteSwatches[4].IsSelected);

        // Editing Saturation clears SolidKelvin.
        vm.SaturationPercent = 50;
        UiHarness.Pump();
        Assert.Null(ui.Host.Config.Lighting.SolidKelvin);
        Assert.False(vm.IsWhiteTemperatureActive);
        Assert.Equal("RGB active", vm.KelvinText);
        Assert.Equal("RGB active", kelvinReadout.Text);
        Assert.Contains("inactive", kelvinSlider.Classes);
        Assert.Contains("inactive", kelvinReadout.Classes);

        // Selecting Warm White 2700K sets SolidKelvin, then editing Hex clears SolidKelvin.
        vm.WhiteSwatches[1].SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(2700, ui.Host.Config.Lighting.SolidKelvin);
        Assert.Equal(2700, vm.Kelvin);
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.Equal("2700K", vm.KelvinText);
        Assert.Equal("2700K", kelvinReadout.Text);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);

        vm.HexColor = "#22AAFF";
        UiHarness.Pump();
        Assert.Null(ui.Host.Config.Lighting.SolidKelvin);
        Assert.False(vm.IsWhiteTemperatureActive);
        Assert.Equal("RGB active", vm.KelvinText);
        Assert.Equal("RGB active", kelvinReadout.Text);
        Assert.Contains("inactive", kelvinSlider.Classes);
        Assert.Contains("inactive", kelvinReadout.Classes);

        // Selecting a colour preset clears SolidKelvin.
        vm.Kelvin = 2200;
        UiHarness.Pump();
        Assert.Equal(2200, ui.Host.Config.Lighting.SolidKelvin);
        Assert.Equal("2200K", vm.KelvinText);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        vm.ColorSwatches[0].SelectCommand.Execute(null); // Coral
        UiHarness.Pump();
        Assert.Null(ui.Host.Config.Lighting.SolidKelvin);
        Assert.False(vm.IsWhiteTemperatureActive);
        Assert.Equal("RGB active", vm.KelvinText);
        Assert.Equal("RGB active", kelvinReadout.Text);
        Assert.Contains("inactive", kelvinSlider.Classes);
        Assert.Contains("inactive", kelvinReadout.Classes);

        // Switching Apply to between a white-temperature light and an RGB target refreshes KelvinText and inactive state.
        var allLightsTarget = vm.Targets.First(t => t.IsAllLights);
        var singleLightTarget = vm.Targets.First(t => t.Device is not null);
        vm.SelectedTarget = singleLightTarget;
        UiHarness.Pump();
        vm.Kelvin = 5000;
        UiHarness.Pump();
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.Equal("5000K", vm.KelvinText);
        Assert.Equal("5000K", kelvinReadout.Text);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);

        vm.SelectedTarget = allLightsTarget;
        UiHarness.Pump();
        Assert.False(vm.IsWhiteTemperatureActive);
        Assert.Equal("RGB active", vm.KelvinText);
        Assert.Equal("RGB active", kelvinReadout.Text);
        Assert.Contains("inactive", kelvinSlider.Classes);
        Assert.Contains("inactive", kelvinReadout.Classes);

        vm.SelectedTarget = singleLightTarget;
        UiHarness.Pump();
        Assert.True(vm.IsWhiteTemperatureActive);
        Assert.Equal("5000K", vm.KelvinText);
        Assert.Equal("5000K", kelvinReadout.Text);
        Assert.DoesNotContain("inactive", kelvinSlider.Classes);
        Assert.DoesNotContain("inactive", kelvinReadout.Classes);

        // Narrow window width check (1000px) — slider does not clip and zero binding errors.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        var sliderRect = WindowRect(ui.Window, kelvinSlider);
        Assert.True(sliderRect.Right <= 1000, $"KelvinSlider clips past 1000px: {sliderRect}");

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scene_direction_drag_skips_layer_rebuilds_and_fires_override_notifications_only_on_creation()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "desk-left", Name = "Desk Left", Room = "Desk", Sku = "H6056", Transport = TransportKind.Lan, Address = "192.168.1.10", SegmentCount = 12 },
                new DeviceConfig { Id = "desk-right", Name = "Desk Right", Room = "Desk", Sku = "H6199", Transport = TransportKind.Lan, Address = "192.168.1.11", SegmentCount = 15 },
                new DeviceConfig { Id = "wall-bar", Name = "Wall Bar", Room = "Wall", Sku = "H6061", Transport = TransportKind.Lan, Address = "192.168.1.20", SegmentCount = 10 },
            ],
        };
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        string[] overrideProps =
        [
            nameof(AmbientPageViewModel.SelectedTargetHasOverride),
            nameof(AmbientPageViewModel.HasAnyOverrides),
            nameof(AmbientPageViewModel.ShowResetAllOverrides),
            nameof(AmbientPageViewModel.ResetAllOverridesText),
            nameof(AmbientPageViewModel.ShowAmbientAllButton),
            nameof(AmbientPageViewModel.AmbientAllConfirmationText),
        ];

        var vmProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmProps.Add(e.PropertyName);

        var deviceProps = RecordNonRuntimeDeviceProperties(ui.Main.Devices);

        // 1. All lights target: multi-degree drag updates angle & text, keeps pending save, skips layer rebuild & override notifications.
        var layersBeforeAll = ui.Main.Preview.Layers;
        vmProps.Clear();
        foreach (var list in deviceProps.Values)
        {
            list.Clear();
        }

        vm.SceneDirectionDegrees = 15;
        vm.SceneDirectionDegrees = 45;
        vm.SceneDirectionDegrees = 90;
        vm.SceneDirectionDegrees = 180;
        UiHarness.Pump();

        Assert.Same(layersBeforeAll, ui.Main.Preview.Layers);
        Assert.Equal(180.0, vm.SceneDirectionDegrees);
        Assert.Equal("180° ←", vm.SceneDirectionText);
        Assert.Equal(180.0, ui.Host.Config.Lighting.SceneDirectionDegrees, 4);
        Assert.True(ui.Main.HasPendingSave);
        Assert.True(ui.Main.IsSavePending);
        Assert.Contains(nameof(AmbientPageViewModel.SceneDirectionDegrees), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SceneDirectionText), vmProps);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.All(deviceProps.Values, list => Assert.Empty(list));

        // 2. Single-device target: first move creates override & notifies once; subsequent moves skip override & device notifications.
        var wallBar = ui.Main.Devices.Single(d => d.Id == "wall-bar");
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, wallBar));
        UiHarness.Pump();
        Assert.False(wallBar.HasLightingOverride);

        var layersBeforeSingle = ui.Main.Preview.Layers;
        vmProps.Clear();
        deviceProps["wall-bar"].Clear();

        vm.SceneDirectionDegrees = 30;
        UiHarness.Pump();

        Assert.Same(layersBeforeSingle, ui.Main.Preview.Layers);
        Assert.True(wallBar.HasLightingOverride);
        Assert.Equal(30.0, wallBar.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal("30°", vm.SceneDirectionText);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedTargetHasOverride), vmProps);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), deviceProps["wall-bar"]);
        Assert.True(ui.Main.HasPendingSave);

        vmProps.Clear();
        deviceProps["wall-bar"].Clear();

        vm.SceneDirectionDegrees = 60;
        vm.SceneDirectionDegrees = 90;
        UiHarness.Pump();

        Assert.Same(layersBeforeSingle, ui.Main.Preview.Layers);
        Assert.Equal(90.0, wallBar.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal("90° ↓", vm.SceneDirectionText);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.Empty(deviceProps["wall-bar"]);
        Assert.True(ui.Main.HasPendingSave);

        // 3. Room target: first move creates overrides on all room devices & notifies once; subsequent moves skip override & device notifications.
        var deskLeft = ui.Main.Devices.Single(d => d.Id == "desk-left");
        var deskRight = ui.Main.Devices.Single(d => d.Id == "desk-right");
        vm.SelectedTarget = vm.Targets.Single(t => t.IsRoom && string.Equals(t.RoomName, "Desk", StringComparison.OrdinalIgnoreCase));
        UiHarness.Pump();
        Assert.False(deskLeft.HasLightingOverride);
        Assert.False(deskRight.HasLightingOverride);

        var layersBeforeRoom = ui.Main.Preview.Layers;
        vmProps.Clear();
        deviceProps["desk-left"].Clear();
        deviceProps["desk-right"].Clear();

        vm.SceneDirectionDegrees = 120;
        UiHarness.Pump();

        Assert.Same(layersBeforeRoom, ui.Main.Preview.Layers);
        Assert.True(deskLeft.HasLightingOverride);
        Assert.True(deskRight.HasLightingOverride);
        Assert.Equal(120.0, deskLeft.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal(120.0, deskRight.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal("120°", vm.SceneDirectionText);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedTargetHasOverride), vmProps);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), deviceProps["desk-left"]);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), deviceProps["desk-right"]);
        Assert.True(ui.Main.HasPendingSave);

        vmProps.Clear();
        deviceProps["desk-left"].Clear();
        deviceProps["desk-right"].Clear();

        vm.SceneDirectionDegrees = 150;
        vm.SceneDirectionDegrees = 270;
        UiHarness.Pump();

        Assert.Same(layersBeforeRoom, ui.Main.Preview.Layers);
        Assert.Equal(270.0, deskLeft.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal(270.0, deskRight.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal("270° ↑", vm.SceneDirectionText);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.Empty(deviceProps["desk-left"]);
        Assert.Empty(deviceProps["desk-right"]);
        Assert.True(ui.Main.HasPendingSave);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Periodic_snapshot_status_ticks_do_not_broadcast_ambient_override_notifications()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "wall-bar", Name = "Wall Bar", Room = "Wall", Sku = "H6061", Transport = TransportKind.Lan, Address = "192.168.1.20", SegmentCount = 10 },
            ],
        };
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        string[] overrideProps =
        [
            nameof(AmbientPageViewModel.SelectedTargetHasOverride),
            nameof(AmbientPageViewModel.HasAnyOverrides),
            nameof(AmbientPageViewModel.ShowResetAllOverrides),
            nameof(AmbientPageViewModel.ResetAllOverridesText),
            nameof(AmbientPageViewModel.ShowAmbientAllButton),
            nameof(AmbientPageViewModel.AmbientAllConfirmationText),
        ];

        var vmProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmProps.Add(e.PropertyName);

        // Wait past MainViewModel.StatusIntervalMs (250 ms) so at least one periodic status tick runs in ApplyLatestSnapshot.
        await Task.Delay(320);
        UiHarness.Pump();

        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    private static readonly HashSet<string> RuntimeDeviceTelemetryProperties = new(StringComparer.Ordinal)
    {
        nameof(DeviceViewModel.State),
        nameof(DeviceViewModel.StatusText),
        nameof(DeviceViewModel.FramesPerSecond),
        nameof(DeviceViewModel.Colors),
        nameof(DeviceViewModel.VisualColors),
        nameof(DeviceViewModel.IsRunning),
        nameof(DeviceViewModel.HasProblem),
        nameof(DeviceViewModel.IsProblemError),
        nameof(DeviceViewModel.ProblemText),
        nameof(DeviceViewModel.UpdatesText),
        nameof(DeviceViewModel.DetailsLine),
        nameof(DeviceViewModel.ListMeta),
    };

    private static Dictionary<string, List<string?>> RecordNonRuntimeDeviceProperties(IEnumerable<DeviceViewModel> devices)
    {
        var deviceProps = new Dictionary<string, List<string?>>();
        foreach (var d in devices)
        {
            var list = new List<string?>();
            deviceProps[d.Id] = list;
            d.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is null || !RuntimeDeviceTelemetryProperties.Contains(e.PropertyName))
                {
                    list.Add(e.PropertyName);
                }
            };
        }

        return deviceProps;
    }

    [AvaloniaFact]
    public async Task Ambient_gradient_tab_edits_stops_presets_spatial_and_single_light_override()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        Assert.Equal(6, vm.GradientPresets.Count);

        // Switch to Gradient tab and select Sunset Glow preset (3 stops).
        vm.IsGradientMode = true;
        UiHarness.Pump();
        Assert.True(vm.IsGradientMode);
        Assert.False(vm.IsSolidMode);
        Assert.False(vm.IsSceneMode);

        vm.GradientPresets[0].SelectCommand.Execute(null); // Sunset Glow
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        Assert.Equal(LightingMode.Gradient, ui.Host.Config.Lighting.Mode);
        Assert.Equal(3, vm.GradientStops.Count);
        Assert.Equal(1, vm.SelectedGradientStopIndex);
        Assert.Equal("#E0448A", vm.HexColor);
        Assert.Equal("Showing 3-stop gradient at 85%", vm.AmbientHeadline);
        Assert.True(vm.GradientPresets[0].IsSelected);

        // Spatial sync toggle & Flow direction slider.
        vm.GradientAngleDegrees = 45;
        UiHarness.Pump();
        Assert.Equal(45, ui.Host.Config.Lighting.GradientAngleDegrees);
        Assert.Equal("45°", vm.GradientAngleText);
        ui.Screenshot("ambient-gradient");

        var angleSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GradientAngleSlider");
        Assert.True(angleSlider.IsEnabled);
        vm.GradientSpatial = false;
        UiHarness.Pump();
        Assert.False(ui.Host.Config.Lighting.GradientSpatial);
        Assert.Equal("Per device", vm.GradientSpatialModeText);
        Assert.False(angleSlider.IsEnabled);

        // Edit selected stop via Hex input.
        vm.HexColor = "#33CCFF";
        UiHarness.Pump();
        Assert.Equal(new Rgb(0x33, 0xCC, 0xFF), ui.Host.Config.Lighting.GradientStops[1].Color);

        // Move stop past another stop and verify sorted index tracking.
        var movedIdx = vm.MoveGradientStop(0, 0.80);
        UiHarness.Pump();
        Assert.Equal(1, movedIdx);
        Assert.Equal(1, vm.SelectedGradientStopIndex);

        // Add stops up to 8 max, verifying CanAddGradientStop disables at 8.
        while (vm.CanAddGradientStop)
        {
            vm.AddGradientStopCommand.Execute(null);
            UiHarness.Pump();
        }

        Assert.Equal(LightingSettings.MaxGradientStops, vm.GradientStops.Count);
        Assert.False(vm.CanAddGradientStop);
        var addBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddGradientStopButton");
        Assert.False(addBtn.IsEnabled);

        // Remove stops down to 2 min, verifying CanRemoveGradientStop disables at 2.
        while (vm.CanRemoveGradientStop)
        {
            vm.RemoveSelectedGradientStopCommand.Execute(null);
            UiHarness.Pump();
        }

        Assert.Equal(LightingSettings.MinGradientStops, vm.GradientStops.Count);
        Assert.False(vm.CanRemoveGradientStop);
        var removeBtn = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveGradientStopButton");
        Assert.False(removeBtn.IsEnabled);

        // Single-light override: switch global back to Solid, then override one light with Gradient and Reset.
        vm.ColorSwatches[0].SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);

        var stripDevice = ui.Main.Devices[0];
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, stripDevice));
        UiHarness.Pump();
        vm.GradientPresets[1].SelectCommand.Execute(null); // Aurora Mist on single device
        UiHarness.Pump();

        Assert.True(stripDevice.HasLightingOverride);
        Assert.Equal(LightingMode.Gradient, stripDevice.EffectiveLightingMode);
        Assert.Equal("Gradient", stripDevice.LightingModeBadge);
        Assert.False(ui.Main.Devices[1].HasLightingOverride);
        Assert.Contains("3-stop gradient", vm.AmbientHeadline, StringComparison.Ordinal);

        vm.ClearSelectedTargetOverrideCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(stripDevice.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, stripDevice.EffectiveLightingMode);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_gradient_spatial_preview_drags_compass_snaps_cardinals_stays_static_and_reflows()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsGradientMode = true;
        UiHarness.Pump();

        vm.GradientPresets[0].SelectCommand.Execute(null); // Sunset Glow
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        var preview = ui.Window.GetVisualDescendants().OfType<SpatialScenePreview>().Single(p => p.Name == "GradientSpatialPreview");
        var angleSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GradientAngleSlider");
        var controlsPanel = ui.Window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "GradientControlsPanel");
        var tiles = controlsPanel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("sceneControlTile")).ToList();

        Assert.True(preview.IsEffectivelyVisible);
        Assert.Equal("Spatial gradient preview", AutomationProperties.GetName(preview));
        Assert.Equal(3, tiles.Count);
        Assert.False(preview.IsAnimationRunningForTesting);

        // Dragging the compass handle to 45° updates ViewModel, readout, slider, and live config.
        var center = preview.CompassCenterForTesting;
        var radius = preview.CompassRadiusForTesting;
        Assert.True(radius >= 20, $"Expected visible compass radius, got {radius}.");

        var startWin = preview.TranslatePoint(preview.ArrowTipForTesting, ui.Window)!.Value;
        var diagOffset = radius * Math.Sqrt(0.5);
        var target45Win = preview.TranslatePoint(new Point(center.X + diagOffset, center.Y + diagOffset), ui.Window)!.Value;

        ui.Window.MouseDown(startWin, MouseButton.Left);
        UiHarness.Pump();
        ui.Window.MouseMove(target45Win);
        UiHarness.Pump();
        ui.Window.MouseUp(target45Win, MouseButton.Left);
        UiHarness.Pump();

        Assert.InRange(vm.GradientAngleDegrees, 43.0, 47.0);
        Assert.Equal($"{vm.GradientAngleDegrees:0}°", vm.GradientAngleText);
        Assert.Equal(vm.GradientAngleDegrees, angleSlider.Value, 3);
        Assert.Equal(vm.GradientAngleDegrees, ui.Host.Config.Lighting.GradientAngleDegrees, 3);
        Assert.False(preview.IsAnimationRunningForTesting);

        // Clicking cardinal markers snaps cleanly to 90°, 180°, 270°, and 0°.
        Click(ui.Window, preview, new Point(center.X, center.Y + radius));
        Assert.Equal(90.0, vm.GradientAngleDegrees);
        Assert.Equal("90° ↓", vm.GradientAngleText);
        Assert.Equal(90.0, angleSlider.Value, 3);

        Click(ui.Window, preview, new Point(center.X - radius, center.Y));
        Assert.Equal(180.0, vm.GradientAngleDegrees);
        Assert.Equal("180° ←", vm.GradientAngleText);

        Click(ui.Window, preview, new Point(center.X, center.Y - radius));
        Assert.Equal(270.0, vm.GradientAngleDegrees);
        Assert.Equal("270° ↑", vm.GradientAngleText);

        Click(ui.Window, preview, new Point(center.X + radius, center.Y));
        Assert.Equal(0.0, vm.GradientAngleDegrees);
        Assert.Equal("0° →", vm.GradientAngleText);

        // Wide (1280px): preview sits beside the controls stack without clipping.
        var widePreviewRect = WindowRect(ui.Window, preview);
        var wideControlsRect = WindowRect(ui.Window, controlsPanel);
        Assert.True(widePreviewRect.Right <= wideControlsRect.Left + 1,
            $"Expected gradient preview ({widePreviewRect}) beside controls ({wideControlsRect}) at 1280px.");
        Assert.All(tiles, t => Assert.True(WindowRect(ui.Window, t).Right <= 1280, $"Control tile clipped at 1280px: {WindowRect(ui.Window, t)}"));

        // Toggling Spatial sync off switches to Per device, disables angle slider, and ignores canvas drags.
        vm.GradientSpatial = false;
        UiHarness.Pump();
        Assert.False(angleSlider.IsEnabled);
        Assert.False(preview.IsAnimationRunningForTesting);
        ui.Screenshot("ambient-gradient-per-device");

        Click(ui.Window, preview, new Point(center.X, center.Y + radius));
        Assert.Equal(0.0, vm.GradientAngleDegrees);

        // Narrow (1000px): preview stacks cleanly above controls with unclipped tiles.
        ui.Window.Width = 1000;
        UiHarness.Pump();

        var narrowPreviewRect = WindowRect(ui.Window, preview);
        var narrowControlsRect = WindowRect(ui.Window, controlsPanel);
        Assert.True(narrowPreviewRect.Bottom <= narrowControlsRect.Top + 1,
            $"Expected gradient preview ({narrowPreviewRect}) stacked above controls ({narrowControlsRect}) at 1000px.");
        Assert.True(narrowPreviewRect.Right <= 1000, $"Gradient preview clipped at 1000px: {narrowPreviewRect}");
        Assert.All(tiles, t => Assert.True(WindowRect(ui.Window, t).Right <= 1000, $"Control tile clipped at 1000px: {WindowRect(ui.Window, t)}"));

        // Stopping live sync populates Preview.Layers with Gradient LightingState so non-targeted previews retain stops.
        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.All(ui.Main.Preview.Layers, layer =>
        {
            Assert.NotNull(layer.LightingState);
            Assert.Equal(LightingMode.Gradient, layer.LightingState!.Value.Mode);
            Assert.Equal(3, layer.LightingState.Value.GradientStops.Length);
            Assert.False(layer.LightingState.Value.GradientSpatial);
        });
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_shared_swatches_scenes_and_tab_switches_preserve_per_light_overrides()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        var desk = ui.Main.Devices[2];

        // Start ambient solid colour on all lights, then give Desk lamp a custom warm-white override.
        vm.ColorSwatches[5].SelectCommand.Execute(null); // Ocean
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientOnlyActive, Timeout));
        UiHarness.Pump();

        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();
        var warmWhite = vm.WhiteSwatches[1]; // Warm White 2700K
        warmWhite.SelectCommand.Execute(null);
        vm.BrightnessPercent = 65;
        UiHarness.Pump();

        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride.SolidColor);
        Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);

        // Return to All lights: clicking white swatch, colour swatch, scene card, or switching tabs preserves Desk lamp's override.
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.True(vm.ShowResetAllOverrides);
        Assert.Equal("Reset all (1)", vm.ResetAllOverridesText);

        // 1. White swatch
        var daylight = vm.WhiteSwatches[4]; // Daylight 6500K
        daylight.SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(daylight.Rgb, ui.Host.Config.Lighting.SolidColor);
        Assert.Equal(6500, ui.Host.Config.Lighting.SolidKelvin);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride!.SolidColor);
        Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.Null(bars.Model.LightingOverride);
        Assert.Null(tv.Model.LightingOverride);
        Assert.True(vm.ShowResetAllOverrides);

        // 2. Colour swatch
        var coral = vm.ColorSwatches[0]; // Coral
        coral.SelectCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(coral.Rgb, ui.Host.Config.Lighting.SolidColor);
        Assert.Null(ui.Host.Config.Lighting.SolidKelvin);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride!.SolidColor);
        Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
        Assert.True(vm.ShowResetAllOverrides);

        // 3. Switching to Scenes & effects tab while ambient-only is active
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride.SolidColor);
        Assert.True(vm.ShowResetAllOverrides);

        // 4. Selecting a scene card
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        UiHarness.Pump();
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
        Assert.Equal("aurora", ui.Host.Config.Lighting.SceneId);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride.SolidColor);
        Assert.True(vm.ShowResetAllOverrides);

        // 5. Switching back to Solid colour tab while active
        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride!.SolidColor);

        // 6. Switching tabs while stopped in ambient mode also preserves overrides
        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        vm.IsSceneMode = true;
        UiHarness.Pump();
        Assert.Equal(LightingMode.Scene, ui.Host.Config.Lighting.Mode);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride!.SolidColor);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_room_target_highlights_preview_shows_mixed_state_and_updates_effective_brightness_range()
    {
        var config = UiTests.DemoConfig();
        config.Lighting.Mode = LightingMode.Scene;
        config.Lighting.SceneId = "aurora";
        config.Lighting.Brightness = 0.85;
        // Flow Plus bars + Desk lamp in Room: Desk; TV backlight in Room: Living.
        config.Devices[0].Room = "Desk";
        config.Devices[0].Brightness = 1.00;
        config.Devices[1].Room = "Living";
        config.Devices[1].Brightness = 1.00;
        config.Devices[2].Room = "Desk";
        config.Devices[2].Brightness = 0.75;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        var deskLamp = ui.Main.Devices[2];

        // Start ambient so headlines and live preview are active.
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora on All lights
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        var preview = ui.Window.GetVisualDescendants().OfType<SpatialScenePreview>().Single(p => p.Name == "SpatialScenePreview");
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<Border>(), b => b.Name == "RoomMixedHeaderBadge");
        var targetBadge = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "RoomMixedTargetBadge");
        var solidEffective = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SolidEffectiveBrightnessText");
        var gradientEffective = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "GradientEffectiveBrightnessText");
        var sceneEffective = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SceneEffectiveBrightnessText");

        // All lights: HighlightIds is null, every layer is targeted, mixed badge hidden, effective text hidden.
        Assert.Null(vm.SelectedTargetDeviceIds);
        Assert.Null(preview.HighlightIds);
        Assert.True(preview.IsLayerTargetedForTesting(bars.Id));
        Assert.True(preview.IsLayerTargetedForTesting(tv.Id));
        Assert.True(preview.IsLayerTargetedForTesting(deskLamp.Id));
        Assert.False(vm.IsSelectedRoomMixed);
        Assert.False(targetBadge.IsVisible);
        Assert.False(sceneEffective.IsVisible);

        // Give Desk lamp a different scene (Sunset) so Room: Desk has mixed scenes.
        var sunsetOverride = ui.Host.Config.Lighting.Clone();
        sunsetOverride.Mode = LightingMode.Scene;
        sunsetOverride.SceneId = "sunset";
        sunsetOverride.Brightness = 0.85;
        deskLamp.SetLightingOverride(sunsetOverride);
        UiHarness.Pump();

        // Select Room: Desk -> preview highlights only Desk lights, mixed scenes badge appears, effective range shows 64%–85%.
        var deskRoomTarget = Assert.Single(vm.Targets, t => t.IsRoom && t.RoomKey == "Desk");
        vm.SelectedTarget = deskRoomTarget;
        UiHarness.Pump();

        Assert.Equal([bars.Id, deskLamp.Id], vm.SelectedTargetDeviceIds);
        Assert.Equal([bars.Id, deskLamp.Id], preview.HighlightIds);
        Assert.True(preview.IsLayerTargetedForTesting(bars.Id));
        Assert.True(preview.IsLayerTargetedForTesting(deskLamp.Id));
        Assert.False(preview.IsLayerTargetedForTesting(tv.Id));
        Assert.Equal(3, preview.Layers?.Count);

        Assert.True(vm.IsSelectedRoomMixed);
        Assert.Equal("Mixed scenes", vm.SelectedRoomMixedLabel);
        Assert.Equal("Desk: Mixed scenes at 85%", vm.AmbientHeadline);
        Assert.True(targetBadge.IsVisible);
        Assert.All(vm.Scenes, s => Assert.False(s.IsSelected));

        Assert.True(sceneEffective.IsVisible);
        Assert.Equal("Effective: 64%–85%", sceneEffective.Text);
        var roomTip = ToolTip.GetTip(sceneEffective) as string;
        Assert.NotNull(roomTip);
        Assert.Contains("Flow Plus bars: 85% (85% × 100% cap)", roomTip, StringComparison.Ordinal);
        Assert.Contains("Desk lamp: 64% (85% × 75% cap)", roomTip, StringComparison.Ordinal);

        ui.Screenshot("ambient-room-mixed-scenes");

        // Changing a room member's brightness cap updates the room effective brightness range live.
        deskLamp.BrightnessPercent = 100;
        UiHarness.Pump();
        Assert.Equal("Effective: 85%", sceneEffective.Text);
        Assert.Equal("Effective: 85%", vm.EffectiveBrightnessText);

        bars.BrightnessPercent = 50;
        UiHarness.Pump();
        Assert.Equal("Effective: 43%–85%", sceneEffective.Text);
        Assert.Equal("Effective: 43%–85%", vm.EffectiveBrightnessText);

        // Switch Desk lamp to Solid colour while bars stay on Aurora -> Mixed settings.
        var solidOverride = ui.Host.Config.Lighting.Clone();
        solidOverride.Mode = LightingMode.SolidColor;
        solidOverride.SolidColor = new Rgb(0xFF, 0xA8, 0x5C);
        solidOverride.Brightness = 0.85;
        deskLamp.SetLightingOverride(solidOverride);
        UiHarness.Pump();

        Assert.True(vm.IsSelectedRoomMixed);
        Assert.Equal("Mixed settings", vm.SelectedRoomMixedLabel);
        Assert.Equal("Desk: Mixed settings at 85%", vm.AmbientHeadline);
        Assert.True(targetBadge.IsVisible);

        // Solid tab also shows the room effective brightness range and tooltip.
        vm.IsSolidMode = true;
        UiHarness.Pump();
        Assert.True(solidEffective.IsVisible);
        Assert.Equal("Effective: 43%–85%", solidEffective.Text);
        var solidTip = ToolTip.GetTip(solidEffective) as string;
        Assert.NotNull(solidTip);
        Assert.Contains("Flow Plus bars: 43% (85% × 50% cap)", solidTip, StringComparison.Ordinal);
        Assert.Contains("Desk lamp: 85% (85% × 100% cap)", solidTip, StringComparison.Ordinal);

        // Gradient tab also exposes EffectiveBrightnessToolTip on GradientEffectiveBrightnessText.
        vm.IsGradientMode = true;
        UiHarness.Pump();
        Assert.True(gradientEffective.IsVisible);
        Assert.Equal("Effective: 43%–85%", gradientEffective.Text);
        var gradientTip = ToolTip.GetTip(gradientEffective) as string;
        Assert.NotNull(gradientTip);
        Assert.Contains("Flow Plus bars: 43% (85% × 50% cap)", gradientTip, StringComparison.Ordinal);
        Assert.Contains("Desk lamp: 85% (85% × 100% cap)", gradientTip, StringComparison.Ordinal);

        // Applying Aurora to Room: Desk unifies the room and clears mixed indicators.
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        UiHarness.Pump();
        Assert.False(vm.IsSelectedRoomMixed);
        Assert.Equal(string.Empty, vm.SelectedRoomMixedLabel);
        Assert.False(targetBadge.IsVisible);
        Assert.Equal("Desk: Playing Aurora at 85%", vm.AmbientHeadline);
        Assert.True(vm.Scenes[0].IsSelected);

        // Differing brightnesses on the same scene also trigger Mixed settings.
        var dimAurora = bars.EffectiveLighting.Clone();
        dimAurora.Brightness = 0.50;
        bars.SetLightingOverride(dimAurora);
        UiHarness.Pump();
        Assert.True(vm.IsSelectedRoomMixed);
        Assert.Equal("Mixed settings", vm.SelectedRoomMixedLabel);
        Assert.Equal("Desk: Mixed settings", vm.AmbientHeadline);

        // Selecting a single light highlights only that light, hides room mixed badge, and preserves single-light effective format.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, deskLamp));
        UiHarness.Pump();
        Assert.Equal([deskLamp.Id], vm.SelectedTargetDeviceIds);
        Assert.Equal([deskLamp.Id], preview.HighlightIds);
        Assert.True(preview.IsLayerTargetedForTesting(deskLamp.Id));
        Assert.False(preview.IsLayerTargetedForTesting(bars.Id));
        Assert.False(preview.IsLayerTargetedForTesting(tv.Id));
        Assert.False(vm.IsSelectedRoomMixed);
        Assert.False(targetBadge.IsVisible);
        Assert.Equal("Effective: 85% (85% × 100% cap)", vm.EffectiveBrightnessText);
        Assert.Equal("Effective: 85%", sceneEffective.Text);
        ui.Screenshot("ambient-single-light-highlight");

        // Narrow window width check (1000px) with room mixed state — no clipping or binding errors.
        vm.SelectedTarget = deskRoomTarget;
        ui.Window.Width = 1000;
        UiHarness.Pump();
        Assert.True(WindowRect(ui.Window, targetBadge).Right <= 1000);
        Assert.True(WindowRect(ui.Window, sceneEffective).Right <= 1000);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_reset_all_and_ambient_all_show_inline_undo_bar_and_restore_overrides()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var tv = ui.Main.Devices[1];
        var desk = ui.Main.Devices[2];
        var undoBar = ui.Window.FindControl<UndoBar>("MainUndoBar");
        Assert.NotNull(undoBar);
        var undoButton = undoBar.FindControl<Button>("UndoBarActionButton");
        var dismissButton = undoBar.FindControl<Button>("UndoBarDismissButton");
        Assert.NotNull(undoButton);
        Assert.NotNull(dismissButton);
        var resetAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ResetAllOverridesButton");
        var ambientAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AmbientAllButton");

        Assert.False(undoBar.IsVisible);

        // Start ScreenSync and give Desk lamp a custom warm-white override (mixed mode).
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();

        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();
        var warmWhite = vm.WhiteSwatches[1]; // Warm White 2700K
        warmWhite.SelectCommand.Execute(null);
        vm.BrightnessPercent = 65;
        UiHarness.Pump();

        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.True(resetAllButton.IsVisible);
        Assert.Equal("Reset all (1)", vm.ResetAllOverridesText);

        // 1. Clicking Reset all (1) clears the override and displays the inline Undo banner.
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(desk.HasLightingOverride);
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(resetAllButton.IsVisible);
        Assert.True(vm.IsOverrideUndoVisible);
        Assert.True(undoBar.IsVisible);
        Assert.Equal($"Cleared 1 custom override ({desk.Title}).", vm.OverrideUndoText);
        ui.Screenshot("ambient-reset-all-undo");

        // Verify narrow width (1000 px) layout has no clipping or overlap on Undo banner.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        Assert.True(WindowRect(ui.Window, undoBar).Right <= 1000);
        Assert.False(WindowRect(ui.Window, undoButton).Intersects(WindowRect(ui.Window, dismissButton)));
        ui.Window.Width = 1280;
        UiHarness.Pump();

        // Clicking Undo restores the exact LightingOverride, updates the live engine, and hides the bar.
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.UndoClearedOverridesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(vm.IsOverrideUndoVisible);
        Assert.False(undoBar.IsVisible);
        Assert.True(ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride.SolidColor);
        Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.Equal("Solid", desk.LightingModeBadge);
        Assert.True(resetAllButton.IsVisible);
        Assert.True(ui.Main.IsMixedActive);

        // 2. Requesting Ambient all with 2 overrides immediately switches all lights, shows the non-blocking Undo banner, and Undo restores overrides + shared ScreenSync mode.
        tv.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.Scene,
            SceneId = "aurora",
            Brightness = 0.50,
        });
        UiHarness.Pump();
        Assert.Equal("Reset all (2)", vm.ResetAllOverridesText);

        await vm.RequestAmbientAllCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.True(undoBar.IsVisible);
        Assert.Contains("Cleared 2 custom overrides", vm.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(tv.Title, vm.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(desk.Title, vm.OverrideUndoText, StringComparison.Ordinal);

        engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.UndoClearedOverridesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(undoBar.IsVisible);
        Assert.True(ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsMixedActive);
        Assert.True(ambientAllButton.IsVisible);
        Assert.True(resetAllButton.IsVisible);
        Assert.Equal("Reset all (2)", vm.ResetAllOverridesText);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.True(tv.HasLightingOverride);
        Assert.Equal(LightingMode.Scene, tv.Model.LightingOverride!.Mode);
        Assert.Equal("aurora", tv.Model.LightingOverride.SceneId);
        Assert.Equal(0.50, tv.Model.LightingOverride.Brightness, 3);

        // 3. Clicking Dismiss hides the Undo banner and discards the snapshot.
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(undoBar.IsVisible);

        vm.DismissOverrideUndoCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(undoBar.IsVisible);
        Assert.False(vm.IsOverrideUndoVisible);
        vm.UndoClearedOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasAnyLightingOverrides);

        // 4. Manually creating a new per-light override hides the Undo banner and discards the snapshot.
        desk.SetLightingModeCommand.Execute(LightingMode.SolidColor);
        UiHarness.Pump();
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(undoBar.IsVisible);

        tv.SetLightingModeCommand.Execute(LightingMode.Scene);
        UiHarness.Pump();
        Assert.False(undoBar.IsVisible);
        Assert.False(vm.IsOverrideUndoVisible);
        Assert.False(desk.HasLightingOverride);
        Assert.True(tv.HasLightingOverride);

        // 5. Removing all snapshotted devices hides the Undo banner and discards the snapshot.
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(undoBar.IsVisible);

        await ui.Main.RemoveDeviceAsync(tv);
        UiHarness.Pump();
        Assert.False(undoBar.IsVisible);
        Assert.False(vm.IsOverrideUndoVisible);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public void Spatial_scene_preview_dims_non_targeted_layers_and_keeps_their_actual_state()
    {
        var leftBar = new DeviceConfig { Id = "targeted", Name = "Desk Bars", Sku = "H6056", SegmentCount = 6 };
        var topStrip = new DeviceConfig { Id = "other", Name = "TV Strip", Sku = "H6199", SegmentCount = 6 };

        var layers = new[]
        {
            new PreviewLayer(
                leftBar.Id,
                leftBar.Name,
                LayoutBuilder.ResolveVisualZones(leftBar),
                Colors: null,
                Enabled: true,
                RoomTransform: new RoomTransform(0.2, 0.5, 1.0, 0),
                PhysicalLayout: DeviceGeometryBuilder.Build(leftBar),
                LightingState: new PreviewLightingState(LightingMode.Scene, new Rgb(255, 255, 255), "aurora", 0.85f, true, 0f)),
            new PreviewLayer(
                topStrip.Id,
                topStrip.Name,
                LayoutBuilder.ResolveVisualZones(topStrip),
                Colors: Enumerable.Repeat(new Rgb(20, 60, 220), 6).ToArray(),
                Enabled: true,
                RoomTransform: new RoomTransform(0.8, 0.5, 1.0, 0),
                PhysicalLayout: DeviceGeometryBuilder.Build(topStrip),
                LightingState: new PreviewLightingState(LightingMode.SolidColor, new Rgb(20, 60, 220), "aurora", 0.85f, true, 0f)),
        };

        var preview = new SpatialScenePreview
        {
            Width = 480,
            Height = 220,
            Layers = layers,
            HighlightIds = ["targeted"],
            SceneId = "fireplace",
            SpatialScenes = false,
            BrightnessPercent = 100,
            IsActive = false,
        };
        var window = new Window { Width = 520, Height = 260, Content = preview };
        window.Show();
        UiHarness.Pump();

        using var frameA = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(480, 220), new Vector(96, 96));
        using (var ctx = frameA.CreateDrawingContext())
        {
            preview.Render(ctx);
        }

        // Changing edited SceneId from fireplace (warm red/orange) to ocean (cool blue) must change pixels on the targeted side,
        // while keeping the non-targeted light's region invariant (it renders its actual solid blue live Colors, not the edited scene).
        preview.SceneId = "ocean";
        using var frameB = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(480, 220), new Vector(96, 96));
        using (var ctx = frameB.CreateDrawingContext())
        {
            preview.Render(ctx);
        }

        // Verify steady-state HighlightIds rendering does not blow up allocations compared to warmup.
        var pixelsA = ReadBitmapBgra(frameA);
        var pixelsB = ReadBitmapBgra(frameB);

        var leftDiff = SumRgbDiff(pixelsA, pixelsB, 480, x0: 40, x1: 210, y0: 40, y1: 180);
        var rightDiff = SumRgbDiff(pixelsA, pixelsB, 480, x0: 270, x1: 440, y0: 40, y1: 180);
        Assert.True(leftDiff > 2000, $"Expected targeted light region to change with edited SceneId, got diff={leftDiff}.");
        Assert.Equal(0, rightDiff);

        window.Close();
    }

    [AvaloniaFact]
    public async Task Ambient_gradient_notify_state_and_stop_bar_cache_stops_brush_and_cursors()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsGradientMode = true;
        UiHarness.Pump();
        vm.GradientPresets[0].SelectCommand.Execute(null); // Sunset Glow (3 stops)
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        // Repeated NotifyState() with unchanged stops preserves GradientStops reference and emits no gradient PropertyChanged events.
        var initialStops = vm.GradientStops;
        var gradientNotifications = new List<string?>();
        void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(AmbientPageViewModel.GradientStops)
                or nameof(AmbientPageViewModel.SelectedGradientStopIndex)
                or nameof(AmbientPageViewModel.CanAddGradientStop)
                or nameof(AmbientPageViewModel.CanRemoveGradientStop))
            {
                gradientNotifications.Add(e.PropertyName);
            }
        }

        vm.PropertyChanged += OnVmPropertyChanged;
        try
        {
            for (var i = 0; i < 8; i++)
            {
                vm.NotifyState();
                Assert.Same(initialStops, vm.GradientStops);
            }

            Assert.Empty(gradientNotifications);

            // Editing a stop refreshes GradientStops and raises PropertyChanged.
            vm.HexColor = "#22CC88";
            UiHarness.Pump();
            Assert.NotSame(initialStops, vm.GradientStops);
            Assert.Contains(nameof(AmbientPageViewModel.GradientStops), gradientNotifications);

            // Subsequent idle NotifyState() ticks remain silent and keep the new cached reference.
            var updatedStops = vm.GradientStops;
            gradientNotifications.Clear();
            vm.NotifyState();
            vm.NotifyState();
            Assert.Same(updatedStops, vm.GradientStops);
            Assert.Empty(gradientNotifications);
        }
        finally
        {
            vm.PropertyChanged -= OnVmPropertyChanged;
        }

        // Verify GradientStopBar track brush caching across repeated renders, SelectedIndex changes, and stop edits.
        var bar = new GradientStopBar
        {
            Width = 320,
            Height = 40,
            Stops =
            [
                new Sparkie.Core.Lighting.GradientStop(0.0, new Rgb(255, 107, 74)),
                new Sparkie.Core.Lighting.GradientStop(0.5, new Rgb(224, 68, 138)),
                new Sparkie.Core.Lighting.GradientStop(1.0, new Rgb(49, 46, 129)),
            ],
            SelectedIndex = 0,
        };

        var hostWindow = new Window
        {
            Width = 360,
            Height = 80,
            Content = bar,
        };
        hostWindow.Show();
        UiHarness.Pump();

        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(320, 40), new Vector(96, 96));
        void RenderBar()
        {
            using var ctx = bitmap.CreateDrawingContext();
            bar.Render(ctx);
        }

        RenderBar();
        var brush1 = bar.CachedTrackBrush;
        Assert.NotNull(brush1);

        // Repeated render with identical stops reuses the cached brush.
        RenderBar();
        Assert.Same(brush1, bar.CachedTrackBrush);

        // Changing SelectedIndex does not rebuild the track brush.
        bar.SelectedIndex = 2;
        RenderBar();
        Assert.Same(brush1, bar.CachedTrackBrush);

        // Replacing Stops with a new list having identical stop values still reuses the cached brush.
        bar.Stops =
        [
            new Sparkie.Core.Lighting.GradientStop(0.0, new Rgb(255, 107, 74)),
            new Sparkie.Core.Lighting.GradientStop(0.5, new Rgb(224, 68, 138)),
            new Sparkie.Core.Lighting.GradientStop(1.0, new Rgb(49, 46, 129)),
        ];
        RenderBar();
        Assert.Same(brush1, bar.CachedTrackBrush);

        // Moving a stop rebuilds the track brush.
        bar.Stops =
        [
            new Sparkie.Core.Lighting.GradientStop(0.0, new Rgb(255, 107, 74)),
            new Sparkie.Core.Lighting.GradientStop(0.65, new Rgb(224, 68, 138)),
            new Sparkie.Core.Lighting.GradientStop(1.0, new Rgb(49, 46, 129)),
        ];
        RenderBar();
        var brush2 = bar.CachedTrackBrush;
        Assert.NotNull(brush2);
        Assert.NotSame(brush1, brush2);

        // Recoloring a stop rebuilds the track brush.
        bar.Stops =
        [
            new Sparkie.Core.Lighting.GradientStop(0.0, new Rgb(255, 107, 74)),
            new Sparkie.Core.Lighting.GradientStop(0.65, new Rgb(0, 200, 120)),
            new Sparkie.Core.Lighting.GradientStop(1.0, new Rgb(49, 46, 129)),
        ];
        RenderBar();
        var brush3 = bar.CachedTrackBrush;
        Assert.NotNull(brush3);
        Assert.NotSame(brush2, brush3);

        // Verify GradientStopBar reuses cached Cursor instances across repeated hover OnPointerMoved events.
        var origin = bar.TranslatePoint(new Point(0, 0), hostWindow) ?? new Point(0, 0);
        var centerY = origin.Y + (bar.Bounds.Height * 0.5);
        var handle0Point = new Point(origin.X + 14.0, centerY);
        var handle0Nudge = new Point(origin.X + 16.0, centerY);
        var trackGapPoint = new Point(origin.X + (bar.Bounds.Width * 0.30), centerY);
        var trackGapNudge = new Point(origin.X + (bar.Bounds.Width * 0.35), centerY);

        var initialCrossCursor = bar.Cursor;
        Assert.NotNull(initialCrossCursor);

        hostWindow.MouseMove(trackGapPoint);
        UiHarness.Pump();
        Assert.Same(initialCrossCursor, bar.Cursor);

        hostWindow.MouseMove(trackGapNudge);
        UiHarness.Pump();
        Assert.Same(initialCrossCursor, bar.Cursor);

        hostWindow.MouseMove(handle0Point);
        UiHarness.Pump();
        var handCursor = bar.Cursor;
        Assert.NotNull(handCursor);
        Assert.NotSame(initialCrossCursor, handCursor);

        hostWindow.MouseMove(handle0Nudge);
        UiHarness.Pump();
        Assert.Same(handCursor, bar.Cursor);

        hostWindow.MouseMove(trackGapPoint);
        UiHarness.Pump();
        Assert.Same(initialCrossCursor, bar.Cursor);

        hostWindow.MouseMove(handle0Point);
        UiHarness.Pump();
        Assert.Same(handCursor, bar.Cursor);

        hostWindow.Close();
        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_gradient_stop_while_syncing_debounces_engine_updates_and_preserves_live_preview()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.SelectGradientPreset(LightingGradients.Presets[0]);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.Gradient, Timeout));
        await Task.Delay(120);
        UiHarness.Pump();

        var gradientStopNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AmbientPageViewModel.GradientStops))
            {
                gradientStopNotifications++;
            }
        };

        var layersBefore = ui.Main.Preview.Layers;
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        var stopIndex = 1;
        for (var i = 1; i <= 50; i++)
        {
            stopIndex = vm.MoveGradientStop(stopIndex, 0.15 + (i * 0.014));
        }

        Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Equal(50, gradientStopNotifications);
        Assert.Equal(0.85, vm.GradientStops[stopIndex].Position, 2);
        Assert.True(ui.Main.HasPendingSave);

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
        Assert.Equal(engineUpdatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_hue_in_gradient_mode_while_syncing_debounces_engine_updates_and_preserves_live_preview()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.SelectGradientPreset(LightingGradients.Presets[0]);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.Gradient, Timeout));
        await Task.Delay(120);
        UiHarness.Pump();

        vm.SelectGradientStop(0);
        vm.SaturationPercent = 100;
        await Task.Delay(120);
        UiHarness.Pump();

        var gradientStopNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AmbientPageViewModel.GradientStops))
            {
                gradientStopNotifications++;
            }
        };

        var initialColor = vm.GradientStops[0].Color;
        var layersBefore = ui.Main.Preview.Layers;
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;

        for (var i = 1; i <= 50; i++)
        {
            vm.Hue = i * 6.0;
        }

        Assert.Equal(engineUpdatesBefore, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Equal(50, gradientStopNotifications);
        Assert.NotEqual(initialColor, vm.GradientStops[0].Color);
        Assert.True(ui.Main.HasPendingSave);

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore, Timeout));
        Assert.Equal(engineUpdatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Dragging_gradient_angle_debounces_engine_updates_skips_layer_rebuilds_and_clears_override_undo()
    {
        var cfg = UiTests.DemoConfig();
        cfg.Devices[0].Room = "Desk";
        cfg.Devices[1].Room = "Desk";
        cfg.Devices[2].Room = "Wall";

        await using var ui = UiHarness.Create(cfg);
        ui.ShowPage(AppPage.Ambient);
        var vm = ui.Main.AmbientPage;

        vm.SelectGradientPreset(LightingGradients.Presets[0]);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Host.Config.Lighting.Mode == LightingMode.Gradient, Timeout));
        await Task.Delay(120);
        UiHarness.Pump();

        string[] overrideProps =
        [
            nameof(AmbientPageViewModel.SelectedTargetHasOverride),
            nameof(AmbientPageViewModel.HasAnyOverrides),
            nameof(AmbientPageViewModel.ShowResetAllOverrides),
            nameof(AmbientPageViewModel.ResetAllOverridesText),
            nameof(AmbientPageViewModel.ShowAmbientAllButton),
            nameof(AmbientPageViewModel.AmbientAllConfirmationText),
        ];

        var vmProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmProps.Add(e.PropertyName);

        var deviceProps = RecordNonRuntimeDeviceProperties(ui.Main.Devices);

        // 1. All lights target: debounced updates, unchanged Preview.Layers, no override/device notifications.
        var layersBeforeAll = ui.Main.Preview.Layers;
        var engineUpdatesBeforeAll = ui.Host.Engine.ConfigUpdateCount;
        vmProps.Clear();
        foreach (var list in deviceProps.Values)
        {
            list.Clear();
        }

        vm.GradientAngleDegrees = 15;
        vm.GradientAngleDegrees = 45;
        vm.GradientAngleDegrees = 90;
        vm.GradientAngleDegrees = 180;

        Assert.Equal(engineUpdatesBeforeAll, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeAll, ui.Main.Preview.Layers);
        Assert.Equal(180.0, vm.GradientAngleDegrees);
        Assert.Equal("180° ←", vm.GradientAngleText);
        Assert.Equal(180.0, ui.Host.Config.Lighting.GradientAngleDegrees, 4);
        Assert.True(ui.Main.HasPendingSave);
        Assert.Contains(nameof(AmbientPageViewModel.GradientAngleDegrees), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.GradientAngleText), vmProps);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.All(deviceProps.Values, list => Assert.Empty(list));

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBeforeAll, Timeout));
        Assert.Equal(engineUpdatesBeforeAll + 1, ui.Host.Engine.ConfigUpdateCount);

        // 2. Single-device target: first edit clears override undo snapshot and notifies once; subsequent ticks stay silent.
        var singleDevice = ui.Main.Devices[2];
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, singleDevice));
        UiHarness.Pump();

        vm.GradientAngleDegrees = 45;
        UiHarness.Pump();
        Assert.True(singleDevice.HasLightingOverride);
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(singleDevice.HasLightingOverride);
        Assert.True(vm.IsOverrideUndoVisible);

        await Task.Delay(120);
        UiHarness.Pump();

        var layersBeforeSingle = ui.Main.Preview.Layers;
        var engineUpdatesBeforeSingle = ui.Host.Engine.ConfigUpdateCount;
        vmProps.Clear();
        deviceProps[singleDevice.Id].Clear();

        vm.GradientAngleDegrees = 30;

        Assert.Equal(engineUpdatesBeforeSingle, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeSingle, ui.Main.Preview.Layers);
        Assert.True(singleDevice.HasLightingOverride);
        Assert.False(vm.IsOverrideUndoVisible);
        Assert.Equal(30.0, singleDevice.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedTargetHasOverride), vmProps);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), deviceProps[singleDevice.Id]);

        vmProps.Clear();
        deviceProps[singleDevice.Id].Clear();

        vm.GradientAngleDegrees = 60;
        vm.GradientAngleDegrees = 90;

        Assert.Equal(engineUpdatesBeforeSingle, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeSingle, ui.Main.Preview.Layers);
        Assert.Equal(90.0, singleDevice.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Equal("90° ↓", vm.GradientAngleText);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.Empty(deviceProps[singleDevice.Id]);

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBeforeSingle, Timeout));
        Assert.Equal(engineUpdatesBeforeSingle + 1, ui.Host.Engine.ConfigUpdateCount);

        // 3. Room target: first edit creates overrides on all room devices & notifies once; subsequent ticks stay silent.
        var deskA = ui.Main.Devices[0];
        var deskB = ui.Main.Devices[1];
        vm.SelectedTarget = vm.Targets.Single(t => t.IsRoom && string.Equals(t.RoomName, "Desk", StringComparison.OrdinalIgnoreCase));
        UiHarness.Pump();
        Assert.False(deskA.HasLightingOverride);
        Assert.False(deskB.HasLightingOverride);

        var layersBeforeRoom = ui.Main.Preview.Layers;
        var engineUpdatesBeforeRoom = ui.Host.Engine.ConfigUpdateCount;
        vmProps.Clear();
        deviceProps[deskA.Id].Clear();
        deviceProps[deskB.Id].Clear();

        vm.GradientAngleDegrees = 120;

        Assert.Equal(engineUpdatesBeforeRoom, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeRoom, ui.Main.Preview.Layers);
        Assert.True(deskA.HasLightingOverride);
        Assert.True(deskB.HasLightingOverride);
        Assert.Equal(120.0, deskA.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Equal(120.0, deskB.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedTargetHasOverride), vmProps);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), deviceProps[deskA.Id]);
        Assert.Contains(nameof(DeviceViewModel.HasLightingOverride), deviceProps[deskB.Id]);

        vmProps.Clear();
        deviceProps[deskA.Id].Clear();
        deviceProps[deskB.Id].Clear();

        vm.GradientAngleDegrees = 210;
        vm.GradientAngleDegrees = 270;

        Assert.Equal(engineUpdatesBeforeRoom, ui.Host.Engine.ConfigUpdateCount);
        Assert.Same(layersBeforeRoom, ui.Main.Preview.Layers);
        Assert.Equal(270.0, deskA.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Equal(270.0, deskB.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Equal("270° ↑", vm.GradientAngleText);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.Empty(deviceProps[deskA.Id]);
        Assert.Empty(deviceProps[deskB.Id]);

        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > engineUpdatesBeforeRoom, Timeout));
        Assert.Equal(engineUpdatesBeforeRoom + 1, ui.Host.Engine.ConfigUpdateCount);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_power_toggle_and_gradient_presets_preserve_per_light_overrides_and_show_kept_badge()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        var desk = ui.Main.Devices[2];
        var keptBadge = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "KeptOverridesBadge");
        var resetAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ResetAllOverridesButton");

        // No overrides yet -> kept badge and Reset all are hidden.
        Assert.False(keptBadge.IsVisible);
        Assert.Equal(string.Empty, vm.KeptOverridesBadgeText);

        // Give Desk lamp a custom warm-white override while idle.
        var warmWhite = vm.WhiteSwatches[1]; // Warm White 2700K
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = warmWhite.Rgb,
            SolidKelvin = 2700,
            Brightness = 0.65,
        });
        UiHarness.Pump();

        Assert.True(vm.IsTargetingAllLights);
        Assert.True(keptBadge.IsVisible);
        Assert.Equal("1 custom override kept", vm.KeptOverridesBadgeText);
        Assert.Equal("Reset all (1)", vm.ResetAllOverridesText);

        // 1. Toggling Ambient power on from idle under All lights preserves Desk lamp's override.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
        UiHarness.Pump();

        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(warmWhite.Rgb, desk.Model.LightingOverride.SolidColor);
        Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.Null(bars.Model.LightingOverride);
        Assert.Null(tv.Model.LightingOverride);

        // Turning Ambient off and back on preserves Desk lamp's override.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Main.IsSyncing, Timeout));
        UiHarness.Pump();
        Assert.True(desk.HasLightingOverride);

        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));
        UiHarness.Pump();
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);

        // 2. Switching from Screen Sync via ToggleAmbientCommand under All lights preserves overrides.
        await ui.Main.SetLightingModeAsync(LightingMode.ScreenSync, startIfStopped: true, clearOverrides: false);
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.ScreenSync,
            Brightness = 0.65,
        });
        UiHarness.Pump();
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsMixedActive);
        Assert.True(desk.HasLightingOverride);

        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(LightingMode.ScreenSync, desk.Model.LightingOverride!.Mode);

        // Restore Desk lamp to warm white and add a second override on TV backlight.
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = warmWhite.Rgb,
            SolidKelvin = 2700,
            Brightness = 0.65,
        });
        tv.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.Scene,
            SceneId = "aurora",
            Brightness = 0.50,
        });
        UiHarness.Pump();

        Assert.True(keptBadge.IsVisible);
        Assert.Equal("2 custom overrides kept", vm.KeptOverridesBadgeText);
        Assert.Equal("Reset all (2)", vm.ResetAllOverridesText);

        // 3. Selecting gradient presets under All lights updates shared stops while keeping all overrides intact.
        var presetA = vm.GradientPresets[0];
        presetA.SelectCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(LightingMode.Gradient, ui.Host.Config.Lighting.Mode);
        Assert.Equal(presetA.Model.Stops.Length, ui.Host.Config.Lighting.GradientStops.Count);
        Assert.Equal(presetA.Model.Stops[0].Color, ui.Host.Config.Lighting.GradientStops[0].Color);
        Assert.Null(bars.Model.LightingOverride);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);
        Assert.True(tv.HasLightingOverride);
        Assert.Equal("aurora", tv.Model.LightingOverride!.SceneId);
        Assert.True(keptBadge.IsVisible);
        Assert.Equal("2 custom overrides kept", vm.KeptOverridesBadgeText);

        var presetB = vm.GradientPresets[1];
        presetB.SelectCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(presetB.Model.Stops[0].Color, ui.Host.Config.Lighting.GradientStops[0].Color);
        Assert.True(desk.HasLightingOverride);
        Assert.True(tv.HasLightingOverride);
        ui.Screenshot("ambient-gradient-kept-overrides");

        // Narrow window width (1000 px) check: kept badge and Reset all do not clip or overlap.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        Assert.True(WindowRect(ui.Window, keptBadge).Right <= 1000);
        Assert.True(WindowRect(ui.Window, resetAllButton).Right <= 1000);
        Assert.False(WindowRect(ui.Window, keptBadge).Intersects(WindowRect(ui.Window, resetAllButton)));
        ui.Window.Width = 1280;
        UiHarness.Pump();

        // Targeting an individual light hides the kept overrides badge.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();
        Assert.False(keptBadge.IsVisible);

        // Returning to All lights and clearing all overrides hides the kept overrides badge.
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.True(keptBadge.IsVisible);

        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(keptBadge.IsVisible);
        Assert.Equal(string.Empty, vm.KeptOverridesBadgeText);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scoped_single_light_and_room_reset_open_inline_undo_bar_and_restore_without_altering_other_lights()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Living";
        config.Devices[2].Room = "Desk";

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var bars = ui.Main.Devices[0];
        var tv = ui.Main.Devices[1];
        var desk = ui.Main.Devices[2];
        var undoBar = ui.Window.FindControl<UndoBar>("MainUndoBar");
        Assert.NotNull(undoBar);
        var keptBadge = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "KeptOverridesBadge");

        // Start ambient gradient on all lights.
        vm.GradientPresets[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientOnlyActive, Timeout));
        UiHarness.Pump();

        // Give all 3 lights distinct overrides.
        var warmWhite = vm.WhiteSwatches[1];
        bars.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(60, 140, 255),
            Brightness = 0.70,
        });
        desk.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = warmWhite.Rgb,
            SolidKelvin = 2700,
            Brightness = 0.65,
        });
        tv.SetLightingOverride(new LightingSettings
        {
            Mode = LightingMode.Scene,
            SceneId = "aurora",
            Brightness = 0.50,
        });
        UiHarness.Pump();

        // 1. Resetting a single light opens ClearedOverridesUndoBar with that light's name and leaves other lights untouched.
        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, desk));
        UiHarness.Pump();
        vm.ClearSelectedTargetOverrideCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(desk.HasLightingOverride);
        Assert.True(bars.HasLightingOverride);
        Assert.True(tv.HasLightingOverride);
        Assert.True(vm.IsOverrideUndoVisible);
        Assert.True(undoBar.IsVisible);
        Assert.Equal($"Cleared 1 custom override ({desk.Title}).", vm.OverrideUndoText);

        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.UndoClearedOverridesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(undoBar.IsVisible);
        Assert.True(ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.Equal(new Rgb(60, 140, 255), bars.Model.LightingOverride!.SolidColor);
        Assert.Equal("aurora", tv.Model.LightingOverride!.SceneId);

        // 2. Resetting a room opens ClearedOverridesUndoBar with the cleared room lights and leaves Living room untouched.
        var deskRoomTarget = vm.Targets.Single(t => t.IsRoom && t.RoomKey == "Desk");
        vm.SelectedTarget = deskRoomTarget;
        UiHarness.Pump();
        vm.ClearSelectedTargetOverrideCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(bars.HasLightingOverride);
        Assert.False(desk.HasLightingOverride);
        Assert.True(tv.HasLightingOverride);
        Assert.True(undoBar.IsVisible);
        Assert.Contains("Cleared 2 custom overrides", vm.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(bars.Title, vm.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(desk.Title, vm.OverrideUndoText, StringComparison.Ordinal);
        Assert.DoesNotContain(tv.Title, vm.OverrideUndoText, StringComparison.Ordinal);

        // Switching back to All lights shows both the inline undo bar and the kept overrides badge for TV backlight.
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        Assert.True(undoBar.IsVisible);
        Assert.True(keptBadge.IsVisible);
        Assert.Equal("1 custom override kept", vm.KeptOverridesBadgeText);
        ui.Screenshot("ambient-scoped-room-reset-undo");

        engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;
        vm.UndoClearedOverridesCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(undoBar.IsVisible);
        Assert.True(ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore);
        Assert.True(bars.HasLightingOverride);
        Assert.Equal(new Rgb(60, 140, 255), bars.Model.LightingOverride!.SolidColor);
        Assert.Equal(0.70, bars.Model.LightingOverride.Brightness, 3);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.True(tv.HasLightingOverride);
        Assert.Equal("aurora", tv.Model.LightingOverride!.SceneId);

        // 3. Removing a device from a scoped room undo snapshot prunes it cleanly so Undo still restores remaining devices.
        vm.SelectedTarget = deskRoomTarget;
        UiHarness.Pump();
        vm.ClearSelectedTargetOverrideCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(undoBar.IsVisible);

        await ui.Main.RemoveDeviceAsync(bars);
        UiHarness.Pump();
        Assert.True(undoBar.IsVisible);
        Assert.Equal($"Cleared 1 custom override ({desk.Title}).", vm.OverrideUndoText);

        vm.UndoClearedOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(undoBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);
        Assert.True(tv.HasLightingOverride);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    private static byte[] ReadBitmapBgra(Avalonia.Media.Imaging.RenderTargetBitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var buffer = new byte[stride * size.Height];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(buffer, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), handle.AddrOfPinnedObject(), buffer.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        return buffer;
    }

    private static long SumRgbDiff(byte[] a, byte[] b, int width, int x0, int x1, int y0, int y1)
    {
        long sum = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = ((y * width) + x) * 4;
                sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            }
        }

        return sum;
    }

    [AvaloniaFact]
    public async Task Spatial_scene_preview_isolates_targeted_room_or_light_and_updates_when_devices_change()
    {
        var config = new AppConfig
        {
            Capture = { Backend = Sparkie.Core.Capture.CaptureBackendKind.TestEdges },
            Lighting =
            {
                Mode = LightingMode.Scene,
                SceneId = "aurora",
                SpatialScenes = true,
                SceneDirectionDegrees = 0,
                Brightness = 0.85,
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "tv",
                    Name = "TV backlight",
                    Room = "Living room",
                    Sku = "H6199",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    SegmentCount = 12,
                    Runs = Sparkie.Core.Layout.LayoutBuilder.Perimeter(3, 3, 3, 3, Sparkie.Core.Layout.StartCorner.BottomLeft, clockwise: true, depth: 0.14),
                    CanvasX = 0.5,
                    CanvasY = 0.5,
                    CanvasScale = 1.0,
                },
                new DeviceConfig
                {
                    Id = "lamp",
                    Name = "Floor lamp",
                    Room = "Living room",
                    Sku = "H6072",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    SegmentCount = 6,
                    Runs = Sparkie.Core.Layout.LayoutBuilder.Perimeter(6, 0, 0, 0, Sparkie.Core.Layout.StartCorner.BottomLeft, clockwise: true, depth: 0.14),
                    CanvasX = -0.25,
                    CanvasY = 0.5,
                    CanvasScale = 1.0,
                    CanvasFlipX = true,
                    CanvasFlipY = true,
                },
                new DeviceConfig
                {
                    Id = "desk",
                    Name = "Desk strip",
                    Room = "Office",
                    Sku = "H618A",
                    Transport = TransportKind.Lan,
                    Address = "LAN",
                    SegmentCount = 10,
                    Runs = Sparkie.Core.Layout.LayoutBuilder.Perimeter(0, 0, 0, 10, Sparkie.Core.Layout.StartCorner.BottomLeft, clockwise: true, depth: 0.14),
                    CanvasX = 0.5,
                    CanvasY = 1.25,
                    CanvasScale = 1.0,
                },
            ],
        };

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        vm.IsSceneMode = true;
        UiHarness.Pump();

        var preview = ui.Window.GetVisualDescendants().OfType<SpatialScenePreview>().Single(p => p.Name == "SpatialScenePreview");

        // 1. All lights: no target filter, no scope badge.
        Assert.True(vm.IsTargetingAllLights);
        Assert.Null(vm.SelectedTargetDeviceIds);
        Assert.Null(vm.PreviewScopeLabel);
        Assert.Null(preview.HighlightIds);
        Assert.Null(preview.ScopeLabel);
        Assert.Equal(default, preview.ScopePillRectForTesting);
        Assert.True(preview.DegreePillRectForTesting.Width > 0);
        ui.Screenshot("ambient-scenes-all-lights");

        // 2. Room target ("Living room"): targets TV backlight + Floor lamp, hides Desk strip from animation, shows top-left scope badge.
        var livingRoomTarget = vm.Targets.Single(t => t.IsRoom && t.RoomName == "Living room");
        vm.SelectedTarget = livingRoomTarget;
        UiHarness.Pump();

        Assert.NotNull(vm.SelectedTargetDeviceIds);
        Assert.Equal(2, vm.SelectedTargetDeviceIds.Count);
        Assert.Contains("tv", vm.SelectedTargetDeviceIds);
        Assert.Contains("lamp", vm.SelectedTargetDeviceIds);
        Assert.DoesNotContain("desk", vm.SelectedTargetDeviceIds);
        Assert.Equal("Living room · 2 lights", vm.PreviewScopeLabel);
        Assert.Same(vm.SelectedTargetDeviceIds, preview.HighlightIds);
        Assert.Equal("Living room · 2 lights", preview.ScopeLabel);
        Assert.True(preview.ScopePillRectForTesting.Width > 0);
        Assert.True(preview.DegreePillRectForTesting.Width > 0);
        Assert.False(preview.ScopePillRectForTesting.Intersects(preview.DegreePillRectForTesting));
        ui.Screenshot("ambient-scenes-room-scope");

        // 3. Single light target ("Floor lamp"): targets only the flipped Floor lamp, shows its name in scope badge.
        var floorLampTarget = vm.Targets.Single(t => t.Device?.Id == "lamp");
        vm.SelectedTarget = floorLampTarget;
        UiHarness.Pump();

        Assert.NotNull(vm.SelectedTargetDeviceIds);
        Assert.Single(vm.SelectedTargetDeviceIds);
        Assert.Contains("lamp", vm.SelectedTargetDeviceIds);
        Assert.Equal("Floor lamp", vm.PreviewScopeLabel);
        Assert.Equal("Floor lamp", preview.ScopeLabel);
        Assert.False(preview.ScopePillRectForTesting.Intersects(preview.DegreePillRectForTesting));
        ui.Screenshot("ambient-scenes-single-light-scope");

        // 4. Dynamic updates when Main.Devices changes while a room is targeted.
        vm.SelectedTarget = livingRoomTarget;
        UiHarness.Pump();
        Assert.Equal(2, vm.SelectedTargetDeviceIds!.Count);

        var added = ui.Main.AddDevice(new DeviceConfig
        {
            Id = "accent",
            Name = "Accent bulb",
            Room = "Living room",
            Sku = "H6008",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            SegmentCount = 1,
        });
        UiHarness.Pump();

        Assert.NotNull(vm.SelectedTargetDeviceIds);
        Assert.Equal(3, vm.SelectedTargetDeviceIds.Count);
        Assert.Contains("accent", vm.SelectedTargetDeviceIds);
        Assert.Equal("Living room · 3 lights", vm.PreviewScopeLabel);

        await ui.Main.RemoveDeviceAsync(added);
        UiHarness.Pump();

        Assert.NotNull(vm.SelectedTargetDeviceIds);
        Assert.Equal(2, vm.SelectedTargetDeviceIds.Count);
        Assert.DoesNotContain("accent", vm.SelectedTargetDeviceIds);
        Assert.Equal("Living room · 2 lights", vm.PreviewScopeLabel);

        // 5. Returning to All lights clears scope badge and target set.
        vm.SelectedTarget = vm.Targets.First(t => t.IsAllLights);
        UiHarness.Pump();
        Assert.Null(vm.SelectedTargetDeviceIds);
        Assert.Null(vm.PreviewScopeLabel);
        Assert.Equal(default, preview.ScopePillRectForTesting);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_mixed_room_gradient_mutations_unify_devices_and_sync_presets_badges_and_tooltip()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "desk-left", Name = "Desk Left", Room = "Desk", Sku = "H6056", Transport = TransportKind.Lan, Address = "192.168.1.10", SegmentCount = 12, Brightness = 1.0 },
                new DeviceConfig { Id = "desk-right", Name = "Desk Right", Room = "Desk", Sku = "H6199", Transport = TransportKind.Lan, Address = "192.168.1.11", SegmentCount = 15, Brightness = 0.6 },
            ],
        };
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var deskLeft = ui.Main.Devices.Single(d => d.Id == "desk-left");
        var deskRight = ui.Main.Devices.Single(d => d.Id == "desk-right");

        // Start ambient on Gradient Sunset Glow preset.
        vm.IsGradientMode = true;
        vm.GradientPresets[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        // Give desk-left and desk-right different gradient presets, angles, and spatial settings.
        var leftOverride = ui.Host.Config.Lighting.Clone();
        leftOverride.Mode = LightingMode.Gradient;
        leftOverride.GradientStops = LightingSettings.NormalizeGradientStops([.. LightingGradients.Presets[0].Stops]);
        leftOverride.GradientSpatial = true;
        leftOverride.GradientAngleDegrees = 30;
        deskLeft.SetLightingOverride(leftOverride);

        var rightOverride = ui.Host.Config.Lighting.Clone();
        rightOverride.Mode = LightingMode.Gradient;
        rightOverride.GradientStops = LightingSettings.NormalizeGradientStops([.. LightingGradients.Presets[1].Stops]);
        rightOverride.GradientSpatial = false;
        rightOverride.GradientAngleDegrees = 120;
        deskRight.SetLightingOverride(rightOverride);
        UiHarness.Pump();

        var deskRoomTarget = Assert.Single(vm.Targets, t => t.IsRoom && t.RoomKey == "Desk");
        vm.SelectedTarget = deskRoomTarget;
        UiHarness.Pump();

        // Mixed room with differing gradient stops: no preset highlighted, only RoomMixedTargetBadge shown, tooltip on GradientEffectiveBrightnessText.
        Assert.True(vm.IsSelectedRoomMixed);
        Assert.Equal("Mixed settings", vm.SelectedRoomMixedLabel);
        Assert.All(vm.GradientPresets, p => Assert.False(p.IsSelected));
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<Border>(), b => b.Name == "RoomMixedHeaderBadge");
        var targetBadge = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "RoomMixedTargetBadge");
        Assert.True(targetBadge.IsVisible);

        var gradientEffective = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "GradientEffectiveBrightnessText");
        Assert.True(gradientEffective.IsVisible);
        var tip = ToolTip.GetTip(gradientEffective) as string;
        Assert.NotNull(tip);
        Assert.Contains("Desk Left: 85% (85% × 100% cap)", tip, StringComparison.Ordinal);
        Assert.Contains("Desk Right: 51% (85% × 60% cap)", tip, StringComparison.Ordinal);

        ui.Screenshot("ambient-room-mixed-gradient");

        var vmProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmProps.Add(e.PropertyName);

        // 1. Setting GradientSpatial to true (matching representative desk-left!) still updates desk-right and notifies room state & headline.
        vmProps.Clear();
        vm.GradientSpatial = true;
        UiHarness.Pump();

        Assert.True(deskLeft.Model.LightingOverride!.GradientSpatial);
        Assert.True(deskRight.Model.LightingOverride!.GradientSpatial);
        Assert.Contains(nameof(AmbientPageViewModel.IsSelectedRoomMixed), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedLabel), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedToolTip), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.AmbientHeadline), vmProps);

        // 2. Setting GradientAngleDegrees to 30 (matching representative desk-left!) still updates desk-right,
        // skips layer rebuilds and repeated override/device notifications, and notifies room state & headline.
        string[] overrideProps =
        [
            nameof(AmbientPageViewModel.SelectedTargetHasOverride),
            nameof(AmbientPageViewModel.HasAnyOverrides),
            nameof(AmbientPageViewModel.ShowResetAllOverrides),
            nameof(AmbientPageViewModel.ResetAllOverridesText),
            nameof(AmbientPageViewModel.ShowAmbientAllButton),
            nameof(AmbientPageViewModel.AmbientAllConfirmationText),
        ];
        var deviceProps = new List<string?>();
        deskLeft.PropertyChanged += (_, e) => deviceProps.Add(e.PropertyName);
        deskRight.PropertyChanged += (_, e) => deviceProps.Add(e.PropertyName);

        var layersBefore = ui.Main.Preview.Layers;
        vmProps.Clear();
        deviceProps.Clear();

        vm.GradientAngleDegrees = 30;
        UiHarness.Pump();

        Assert.Same(layersBefore, ui.Main.Preview.Layers);
        Assert.Equal(30.0, deskLeft.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Equal(30.0, deskRight.Model.LightingOverride!.GradientAngleDegrees, 4);
        Assert.Contains(nameof(AmbientPageViewModel.IsSelectedRoomMixed), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.AmbientHeadline), vmProps);
        Assert.All(overrideProps, prop => Assert.DoesNotContain(prop, vmProps));
        Assert.Empty(deviceProps);

        // 3. Selecting a gradient preset unifies stops across the room, notifies room state, clears mixed badge, and selects the preset.
        vmProps.Clear();
        vm.GradientPresets[0].SelectCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(LightingSettings.GradientStopsMatch(deskLeft.Model.LightingOverride!.GradientStops, deskRight.Model.LightingOverride!.GradientStops));
        Assert.False(vm.IsSelectedRoomMixed);
        Assert.False(targetBadge.IsVisible);
        Assert.True(vm.GradientPresets[0].IsSelected);
        Assert.Equal("Desk: Showing 3-stop gradient at 85%", vm.AmbientHeadline);
        Assert.Contains(nameof(AmbientPageViewModel.IsSelectedRoomMixed), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedLabel), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedToolTip), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.AmbientHeadline), vmProps);

        // 4. Diverge desk-right stops, then call ApplyGradientStops (via AddGradientStopCommand) -> unifies stops and clears mixed badge.
        var divergedRight = deskRight.Model.LightingOverride!.Clone();
        divergedRight.GradientStops = LightingSettings.NormalizeGradientStops([.. LightingGradients.Presets[2].Stops]);
        deskRight.SetLightingOverride(divergedRight);
        UiHarness.Pump();
        Assert.True(vm.IsSelectedRoomMixed);
        Assert.All(vm.GradientPresets, p => Assert.False(p.IsSelected));

        vmProps.Clear();
        vm.AddGradientStopCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(LightingSettings.GradientStopsMatch(deskLeft.Model.LightingOverride!.GradientStops, deskRight.Model.LightingOverride!.GradientStops));
        Assert.False(vm.IsSelectedRoomMixed);
        Assert.False(targetBadge.IsVisible);
        Assert.Equal("Desk: Showing 4-stop gradient at 85%", vm.AmbientHeadline);
        Assert.Contains(nameof(AmbientPageViewModel.IsSelectedRoomMixed), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedLabel), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedToolTip), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.AmbientHeadline), vmProps);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Ambient_scene_direction_unifies_mixed_room_and_clears_override_undo_banner()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "desk-left", Name = "Desk Left", Room = "Desk", Sku = "H6056", Transport = TransportKind.Lan, Address = "192.168.1.10", SegmentCount = 12 },
                new DeviceConfig { Id = "desk-right", Name = "Desk Right", Room = "Desk", Sku = "H6199", Transport = TransportKind.Lan, Address = "192.168.1.11", SegmentCount = 15 },
            ],
        };
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Ambient);

        var vm = ui.Main.AmbientPage;
        var deskLeft = ui.Main.Devices.Single(d => d.Id == "desk-left");
        var deskRight = ui.Main.Devices.Single(d => d.Id == "desk-right");

        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing && vm.IsAmbientActive, Timeout));
        UiHarness.Pump();

        // Give desk-left and desk-right different scene directions while sharing Aurora scene.
        var leftOverride = ui.Host.Config.Lighting.Clone();
        leftOverride.Mode = LightingMode.Scene;
        leftOverride.SceneId = "aurora";
        leftOverride.SpatialScenes = true;
        leftOverride.SceneDirectionDegrees = 45;
        deskLeft.SetLightingOverride(leftOverride);

        var rightOverride = leftOverride.Clone();
        rightOverride.SceneDirectionDegrees = 180;
        deskRight.SetLightingOverride(rightOverride);
        UiHarness.Pump();

        var deskRoomTarget = Assert.Single(vm.Targets, t => t.IsRoom && t.RoomKey == "Desk");
        vm.SelectedTarget = deskRoomTarget;
        UiHarness.Pump();

        Assert.True(vm.IsSelectedRoomMixed);
        Assert.Equal("Desk: Mixed settings at 85%", vm.AmbientHeadline);

        var vmProps = new List<string?>();
        vm.PropertyChanged += (_, e) => vmProps.Add(e.PropertyName);

        // Setting SceneDirectionDegrees to 45 (already matching desk-left!) unifies desk-right and refreshes badge & headline.
        vm.SceneDirectionDegrees = 45;
        UiHarness.Pump();

        Assert.Equal(45.0, deskLeft.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal(45.0, deskRight.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.False(vm.IsSelectedRoomMixed);
        Assert.Equal("Desk: Playing Aurora at 85%", vm.AmbientHeadline);
        Assert.Contains(nameof(AmbientPageViewModel.IsSelectedRoomMixed), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedLabel), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.SelectedRoomMixedToolTip), vmProps);
        Assert.Contains(nameof(AmbientPageViewModel.AmbientHeadline), vmProps);

        // Clear all overrides to show the override undo banner, then edit SceneDirectionDegrees on a single light -> clears undo banner.
        vm.SelectedTarget = vm.Targets[0]; // All lights
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(vm.IsOverrideUndoVisible);

        vm.SelectedTarget = vm.Targets.Single(t => ReferenceEquals(t.Device, deskLeft));
        vm.SceneDirectionDegrees = 90;
        UiHarness.Pump();
        Assert.False(vm.IsOverrideUndoVisible);

        // Repeat for room target -> editing SceneDirectionDegrees on a room also clears the override undo banner.
        vm.SelectedTarget = vm.Targets[0]; // All lights
        vm.ClearAllOverridesCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(vm.IsOverrideUndoVisible);

        vm.SelectedTarget = deskRoomTarget;
        vm.SceneDirectionDegrees = 135;
        UiHarness.Pump();
        Assert.False(vm.IsOverrideUndoVisible);
        Assert.Equal(135.0, deskLeft.Model.LightingOverride!.SceneDirectionDegrees, 4);
        Assert.Equal(135.0, deskRight.Model.LightingOverride!.SceneDirectionDegrees, 4);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }
}

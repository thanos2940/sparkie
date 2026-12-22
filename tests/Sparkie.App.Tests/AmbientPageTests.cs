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
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class AmbientPageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Ambient_page_renders_solid_and_scene_controls_and_drives_lights()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Ambient lighting", texts);
        Assert.Contains("Solid colour", texts);
        Assert.Contains("Scenes & effects", texts);
        Assert.Contains("White temperatures", texts);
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
        Assert.Contains("Turn off", texts);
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

        Assert.Contains("Reconnecting…", UiHarness.VisibleTexts(cards[2]));
        Assert.Contains("Bluetooth unavailable", UiHarness.VisibleTexts(cards[1]));
        Assert.DoesNotContain("Reconnecting…", UiHarness.VisibleTexts(cards[0]));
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
        Assert.Equal(2, modeCaptions.Count);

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

    private static void AssertNoOverlaps(IReadOnlyList<Rect> rects)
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

        // Selecting "All lights" and choosing a scene clears all per-light overrides and applies uniformly.
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();
        vm.SelectedTarget = vm.Targets[0];
        UiHarness.Pump();
        vm.Scenes[0].SelectCommand.Execute(null); // Aurora
        UiHarness.Pump();

        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(ui.Main.IsMixedMode);
        Assert.True(ui.Main.IsAmbientOnlyActive);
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
}

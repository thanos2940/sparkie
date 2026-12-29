using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>The redesigned shell rail and the Live sync page.</summary>
public sealed class LiveSyncPageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Idle_live_sync_shows_plain_controls_and_hides_details_until_asked()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        var texts = ui.VisibleTexts().ToList();
        foreach (var expected in new[]
                 {
                     "Live sync", "Off — your lights are back to normal", "Sync off", "Details", "Sync settings", "Part", "All",
                     "Reaction speed", "Balanced", "Brightness", "Relative brightness", "Saturation", "Smooth", "Instant",
                     "Dim", "Full", "True to screen", "Lift dark scenes", "Muted", "Vivid", "More colour settings",
                     "Live preview", "Sync is off", "Lights", "Manage lights", "Flow Plus bars", "TV backlight", "Desk lamp",
                 })
        {
            Assert.Contains(expected, texts);
        }

        // Details are off by default, and there are no made-up delay numbers anywhere.
        Assert.False(ui.Main.SyncPage.ShowDetails);
        Assert.DoesNotContain("Turn sync on to see live details.", texts);
        Assert.DoesNotContain(texts, t => t.Contains("delay", StringComparison.OrdinalIgnoreCase) || t.Contains("latency", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.StartsWith(ui.Main.Devices[0].ModelName + " · ", StringComparison.Ordinal));

        // The old Zones toggle, black-bar toggle and smoothing slider moved off this page (they stay in Settings).
        Assert.DoesNotContain("Ignore black bars", texts);
        Assert.DoesNotContain("Smoothing", texts);

        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        Assert.False(preview.AllowRegionSelection);
        Assert.True(preview.ShowZones);
        Assert.False(preview.ShowAverageGlow);

        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        Assert.DoesNotContain("on", power.Classes);
        Assert.Same(ui.Main.ToggleSyncCommand, power.Command);

        ui.Main.SyncPage.ShowDetails = true;
        UiHarness.Pump();
        texts = ui.VisibleTexts().ToList();
        Assert.Contains("Turn sync on to see live details.", texts);
        Assert.Contains($"{ui.Main.Devices[0].ModelName} · Wi-Fi · {ui.Main.Devices[0].StatusText}", texts);
        ui.Screenshot("idle-sync-details");

        // At the minimum window width the header, the two main cards and the light cards still fit side by side
        // without overlapping or running off the window.
        ui.Main.SyncPage.ShowDetails = false;
        ui.Window.Width = 1000;
        UiHarness.Pump();
        ui.Screenshot("idle-sync-narrow");
        var settingsCard = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Sync settings").GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card")));
        var previewCard = WindowRect(ui.Window, preview.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card")));
        Assert.False(settingsCard.Intersects(previewCard), $"{settingsCard} overlaps {previewCard}");
        Assert.True(previewCard.Right <= 1000, $"The preview card runs off the window: {previewCard}");
        var powerRect = WindowRect(ui.Window, power);
        var chipRect = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("chip")));
        Assert.False(powerRect.Intersects(chipRect));
        Assert.True(powerRect.Right <= 1000, $"The power button runs off the window: {powerRect}");
        foreach (var card in ui.Window.GetVisualDescendants().OfType<ToggleButton>().Where(b => b.Classes.Contains("lightCard")))
        {
            Assert.True(WindowRect(ui.Window, card).Right <= 1000, "A light card runs off the window.");
        }

        AssertNoBindingErrors(ui);
    }

    private static Rect WindowRect(Window window, Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);

    [AvaloniaFact]
    public async Task Clicking_a_light_card_toggles_whether_it_is_used_and_the_gear_opens_its_settings()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        var cards = ui.Window.GetVisualDescendants().OfType<ToggleButton>().Where(b => b.Classes.Contains("lightCard")).ToList();
        Assert.Equal(3, cards.Count);
        var bars = ui.Main.Devices[0];
        Assert.True(bars.Enabled);
        Assert.True(cards[0].IsChecked);

        // A click on the card body (away from the gear) turns the light off for syncing and saves it.
        Click(ui.Window, cards[0], new Point(24, cards[0].Bounds.Height - 12));
        Assert.False(bars.Enabled);
        Assert.False(cards[0].IsChecked);
        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.False(saved.Devices[0].Enabled);

        Click(ui.Window, cards[0], new Point(24, cards[0].Bounds.Height - 12));
        Assert.True(bars.Enabled);

        // Every card has its own gear, a sibling of the card: clicking it opens the light and does not toggle it.
        var gears = ui.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("cardIcon")).ToList();
        Assert.Equal(3, gears.Count);
        Assert.All(gears, g => Assert.Equal("Light settings", ToolTip.GetTip(g)));
        Assert.Equal("Light settings for TV backlight", AutomationProperties.GetName(gears[1]));
        Assert.DoesNotContain(gears[1].GetVisualAncestors(), a => a is ToggleButton);

        var tv = ui.Main.Devices[1];
        Click(ui.Window, gears[1], new Point(gears[1].Bounds.Width / 2, gears[1].Bounds.Height / 2));
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);
        Assert.Same(tv, ui.Main.LightsPage.SelectedDevice);
        Assert.True(tv.Enabled);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Light_card_brightness_slider_updates_config_without_toggling_enabled_and_disables_when_light_is_off()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Brightness = 1.0;
        config.Devices[1].Brightness = 0.75;
        config.Devices[2].Brightness = 0.60;
        config.Devices[2].Enabled = false;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        var lightCards = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(3, lightCards.Count);

        for (var i = 0; i < lightCards.Count; i++)
        {
            var device = ui.Main.Devices[i];
            var slider = Assert.Single(lightCards[i].GetVisualDescendants().OfType<Slider>());
            Assert.Equal(0, slider.Minimum);
            Assert.Equal(100, slider.Maximum);
            Assert.Equal(device.BrightnessPercent, slider.Value);
            Assert.Equal($"Light cap for {device.Title}", AutomationProperties.GetName(slider));
            Assert.Contains("Live sync and Ambient", ToolTip.GetTip(slider) as string ?? string.Empty);
            Assert.Contains("Light cap", UiHarness.VisibleTexts(lightCards[i]));
            // The Light cap slider is a sibling outside the card's ToggleButton.
            Assert.DoesNotContain(slider.GetVisualAncestors(), a => a is ToggleButton);
        }

        var tvCard = lightCards[1];
        var tvSlider = Assert.Single(tvCard.GetVisualDescendants().OfType<Slider>());
        var tv = ui.Main.Devices[1];
        var lampSlider = Assert.Single(lightCards[2].GetVisualDescendants().OfType<Slider>());

        Assert.True(tvSlider.IsEffectivelyEnabled);
        Assert.False(lampSlider.IsEffectivelyEnabled);
        Assert.Equal(60, lampSlider.Value);
        Assert.Contains("60%", UiHarness.VisibleTexts(lightCards[2]));

        ui.Screenshot("sync-light-cards-brightness");

        // Dragging the card's brightness slider updates DeviceConfig.Brightness and persists without toggling Enabled.
        var beforeBrightness = tv.BrightnessPercent;
        DragHorizontal(ui.Window, tvSlider, fromFraction: 0.75, toFraction: 0.35);

        Assert.True(tv.Enabled);
        Assert.True(tv.BrightnessPercent < beforeBrightness, $"Expected brightness to decrease from {beforeBrightness}, got {tv.BrightnessPercent}.");
        Assert.Equal(tv.BrightnessPercent / 100.0, ui.Host.Config.Devices[1].Brightness, 3);

        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(ui.Host.Config.Devices[1].Brightness, saved.Devices[1].Brightness, 3);
        Assert.True(saved.Devices[1].Enabled);

        // Turning the light off disables its inline brightness slider while preserving its saved percentage.
        var savedPercent = tv.BrightnessPercent;
        tv.Enabled = false;
        UiHarness.Pump();
        Assert.False(tvSlider.IsEffectivelyEnabled);
        Assert.Equal(savedPercent, tvSlider.Value);
        Assert.Equal(savedPercent / 100.0, ui.Host.Config.Devices[1].Brightness, 3);

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task All_mode_swaps_the_zones_for_one_average_glow()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        var modeToggle = Assert.Single(ui.Window.GetVisualDescendants().OfType<SyncModeToggle>());
        var radios = modeToggle.GetVisualDescendants().OfType<RadioButton>().Where(r => r.Classes.Contains("segment")).ToList();
        Assert.Equal(2, radios.Count);
        Assert.True(radios[0].IsChecked);

        ui.Main.SettingsPage.IsAllMode = true;
        UiHarness.Pump();
        Assert.False(preview.ShowZones);
        Assert.True(preview.ShowAverageGlow);
        Assert.True(radios[1].IsChecked);
        Assert.False(radios[0].IsChecked);
        Assert.Contains("Every light shows the screen's average colour.", ui.VisibleTexts());

        // Picking Part on the page switches back and is saved.
        radios[0].IsChecked = true;
        UiHarness.Pump();
        Assert.True(ui.Main.SettingsPage.IsPartMode);
        Assert.True(preview.ShowZones);
        Assert.False(preview.ShowAverageGlow);
        Assert.Equal(Sparkie.Core.Color.SyncMode.Part, ui.Host.Config.Color.SyncMode);

        // The glow follows the published screen average while syncing.
        ui.Main.SettingsPage.IsAllMode = true;
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => preview.AverageGlowColor is not null, Timeout), "The preview never got the screen average.");
        Assert.Equal(ui.Main.Preview.ScreenAverage, preview.AverageGlowColor);
        Assert.DoesNotContain("Sync is off", ui.VisibleTexts());
        ui.Screenshot("sync-running-all");
        await ui.Main.StopSyncAsync();
        UiHarness.Pump();
        Assert.Null(preview.AverageGlowColor);
        Assert.Contains("Sync is off", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Details_show_measured_facts_and_each_lights_line_while_syncing()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        var bars = ui.Main.Devices[0];
        Assert.True(await UiHarness.WaitUntilAsync(() => bars.State == OutputState.Running && ui.Main.DetailFacts.Count > 0, Timeout),
            $"State {bars.State}, facts: {string.Join(", ", ui.Main.DetailFacts)}");

        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        Assert.Contains("on", power.Classes);
        Assert.Contains("Sync on", ui.VisibleTexts());
        Assert.DoesNotContain(ui.VisibleTexts(), t => t.StartsWith("Lights updated ", StringComparison.Ordinal));

        var facts = ui.Main.DetailFacts;
        Assert.Contains("Test pattern", facts);
        Assert.Contains(facts, f => f.StartsWith("Screen ", StringComparison.Ordinal) && f.EndsWith(" fps", StringComparison.Ordinal));
        Assert.Contains(facts, f => f.StartsWith("Lights updated ", StringComparison.Ordinal) && f.EndsWith("×/s", StringComparison.Ordinal));
        Assert.Contains(facts, f => f.StartsWith("Colour work ", StringComparison.Ordinal) && f.EndsWith(" ms", StringComparison.Ordinal));
        Assert.Contains(facts[^1], new[] { "Black-bar detection off", "Black bars trimmed", "No black bars" });
        Assert.DoesNotContain(facts, f => f.Contains("delay", StringComparison.OrdinalIgnoreCase) || f.Contains("latency", StringComparison.OrdinalIgnoreCase));

        ui.Main.SyncPage.ShowDetails = true;
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.VisibleTexts().Any(t => t.StartsWith("Lights updated ", StringComparison.Ordinal))
                  && ui.VisibleTexts().Any(t => t.StartsWith(bars.ModelName + " · Wi-Fi · ", StringComparison.Ordinal)), Timeout),
            "Visible: " + string.Join(" | ", ui.VisibleTexts()));
        Assert.DoesNotContain("Turn sync on to see live details.", ui.VisibleTexts());

        // The black-bar fact follows the Settings toggle.
        ui.Main.SettingsPage.LetterboxDetection = false;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.DetailFacts.Count > 0 && ui.Main.DetailFacts[^1] == "Black-bar detection off", Timeout),
            "Facts: " + string.Join(", ", ui.Main.DetailFacts));
        ui.Screenshot("sync-running-details");

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.Main.DetailFacts);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Ambient_mode_shows_ambient_overlay_and_turn_off_action_and_switches_to_screen_sync_in_one_click()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        // Start solid colour ambient lighting.
        ui.Main.AmbientPage.ColorSwatches[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Main.Devices[0].State == OutputState.Running, Timeout));
        Assert.True(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.True(ui.Main.IsAmbientActive);

        // Switch to Live sync page: screen sync is off, ambient overlay and Turn off button are shown.
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Switch to sync", texts);
        Assert.Contains("Stop lighting", texts);
        Assert.Contains("Ambient lighting is active", texts);
        Assert.Contains(ui.Main.AmbientPreviewOverlayText, texts);
        Assert.Contains("Switch to live sync", texts);
        Assert.DoesNotContain("Sync is off", texts);

        var power = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        Assert.DoesNotContain("on", power.Classes);
        var turnOff = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Stop lighting"));
        Assert.True(turnOff.IsVisible);
        Assert.Same(ui.Main.TurnOffCommand, turnOff.Command);

        ui.Screenshot("sync-page-while-ambient-active");

        // Verify header layout fits cleanly at minimum width (1000 px) with Turn off button visible.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        ui.Screenshot("sync-page-while-ambient-active-narrow");
        var powerRect = WindowRect(ui.Window, power);
        var turnOffRect = WindowRect(ui.Window, turnOff);
        var chipRect = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("chip")));
        Assert.False(turnOffRect.Intersects(powerRect), $"{turnOffRect} overlaps {powerRect}");
        Assert.False(turnOffRect.Intersects(chipRect), $"{turnOffRect} overlaps {chipRect}");
        Assert.True(powerRect.Right <= 1000, $"The power button runs off the window: {powerRect}");

        // Clicking SyncPage power button switches to ScreenSync in one click without stopping the engine.
        var engineStopped = false;
        ui.Main.SyncStateChanged += () =>
        {
            if (!ui.Main.IsSyncing)
            {
                engineStopped = true;
            }
        };

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(engineStopped);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.Contains("on", power.Classes);
        Assert.False(turnOff.IsVisible);
        Assert.Contains("Sync on", ui.VisibleTexts());
        Assert.DoesNotContain("Ambient lighting is active", ui.VisibleTexts());

        // Start ambient again and verify secondary Turn off button stops lighting completely.
        ui.Main.AmbientPage.Scenes[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        UiHarness.Pump();
        Assert.True(turnOff.IsVisible);

        await ui.Main.TurnOffCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.False(turnOff.IsVisible);
        Assert.Contains("Sync is off", ui.VisibleTexts());
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Light_cards_show_live_colour_strips_and_a_note_only_for_a_problem()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        var cards = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(ui.Main.Devices.Count, cards.Count);
        ColorStrip StripOf(LightCardControl card) => Assert.Single(card.GetVisualDescendants().OfType<ColorStrip>());
        List<string> TextsOf(LightCardControl card) => UiHarness.VisibleTexts(card).ToList();

        // Every card's strip follows its light's colours while syncing on this page.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => cards.All(c => StripOf(c).Colors is { Count: > 0 }), Timeout),
            "Strips: " + string.Join(", ", cards.Select(c => StripOf(c).Colors?.Count ?? -1)));
        foreach (var card in cards)
        {
            var device = Assert.IsType<DeviceViewModel>(card.DataContext);
            Assert.Same(device.VisualColors, StripOf(card).Colors);
            Assert.DoesNotContain("Reconnecting…", TextsOf(card));
        }

        await ui.Main.StopSyncAsync();
        UiHarness.Pump();

        // A light connecting again after it had been running shows "Reconnecting…" on its own card only.
        var bars = ui.Main.Devices[0];
        var barsCard = cards.Single(c => ReferenceEquals(c.DataContext, bars));
        bars.ApplyRuntime(new Core.Engine.DeviceSnapshot(bars.Id, bars.Title, [], [], OutputState.Running, "Streaming", 30, 30, []));
        UiHarness.Pump();
        Assert.False(bars.HasProblem);
        Assert.DoesNotContain("Reconnecting…", TextsOf(barsCard));

        bars.ApplyRuntime(OutputState.Connecting, "Connecting");
        UiHarness.Pump();
        Assert.True(bars.HasProblem);
        Assert.Contains("Reconnecting…", TextsOf(barsCard));
        Assert.All(cards.Where(c => c != barsCard), c => Assert.DoesNotContain("Reconnecting…", TextsOf(c)));

        // It goes away again once the problem does.
        bars.ClearRuntime("Not syncing");
        UiHarness.Pump();
        Assert.False(bars.HasProblem);
        Assert.DoesNotContain("Reconnecting…", TextsOf(barsCard));
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Light_card_mode_button_is_a_sibling_isolated_from_toggle_hover_press_and_disabled_opacity()
    {
        var config = UiTests.DemoConfig();
        config.Devices[2].Enabled = false;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        var cards = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(3, cards.Count);

        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var device = ui.Main.Devices[i];
            var toggle = Assert.Single(card.GetVisualDescendants().OfType<ToggleButton>(), b => b.Classes.Contains("lightCard"));
            var gear = Assert.Single(card.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("cardIcon"));
            var modeButton = Assert.Single(card.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("modePill"));
            var slider = Assert.Single(card.GetVisualDescendants().OfType<Slider>());
            var strip = Assert.Single(card.GetVisualDescendants().OfType<ColorStrip>());

            // None of the sibling controls are nested inside ToggleButton.lightCard.
            Assert.DoesNotContain(gear.GetVisualAncestors(), a => a is ToggleButton);
            Assert.DoesNotContain(modeButton.GetVisualAncestors(), a => a is ToggleButton);
            Assert.DoesNotContain(slider.GetVisualAncestors(), a => a is ToggleButton);
            Assert.DoesNotContain(strip.GetVisualAncestors(), a => a is ToggleButton);

            // Logical document/Tab order: card toggle -> settings button -> mode button -> Light cap slider.
            var focusables = card.GetVisualDescendants()
                .OfType<Control>()
                .Where(c => ReferenceEquals(c, toggle) || ReferenceEquals(c, gear) || ReferenceEquals(c, modeButton) || ReferenceEquals(c, slider))
                .ToList();
            Assert.Equal([toggle, gear, modeButton, slider], focusables);

            Assert.Equal($"Use {device.Title}", AutomationProperties.GetName(toggle));
            Assert.Equal($"Light settings for {device.Title}", AutomationProperties.GetName(gear));
            Assert.Equal($"Lighting mode for {device.Title}", AutomationProperties.GetName(modeButton));
            Assert.Equal($"Light cap for {device.Title}", AutomationProperties.GetName(slider));
        }

        // Hovering and pressing the mode button never activates hover/pressed on ToggleButton.lightCard or toggles Enabled.
        var firstCard = cards[0];
        var firstToggle = Assert.Single(firstCard.GetVisualDescendants().OfType<ToggleButton>(), b => b.Classes.Contains("lightCard"));
        var firstMode = Assert.Single(firstCard.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("modePill"));
        firstMode.BringIntoView();
        UiHarness.Pump();
        var modeCenter = WindowRect(ui.Window, firstMode).Center;

        ui.Window.MouseMove(modeCenter);
        UiHarness.Pump();
        Assert.True(firstMode.IsPointerOver);
        Assert.False(firstToggle.IsPointerOver);

        ui.Window.MouseDown(modeCenter, MouseButton.Left);
        UiHarness.Pump();
        Assert.True(firstMode.IsPressed);
        Assert.False(firstToggle.IsPressed);
        Assert.False(firstToggle.IsPointerOver);

        ui.Window.MouseUp(modeCenter, MouseButton.Left);
        UiHarness.Pump();
        Assert.True(ui.Main.Devices[0].Enabled);

        // Disabling a light dims ToggleButton.lightCard without dimming the sibling mode button.
        var disabledCard = cards[2];
        var disabledToggle = Assert.Single(disabledCard.GetVisualDescendants().OfType<ToggleButton>(), b => b.Classes.Contains("lightCard"));
        var disabledMode = Assert.Single(disabledCard.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("modePill"));
        Assert.True(disabledToggle.Opacity < 0.9, $"Expected disabled card header toggle to be dimmed, got {disabledToggle.Opacity}.");
        Assert.Equal(1.0, disabledMode.Opacity);
        Assert.True(disabledMode.IsEffectivelyEnabled);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Rail_has_five_icon_items_in_page_order_and_follows_the_current_page()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var rail = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("nav"));
        var items = rail.Items.OfType<ListBoxItem>().ToList();
        Assert.Equal(6, items.Count);
        Assert.Equal(Enum.GetValues<AppPage>().Length, items.Count);
        var labels = items.Select(i => i.GetVisualDescendants().OfType<TextBlock>().Single().Text).ToList();
        Assert.Equal(["Sync", "Ambient", "Lights", "Layout", "Settings", "Log"], labels);
        Assert.All(items, i => Assert.Single(i.GetVisualDescendants().OfType<PathIcon>()));
        Assert.All(items, i => Assert.NotNull(ToolTip.GetTip(i)));

        // The old rail status block and sync button are gone: the power button on Live sync replaces them.
        Assert.DoesNotContain(ui.Window.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("sync"));
        Assert.Contains(rail.GetVisualAncestors().OfType<Border>(), b => Math.Abs(b.Bounds.Width - 84) < 0.5);

        ui.Main.CurrentPage = AppPage.Lights;
        UiHarness.Pump();
        Assert.Equal(2, rail.SelectedIndex);

        rail.SelectedIndex = 4;
        UiHarness.Pump();
        Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Sync_grid_stays_symmetric_with_smooth_blend_off_and_on_at_1000_and_1280()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        foreach (var width in new[] { 1280.0, 1000.0 })
        {
            ui.Window.Width = width;
            foreach (var blendOn in new[] { false, true })
            {
                ui.Main.SettingsPage.IsBlendTransition = blendOn;
                UiHarness.Pump();

                var sliders = ui.Window.GetVisualDescendants().OfType<Slider>().ToList();
                var reaction = sliders.Single(s => AutomationProperties.GetName(s) == "Reaction speed");
                var brightness = sliders.Single(s => AutomationProperties.GetName(s) == "Brightness");
                var relBrightness = sliders.Single(s => AutomationProperties.GetName(s) == "Relative brightness");
                var saturation = sliders.Single(s => AutomationProperties.GetName(s) == "Saturation");

                var reactionRect = WindowRect(ui.Window, reaction);
                var brightnessRect = WindowRect(ui.Window, brightness);
                var relRect = WindowRect(ui.Window, relBrightness);
                var satRect = WindowRect(ui.Window, saturation);

                // Row 0 sliders align vertically and Row 1 sliders align vertically with no gap under Brightness.
                Assert.True(Math.Abs(reactionRect.Top - brightnessRect.Top) < 1.0,
                    $"Width {width}, blend {blendOn}: Reaction ({reactionRect.Top}) vs Brightness ({brightnessRect.Top})");
                Assert.True(Math.Abs(relRect.Top - satRect.Top) < 1.0,
                    $"Width {width}, blend {blendOn}: RelBrightness ({relRect.Top}) vs Saturation ({satRect.Top})");
                Assert.True(relRect.Top > reactionRect.Bottom && relRect.Top - reactionRect.Bottom < 65,
                    $"Width {width}, blend {blendOn}: unexpected gap between Row 0 and Row 1 ({relRect.Top - reactionRect.Bottom:F1}px)");

                var blendToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
                    .Single(t => Equals(t.OffContent, "Smooth blend"));
                var blendRect = WindowRect(ui.Window, blendToggle);
                Assert.True(blendRect.Top > relRect.Bottom,
                    $"Width {width}, blend {blendOn}: Smooth blend ({blendRect.Top}) should sit below Row 1 ({relRect.Bottom})");

                if (blendOn)
                {
                    var ignoreSlider = sliders.Single(s => AutomationProperties.GetName(s) == "Ignore small changes");
                    var ignoreRect = WindowRect(ui.Window, ignoreSlider);
                    Assert.True(ignoreSlider.IsEffectivelyVisible);
                    Assert.True(ignoreRect.Top > blendRect.Bottom);
                    ui.Screenshot($"sync-blend-on-{(int)width}");
                }
            }
        }

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Light_card_list_adapts_columns_and_aligns_flush_right_on_sync_and_ambient_pages()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        foreach (var page in new[] { AppPage.Sync, AppPage.Ambient })
        {
            ui.ShowPage(page);

            foreach (var (width, expectedColumns) in new[] { (1280.0, 3), (1000.0, 2) })
            {
                ui.Window.Width = width;
                UiHarness.Pump();

                var list = Assert.Single(ui.Window.GetVisualDescendants().OfType<LightCardList>());
                var grid = Assert.Single(list.GetVisualDescendants().OfType<ResponsiveUniformGrid>());
                Assert.Equal(expectedColumns, grid.Columns);

                var cards = list.GetVisualDescendants().OfType<LightCardControl>().ToList();
                Assert.Equal(3, cards.Count);

                var listRect = WindowRect(ui.Window, list);
                var firstRowCards = cards.Take(expectedColumns).Select(c => WindowRect(ui.Window, c)).ToList();

                // Cards in the first row have equal width and align flush with the right edge of LightCardList.
                for (var i = 1; i < firstRowCards.Count; i++)
                {
                    Assert.True(Math.Abs(firstRowCards[i].Width - firstRowCards[0].Width) < 1.5,
                        $"{page} @ {width}: unequal card widths {firstRowCards[0].Width:F1} vs {firstRowCards[i].Width:F1}");
                }

                Assert.True(Math.Abs(firstRowCards[^1].Right - listRect.Right) < 2.0,
                    $"{page} @ {width}: right edge {firstRowCards[^1].Right:F1} != list right {listRect.Right:F1}");
            }
        }

        // Verify DetailsLine wraps up to 2 lines at 1000px with ShowDetails enabled.
        ui.ShowPage(AppPage.Sync);
        ui.Window.Width = 1000;
        ui.Main.SyncPage.ShowDetails = true;
        UiHarness.Pump();
        ui.Screenshot("idle-sync-details-narrow");

        var detailBlocks = ui.Window.GetVisualDescendants().OfType<LightCardControl>()
            .Select(c => c.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == ((DeviceViewModel)c.DataContext!).DetailsLine))
            .ToList();
        Assert.Equal(3, detailBlocks.Count);
        Assert.All(detailBlocks, tb =>
        {
            Assert.Equal(Avalonia.Media.TextWrapping.Wrap, tb.TextWrapping);
            Assert.Equal(2, tb.MaxLines);
        });

        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Narrow_sync_mode_captions_and_preview_overlays_fit_cleanly_at_1000px()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        ui.Window.Width = 1000;
        UiHarness.Pump();

        // Part and All captions inside SyncModeToggle should both occupy 2 balanced lines (matching heights).
        var modeToggle = Assert.Single(ui.Window.GetVisualDescendants().OfType<SyncModeToggle>());
        var captions = modeToggle.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("caption") && t.IsEffectivelyVisible)
            .ToList();
        Assert.Equal(2, captions.Count);
        Assert.True(Math.Abs(captions[0].Bounds.Height - captions[1].Bounds.Height) < 2.0,
            $"Part caption height ({captions[0].Bounds.Height:F1}) != All caption height ({captions[1].Bounds.Height:F1})");

        // Sync is off overlay fits inside the ScreenPreview screen rectangle.
        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<ScreenPreview>());
        Assert.True(preview.TryGetScreenRect(out var screenRect, out _));
        var previewOrigin = preview.TranslatePoint(default, ui.Window) ?? throw new InvalidOperationException();
        var screenInWindow = new Rect(previewOrigin + screenRect.Position, screenRect.Size);

        var syncOffTitle = ui.Window.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && t.Text == "Sync is off");
        var syncOffOverlay = WindowRect(ui.Window, syncOffTitle.GetVisualAncestors().OfType<Border>().First());
        Assert.True(screenInWindow.Contains(syncOffOverlay.TopLeft) && screenInWindow.Contains(syncOffOverlay.BottomRight),
            $"Sync is off overlay {syncOffOverlay} exceeds screen rect {screenInWindow}");

        // Ambient lighting is active overlay also fits inside the ScreenPreview screen rectangle at 1000px.
        ui.Main.AmbientPage.ColorSwatches[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));
        UiHarness.Pump();

        var ambientTitle = ui.Window.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && t.Text == "Ambient lighting is active");
        var ambientOverlay = WindowRect(ui.Window, ambientTitle.GetVisualAncestors().OfType<Border>().First());
        Assert.True(screenInWindow.Contains(ambientOverlay.TopLeft) && screenInWindow.Contains(ambientOverlay.BottomRight),
            $"Ambient overlay {ambientOverlay} exceeds screen rect {screenInWindow}");

        await ui.Main.TurnOffCommand.ExecuteAsync(null);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ToggleSync_with_per_light_overrides_in_ambient_only_active_state_confirms_on_sync_and_non_sync_pages()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        // Start solid colour ambient lighting and give one light a custom ambient override.
        ui.Main.AmbientPage.ColorSwatches[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive && ui.Main.Devices[0].State == OutputState.Running, Timeout));

        var desk = ui.Main.Devices[2];
        desk.SetLightingModeCommand.Execute(Sparkie.Core.Lighting.LightingMode.Scene);
        UiHarness.Pump();

        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.False(ui.Main.HasScreenSyncLights);
        Assert.True(ui.Main.HasAnyLightingOverrides);

        var confirmBar = ui.Window.FindControl<Border>("SyncOverrideConfirmationBar");
        Assert.NotNull(confirmBar);
        Assert.False(confirmBar.IsVisible);

        // On SyncPage, ToggleSyncCommand opens the confirmation banner without clearing overrides.
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.True(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.True(confirmBar.IsVisible);
        Assert.Contains("1 custom override", ui.Main.SyncOverrideConfirmationText, StringComparison.Ordinal);
        Assert.Contains(desk.Title, ui.Main.SyncOverrideConfirmationText, StringComparison.Ordinal);
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsAmbientOnlyActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        ui.Screenshot("sync-override-confirm-sync-page");

        // Repeated ToggleSyncCommand triggers remain a safe no-op while the banner is open.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.True(confirmBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsAmbientOnlyActive);

        // Cancel dismisses the banner and preserves overrides and ambient state.
        ui.Main.CancelSyncOverrideClearCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.False(confirmBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        Assert.True(ui.Main.IsAmbientOnlyActive);

        // Triggering ToggleSyncCommand from a non-sync page (e.g. Ambient via Ctrl+Shift+S) shows the banner in place.
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);
        Assert.True(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.True(confirmBar.IsVisible);
        Assert.True(desk.HasLightingOverride);
        ui.Screenshot("sync-override-confirm-ambient-page");

        // Confirming switches to screen sync and clears all overrides.
        await ui.Main.ConfirmSyncOverrideClearCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.False(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.False(confirmBar.IsVisible);
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);

        await ui.Main.StopSyncAsync();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task ToggleSync_with_per_light_overrides_in_idle_state_confirms_and_auto_dismisses_when_overrides_change()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Ambient);

        // Configure ambient global mode with a per-light override, then stop so the app is idle.
        ui.Main.AmbientPage.ColorSwatches[0].SelectCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientActive, Timeout));

        var bars = ui.Main.Devices[0];
        var desk = ui.Main.Devices[2];
        desk.SetLightingModeCommand.Execute(Sparkie.Core.Lighting.LightingMode.Scene);
        UiHarness.Pump();

        await ui.Main.TurnOffCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.HasScreenSyncLights);
        Assert.True(ui.Main.HasAnyLightingOverrides);

        var confirmBar = ui.Window.FindControl<Border>("SyncOverrideConfirmationBar");
        Assert.NotNull(confirmBar);

        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        // Triggering ToggleSyncCommand while idle opens confirmation without starting sync or clearing overrides.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.True(confirmBar.IsVisible);
        Assert.False(ui.Main.IsSyncing);
        Assert.True(desk.HasLightingOverride);

        // Switching any light back to ScreenSync makes HasScreenSyncLights true and auto-dismisses the banner.
        bars.SetLightingModeCommand.Execute(Sparkie.Core.Lighting.LightingMode.ScreenSync);
        UiHarness.Pump();
        Assert.True(ui.Main.HasScreenSyncLights);
        Assert.False(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.False(confirmBar.IsVisible);

        // Restore bars override so HasScreenSyncLights is false again, re-open confirmation, then clear the remaining override manually.
        bars.ClearLightingOverrideCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasScreenSyncLights);

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.True(confirmBar.IsVisible);

        desk.ClearLightingOverrideCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.False(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.False(confirmBar.IsVisible);

        // Re-apply override, re-open confirmation, and confirm Sync all & clear to start screen sync.
        desk.SetLightingModeCommand.Execute(Sparkie.Core.Lighting.LightingMode.Scene);
        UiHarness.Pump();
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(confirmBar.IsVisible);

        await ui.Main.ConfirmSyncOverrideClearCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncOverrideConfirmationOpen);
        Assert.False(confirmBar.IsVisible);
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);

        await ui.Main.StopSyncAsync();
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Live_sync_override_clear_shows_inline_undo_bar_and_restores_overrides_shared_settings_and_stopped_state()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        var syncVm = ui.Main.SyncPage;
        var tv = ui.Main.Devices[1];
        var desk = ui.Main.Devices[2];

        var undoBar = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ClearedOverridesUndoBar");
        var undoButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "UndoClearedOverridesButton");
        var dismissButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DismissClearedOverridesButton");

        Assert.False(undoBar.IsVisible);
        Assert.Contains("banner", undoBar.Classes);
        Assert.Contains("info", undoBar.Classes);

        // 1. Running mixed state: SyncAllConfirmationBar -> Sync all & clear shows ClearedOverridesUndoBar across Sync, Ambient, and Main.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();

        desk.SetLightingOverride(new Sparkie.Core.Lighting.LightingSettings
        {
            Mode = Sparkie.Core.Lighting.LightingMode.SolidColor,
            SolidColor = new Sparkie.Core.Color.Rgb(255, 180, 90),
            SolidKelvin = 2700,
            Brightness = 0.65,
        });
        tv.SetLightingOverride(new Sparkie.Core.Lighting.LightingSettings
        {
            Mode = Sparkie.Core.Lighting.LightingMode.Scene,
            SceneId = "aurora",
            Brightness = 0.50,
        });
        UiHarness.Pump();

        Assert.True(ui.Main.IsMixedActive);
        await syncVm.RequestSyncAllCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(syncVm.IsSyncAllConfirmationOpen);

        await syncVm.ConfirmSyncAllCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(syncVm.IsSyncAllConfirmationOpen);
        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.True(syncVm.IsOverrideUndoVisible);
        Assert.True(ui.Main.AmbientPage.IsOverrideUndoVisible);
        Assert.True(undoBar.IsVisible);
        Assert.Contains("Cleared 2 custom overrides", syncVm.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(tv.Title, syncVm.OverrideUndoText, StringComparison.Ordinal);
        Assert.Contains(desk.Title, syncVm.OverrideUndoText, StringComparison.Ordinal);
        ui.Screenshot("live-sync-override-undo");

        // Verify narrow width (1000 px) layout has no clipping or overlap on Undo banner.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        var barOrigin = undoBar.TranslatePoint(default, ui.Window);
        var undoOrigin = undoButton.TranslatePoint(default, ui.Window);
        var dismissOrigin = dismissButton.TranslatePoint(default, ui.Window);
        Assert.NotNull(barOrigin);
        Assert.NotNull(undoOrigin);
        Assert.NotNull(dismissOrigin);
        var barRect = new Rect(barOrigin.Value, undoBar.Bounds.Size);
        var undoRect = new Rect(undoOrigin.Value, undoButton.Bounds.Size);
        var dismissRect = new Rect(dismissOrigin.Value, dismissButton.Bounds.Size);
        Assert.True(barRect.Right <= 1000);
        Assert.False(undoRect.Intersects(dismissRect));
        ui.Window.Width = 1280;
        UiHarness.Pump();

        // Clicking Undo restores both overrides and keeps Live sync running.
        var engineUpdatesBefore = ui.Host.Engine.ConfigUpdateCount;
        await syncVm.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(syncVm.IsOverrideUndoVisible);
        Assert.False(ui.Main.AmbientPage.IsOverrideUndoVisible);
        Assert.False(undoBar.IsVisible);
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsMixedActive);
        Assert.True(ui.Host.Engine.ConfigUpdateCount > engineUpdatesBefore);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.SolidColor, desk.Model.LightingOverride!.Mode);
        Assert.Equal(2700, desk.Model.LightingOverride.SolidKelvin);
        Assert.Equal(0.65, desk.Model.LightingOverride.Brightness, 3);
        Assert.True(tv.HasLightingOverride);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.Scene, tv.Model.LightingOverride!.Mode);
        Assert.Equal("aurora", tv.Model.LightingOverride.SceneId);
        Assert.Equal(0.50, tv.Model.LightingOverride.Brightness, 3);

        // 2. Stopped state: SyncOverrideConfirmationBar -> Sync all & clear starts Live sync; Undo stops lighting and restores shared ambient settings + overrides.
        await ui.Main.TurnOffCommand.ExecuteAsync(null);
        UiHarness.Pump();

        tv.ClearLightingOverride();
        ui.Host.Config.Lighting.Mode = Sparkie.Core.Lighting.LightingMode.SolidColor;
        ui.Host.Config.Lighting.SolidColor = new Sparkie.Core.Color.Rgb(24, 96, 180);
        ui.Host.Config.Lighting.SolidKelvin = 3200;
        ui.Host.Config.Lighting.Brightness = 0.70;
        ui.Main.RefreshLightingStatus();
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.HasScreenSyncLights);
        Assert.True(desk.HasLightingOverride);

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncOverrideConfirmationOpen);

        await ui.Main.ConfirmSyncOverrideClearCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();

        Assert.False(ui.Main.HasAnyLightingOverrides);
        Assert.True(ui.Main.IsSyncing);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(syncVm.IsOverrideUndoVisible);
        Assert.True(undoBar.IsVisible);
        Assert.Equal($"Cleared 1 custom override ({desk.Title}).", syncVm.OverrideUndoText);

        await syncVm.UndoClearedOverridesCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(syncVm.IsOverrideUndoVisible);
        Assert.False(ui.Main.AmbientPage.IsOverrideUndoVisible);
        Assert.False(undoBar.IsVisible);
        Assert.Equal(Sparkie.Core.Lighting.LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal(new Sparkie.Core.Color.Rgb(24, 96, 180), ui.Host.Config.Lighting.SolidColor);
        Assert.Equal(3200, ui.Host.Config.Lighting.SolidKelvin);
        Assert.Equal(0.70, ui.Host.Config.Lighting.Brightness, 3);
        Assert.True(desk.HasLightingOverride);
        Assert.Equal(2700, desk.Model.LightingOverride!.SolidKelvin);

        // 3. Dismiss clears the undo banner across SyncPage and AmbientPage.
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        UiHarness.Pump();
        await ui.Main.ConfirmSyncOverrideClearCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, Timeout));
        UiHarness.Pump();
        Assert.True(syncVm.IsOverrideUndoVisible);
        Assert.True(ui.Main.AmbientPage.IsOverrideUndoVisible);

        syncVm.DismissOverrideUndoCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(syncVm.IsOverrideUndoVisible);
        Assert.False(ui.Main.AmbientPage.IsOverrideUndoVisible);
        Assert.False(undoBar.IsVisible);

        await ui.Main.StopSyncAsync();
        AssertNoBindingErrors(ui);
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

    private static void DragHorizontal(Window window, Control control, double fromFraction, double toFraction)
    {
        control.BringIntoView();
        UiHarness.Pump();
        var y = control.Bounds.Height / 2;
        var start = control.TranslatePoint(new Point(control.Bounds.Width * fromFraction, y), window)
            ?? throw new InvalidOperationException("Failed to translate the drag start point to the window.");
        var end = control.TranslatePoint(new Point(control.Bounds.Width * toFraction, y), window)
            ?? throw new InvalidOperationException("Failed to translate the drag end point to the window.");
        window.MouseDown(start, MouseButton.Left);
        UiHarness.Pump();
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        UiHarness.Pump();
        window.MouseUp(end, MouseButton.Left);
        UiHarness.Pump();
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>UI tests for Sync profile presets, new Colour settings, surfaced RazerGradient, and Guided Calibration inline controls.</summary>
public sealed class SyncPresetsAndCalibrationUiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Sync_profile_buttons_apply_presets_and_revert_to_custom_on_edit()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        var settings = ui.Main.SettingsPage;
        var texts = ui.VisibleTexts().ToList();
        foreach (var label in new[] { "Sync profile", "Movie", "Game", "Relax", "Accurate" })
        {
            Assert.Contains(label, texts);
        }

        // Apply each preset via the ViewModel command and verify ActivePreset & flags update.
        settings.ApplyPresetCommand.Execute(SyncPresetKind.Game);
        UiHarness.Pump();
        Assert.Equal(SyncPresetKind.Game, settings.ActivePreset);
        Assert.True(settings.IsGamePreset);
        Assert.False(settings.IsMoviePreset);
        Assert.False(settings.IsRelaxPreset);
        Assert.False(settings.IsAccuratePreset);

        settings.ApplyPresetCommand.Execute(SyncPresetKind.Relax);
        UiHarness.Pump();
        Assert.Equal(SyncPresetKind.Relax, settings.ActivePreset);
        Assert.True(settings.IsRelaxPreset);

        settings.ApplyPresetCommand.Execute(SyncPresetKind.Accurate);
        UiHarness.Pump();
        Assert.Equal(SyncPresetKind.Accurate, settings.ActivePreset);
        Assert.True(settings.IsAccuratePreset);

        settings.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        UiHarness.Pump();
        Assert.Equal(SyncPresetKind.Movie, settings.ActivePreset);
        Assert.True(settings.IsMoviePreset);

        // Editing a color setting notifies ActivePreset and transitions away from Movie when it differs.
        var raised = new List<string?>();
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        settings.SaturationPercent = 185;
        UiHarness.Pump();
        Assert.Contains(nameof(SettingsPageViewModel.ActivePreset), raised);
        Assert.Contains(nameof(SettingsPageViewModel.IsMoviePreset), raised);
        Assert.Equal(SyncPresetKind.Custom, settings.ActivePreset);
        Assert.False(settings.IsMoviePreset);

        // Verify narrow layout at 1000px width keeps Sync settings and Live preview non-overlapping.
        ui.Window.Width = 1000;
        UiHarness.Pump();
        var settingsCard = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Sync settings").GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card")));
        var previewCard = WindowRect(ui.Window, ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Live preview").GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card")));
        Assert.False(settingsCard.Intersects(previewCard), $"{settingsCard} overlaps {previewCard}");
        Assert.True(previewCard.Right <= 1000, $"Preview card clipped at 1000px: {previewCard}");

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Settings_page_exposes_and_clamps_new_colour_controls()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.ShowAdvancedColour = true;
        UiHarness.Pump();

        var texts = ui.VisibleTexts().ToList();
        foreach (var label in new[] { "Chroma-weighted sampling", "Spatial segment blend", "Screen edge inset" })
        {
            Assert.Contains(label, texts);
        }

        Assert.Contains(
            ui.Window.GetVisualDescendants().OfType<ToggleSwitch>().Where(t => t.IsEffectivelyVisible),
            t => (t.OnContent?.ToString() ?? string.Empty).Contains("Eye-comfort flash damping", StringComparison.Ordinal)
                 || (t.OffContent?.ToString() ?? string.Empty).Contains("Eye-comfort flash damping", StringComparison.Ordinal));

        var settings = ui.Main.SettingsPage;
        settings.ChromaWeightPercent = 65;
        settings.SpatialBlendPercent = 40;
        settings.EdgeInsetPercent = 4;
        settings.EyeComfortDamping = true;
        UiHarness.Pump();

        Assert.Equal(65, settings.ChromaWeightPercent);
        Assert.Equal(40, settings.SpatialBlendPercent);
        Assert.Equal(4, settings.EdgeInsetPercent);
        Assert.True(settings.EyeComfortDamping);

        // Clamping bounds.
        settings.ChromaWeightPercent = 150;
        settings.SpatialBlendPercent = -10;
        settings.EdgeInsetPercent = 25;
        Assert.Equal(100, settings.ChromaWeightPercent);
        Assert.Equal(0, settings.SpatialBlendPercent);
        Assert.Equal(10, settings.EdgeInsetPercent);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Razer_gradient_is_surfaced_without_expanding_more_wifi_options()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab;
        ui.ShowPage(AppPage.Lights);

        var expander = ui.Window.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Header, "More Wi-Fi options"));
        Assert.False(expander.IsExpanded);

        var gradientCheck = ui.Window.GetVisualDescendants().OfType<CheckBox>()
            .Single(c => c.IsEffectivelyVisible && Equals(c.Content, "Blend smoothly between segments"));
        Assert.Equal(bars.RazerGradient, gradientCheck.IsChecked);

        gradientCheck.IsChecked = !bars.RazerGradient;
        UiHarness.Pump();
        Assert.Equal(gradientCheck.IsChecked, bars.RazerGradient);

        // Switching to Single colour hides the DreamView gradient checkbox.
        bars.IsSingleColourMode = true;
        UiHarness.Pump();
        Assert.DoesNotContain(
            ui.Window.GetVisualDescendants().OfType<CheckBox>(),
            c => c.IsEffectivelyVisible && Equals(c.Content, "Blend smoothly between segments"));

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_shows_step3_and_step4_controls_and_bypasses_relative_brightness_in_steps_1_and_2()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = page.Calibration!;
        Assert.Equal(0, cal.StepIndex);
        Assert.False(cal.ShowBlackLevelControls);
        Assert.False(cal.ShowSaturationControl);

        // Step 2 (Mid-Grey & Gamma): changing global RelativeBrightness must NOT change the output sent to the light.
        await cal.GoToStepAsync(1);
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout));
        var baselineFrame = ui.Light.RazerFrames.Last()[0];

        var beforeCount = ui.Light.RazerFrames.Count;
        ui.Main.SettingsPage.RelativeBrightnessPercent = 90;
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount, Timeout));
        var afterRelativeBoostFrame = ui.Light.RazerFrames.Last()[0];
        Assert.Equal(baselineFrame, afterRelativeBoostFrame);

        // Step 3 (Dark Scene & Black Level): reveals Black threshold & Min brightness inline.
        await cal.GoToStepAsync(2);
        UiHarness.Pump();
        Assert.True(cal.ShowBlackLevelControls);
        Assert.False(cal.ShowSaturationControl);
        var step3Texts = ui.VisibleTexts().ToList();
        Assert.Contains("Black threshold", step3Texts);
        Assert.Contains("Min brightness", step3Texts);

        // Step 4 (Primaries & Saturation): reveals Saturation inline.
        await cal.GoToStepAsync(3);
        UiHarness.Pump();
        Assert.False(cal.ShowBlackLevelControls);
        Assert.True(cal.ShowSaturationControl);
        var step4Texts = ui.VisibleTexts().ToList();
        Assert.Contains("Saturation", step4Texts);

        // Step 5 (Skin Tones & Warm Scene): also reveals Saturation inline alongside Warmth.
        await cal.GoToStepAsync(4);
        UiHarness.Pump();
        Assert.False(cal.ShowBlackLevelControls);
        Assert.True(cal.ShowSaturationControl);
        Assert.True(cal.ShowWarmthControl);
        var step5Texts = ui.VisibleTexts().ToList();
        Assert.Contains("Warmth", step5Texts);
        Assert.Contains("Saturation", step5Texts);
        Assert.Contains("All lights", step5Texts);

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_filters_sliders_per_step_fits_1280x800_and_aligns_labels()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        ui.Window.Width = 1280;
        ui.Window.Height = 800;

        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);

        // Make Restore global visible too so we verify the full footer fits without clipping on every step.
        ui.Main.SettingsPage.SaturationPercent = 140;
        UiHarness.Pump();

        var expectedByStep = new (string Hint, string[] PrimaryLabels, string[] HiddenLabels, bool ExpectAllLightsBadge, bool RelativeInMore)[]
        {
            ("Warmth, Red, Green, Blue", ["Warmth", "Red", "Green", "Blue"], ["Gamma", "Brightness", "Relative brightness", "Black threshold", "Min brightness", "Saturation"], false, false),
            ("Gamma, Brightness", ["Gamma", "Brightness"], ["Warmth", "Red", "Green", "Blue", "Relative brightness", "Black threshold", "Min brightness", "Saturation"], false, false),
            ("Black threshold, Min brightness", ["Black threshold", "Min brightness"], ["Warmth", "Gamma", "Brightness", "Relative brightness", "Red", "Green", "Blue", "Saturation"], true, true),
            ("Saturation, Red, Green, Blue", ["Saturation", "Red", "Green", "Blue"], ["Warmth", "Gamma", "Brightness", "Relative brightness", "Black threshold", "Min brightness"], true, true),
            ("Warmth, Saturation", ["Warmth", "Saturation"], ["Gamma", "Brightness", "Relative brightness", "Red", "Green", "Blue", "Black threshold", "Min brightness"], true, true),
        };

        for (var step = 0; step < expectedByStep.Length; step++)
        {
            await cal.GoToStepAsync(step);
            UiHarness.Pump();

            var (hint, primaryLabels, hiddenLabels, expectBadge, relativeInMore) = expectedByStep[step];
            Assert.Equal(hint, cal.TargetControlHint);
            Assert.False(cal.IsMoreSlidersExpanded);

            var card = ui.Window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.IsEffectivelyVisible && t.Text == cal.StepHeader)
                .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card"));

            var cardTexts = card.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t.Text!)
                .ToList();

            foreach (var label in primaryLabels)
            {
                Assert.Contains(label, cardTexts);
            }

            foreach (var label in hiddenLabels)
            {
                Assert.DoesNotContain(label, cardTexts);
            }

            if (expectBadge)
            {
                Assert.Contains("All lights", cardTexts);
            }
            else
            {
                Assert.DoesNotContain("All lights", cardTexts);
            }

            // Every visible slider and footer button must fit inside the 1280x800 window without clipping.
            var visibleSliders = card.GetVisualDescendants().OfType<Slider>().Where(s => s.IsEffectivelyVisible).ToList();
            Assert.Equal(primaryLabels.Length, visibleSliders.Count);
            foreach (var slider in visibleSliders)
            {
                var rect = WindowRect(ui.Window, slider);
                Assert.True(rect.Top >= 0 && rect.Bottom <= ui.Window.Bounds.Height,
                    $"Step {step + 1} slider clipped vertically at 1280x800: {rect} vs height {ui.Window.Bounds.Height}");
                Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                    $"Step {step + 1} slider clipped horizontally at 1280x800: {rect} vs width {ui.Window.Bounds.Width}");
            }

            var footerButtons = new[] { "Reset this light", "Restore global", "Previous", step < 4 ? "Next" : "Done" };
            foreach (var buttonText in footerButtons)
            {
                var button = card.GetVisualDescendants().OfType<Button>()
                    .Last(b => b.IsEffectivelyVisible && Equals(b.Content, buttonText));
                var rect = WindowRect(ui.Window, button);
                Assert.True(rect.Top >= 0 && rect.Bottom <= ui.Window.Bounds.Height,
                    $"Step {step + 1} button '{buttonText}' clipped vertically at 1280x800: {rect} vs height {ui.Window.Bounds.Height}");
                Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                    $"Step {step + 1} button '{buttonText}' clipped horizontally at 1280x800: {rect} vs width {ui.Window.Bounds.Width}");
            }

            // Expand "More light sliders" and verify Relative brightness is hidden on Steps 1-2 and shown on Steps 3-5.
            cal.IsMoreSlidersExpanded = true;
            UiHarness.Pump();
            var expandedTexts = card.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t.Text!)
                .ToList();
            if (relativeInMore)
            {
                Assert.Contains("Relative brightness", expandedTexts);
            }
            else
            {
                Assert.DoesNotContain("Relative brightness", expandedTexts);
            }
        }

        // Verify Step 5 Saturation slider binds directly to Settings.SaturationPercent.
        await cal.GoToStepAsync(4);
        UiHarness.Pump();
        var step5Card = ui.Window.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && t.Text == cal.StepHeader)
            .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card"));
        var satSlider = step5Card.GetVisualDescendants().OfType<Slider>()
            .Single(s => s.IsEffectivelyVisible && s.Maximum == 200);
        satSlider.Value = 155;
        UiHarness.Pump();
        Assert.Equal(155, ui.Main.SettingsPage.SaturationPercent);

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_keeps_slider_tracks_usable_and_warmth_text_unclipped_at_1000px_and_1280px()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);

        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        ui.Main.SettingsPage.SaturationPercent = 140;
        UiHarness.Pump();

        var captureScreenshots = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SPARKIE_SCREENSHOTS"));
        var sizes = new (double Width, double Height)[]
        {
            (1000, 640),
            (1280, 800),
        };

        foreach (var (width, height) in sizes)
        {
            ui.Window.Width = width;
            ui.Window.Height = height;
            UiHarness.Pump();

            for (var step = 0; step < CalibrationPresets.Steps.Count; step++)
            {
                await cal.GoToStepAsync(step);
                UiHarness.Pump();

                var card = ui.Window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.IsEffectivelyVisible && t.Text == cal.StepHeader)
                    .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card"));

                if (step == 2)
                {
                    var minBrightnessSlider = card.GetVisualDescendants().OfType<Slider>()
                        .Single(s => s.IsEffectivelyVisible && s.Maximum == 25);
                    Assert.Equal("Min brightness", AutomationProperties.GetName(minBrightnessSlider));

                    foreach (var labelText in new[] { "Black threshold", "Min brightness" })
                    {
                        var labelBlock = card.GetVisualDescendants().OfType<TextBlock>()
                            .Single(t => t.IsEffectivelyVisible && t.Text == labelText);
                        var labelPanel = Assert.IsType<StackPanel>(labelBlock.Parent);
                        Assert.True(labelPanel.DesiredSize.Width <= 170.5,
                            $"{width}x{height} step {step + 1} '{labelText}' label+badge exceeded 170px column: {labelPanel.DesiredSize.Width:F1}");

                        var row = Grid.GetRow(labelPanel);
                        var rowSlider = card.GetVisualDescendants().OfType<Slider>()
                            .Single(s => s.IsEffectivelyVisible && ReferenceEquals(s.Parent, labelPanel.Parent) && Grid.GetRow(s) == row);
                        var labelRect = WindowRect(ui.Window, labelPanel);
                        var sliderRect = WindowRect(ui.Window, rowSlider);
                        Assert.True(labelRect.Right <= sliderRect.Left + 0.5,
                            $"{width}x{height} step {step + 1} '{labelText}' overlapped slider: {labelRect} vs {sliderRect}");
                    }
                }

                foreach (var expanded in new[] { false, true })
                {
                    cal.IsMoreSlidersExpanded = expanded;
                    UiHarness.Pump();

                    var visibleSliders = card.GetVisualDescendants().OfType<Slider>()
                        .Where(s => s.IsEffectivelyVisible)
                        .ToList();
                    Assert.NotEmpty(visibleSliders);

                    foreach (var slider in visibleSliders)
                    {
                        Assert.True(slider.Bounds.Width >= 80,
                            $"{width}x{height} step {step + 1} (expanded={expanded}) slider '{AutomationProperties.GetName(slider)}' collapsed to width {slider.Bounds.Width:F1}px");

                        var track = slider.GetTemplateDescendants().OfType<Track>().FirstOrDefault(t => t.IsEffectivelyVisible);
                        if (track is not null)
                        {
                            Assert.True(track.Bounds.Width >= 80,
                                $"{width}x{height} step {step + 1} (expanded={expanded}) slider '{AutomationProperties.GetName(slider)}' track collapsed to {track.Bounds.Width:F1}px");
                        }
                    }

                    // Verify ColorTemperatureText is unclipped at both 2000 K and 10000 K whenever Warmth is visible.
                    var warmthSliders = visibleSliders
                        .Where(s => string.Equals(AutomationProperties.GetName(s), "Warmth", StringComparison.Ordinal))
                        .ToList();
                    if (warmthSliders.Count > 0)
                    {
                        foreach (var kelvin in new[] { 2000, 10000 })
                        {
                            device.ColorTemperatureK = kelvin;
                            UiHarness.Pump();

                            var expectedText = device.ColorTemperatureText;
                            var valueBlock = card.GetVisualDescendants().OfType<TextBlock>()
                                .Single(t => t.IsEffectivelyVisible && t.Text == expectedText);
                            Assert.True(valueBlock.Bounds.Width >= valueBlock.DesiredSize.Width - 0.5,
                                $"{width}x{height} step {step + 1} (expanded={expanded}) '{expectedText}' clipped: bounds {valueBlock.Bounds.Width:F1} < desired {valueBlock.DesiredSize.Width:F1}");

                            var valueRect = WindowRect(ui.Window, valueBlock);
                            var sliderRect = WindowRect(ui.Window, warmthSliders[0]);
                            Assert.True(sliderRect.Right <= valueRect.Left + 0.5,
                                $"{width}x{height} step {step + 1} (expanded={expanded}) '{expectedText}' overlapped slider: {sliderRect} vs {valueRect}");
                            Assert.True(valueRect.Right <= ui.Window.Bounds.Width,
                                $"{width}x{height} step {step + 1} (expanded={expanded}) '{expectedText}' clipped at window edge: {valueRect}");
                        }
                    }

                    // At 1280x800 with More light sliders collapsed, verify the full card including footer fits vertically.
                    if (width == 1280 && height == 800 && !expanded)
                    {
                        var footerButtons = new[] { "Reset this light", "Restore global", "Previous", step < 4 ? "Next" : "Done" };
                        foreach (var buttonText in footerButtons)
                        {
                            var button = card.GetVisualDescendants().OfType<Button>()
                                .Last(b => b.IsEffectivelyVisible && Equals(b.Content, buttonText));
                            var rect = WindowRect(ui.Window, button);
                            Assert.True(rect.Top >= 0 && rect.Bottom <= ui.Window.Bounds.Height,
                                $"1280x800 step {step + 1} button '{buttonText}' clipped vertically: {rect}");
                        }
                    }

                    if (captureScreenshots && !expanded)
                    {
                        if (width == 1000 && step == 0)
                        {
                            device.ColorTemperatureK = 2000;
                            ui.ScrollToEnd();
                            ui.Screenshot("calibration-1000x640-step1");
                            foreach (var scroller in ui.Window.GetVisualDescendants().OfType<ScrollViewer>().Where(v => v.IsEffectivelyVisible))
                            {
                                scroller.ScrollToHome();
                            }

                            UiHarness.Pump();
                        }
                        else if (width == 1000 && step == 2)
                        {
                            ui.ScrollToEnd();
                            ui.Screenshot("calibration-1000x640-step3");
                            foreach (var scroller in ui.Window.GetVisualDescendants().OfType<ScrollViewer>().Where(v => v.IsEffectivelyVisible))
                            {
                                scroller.ScrollToHome();
                            }

                            UiHarness.Pump();
                        }
                        else if (width == 1280 && step == 3)
                        {
                            ui.Screenshot("calibration-1280x800-step4");
                        }
                    }
                }
            }
        }

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_reset_this_light_and_restore_global_are_independent()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        var settings = ui.Main.SettingsPage;

        settings.BlackThreshold = 10;
        settings.MinBrightnessPercent = 4;
        settings.SaturationPercent = 120;

        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        Assert.False(cal.HasGlobalChanges);

        // Mutate both per-light and global settings.
        device.ColorTemperatureK = 4800;
        device.Gamma = 1.45;
        settings.BlackThreshold = 24;
        settings.MinBrightnessPercent = 12;
        settings.SaturationPercent = 165;
        UiHarness.Pump();

        Assert.True(cal.HasGlobalChanges);

        // Reset this light resets only per-light properties; global changes remain until restored.
        cal.ResetToDefaultsCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(6500, device.ColorTemperatureK);
        Assert.Equal(1.0, device.Gamma);
        Assert.Equal(24, settings.BlackThreshold);
        Assert.Equal(12, settings.MinBrightnessPercent);
        Assert.Equal(165, settings.SaturationPercent);
        Assert.True(cal.HasGlobalChanges);

        // Restore global restores the exact session-start snapshot.
        cal.RestoreGlobalSettingsCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal(10, settings.BlackThreshold);
        Assert.Equal(4, settings.MinBrightnessPercent);
        Assert.Equal(120, settings.SaturationPercent);
        Assert.False(cal.HasGlobalChanges);

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_closes_and_stops_output_on_page_leave_tab_leave_and_window_hide()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        ui.ShowPage(AppPage.Lights);

        // 1. Leaving AppPage.Lights stops calibration output.
        await page.StartCalibrationCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout));
        var disablesBeforePageLeave = ui.Light.RazerDisables;
        ui.Main.CurrentPage = AppPage.Sync;
        UiHarness.Pump();
        Assert.False(page.IsCalibrating);
        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > disablesBeforePageLeave, Timeout));

        // 2. Switching away from ColourTab stops calibration output.
        ui.ShowPage(AppPage.Lights);
        await page.StartCalibrationCommand.ExecuteAsync(null);
        var framesBeforeTabLeave = ui.Light.RazerFrames.Count;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > framesBeforeTabLeave, Timeout));
        var disablesBeforeTabLeave = ui.Light.RazerDisables;
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        UiHarness.Pump();
        Assert.False(page.IsCalibrating);
        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > disablesBeforeTabLeave, Timeout));

        // 3. Hiding window to tray (IsWindowVisible = false) stops calibration output.
        await page.StartCalibrationCommand.ExecuteAsync(null);
        var framesBeforeHide = ui.Light.RazerFrames.Count;
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > framesBeforeHide, Timeout));
        var disablesBeforeHide = ui.Light.RazerDisables;
        ui.Main.IsWindowVisible = false;
        UiHarness.Pump();
        Assert.False(page.IsCalibrating);
        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > disablesBeforeHide, Timeout));

        Assert.Empty(ui.BindingErrors);
    }

    private static Rect WindowRect(Window window, Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);
}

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

            // Every visible slider and footer button must render unclipped within the card and window width.
            var cardRect = WindowRect(ui.Window, card);
            var visibleSliders = card.GetVisualDescendants().OfType<Slider>().Where(s => s.IsEffectivelyVisible).ToList();
            Assert.Equal(primaryLabels.Length, visibleSliders.Count);
            foreach (var slider in visibleSliders)
            {
                var rect = WindowRect(ui.Window, slider);
                Assert.True(rect.Top >= cardRect.Top && rect.Bottom <= cardRect.Bottom,
                    $"Step {step + 1} slider clipped vertically inside card at 1280x800: {rect} vs card {cardRect}");
                Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                    $"Step {step + 1} slider clipped horizontally at 1280x800: {rect} vs width {ui.Window.Bounds.Width}");
            }

            var footerButtons = new[] { "Reset to defaults", "Cancel", "Previous", step < 4 ? "Next" : "Done" };
            foreach (var buttonText in footerButtons)
            {
                var button = card.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && Equals(b.Content, buttonText));
                var rect = WindowRect(ui.Window, button);
                Assert.True(rect.Top >= cardRect.Top && rect.Bottom <= cardRect.Bottom,
                    $"Step {step + 1} button '{buttonText}' clipped vertically inside card at 1280x800: {rect} vs card {cardRect}");
                Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                    $"Step {step + 1} button '{buttonText}' clipped horizontally at 1280x800: {rect} vs width {ui.Window.Bounds.Width}");
            }

            if (expectBadge)
            {
                Assert.Contains("Shared across all synced lights", cardTexts);
                var restoreGlobal = card.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Restore global"));
                var restoreRect = WindowRect(ui.Window, restoreGlobal);
                Assert.True(restoreRect.Top >= cardRect.Top && restoreRect.Bottom <= cardRect.Bottom,
                    $"Step {step + 1} Restore global clipped vertically inside card at 1280x800: {restoreRect}");
            }
            else
            {
                Assert.DoesNotContain("Shared across all synced lights", cardTexts);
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
                        Assert.True(labelBlock.DesiredSize.Width <= 170.5,
                            $"{width}x{height} step {step + 1} '{labelText}' label exceeded 170px column: {labelBlock.DesiredSize.Width:F1}");

                        var row = Grid.GetRow(labelBlock);
                        var rowSlider = card.GetVisualDescendants().OfType<Slider>()
                            .Single(s => s.IsEffectivelyVisible && ReferenceEquals(s.Parent, labelBlock.Parent) && Grid.GetRow(s) == row);
                        var labelRect = WindowRect(ui.Window, labelBlock);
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

                    // At 1280x800 with More light sliders collapsed, verify footer buttons fit cleanly inside the card and window width.
                    if (width == 1280 && height == 800 && !expanded)
                    {
                        var cardRect = WindowRect(ui.Window, card);
                        var footerButtons = new[] { "Reset to defaults", "Cancel", "Previous", step < 4 ? "Next" : "Done" };
                        foreach (var buttonText in footerButtons)
                        {
                            var button = card.GetVisualDescendants().OfType<Button>()
                                .Last(b => b.IsEffectivelyVisible && Equals(b.Content, buttonText));
                            var rect = WindowRect(ui.Window, button);
                            Assert.True(rect.Top >= cardRect.Top && rect.Bottom <= cardRect.Bottom,
                                $"1280x800 step {step + 1} button '{buttonText}' clipped vertically inside card: {rect} vs {cardRect}");
                            Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                                $"1280x800 step {step + 1} button '{buttonText}' clipped horizontally: {rect}");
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

    [AvaloniaFact]
    public async Task Guided_calibration_suppresses_device_relative_brightness_in_steps_1_and_2_and_restores_in_step_3()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        config.Devices[0].RelativeBrightness = 0f;
        config.Color.RelativeBrightness = 0f;
        config.Color.BlackThreshold = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var bars = ui.Main.Devices[0];
        page.SelectedDevice = bars;
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = page.Calibration!;
        Assert.Equal(0, cal.StepIndex);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout));
        var step1Baseline = ui.Light.RazerFrames.Last()[0];

        // Step 1 (White Balance): non-zero per-device RelativeBrightness must not alter output or reset the saved value.
        var beforeCount = ui.Light.RazerFrames.Count;
        bars.RelativeBrightnessPercent = 80;
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount, Timeout));
        Assert.Equal(step1Baseline, ui.Light.RazerFrames.Last()[0]);
        Assert.Equal(80, bars.RelativeBrightnessPercent);

        // After a step change, a frame of the previous step may still be on its way: wait for the new colour.
        // Step 2 (Mid-Grey & Gamma): non-zero per-device RelativeBrightness must be suppressed.
        beforeCount = ui.Light.RazerFrames.Count;
        await cal.GoToStepAsync(1);
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount && ui.Light.RazerFrames.Last()[0] != step1Baseline, Timeout));
        var step2WithDeviceBoost = ui.Light.RazerFrames.Last()[0];

        beforeCount = ui.Light.RazerFrames.Count;
        bars.RelativeBrightnessPercent = 0;
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount, Timeout));
        var step2Baseline = ui.Light.RazerFrames.Last()[0];
        Assert.Equal(step2Baseline, step2WithDeviceBoost);

        // Step 3 (Dark Scene & Black Level): per-device RelativeBrightness is re-enabled and lifts the dark patch.
        beforeCount = ui.Light.RazerFrames.Count;
        await cal.GoToStepAsync(2);
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount && ui.Light.RazerFrames.Last()[0] != step2Baseline, Timeout));
        var step3Baseline = ui.Light.RazerFrames.Last()[0];

        beforeCount = ui.Light.RazerFrames.Count;
        bars.RelativeBrightnessPercent = 80;
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount, Timeout));
        var step3Boosted = ui.Light.RazerFrames.Last()[0];
        Assert.True(step3Boosted.R > step3Baseline.R, $"Expected Step 3 to lift R from {step3Baseline.R}, got {step3Boosted.R}");
        Assert.True(step3Boosted.G > step3Baseline.G, $"Expected Step 3 to lift G from {step3Baseline.G}, got {step3Boosted.G}");
        Assert.True(step3Boosted.B > step3Baseline.B, $"Expected Step 3 to lift B from {step3Baseline.B}, got {step3Boosted.B}");

        // Stepping back from Step 3 to Step 2 immediately suppresses the boost again without resetting the saved slider value.
        beforeCount = ui.Light.RazerFrames.Count;
        await cal.GoToStepAsync(1);
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > beforeCount && ui.Light.RazerFrames.Last()[0] != step3Boosted, Timeout));
        Assert.Equal(step2Baseline, ui.Light.RazerFrames.Last()[0]);
        Assert.Equal(80, bars.RelativeBrightnessPercent);
        Assert.Equal(0.8f, bars.Model.RelativeBrightness, 3);

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    private static Rect WindowRect(Window window, Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);
    [AvaloniaFact]
    public async Task Guided_calibration_startup_cancelled_while_stop_sync_pending_leaves_no_stranded_output()
    {
        var actions = new (string Name, Func<UiHarness, DevicesPageViewModel, DeviceViewModel, Task> Interrupt)[]
        {
            ("close", async (_, page, _) => await page.CloseCalibrationAsync()),
            ("switch-tab", (_, page, _) =>
            {
                page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
                return Task.CompletedTask;
            }),
            ("switch-light", (ui, page, _) =>
            {
                page.SelectedDevice = ui.Main.Devices[1];
                return Task.CompletedTask;
            }),
            ("remove-light", async (ui, _, device) => await ui.Main.RemoveDeviceAsync(device)),
        };

        foreach (var (name, interrupt) in actions)
        {
            var config = UiTests.DemoConfig();
            config.Devices[0].RazerStartDelayMs = 0;
            await using var ui = UiHarness.Create(config);
            var page = ui.Main.LightsPage;
            var device = ui.Main.Devices[0];
            page.SelectedDevice = device;
            page.SelectedDetailTab = DevicesPageViewModel.ColourTab;
            ui.ShowPage(AppPage.Lights);

            await ui.Main.StartSyncAsync();
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout), $"[{name}] Sync never produced frames.");

            var startTask = page.StartCalibrationCommand.ExecuteAsync(null);
            Assert.False(startTask.IsCompleted, $"[{name}] Expected StopSyncAsync to be pending during calibration startup.");
            Assert.NotNull(page.Calibration);

            await interrupt(ui, page, device);
            await startTask.WaitAsync(Timeout);
            UiHarness.Pump();

            Assert.True(
                await UiHarness.WaitUntilAsync(() => page.Calibration is null && ui.Main.CalibrationOutputForTesting is null, Timeout),
                $"[{name}] Stranded calibration output remained active after interruption.");
            Assert.False(page.IsCalibrating, $"[{name}] Calibration UI should be closed.");
            Assert.Null(ui.Main.CalibrationOutputForTesting);
            Assert.Empty(ui.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task Rapid_swatch_clicks_and_post_disposal_clicks_never_strand_calibration_output()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        await cal.GoToStepAsync(3); // Step 4 has multiple primary swatches.
        Assert.True(cal.Swatches.Count > 1);

        // Rapidly click across all swatches, then immediately close calibration.
        for (var i = 0; i < 3; i++)
        {
            foreach (var swatch in cal.Swatches)
            {
                swatch.SelectCommand.Execute(null);
            }
        }

        await page.CloseCalibrationAsync();
        UiHarness.Pump();

        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.CalibrationOutputForTesting is null, Timeout));

        // Clicking swatches or calling StartAsync/GoToStepAsync after disposal must be ignored safely.
        var framesAfterClose = ui.Light.RazerFrames.Count;
        cal.Swatches[0].SelectCommand.Execute(null);
        await cal.StartAsync();
        await cal.GoToStepAsync(0);
        UiHarness.Pump();

        Assert.Null(ui.Main.CalibrationOutputForTesting);
        Assert.Equal(framesAfterClose, ui.Light.RazerFrames.Count);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Switching_from_overview_to_colour_tab_closes_segment_finder_and_stops_test_output()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        ui.ShowPage(AppPage.Lights);

        await page.FindSegmentCountCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.NotNull(page.SegmentFinder);
        Assert.NotNull(ui.Host.Tests.Output);

        page.SelectedDetailTab = DevicesPageViewModel.ColourTab;
        UiHarness.Pump();

        Assert.True(
            await UiHarness.WaitUntilAsync(() => page.SegmentFinder is null && ui.Host.Tests.Output is null, Timeout),
            "Leaving OverviewTab should close SegmentFinder and stop its hardware test output.");
        Assert.False(page.IsFindingSegments);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Starting_calibration_while_segment_finder_is_open_closes_segment_finder_first()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        ui.ShowPage(AppPage.Lights);

        await page.FindSegmentCountCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.NotNull(page.SegmentFinder);
        Assert.NotNull(ui.Host.Tests.Output);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Null(page.SegmentFinder);
        Assert.False(page.IsFindingSegments);
        Assert.Null(ui.Host.Tests.Output);
        Assert.Equal(DevicesPageViewModel.ColourTab, page.SelectedDetailTab);
        Assert.NotNull(page.Calibration);
        Assert.NotNull(ui.Main.CalibrationOutputForTesting);

        await page.CloseCalibrationAsync();
        Assert.Null(ui.Main.CalibrationOutputForTesting);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Colour_tab_calibration_banner_explains_that_calibration_pauses_live_sync()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        page.SelectedDetailTab = DevicesPageViewModel.ColourTab;
        ui.ShowPage(AppPage.Lights);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Guided colour calibration", texts);
        Assert.Contains(texts, t => t.Contains("pauses live sync", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_reflows_at_1000x840_aligns_columns_and_pins_footer_when_expanded()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        ui.Window.Width = 1000;
        ui.Window.Height = 840;

        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        device.ColorTemperatureK = 10000; // Longest value string: "10000 K (Daylight)"
        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        ui.Main.SettingsPage.SaturationPercent = 140;
        UiHarness.Pump();

        for (var step = 0; step < 5; step++)
        {
            await cal.GoToStepAsync(step);
            UiHarness.Pump();

            var card = ui.Window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.IsEffectivelyVisible && t.Text == cal.StepHeader)
                .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card"));

            // Only a single Done button exists in the card, and it is visible only on Step 5.
            var allDoneButtons = card.GetVisualDescendants().OfType<Button>()
                .Where(b => Equals(b.Content, "Done"))
                .ToList();
            Assert.Single(allDoneButtons);
            Assert.Equal(step == 4, allDoneButtons[0].IsEffectivelyVisible);

            // Steps 3 to 5 display the distinct global subsection with Restore global; Steps 1 to 2 do not.
            var cardTexts = card.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t.Text!)
                .ToList();
            if (step >= 2)
            {
                Assert.Contains("Shared across all synced lights", cardTexts);
                Assert.Contains(
                    card.GetVisualDescendants().OfType<Button>(),
                    b => b.IsEffectivelyVisible && Equals(b.Content, "Restore global"));
            }
            else
            {
                Assert.DoesNotContain("Shared across all synced lights", cardTexts);
            }

            // Step 3 Min brightness slider exposes exact AutomationProperties.Name="Min brightness".
            if (step == 2)
            {
                var minBrightnessSlider = card.GetVisualDescendants().OfType<Slider>()
                    .Single(s => s.IsEffectivelyVisible && s.Maximum == 25);
                Assert.Equal("Min brightness", AutomationProperties.GetName(minBrightnessSlider));
            }

            // Expand "More light sliders" on every step and verify track width, column alignment, and sticky footer.
            cal.IsMoreSlidersExpanded = true;
            UiHarness.Pump();

            var visibleSliders = card.GetVisualDescendants().OfType<Slider>()
                .Where(s => s.IsEffectivelyVisible)
                .ToList();
            Assert.True(visibleSliders.Count >= 2, $"Step {step + 1} expected primary + expanded sliders.");

            var firstRect = WindowRect(ui.Window, visibleSliders[0]);
            foreach (var slider in visibleSliders)
            {
                var rect = WindowRect(ui.Window, slider);
                Assert.True(rect.Width >= 120,
                    $"Step {step + 1} slider '{AutomationProperties.GetName(slider)}' track width {rect.Width:0.0}px < 120px at 1000x840.");
                Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                    $"Step {step + 1} slider '{AutomationProperties.GetName(slider)}' clipped horizontally at 1000x840: {rect}");
                Assert.InRange(Math.Abs(rect.Left - firstRect.Left), 0, 0.5);
                Assert.InRange(Math.Abs(rect.Right - firstRect.Right), 0, 0.5);
            }

            // Verify "10000 K (Daylight)" renders without horizontal truncation.
            var daylightText = card.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.IsEffectivelyVisible && t.Text == "10000 K (Daylight)");
            Assert.True(daylightText.DesiredSize.Width <= daylightText.Bounds.Width + 0.5,
                $"Step {step + 1} '10000 K (Daylight)' truncated: desired {daylightText.DesiredSize.Width:0.0} > bounds {daylightText.Bounds.Width:0.0}");

            // Calibration card has no nested ScrollViewer; it flows inside the outer DevicesPage ScrollViewer.
            Assert.Empty(card.GetVisualDescendants().OfType<ScrollViewer>());
            var cardRect = WindowRect(ui.Window, card);

            foreach (var buttonText in new[] { "Cancel", "Reset to defaults", "Previous", step < 4 ? "Next" : "Done" })
            {
                var button = card.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && Equals(b.Content, buttonText));
                var rect = WindowRect(ui.Window, button);
                Assert.True(rect.Top >= cardRect.Top && rect.Bottom <= cardRect.Bottom,
                    $"Step {step + 1} expanded button '{buttonText}' clipped vertically inside card at 1000x840: {rect} vs card {cardRect}");
                Assert.True(rect.Left >= 0 && rect.Right <= ui.Window.Bounds.Width,
                    $"Step {step + 1} expanded button '{buttonText}' clipped horizontally at 1000x840: {rect} vs width {ui.Window.Bounds.Width}");
            }

            if (step == 1)
            {
                ui.Screenshot("calibration-1000x840-step2-expanded");
            }
            else if (step == 2)
            {
                cal.IsMoreSlidersExpanded = false;
                UiHarness.Pump();
                ui.Screenshot("calibration-1000x840-step3-global");
            }
            else if (step == 3)
            {
                cal.IsMoreSlidersExpanded = false;
                UiHarness.Pump();
                ui.Screenshot("calibration-1000x840-step4-global");
            }
        }

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_cancel_reverts_per_light_and_global_settings_without_factory_reset()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        var settings = ui.Main.SettingsPage;

        // Pre-session non-default per-light and global calibration values.
        device.BrightnessPercent = 72;
        device.RelativeBrightnessPercent = 35;
        device.RedGainPercent = 88;
        device.GreenGainPercent = 91;
        device.BlueGainPercent = 76;
        device.ColorTemperatureK = 5400;
        device.Gamma = 1.35;
        settings.BlackThreshold = 14;
        settings.MinBrightnessPercent = 7;
        settings.SaturationPercent = 135;

        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout));
        var disablesBeforeCancel = ui.Light.RazerDisables;

        // Mutate all 7 per-light properties and all 3 global settings during the session.
        device.BrightnessPercent = 40;
        device.RelativeBrightnessPercent = 80;
        device.RedGainPercent = 50;
        device.GreenGainPercent = 60;
        device.BlueGainPercent = 45;
        device.ColorTemperatureK = 9200;
        device.Gamma = 2.1;
        settings.BlackThreshold = 32;
        settings.MinBrightnessPercent = 18;
        settings.SaturationPercent = 185;
        UiHarness.Pump();

        // Cancel restores every pre-session value and cleanly closes calibration output.
        await cal.CancelCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(page.IsCalibrating);
        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > disablesBeforeCancel, Timeout));

        Assert.Equal(0.72, device.Model.Brightness, 3);
        Assert.Equal(0.35f, device.Model.RelativeBrightness, 3);
        Assert.Equal(0.88, device.Model.RedGain, 3);
        Assert.Equal(0.91, device.Model.GreenGain, 3);
        Assert.Equal(0.76, device.Model.BlueGain, 3);
        Assert.Equal(5400, device.Model.ColorTemperatureK);
        Assert.Equal(1.35f, device.Model.Gamma, 3);
        Assert.Equal(14, settings.BlackThreshold);
        Assert.Equal(7, settings.MinBrightnessPercent);
        Assert.Equal(135, settings.SaturationPercent);

        // ResetToDefaultsCommand still resets the selected light to factory defaults independently.
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var secondSession = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        secondSession.ResetToDefaultsCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(1.0, device.Model.Brightness, 3);
        Assert.Equal(0.0f, device.Model.RelativeBrightness, 3);
        Assert.Equal(1.0, device.Model.RedGain, 3);
        Assert.Equal(1.0, device.Model.GreenGain, 3);
        Assert.Equal(1.0, device.Model.BlueGain, 3);
        Assert.Equal(ColorTemperature.NeutralKelvin, device.Model.ColorTemperatureK);
        Assert.Equal(1.0f, device.Model.Gamma, 3);

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_implicit_exit_reverts_unsaved_edits_and_shows_notice()
    {
        var actions = new (string Name, Action<UiHarness, DevicesPageViewModel> Exit)[]
        {
            ("switch-tab", (_, page) => page.SelectedDetailTab = DevicesPageViewModel.OverviewTab),
            ("switch-light", (ui, page) => page.SelectedDevice = ui.Main.Devices[1]),
            ("leave-lights-page", (ui, _) => ui.Main.CurrentPage = AppPage.Sync),
            ("hide-window", (ui, _) => ui.Main.IsWindowVisible = false),
        };

        foreach (var (name, exit) in actions)
        {
            var config = UiTests.DemoConfig();
            config.Devices[0].RazerStartDelayMs = 0;
            await using var ui = UiHarness.Create(config);
            var page = ui.Main.LightsPage;
            var device = ui.Main.Devices[0];
            var settings = ui.Main.SettingsPage;

            // Pre-session non-default per-light and global calibration values.
            device.BrightnessPercent = 72;
            device.RelativeBrightnessPercent = 35;
            device.RedGainPercent = 88;
            device.GreenGainPercent = 91;
            device.BlueGainPercent = 76;
            device.ColorTemperatureK = 5400;
            device.Gamma = 1.35;
            settings.BlackThreshold = 14;
            settings.MinBrightnessPercent = 7;
            settings.SaturationPercent = 135;

            page.SelectedDevice = device;
            ui.ShowPage(AppPage.Lights);
            await page.StartCalibrationCommand.ExecuteAsync(null);
            UiHarness.Pump();

            var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
            Assert.False(cal.HasUnsavedChanges, $"[{name}] Fresh session should have no unsaved changes.");
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout), $"[{name}] Calibration never produced frames.");

            // Mutate all 7 per-light properties and all 3 global settings during the session.
            device.BrightnessPercent = 40;
            device.RelativeBrightnessPercent = 80;
            device.RedGainPercent = 50;
            device.GreenGainPercent = 60;
            device.BlueGainPercent = 45;
            device.ColorTemperatureK = 9200;
            device.Gamma = 2.1;
            settings.BlackThreshold = 32;
            settings.MinBrightnessPercent = 18;
            settings.SaturationPercent = 185;
            UiHarness.Pump();
            Assert.True(cal.HasUnsavedChanges, $"[{name}] Mutated session should report unsaved changes.");

            exit(ui, page);
            UiHarness.Pump();

            Assert.True(
                await UiHarness.WaitUntilAsync(() => page.Calibration is null && ui.Main.CalibrationOutputForTesting is null, Timeout),
                $"[{name}] Calibration should close and stop output on implicit exit.");
            Assert.False(page.IsCalibrating, $"[{name}] Calibration UI should be closed.");

            // All 10 settings are reverted to their pre-session snapshots.
            Assert.Equal(0.72, device.Model.Brightness, 3);
            Assert.Equal(0.35f, device.Model.RelativeBrightness, 3);
            Assert.Equal(0.88, device.Model.RedGain, 3);
            Assert.Equal(0.91, device.Model.GreenGain, 3);
            Assert.Equal(0.76, device.Model.BlueGain, 3);
            Assert.Equal(5400, device.Model.ColorTemperatureK);
            Assert.Equal(1.35f, device.Model.Gamma, 3);
            Assert.Equal(14, settings.BlackThreshold);
            Assert.Equal(7, settings.MinBrightnessPercent);
            Assert.Equal(135, settings.SaturationPercent);

            Assert.True(ui.Main.HasNotice, $"[{name}] Expected notice banner when unsaved edits were reverted.");
            Assert.True(ui.Main.HasBanner, $"[{name}] Expected global banner to be active.");
            Assert.True(ui.Main.IsNoticeBannerActive, $"[{name}] Expected runtime notice banner to be visible.");
            Assert.NotNull(ui.Main.Notice);
            Assert.Contains("reverted", ui.Main.Notice, StringComparison.OrdinalIgnoreCase);
            Assert.True(ui.Main.HasPendingSave, $"[{name}] Reverting snapshots should schedule a config save.");

            if (name == "switch-tab")
            {
                ui.Screenshot("calibration-implicit-exit-reverted-notice");
            }

            Assert.Empty(ui.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task Guided_calibration_remove_device_reverts_global_settings_and_shows_notice()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        var settings = ui.Main.SettingsPage;

        settings.BlackThreshold = 14;
        settings.MinBrightnessPercent = 7;
        settings.SaturationPercent = 135;

        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        settings.BlackThreshold = 32;
        settings.MinBrightnessPercent = 18;
        settings.SaturationPercent = 185;
        UiHarness.Pump();

        await ui.Main.RemoveDeviceAsync(device);
        UiHarness.Pump();

        Assert.Null(page.Calibration);
        Assert.False(page.IsCalibrating);
        Assert.Equal(14, settings.BlackThreshold);
        Assert.Equal(7, settings.MinBrightnessPercent);
        Assert.Equal(135, settings.SaturationPercent);
        Assert.NotNull(ui.Main.Notice);
        Assert.Contains("reverted", ui.Main.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_done_keeps_edits_cancel_reverts_silently_and_clean_implicit_exit_sets_no_notice()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        var settings = ui.Main.SettingsPage;

        device.BrightnessPercent = 72;
        device.RelativeBrightnessPercent = 35;
        device.RedGainPercent = 88;
        device.GreenGainPercent = 91;
        device.BlueGainPercent = 76;
        device.ColorTemperatureK = 5400;
        device.Gamma = 1.35;
        settings.BlackThreshold = 14;
        settings.MinBrightnessPercent = 7;
        settings.SaturationPercent = 135;

        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);

        // 1. DoneCommand keeps all 10 edited values without setting a revert notice.
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var doneSession = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        device.BrightnessPercent = 64;
        device.RelativeBrightnessPercent = 45;
        device.RedGainPercent = 82;
        device.GreenGainPercent = 86;
        device.BlueGainPercent = 79;
        device.ColorTemperatureK = 6000;
        device.Gamma = 1.5;
        settings.BlackThreshold = 20;
        settings.MinBrightnessPercent = 10;
        settings.SaturationPercent = 150;
        UiHarness.Pump();

        await doneSession.DoneCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Null(page.Calibration);
        Assert.False(page.IsCalibrating);
        Assert.Equal(0.64, device.Model.Brightness, 3);
        Assert.Equal(0.45f, device.Model.RelativeBrightness, 3);
        Assert.Equal(0.82, device.Model.RedGain, 3);
        Assert.Equal(0.86, device.Model.GreenGain, 3);
        Assert.Equal(0.79, device.Model.BlueGain, 3);
        Assert.Equal(6000, device.Model.ColorTemperatureK);
        Assert.Equal(1.5f, device.Model.Gamma, 3);
        Assert.Equal(20, settings.BlackThreshold);
        Assert.Equal(10, settings.MinBrightnessPercent);
        Assert.Equal(150, settings.SaturationPercent);
        Assert.Null(ui.Main.Notice);
        Assert.False(ui.Main.HasNotice);

        // 2. CancelCommand reverts all 10 edited values without setting a revert notice.
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var cancelSession = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        device.BrightnessPercent = 30;
        device.RelativeBrightnessPercent = 85;
        device.RedGainPercent = 40;
        device.GreenGainPercent = 45;
        device.BlueGainPercent = 35;
        device.ColorTemperatureK = 9000;
        device.Gamma = 2.2;
        settings.BlackThreshold = 40;
        settings.MinBrightnessPercent = 20;
        settings.SaturationPercent = 190;
        UiHarness.Pump();

        await cancelSession.CancelCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.Null(page.Calibration);
        Assert.False(page.IsCalibrating);
        Assert.Equal(0.64, device.Model.Brightness, 3);
        Assert.Equal(0.45f, device.Model.RelativeBrightness, 3);
        Assert.Equal(0.82, device.Model.RedGain, 3);
        Assert.Equal(0.86, device.Model.GreenGain, 3);
        Assert.Equal(0.79, device.Model.BlueGain, 3);
        Assert.Equal(6000, device.Model.ColorTemperatureK);
        Assert.Equal(1.5f, device.Model.Gamma, 3);
        Assert.Equal(20, settings.BlackThreshold);
        Assert.Equal(10, settings.MinBrightnessPercent);
        Assert.Equal(150, settings.SaturationPercent);
        Assert.Null(ui.Main.Notice);
        Assert.False(ui.Main.HasNotice);

        // 3. Implicit exit with no slider edits closes silently without a notice.
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var cleanSession = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        Assert.False(cleanSession.HasUnsavedChanges);

        page.SelectedDetailTab = DevicesPageViewModel.OverviewTab;
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => page.Calibration is null && ui.Main.CalibrationOutputForTesting is null, Timeout));
        Assert.Null(ui.Main.Notice);
        Assert.False(ui.Main.HasNotice);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_reverts_per_light_and_global_edits_on_tab_light_and_page_switches()
    {
        var exitPaths = new (string Name, Action<UiHarness, DevicesPageViewModel> Exit)[]
        {
            ("overview-tab", (_, page) => page.SelectedDetailTab = DevicesPageViewModel.OverviewTab),
            ("connection-tab", (_, page) => page.SelectedDetailTab = DevicesPageViewModel.ConnectionTab),
            ("switch-light", (ui, page) => page.SelectedDevice = ui.Main.Devices[1]),
            ("leave-lights-page", (ui, _) => ui.Main.CurrentPage = AppPage.Sync),
        };

        foreach (var (name, exit) in exitPaths)
        {
            var config = UiTests.DemoConfig();
            config.Devices[0].RazerStartDelayMs = 0;
            await using var ui = UiHarness.Create(config);
            var page = ui.Main.LightsPage;
            var device = ui.Main.Devices[0];
            var settings = ui.Main.SettingsPage;

            // Pre-session non-default per-light (7) and global (3) values.
            device.BrightnessPercent = 72;
            device.RelativeBrightnessPercent = 35;
            device.RedGainPercent = 88;
            device.GreenGainPercent = 91;
            device.BlueGainPercent = 76;
            device.ColorTemperatureK = 5400;
            device.Gamma = 1.35;
            settings.BlackThreshold = 14;
            settings.MinBrightnessPercent = 7;
            settings.SaturationPercent = 135;

            page.SelectedDevice = device;
            page.SelectedDetailTab = DevicesPageViewModel.ColourTab;
            ui.ShowPage(AppPage.Lights);

            await page.StartCalibrationCommand.ExecuteAsync(null);
            UiHarness.Pump();
            Assert.NotNull(page.Calibration);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout), $"[{name}] Calibration output never started.");
            var disablesBeforeExit = ui.Light.RazerDisables;

            // Mutate all 7 per-light fields and all 3 global fields.
            device.BrightnessPercent = 40;
            device.RelativeBrightnessPercent = 80;
            device.RedGainPercent = 50;
            device.GreenGainPercent = 60;
            device.BlueGainPercent = 45;
            device.ColorTemperatureK = 9200;
            device.Gamma = 2.1;
            settings.BlackThreshold = 32;
            settings.MinBrightnessPercent = 18;
            settings.SaturationPercent = 185;
            UiHarness.Pump();

            exit(ui, page);
            UiHarness.Pump();

            Assert.False(page.IsCalibrating, $"[{name}] Calibration should close on exit.");
            Assert.Null(page.Calibration);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > disablesBeforeExit, Timeout), $"[{name}] Calibration output did not stop.");

            Assert.Equal(0.72, device.Model.Brightness, 3);
            Assert.Equal(0.35f, device.Model.RelativeBrightness, 3);
            Assert.Equal(0.88, device.Model.RedGain, 3);
            Assert.Equal(0.91, device.Model.GreenGain, 3);
            Assert.Equal(0.76, device.Model.BlueGain, 3);
            Assert.Equal(5400, device.Model.ColorTemperatureK);
            Assert.Equal(1.35f, device.Model.Gamma, 3);
            Assert.Equal(14, settings.BlackThreshold);
            Assert.Equal(7, settings.MinBrightnessPercent);
            Assert.Equal(135, settings.SaturationPercent);
            Assert.Empty(ui.BindingErrors);
        }
    }

    [AvaloniaFact]
    public async Task Guided_calibration_done_commits_per_light_and_global_edits_and_stops_output()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        var settings = ui.Main.SettingsPage;

        device.BrightnessPercent = 72;
        device.RelativeBrightnessPercent = 35;
        device.RedGainPercent = 88;
        device.GreenGainPercent = 91;
        device.BlueGainPercent = 76;
        device.ColorTemperatureK = 5400;
        device.Gamma = 1.35;
        settings.BlackThreshold = 14;
        settings.MinBrightnessPercent = 7;
        settings.SaturationPercent = 135;

        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        await cal.GoToStepAsync(4);
        UiHarness.Pump();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerFrames.Count > 0, Timeout));
        var disablesBeforeDone = ui.Light.RazerDisables;

        device.BrightnessPercent = 64;
        device.RelativeBrightnessPercent = 50;
        device.RedGainPercent = 95;
        device.GreenGainPercent = 84;
        device.BlueGainPercent = 79;
        device.ColorTemperatureK = 6100;
        device.Gamma = 1.55;
        settings.BlackThreshold = 20;
        settings.MinBrightnessPercent = 10;
        settings.SaturationPercent = 150;
        UiHarness.Pump();

        await cal.DoneCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(page.IsCalibrating);
        Assert.Null(page.Calibration);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Light.RazerDisables > disablesBeforeDone, Timeout));

        Assert.Equal(0.64, device.Model.Brightness, 3);
        Assert.Equal(0.50f, device.Model.RelativeBrightness, 3);
        Assert.Equal(0.95, device.Model.RedGain, 3);
        Assert.Equal(0.84, device.Model.GreenGain, 3);
        Assert.Equal(0.79, device.Model.BlueGain, 3);
        Assert.Equal(6100, device.Model.ColorTemperatureK);
        Assert.Equal(1.55f, device.Model.Gamma, 3);
        Assert.Equal(20, settings.BlackThreshold);
        Assert.Equal(10, settings.MinBrightnessPercent);
        Assert.Equal(150, settings.SaturationPercent);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_card_has_no_nested_scrollviewer_and_renders_four_slider_steps_unclipped()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        ui.Window.Width = 1280;
        ui.Window.Height = 800;

        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[0];
        page.SelectedDetailTab = DevicesPageViewModel.ColourTab;
        ui.ShowPage(AppPage.Lights);

        // Standard Colour tab uses "Reset to defaults".
        Assert.Contains(
            ui.Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && Equals(b.Content, "Reset to defaults"));

        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);

        foreach (var step in new[] { 0, 3 })
        {
            await cal.GoToStepAsync(step);
            UiHarness.Pump();

            var card = ui.Window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.IsEffectivelyVisible && t.Text == cal.StepHeader)
                .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("card"));

            // No nested ScrollViewer inside the inline calibration card.
            Assert.Empty(card.GetVisualDescendants().OfType<ScrollViewer>());

            // All 4 sliders render unclipped inside the card.
            var cardRect = WindowRect(ui.Window, card);
            var visibleSliders = card.GetVisualDescendants().OfType<Slider>()
                .Where(s => s.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(4, visibleSliders.Count);
            foreach (var slider in visibleSliders)
            {
                var sliderRect = WindowRect(ui.Window, slider);
                Assert.True(sliderRect.Top >= cardRect.Top && sliderRect.Bottom <= cardRect.Bottom,
                    $"Step {step + 1} slider '{AutomationProperties.GetName(slider)}' clipped by card: {sliderRect} vs {cardRect}");
            }

            // Reset button matches standard Colour tab and footer caption explains revert behavior.
            Assert.Single(card.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Reset to defaults"));
            Assert.DoesNotContain(card.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Reset to factory"));
            Assert.Contains(
                card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible),
                t => string.Equals(t.Text, "Leaving without clicking Done reverts edits", StringComparison.Ordinal));

            if (step == 0)
            {
                ui.Screenshot("calibration-flat-1280x800-step1");
            }
            else if (step == 3)
            {
                ui.Screenshot("calibration-flat-1280x800-step4");
            }
        }

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Guided_calibration_cancel_and_close_prevent_double_restore_and_post_dispose_notifications()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        var page = ui.Main.LightsPage;
        var device = ui.Main.Devices[0];
        var settings = ui.Main.SettingsPage;

        device.ColorTemperatureK = 5600;
        settings.SaturationPercent = 125;

        page.SelectedDevice = device;
        ui.ShowPage(AppPage.Lights);
        await page.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var cal = Assert.IsType<GuidedCalibrationViewModel>(page.Calibration);
        device.ColorTemperatureK = 8200;
        settings.SaturationPercent = 175;
        UiHarness.Pump();

        var calNotificationsAfterClose = new List<string?>();
        await cal.CancelCommand.ExecuteAsync(null);
        UiHarness.Pump();

        cal.PropertyChanged += (_, e) => calNotificationsAfterClose.Add(e.PropertyName);

        // Mutate settings after cancel, then invoke RestoreSnapshot / RestoreGlobalSettings / CloseCalibrationAsync:
        // none should overwrite post-cancel values or raise PropertyChanged on the disposed ViewModel.
        device.ColorTemperatureK = 4500;
        settings.SaturationPercent = 140;
        cal.RestoreSnapshot();
        cal.RestoreGlobalSettings();
        await page.CloseCalibrationAsync();
        UiHarness.Pump();

        Assert.Equal(4500, device.ColorTemperatureK);
        Assert.Equal(140, settings.SaturationPercent);
        Assert.Empty(calNotificationsAfterClose);
        Assert.Empty(ui.BindingErrors);
    }

}

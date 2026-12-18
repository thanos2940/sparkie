using Avalonia;
using Avalonia.Controls;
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

        await page.CloseCalibrationAsync();
        Assert.Empty(ui.BindingErrors);
    }

    private static Rect WindowRect(Window window, Visual visual) =>
        new(visual.TranslatePoint(default, window) ?? throw new InvalidOperationException("Not in the window."), visual.Bounds.Size);
}

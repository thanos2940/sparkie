using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>
/// Headless UI tests covering Pillar 3 Wave B (P4): Pillar 2 colour controls on SyncPage and SettingsPage.
/// </summary>
public sealed class WaveBColorControlsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [AvaloniaFact]
    public async Task P4_ColourStyleStrip_UpdatesExtractionMode_LiveDescription_AndTriggersCustomBadge()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        var natural = ui.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "ColourStyleNaturalButton");
        var balanced = ui.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "ColourStyleBalancedButton");
        var vivid = ui.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "ColourStyleVividButton");
        var desc = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ColourStyleDescription");

        // Start from Movie preset (Balanced).
        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        UiHarness.Pump();

        Assert.True(ui.Main.SettingsPage.IsMoviePreset);
        Assert.False(ui.Main.SettingsPage.IsCustomPreset);
        Assert.Equal(ColorExtractionMode.Balanced, ui.Host.Config.Color.ExtractionMode);
        Assert.True(balanced.IsChecked);
        Assert.Equal("Follows the main colours.", desc.Text);

        // Switching to Vivid updates Color.ExtractionMode, live description, and marks Custom.
        vivid.IsChecked = true;
        UiHarness.Pump();

        Assert.Equal(ColorExtractionMode.Vivid, ui.Host.Config.Color.ExtractionMode);
        Assert.Equal("Picks out the boldest colours.", desc.Text);
        Assert.True(ui.Main.SettingsPage.IsCustomPreset);

        // Switching to Natural maps to Faithful.
        natural.IsChecked = true;
        UiHarness.Pump();

        Assert.Equal(ColorExtractionMode.Faithful, ui.Host.Config.Color.ExtractionMode);
        Assert.Equal("Blends everything on screen.", desc.Text);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P4_AdaptToSceneToggle_RoundTripsWithAdvancedSlider_AndRemembersLastStrength()
    {
        var config = UiTests.DemoConfig();
        config.Color.SceneAdaptation = 0f;

        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Sync);

        var toggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.Name == "AdaptToSceneToggle");
        Assert.False(toggle.IsChecked);
        Assert.Equal(0, ui.Main.SettingsPage.SceneAdaptationPercent);

        // Turning on from 0 uses canonical DefaultSceneAdaptation (50%).
        toggle.IsChecked = true;
        UiHarness.Pump();

        Assert.Equal(0.5f, ui.Host.Config.Color.SceneAdaptation, 3);
        Assert.Equal(50, ui.Main.SettingsPage.SceneAdaptationPercent);

        // Adjusting the Advanced slider to 75% updates Color.SceneAdaptation and remembers 75%.
        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.ShowAdvancedColour = true;
        UiHarness.Pump();

        var slider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "SceneAdaptationSlider");
        slider.Value = 75;
        UiHarness.Pump();

        Assert.Equal(0.75f, ui.Host.Config.Color.SceneAdaptation, 3);
        Assert.True(ui.Main.SettingsPage.IsSceneAdaptationEnabled);

        // Toggling off sets 0%, toggling back on restores remembered 75%.
        ui.Main.SettingsPage.IsSceneAdaptationEnabled = false;
        UiHarness.Pump();
        Assert.Equal(0f, ui.Host.Config.Color.SceneAdaptation, 3);
        Assert.Equal(0, slider.Value);

        ui.Main.SettingsPage.IsSceneAdaptationEnabled = true;
        UiHarness.Pump();
        Assert.Equal(0.75f, ui.Host.Config.Color.SceneAdaptation, 3);
        Assert.Equal(75, slider.Value);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P4_AtomicPresetApply_PushesSingleEngineUpdate_AndUpdatesAllPillar2Controls()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        await ui.Main.StartSyncAsync();
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.ShowAdvancedColour = true;
        UiHarness.Pump();

        var vibranceSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "VibranceSlider");
        var cutBoostSlider = ui.Window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "SceneCutBoostSlider");

        // Track whether IsCustomPreset ever flickers true during an atomic preset apply.
        var sawCustomDuringPreset = false;
        ui.Main.SettingsPage.PropertyChanged += (_, _) =>
        {
            if (ui.Main.SettingsPage.IsCustomPreset)
            {
                sawCustomDuringPreset = true;
            }
        };

        // Movie: Balanced, 60% SceneAdaptation, 25% Vibrance, 50% SceneCutBoost, Blend (SceneCutBoost enabled).
        var updatesBefore = ui.Host.Engine.ConfigUpdateCount;
        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > updatesBefore, Timeout));
        UiHarness.Pump();

        Assert.Equal(updatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.False(sawCustomDuringPreset);
        Assert.Equal(ColorExtractionMode.Balanced, ui.Host.Config.Color.ExtractionMode);
        Assert.Equal(60, ui.Main.SettingsPage.SceneAdaptationPercent);
        Assert.Equal(25, vibranceSlider.Value);
        Assert.Equal(50, cutBoostSlider.Value);
        Assert.True(cutBoostSlider.IsEnabled);

        // Game: Vivid, 25% SceneAdaptation, 50% Vibrance, 0% SceneCutBoost, Responsive (SceneCutBoost disabled).
        updatesBefore = ui.Host.Engine.ConfigUpdateCount;
        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Game);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > updatesBefore, Timeout));
        UiHarness.Pump();

        Assert.Equal(updatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.False(sawCustomDuringPreset);
        Assert.Equal(ColorExtractionMode.Vivid, ui.Host.Config.Color.ExtractionMode);
        Assert.Equal(25, ui.Main.SettingsPage.SceneAdaptationPercent);
        Assert.Equal(50, vibranceSlider.Value);
        Assert.Equal(0, cutBoostSlider.Value);
        Assert.False(cutBoostSlider.IsEnabled);

        // Accurate: Faithful, 0% SceneAdaptation, 0% Vibrance, 0% SceneCutBoost.
        updatesBefore = ui.Host.Engine.ConfigUpdateCount;
        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Accurate);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Host.Engine.ConfigUpdateCount > updatesBefore, Timeout));
        UiHarness.Pump();

        Assert.Equal(updatesBefore + 1, ui.Host.Engine.ConfigUpdateCount);
        Assert.False(sawCustomDuringPreset);
        Assert.Equal(ColorExtractionMode.Faithful, ui.Host.Config.Color.ExtractionMode);
        Assert.False(ui.Main.SettingsPage.IsSceneAdaptationEnabled);
        Assert.Equal(0, vibranceSlider.Value);
        Assert.Equal(0, cutBoostSlider.Value);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P4_ResetAdvancedDefaults_ResetsVibranceAndSceneCutBoost_PreservesColourStyleAndSceneAdaptation()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.ShowAdvancedColour = true;
        UiHarness.Pump();

        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        UiHarness.Pump();

        // Movie sets ExtractionMode=Balanced, SceneAdaptation=0.60, Vibrance=0.25, SceneCutBoost=0.50.
        ui.Main.SettingsPage.ResetColorCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(ColorExtractionMode.Balanced, ui.Host.Config.Color.ExtractionMode);
        Assert.Equal(0.60f, ui.Host.Config.Color.SceneAdaptation, 3);
        Assert.Equal(0f, ui.Host.Config.Color.Vibrance, 3);
        Assert.Equal(0f, ui.Host.Config.Color.SceneCutBoost, 3);
        Assert.True(ui.Main.SettingsPage.CanUndoColorReset);

        // Undo restores Vibrance and SceneCutBoost as well as Movie preset match.
        ui.Main.SettingsPage.UndoColorResetCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal(0.25f, ui.Host.Config.Color.Vibrance, 3);
        Assert.Equal(0.50f, ui.Host.Config.Color.SceneCutBoost, 3);
        Assert.True(ui.Main.SettingsPage.IsMoviePreset);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task P4_SyncPage_FitsCleanlyAt1000x640And1280x840_WithZeroClippingOrBindingErrors()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);
        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        UiHarness.Pump();

        foreach (var (width, height) in new[] { (1000d, 640d), (1280d, 840d) })
        {
            ui.Window.Width = width;
            ui.Window.Height = height;
            UiHarness.Pump();

            var strip = ui.Window.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "ColourStyleStrip");
            var natural = ui.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "ColourStyleNaturalButton");
            var balanced = ui.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "ColourStyleBalancedButton");
            var vivid = ui.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.Name == "ColourStyleVividButton");
            var adaptToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.Name == "AdaptToSceneToggle");

            var stripRect = WindowRect(ui.Window, strip);
            var naturalRect = WindowRect(ui.Window, natural);
            var balancedRect = WindowRect(ui.Window, balanced);
            var vividRect = WindowRect(ui.Window, vivid);
            var adaptRect = WindowRect(ui.Window, adaptToggle);

            Assert.True(stripRect.Right <= width, $"ColourStyleStrip overflowed at {width}x{height}");
            Assert.False(naturalRect.Intersects(balancedRect), $"Natural/Balanced overlapped at {width}x{height}");
            Assert.False(balancedRect.Intersects(vividRect), $"Balanced/Vivid overlapped at {width}x{height}");
            Assert.True(adaptRect.Right <= width, $"AdaptToSceneToggle overflowed at {width}x{height}");
            ui.Screenshot($"sync-waveb-{(int)width}x{(int)height}");
        }

        Assert.Empty(ui.BindingErrors);
    }

    private static Rect WindowRect(Window window, Visual visual)
    {
        var origin = visual.TranslatePoint(default, window) ?? default;
        return new Rect(origin, visual.Bounds.Size);
    }
}

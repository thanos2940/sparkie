using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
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
            () => ui.Main.IsAmbientActive && ui.Main.SyncHeadline == "Ambient lighting is running (Ocean at 85%)",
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

        var preview = Assert.Single(ui.Window.GetVisualDescendants().OfType<Sparkie.App.Controls.ScreenPreview>());
        Assert.Contains("off", preview.Classes);

        var texts = ui.VisibleTexts().ToList();
        Assert.Contains("Ambient lighting is running (Ocean at 85%)", texts);
        Assert.Contains("Switch to sync", texts);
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
    public async Task Ambient_page_does_not_hijack_active_screen_sync_on_tab_or_color_edits()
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

        // Editing Hue, Saturation, and HexColor stages settings without hijacking screen sync.
        vm.Hue = 210;
        vm.SaturationPercent = 80;
        UiHarness.Pump();
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.False(ui.Main.IsAmbientActive);

        vm.HexColor = "#22AAFF";
        UiHarness.Pump();
        Assert.Equal(new Rgb(0x22, 0xAA, 0xFF), ui.Host.Config.Lighting.SolidColor);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);
        Assert.True(ui.Main.IsScreenSyncActive);
        Assert.True(syncDot.IsVisible);
        Assert.False(ambientDot.IsVisible);

        // Clicking Switch to ambient switches in place without stopping the engine.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.True(ui.Main.IsSyncing);
        Assert.True(ui.Main.IsAmbientActive);
        Assert.False(ui.Main.IsScreenSyncActive);
        Assert.Equal(LightingMode.SolidColor, ui.Host.Config.Lighting.Mode);
        Assert.Equal("Ambient on", vm.AmbientPowerText);
        Assert.Contains("on", power.Classes);
        Assert.False(syncDot.IsVisible);
        Assert.True(ambientDot.IsVisible);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }
}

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

        // Turn off via Ambient power button.
        await vm.ToggleAmbientCommand.ExecuteAsync(null);
        Assert.False(ui.Main.IsSyncing);
        Assert.False(vm.IsAmbientActive);

        // Switching to SyncPage and turning Sync on restores ScreenSync mode.
        ui.ShowPage(AppPage.Sync);
        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(ui.Main.IsSyncing);
        Assert.Equal(LightingMode.ScreenSync, ui.Host.Config.Lighting.Mode);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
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
}

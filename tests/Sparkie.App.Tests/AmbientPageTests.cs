using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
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

        // Ambient light cards expose screen-reader names and omit the 38px settings-gear column.
        var lightCards = ui.Window.GetVisualDescendants().OfType<LightCardControl>().ToList();
        Assert.Equal(ui.Main.Devices.Count, lightCards.Count);
        for (var i = 0; i < lightCards.Count; i++)
        {
            var card = lightCards[i];
            var device = ui.Main.Devices[i];
            var toggle = card.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("lightCard"));
            Assert.Equal($"Use {device.Title} when syncing", AutomationProperties.GetName(toggle));
            var headerGrid = card.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "HeaderGrid");
            Assert.Equal(4, headerGrid.ColumnDefinitions.Count);
            var gear = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("cardIcon"));
            Assert.False(gear.IsVisible);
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
}

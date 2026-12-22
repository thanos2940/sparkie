using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Room tags, manual sort order, search filtering, and one-click room toggles across all views.</summary>
public sealed class RoomGroupingAndOrderingTests
{
    private static AppConfig MultiLightConfig() => new()
    {
        Devices =
        [
            new DeviceConfig
            {
                Id = "desk-bars",
                Name = "Desk Bars",
                Sku = "H6056",
                Transport = TransportKind.Lan,
                Address = "192.168.1.10",
                SegmentCount = 12,
                Runs = [LayoutBuilder.EdgeRun(EdgePreset.Left, 6), LayoutBuilder.EdgeRun(EdgePreset.Right, 6)],
            },
            new DeviceConfig
            {
                Id = "desk-strip",
                Name = "Monitor Strip",
                Sku = "H6199",
                Transport = TransportKind.Lan,
                Address = "192.168.1.11",
                SegmentCount = 15,
                Runs = [LayoutBuilder.EdgeRun(EdgePreset.Top, 15)],
            },
            new DeviceConfig
            {
                Id = "wall-left",
                Name = "Wall Panel Left",
                Sku = "H6061",
                Transport = TransportKind.Lan,
                Address = "192.168.1.20",
                SegmentCount = 10,
                Runs = [LayoutBuilder.EdgeRun(EdgePreset.Left, 10)],
            },
            new DeviceConfig
            {
                Id = "wall-right",
                Name = "Wall Panel Right",
                Sku = "H6061",
                Transport = TransportKind.Lan,
                Address = "192.168.1.21",
                SegmentCount = 10,
                Runs = [LayoutBuilder.EdgeRun(EdgePreset.Right, 10)],
            },
            new DeviceConfig
            {
                Id = "corner-lamp",
                Name = "Corner Lamp",
                Sku = "H6008",
                Transport = TransportKind.Ble,
                Address = "A4:C1:38:AB:CD:EF",
                SegmentCount = 1,
                Runs = [LayoutBuilder.EdgeRun(EdgePreset.FullScreen, 1)],
            },
        ],
    };

    [AvaloniaFact]
    public async Task Setting_room_groups_lights_across_all_views_and_clearing_restores_flat_layout()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());

        // Initially no light has a room tag: all views stay flat with no group headers.
        Assert.False(ui.Main.HasRoomGroups);
        Assert.True(ui.Main.ShowFlatDevices);
        Assert.Empty(ui.Main.RoomGroups);
        Assert.Equal(5, ui.Main.FlatDevices.Count);
        Assert.False(ui.Main.LightsPage.ShowRoomGroups);
        Assert.True(ui.Main.LightsPage.ShowFlatList);

        // Assign rooms (including mixed-case "wall" vs "Wall" to verify case-insensitive grouping) and leave one untagged.
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "wall";
        UiHarness.Pump();

        Assert.True(ui.Main.HasRoomGroups);
        Assert.False(ui.Main.ShowFlatDevices);
        Assert.Empty(ui.Main.FlatDevices);
        Assert.Equal(["Desk", "Wall", "Ungrouped"], ui.Main.RoomGroups.Select(g => g.Name).ToArray());
        Assert.Equal(2, ui.Main.RoomGroups[0].Devices.Count);
        Assert.Equal(2, ui.Main.RoomGroups[1].Devices.Count);
        Assert.Single(ui.Main.RoomGroups[2].Devices);
        Assert.Equal(["Desk", "Wall"], ui.Main.LightsPage.RoomSuggestions);

        // 1. DevicesPage shows grouped sections and room autocomplete.
        ui.ShowPage(AppPage.Lights);
        Assert.True(ui.Main.LightsPage.ShowRoomGroups);
        Assert.False(ui.Main.LightsPage.ShowFlatList);
        var lightsTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Desk", lightsTexts);
        Assert.Contains("Wall", lightsTexts);
        Assert.Contains("Ungrouped", lightsTexts);
        Assert.Contains("Room", lightsTexts);
        ui.Screenshot("rooms-lights-page");

        // 2. SyncPage (LightCardList) shows room headers and room toggles.
        ui.ShowPage(AppPage.Sync);
        var syncTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Desk", syncTexts);
        Assert.Contains("Wall", syncTexts);
        Assert.Contains("Ungrouped", syncTexts);
        Assert.Equal(5, ui.Window.GetVisualDescendants().OfType<LightCardControl>().Count());
        ui.Screenshot("rooms-sync-page");

        // 3. AmbientPage (LightCardList) shows room headers and room toggles.
        ui.ShowPage(AppPage.Ambient);
        var ambientTexts = ui.VisibleTexts().ToList();
        Assert.Contains("Desk", ambientTexts);
        Assert.Contains("Wall", ambientTexts);
        Assert.Contains("Ungrouped", ambientTexts);
        ui.Screenshot("rooms-ambient-page");

        // 4. TrayFlyoutView shows compact grouped sections within Width=380 and MaxHeight=240.
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window
        {
            Width = 380,
            SizeToContent = SizeToContent.Height,
            Content = flyoutView,
        };
        flyoutWindow.Show();
        UiHarness.Pump();
        try
        {
            Assert.Equal(380, flyoutView.Width);
            var scroller = Assert.Single(flyoutView.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Equal(240, scroller.MaxHeight);
            var trayTexts = UiHarness.VisibleTexts(flyoutView).ToList();
            Assert.Contains("Desk", trayTexts);
            Assert.Contains("Wall", trayTexts);
            Assert.Contains("Ungrouped", trayTexts);
            // 3 room toggles + 5 individual light toggles = 8 ToggleSwitches.
            Assert.Equal(8, flyoutView.GetVisualDescendants().OfType<ToggleSwitch>().Count());
            ui.Screenshot(flyoutWindow, "rooms-tray-flyout");

            // Clearing all Room values restores the flat layout with no empty group headers.
            foreach (var device in ui.Main.Devices)
            {
                device.Room = string.Empty;
            }

            UiHarness.Pump();
            Assert.False(ui.Main.HasRoomGroups);
            Assert.True(ui.Main.ShowFlatDevices);
            Assert.Empty(ui.Main.RoomGroups);
            Assert.Equal(5, ui.Main.FlatDevices.Count);
            Assert.False(ui.Main.LightsPage.ShowRoomGroups);
            Assert.True(ui.Main.LightsPage.ShowFlatList);
            Assert.DoesNotContain("Ungrouped", UiHarness.VisibleTexts(flyoutView));
            Assert.Equal(5, flyoutView.GetVisualDescendants().OfType<ToggleSwitch>().Count());
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }

        ui.ShowPage(AppPage.Lights);
        Assert.DoesNotContain("Ungrouped", ui.VisibleTexts());
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_toggle_enables_all_when_any_off_and_disables_all_when_all_on_in_one_batch()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.Main.Devices[1].Enabled = false; // Partial state in Desk (1 on, 1 off).
        ui.Main.FlushSave();
        UiHarness.Pump();

        var desk = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        var wall = ui.Main.RoomGroups.Single(g => g.Name == "Wall");
        Assert.False(desk.IsAllEnabled);
        Assert.Equal("1 of 2 on", desk.CountSummary);
        Assert.True(wall.IsAllEnabled);

        var saveTransitions = 0;
        ui.Main.SaveStateChanged += () => saveTransitions++;

        // Clicking room toggle when any light is off enables all lights in that room in one batch.
        desk.ToggleRoomCommand.Execute(null);
        UiHarness.Pump();

        Assert.True(ui.Main.Devices[0].Enabled);
        Assert.True(ui.Main.Devices[1].Enabled);
        Assert.True(desk.IsAllEnabled);
        Assert.True(wall.IsAllEnabled);
        Assert.True(ui.Main.HasPendingSave);
        Assert.Equal(1, saveTransitions);

        // Clicking room toggle when all lights are on disables all lights in that room in one batch.
        ui.Main.FlushSave();
        saveTransitions = 0;
        desk.ToggleRoomCommand.Execute(null);
        UiHarness.Pump();

        Assert.False(ui.Main.Devices[0].Enabled);
        Assert.False(ui.Main.Devices[1].Enabled);
        Assert.False(desk.IsAllEnabled);
        // Wall lights remain untouched.
        Assert.True(ui.Main.Devices[2].Enabled);
        Assert.True(ui.Main.Devices[3].Enabled);
        Assert.True(ui.Main.HasPendingSave);
        Assert.Equal(1, saveTransitions);

        // Verify tray flyout room toggle switch drives the same batch toggle.
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();
        try
        {
            var wallToggle = flyoutView.GetVisualDescendants().OfType<ToggleSwitch>()
                .Single(t => AutomationProperties.GetName(t) == "Toggle all lights in Wall");
            Assert.True(wallToggle.IsChecked);

            wallToggle.IsChecked = false;
            UiHarness.Pump();
            Assert.False(ui.Main.Devices[2].Enabled);
            Assert.False(ui.Main.Devices[3].Enabled);
            Assert.False(wall.IsAllEnabled);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Search_filter_matches_name_room_sku_and_address_without_losing_selection()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        var monitorStrip = ui.Main.Devices[1];
        page.SelectedDevice = monitorStrip;
        UiHarness.Pump();

        // Filter by name
        page.SearchQuery = "Monitor";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Single(page.FilteredRoomGroups);
        Assert.Single(page.FilteredRoomGroups[0].Devices);

        // Filter by room
        page.SearchQuery = "desk";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Equal(["Desk"], page.FilteredRoomGroups.Select(g => g.Name).ToArray());
        Assert.Equal(2, page.FilteredRoomGroups[0].Devices.Count);

        // Filter by SKU
        page.SearchQuery = "h6199";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Single(page.FilteredRoomGroups[0].Devices);

        // Filter by address
        page.SearchQuery = "192.168.1.11";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Single(page.FilteredRoomGroups[0].Devices);

        // Non-matching filter shows empty state
        page.SearchQuery = "does-not-exist";
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        Assert.Contains("No lights match your filter.", ui.VisibleTexts());

        // Clearing search restores all lights
        page.ClearSearchCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.HasSearchQuery);
        Assert.False(page.ShowNoMatches);
        Assert.Equal(3, page.FilteredRoomGroups.Count);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Reordering_updates_sort_order_persists_to_config_and_survives_restart()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.ShowPage(AppPage.Lights);
        var page = ui.Main.LightsPage;

        // Flat list reorder: move "Wall Panel Left" (index 2) up to index 0, then down to index 1.
        var wallLeft = ui.Main.Devices[2];
        page.SelectedDevice = wallLeft;
        UiHarness.Pump();

        Assert.True(page.CanMoveSelectedUp);
        Assert.True(page.CanMoveSelectedDown);

        page.MoveSelectedUpCommand.Execute(null);
        page.MoveSelectedUpCommand.Execute(null);
        UiHarness.Pump();

        Assert.Equal("wall-left", ui.Main.Devices[0].Id);
        Assert.False(page.CanMoveSelectedUp);
        Assert.Equal([0, 1, 2, 3, 4], ui.Main.Devices.Select(d => d.SortOrder).ToArray());

        page.MoveSelectedDownCommand.Execute(null);
        UiHarness.Pump();

        var expectedOrder = new[] { "desk-bars", "wall-left", "desk-strip", "wall-right", "corner-lamp" };
        Assert.Equal(expectedOrder, ui.Main.Devices.Select(d => d.Id).ToArray());
        Assert.Equal([0, 1, 2, 3, 4], ui.Main.Devices.Select(d => d.SortOrder).ToArray());

        // Persist to disk and reload as on app restart.
        ui.Main.FlushSave();
        var reloaded = ConfigStore.Load(ui.Host.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(expectedOrder, reloaded.Devices.Select(d => d.Id).ToArray());
        Assert.Equal([0, 1, 2, 3, 4], reloaded.Devices.Select(d => d.SortOrder).ToArray());

        // Grouped reorder: assign rooms and move the second Desk light up within Desk.
        ui.Main.Devices.Single(d => d.Id == "desk-bars").Room = "Desk";
        ui.Main.Devices.Single(d => d.Id == "desk-strip").Room = "Desk";
        UiHarness.Pump();

        var deskGroup = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        Assert.Equal(["desk-bars", "desk-strip"], deskGroup.Devices.Select(d => d.Id).ToArray());

        page.SelectedDevice = deskGroup.Devices[1];
        Assert.True(page.CanMoveSelectedUp);
        Assert.False(page.CanMoveSelectedDown);
        page.MoveSelectedUpCommand.Execute(null);
        UiHarness.Pump();

        deskGroup = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        Assert.Equal(["desk-strip", "desk-bars"], deskGroup.Devices.Select(d => d.Id).ToArray());

        ui.Main.FlushSave();
        var reloadedGrouped = ConfigStore.Load(ui.Host.ConfigPath, out var groupedProblem);
        Assert.Null(groupedProblem);
        var deskIds = reloadedGrouped.Devices.Where(d => d.Room == "Desk").Select(d => d.Id).ToArray();
        Assert.Equal(["desk-strip", "desk-bars"], deskIds);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_brightness_sliders_dim_room_in_one_batch_follow_enabled_state_and_are_accessible_across_all_views()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        var deskBars = ui.Main.Devices[0];
        var monitorStrip = ui.Main.Devices[1];
        var wallLeft = ui.Main.Devices[2];
        var wallRight = ui.Main.Devices[3];
        var cornerLamp = ui.Main.Devices[4];

        deskBars.Room = "Desk";
        monitorStrip.Room = "Desk";
        wallLeft.Room = "Wall";
        wallRight.Room = "Wall";
        deskBars.BrightnessPercent = 60;
        monitorStrip.BrightnessPercent = 80;
        wallLeft.BrightnessPercent = 40;
        wallRight.BrightnessPercent = 40;
        cornerLamp.BrightnessPercent = 100;
        ui.Main.FlushSave();
        UiHarness.Pump();

        var desk = Assert.Single(ui.Main.RoomGroups, g => g.Name == "Desk");
        var wall = Assert.Single(ui.Main.RoomGroups, g => g.Name == "Wall");

        // Rounded mean of enabled lights: (60 + 80) / 2 = 70.
        Assert.Equal(70, desk.BrightnessPercent);
        Assert.Equal(40, wall.BrightnessPercent);

        // When one light is disabled, mean reflects enabled lights only (60).
        monitorStrip.Enabled = false;
        UiHarness.Pump();
        Assert.Equal(60, desk.BrightnessPercent);
        Assert.True(desk.AnyEnabled);

        // When all lights in the room are disabled, mean falls back to all lights ((60 + 80) / 2 = 70) and AnyEnabled is false.
        deskBars.Enabled = false;
        UiHarness.Pump();
        Assert.False(desk.AnyEnabled);
        Assert.Equal(70, desk.BrightnessPercent);

        // Re-enable Desk and verify batch dimming updates all lights in Desk in one save pass.
        desk.ToggleRoomCommand.Execute(null);
        ui.Main.FlushSave();
        UiHarness.Pump();

        var saveTransitions = 0;
        ui.Main.SaveStateChanged += () => saveTransitions++;
        desk.BrightnessPercent = 50;
        UiHarness.Pump();

        Assert.Equal(50, deskBars.BrightnessPercent);
        Assert.Equal(50, monitorStrip.BrightnessPercent);
        Assert.Equal(50, desk.BrightnessPercent);
        Assert.Equal(40, wallLeft.BrightnessPercent);
        Assert.Equal(40, wallRight.BrightnessPercent);
        Assert.Equal(100, cornerLamp.BrightnessPercent);
        Assert.Equal(1, saveTransitions);

        // 1. SyncPage (LightCardList) room brightness slider accessibility, value binding, and IsEnabled binding.
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        var syncDeskSlider = Assert.Single(
            ui.Window.GetVisualDescendants().OfType<Slider>(),
            s => AutomationProperties.GetName(s) == "Brightness for Desk");
        Assert.Equal(50, syncDeskSlider.Value);
        Assert.True(syncDeskSlider.IsEnabled);

        syncDeskSlider.Value = 75;
        UiHarness.Pump();
        Assert.Equal(75, deskBars.BrightnessPercent);
        Assert.Equal(75, monitorStrip.BrightnessPercent);
        ui.Screenshot("rooms-sync-brightness");

        desk.ToggleRoomCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(syncDeskSlider.IsEnabled);
        desk.ToggleRoomCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(syncDeskSlider.IsEnabled);

        // 2. DevicesPage (Lights) room brightness slider accessibility, value binding, and IsEnabled binding.
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();
        var lightsWallSlider = Assert.Single(
            ui.Window.GetVisualDescendants().OfType<Slider>(),
            s => AutomationProperties.GetName(s) == "Brightness for Wall");
        Assert.Equal(40, lightsWallSlider.Value);
        Assert.True(lightsWallSlider.IsEnabled);

        lightsWallSlider.Value = 35;
        UiHarness.Pump();
        Assert.Equal(35, wallLeft.BrightnessPercent);
        Assert.Equal(35, wallRight.BrightnessPercent);
        ui.Screenshot("rooms-lights-brightness");

        wall.ToggleRoomCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(lightsWallSlider.IsEnabled);
        wall.ToggleRoomCommand.Execute(null);
        UiHarness.Pump();
        Assert.True(lightsWallSlider.IsEnabled);

        // 3. TrayFlyoutView room brightness slider accessibility, value binding, and IsEnabled binding.
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window
        {
            Width = 380,
            SizeToContent = SizeToContent.Height,
            Content = flyoutView,
        };
        flyoutWindow.Show();
        UiHarness.Pump();
        try
        {
            var trayDeskSlider = Assert.Single(
                flyoutView.GetVisualDescendants().OfType<Slider>(),
                s => AutomationProperties.GetName(s) == "Brightness for Desk");
            Assert.Equal(75, trayDeskSlider.Value);
            Assert.True(trayDeskSlider.IsEnabled);

            trayDeskSlider.Value = 65;
            UiHarness.Pump();
            Assert.Equal(65, deskBars.BrightnessPercent);
            Assert.Equal(65, monitorStrip.BrightnessPercent);
            ui.Screenshot(flyoutWindow, "rooms-tray-brightness");

            desk.ToggleRoomCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(trayDeskSlider.IsEnabled);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }

        Assert.Empty(ui.BindingErrors);
    }
}

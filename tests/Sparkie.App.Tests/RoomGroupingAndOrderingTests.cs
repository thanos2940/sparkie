using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
    public async Task Search_filter_matches_model_name_and_clears_selection_on_zero_matches()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        var deskBars = ui.Main.Devices[0];

        // ModelName ("Flow Plus Light Bars" for H6056) matches search queries.
        page.SearchQuery = "Flow Plus Light Bars";
        UiHarness.Pump();
        var matchedGroup = Assert.Single(page.FilteredRoomGroups);
        Assert.Same(deskBars, Assert.Single(matchedGroup.Devices));
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.NotNull(page.Editor);

        // Raw SKU queries still match.
        page.SearchQuery = "h6056";
        UiHarness.Pump();
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.Single(Assert.Single(page.FilteredRoomGroups).Devices);

        // Zero matches clears SelectedDevice and replaces the editor with the empty-filter prompt.
        page.SearchQuery = "no-such-model-xyz";
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.Null(page.SelectedDevice);
        Assert.Null(page.Editor);
        var visibleTexts = ui.VisibleTexts().ToList();
        Assert.Contains("No lights match your filter.", visibleTexts);
        Assert.Contains("No matching lights", visibleTexts);
        Assert.DoesNotContain("Remove this light", visibleTexts);
        Assert.DoesNotContain("Select a light", visibleTexts);
        ui.Screenshot("lights-zero-matches");

        // Clearing the filter restores selection and the editor.
        page.ClearSearchCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.NotNull(page.Editor);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Removing_filtered_light_selects_visible_neighbor_and_undo_respects_active_filter()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        var wallLeft = ui.Main.Devices[2];
        var wallRight = ui.Main.Devices[3];

        page.SearchQuery = "Wall";
        UiHarness.Pump();
        Assert.Same(wallLeft, page.SelectedDevice);

        // Removing the first filtered match selects the remaining visible filtered match, not a hidden Desk light.
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.Same(wallRight, page.SelectedDevice);
        Assert.Same(wallRight, Assert.Single(Assert.Single(page.FilteredRoomGroups).Devices));

        // Removing the last visible match clears selection instead of jumping to a hidden light.
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.Null(page.SelectedDevice);
        Assert.Null(page.Editor);
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);

        // Undo while the filter still matches restores the light in place and re-selects it.
        page.UndoRemoveCommand.Execute(null);
        UiHarness.Pump();
        Assert.NotNull(page.SelectedDevice);
        Assert.Equal("wall-right", page.SelectedDevice.Id);
        Assert.Equal("wall-right", ui.Main.Devices[2].Id);

        // If the user changes the filter before clicking Undo, an unmatched restored light is not selected.
        await page.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        UiHarness.Pump();
        page.SearchQuery = "Desk";
        UiHarness.Pump();
        var deskSelection = page.SelectedDevice;
        Assert.NotNull(deskSelection);
        Assert.Equal("Desk", deskSelection.Room);

        page.UndoRemoveCommand.Execute(null);
        UiHarness.Pump();
        Assert.Contains(ui.Main.Devices, d => d.Id == "wall-right");
        Assert.Same(deskSelection, page.SelectedDevice);
        Assert.Equal("Desk", page.SelectedDevice!.Room);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_grouped_mode_supports_arrow_home_end_navigation_without_blocking_room_toggles()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        Assert.True(page.ShowRoomGroups);

        var deskBars = ui.Main.Devices[0];
        var deskStrip = ui.Main.Devices[1];
        var wallLeft = ui.Main.Devices[2];
        var wallRight = ui.Main.Devices[3];
        var cornerLamp = ui.Main.Devices[4];

        Button RowButtonFor(DeviceViewModel device) =>
            ui.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("lightRow") && ReferenceEquals(b.DataContext, device));

        var firstButton = RowButtonFor(deskBars);
        firstButton.Focus(NavigationMethod.Tab);
        UiHarness.Pump();
        Assert.Same(deskBars, page.SelectedDevice);

        // Down within Desk group
        ui.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        UiHarness.Pump();
        Assert.Same(deskStrip, page.SelectedDevice);
        Assert.Same(RowButtonFor(deskStrip), ui.Window.FocusManager?.GetFocusedElement());

        // Down crosses into Wall group
        ui.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        UiHarness.Pump();
        Assert.Same(wallLeft, page.SelectedDevice);
        Assert.Same(RowButtonFor(wallLeft), ui.Window.FocusManager?.GetFocusedElement());

        // End jumps to last visible light (Ungrouped)
        ui.Window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
        UiHarness.Pump();
        Assert.Same(cornerLamp, page.SelectedDevice);
        Assert.Same(RowButtonFor(cornerLamp), ui.Window.FocusManager?.GetFocusedElement());

        // Up crosses back from Ungrouped into Wall group
        ui.Window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
        UiHarness.Pump();
        Assert.Same(wallRight, page.SelectedDevice);
        Assert.Same(RowButtonFor(wallRight), ui.Window.FocusManager?.GetFocusedElement());

        // Home jumps back to first visible light
        ui.Window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
        UiHarness.Pump();
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.Same(RowButtonFor(deskBars), ui.Window.FocusManager?.GetFocusedElement());

        // KeyDown on a room header ToggleSwitch is ignored by grouped navigation and still toggles the room.
        var wallToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => AutomationProperties.GetName(t) == "Toggle all lights in Wall");
        wallToggle.Focus(NavigationMethod.Tab);
        UiHarness.Pump();

        ui.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        UiHarness.Pump();
        Assert.Same(deskBars, page.SelectedDevice);

        ui.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        ui.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        UiHarness.Pump();
        Assert.False(wallLeft.Enabled);
        Assert.False(wallRight.Enabled);
        Assert.Empty(ui.BindingErrors);
    }
}

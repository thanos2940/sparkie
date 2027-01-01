using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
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

        // 4. TrayFlyoutView shows compact grouped sections within Width=380 inside the single body ScrollViewer.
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
            Assert.Equal("BodyScrollViewer", scroller.Name);
            Assert.Empty(scroller.GetVisualDescendants().OfType<ScrollViewer>());
            var trayTexts = UiHarness.VisibleTexts(flyoutView).ToList();
            Assert.Contains("Desk", trayTexts);
            Assert.Contains("Wall", trayTexts);
            Assert.Contains("Ungrouped", trayTexts);
            // 3 room toggles + 5 individual light toggles = 8 ToggleSwitches.
            Assert.Equal(8, flyoutView.GetVisualDescendants().OfType<ToggleSwitch>().Count());
            UiHarness.Screenshot(flyoutWindow, "rooms-tray-flyout");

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

        // Non-matching filter hides the Order toolbar and duplicate left-pane caption, showing only the right-pane empty state.
        page.SearchQuery = "does-not-exist";
        UiHarness.Pump();
        Assert.True(page.ShowNoMatches);
        var noMatchTexts = ui.VisibleTexts().ToList();
        Assert.DoesNotContain("No lights match your filter.", noMatchTexts);
        Assert.DoesNotContain("Order", noMatchTexts);
        Assert.Contains("No matching lights", noMatchTexts);

        // Clearing search restores all lights and the Order toolbar.
        page.ClearSearchCommand.Execute(null);
        UiHarness.Pump();
        Assert.False(page.HasSearchQuery);
        Assert.False(page.ShowNoMatches);
        Assert.Equal(3, page.FilteredRoomGroups.Count);
        Assert.Contains("Order", ui.VisibleTexts());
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
        Assert.DoesNotContain("No lights match your filter.", visibleTexts);
        Assert.DoesNotContain("Order", visibleTexts);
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

        // If the user changes the filter before clicking Undo, Undo clears the conflicting filter and selects the restored light.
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
        Assert.False(page.HasSearchQuery);
        Assert.Equal(string.Empty, page.SearchQuery);
        Assert.True(page.HasFilterClearedNotice);
        Assert.Contains("Desk", page.FilterClearedNoticeText, StringComparison.Ordinal);
        Assert.NotNull(page.SelectedDevice);
        Assert.Equal("wall-right", page.SelectedDevice.Id);
        Assert.True(page.ShowEditor);
        Assert.False(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);
        Assert.Contains(page.FilteredRoomGroups.SelectMany(g => g.Devices), d => d.Id == "wall-right");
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

    [AvaloniaFact]
    public async Task Zero_match_search_clears_selection_hides_editor_and_shows_clear_filter_prompt()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        page.SelectedDevice = ui.Main.Devices[1];
        UiHarness.Pump();
        Assert.NotNull(page.SelectedDevice);
        Assert.NotNull(page.Editor);

        page.SearchQuery = "no-such-light-xyz";
        UiHarness.Pump();

        Assert.Null(page.SelectedDevice);
        Assert.Null(page.Editor);
        Assert.True(page.ShowNoMatches);
        Assert.False(page.ShowSelectPrompt);

        var texts = ui.VisibleTexts().ToList();
        Assert.DoesNotContain("No lights match your filter.", texts);
        Assert.DoesNotContain("Order", texts);
        Assert.Contains("No matching lights", texts);
        Assert.DoesNotContain("Select a light", texts);
        Assert.DoesNotContain(
            ui.Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) is "Move light up" or "Move light down");
        ui.Screenshot("lights-filter-no-matches");

        var clearButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Clear filter"));
        clearButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.False(page.HasSearchQuery);
        Assert.False(page.ShowNoMatches);
        Assert.NotNull(page.SelectedDevice);
        Assert.NotNull(page.Editor);
        Assert.Contains("Order", ui.VisibleTexts());
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Editing_selected_light_under_active_filter_pins_selection_until_released_and_skips_unrelated_rebuilds()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        var deskBars = ui.Main.Devices[0];
        var monitorStrip = ui.Main.Devices[1];
        page.SelectedDevice = monitorStrip;
        page.SearchQuery = "Monitor";
        UiHarness.Pump();

        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Single(page.FilteredRoomGroups);
        Assert.Single(page.FilteredRoomGroups[0].Devices);

        // Editing Name, Room, Sku, or Address so the light no longer matches keeps it pinned and selected.
        monitorStrip.Name = "Top Strip";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.False(page.ShowNoMatches);
        Assert.Single(page.FilteredRoomGroups);
        Assert.Same(monitorStrip, Assert.Single(page.FilteredRoomGroups[0].Devices));

        monitorStrip.Room = "Office";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Equal(["Office"], page.FilteredRoomGroups.Select(g => g.Name).ToArray());

        monitorStrip.Sku = "H6056";
        monitorStrip.Address = "192.168.1.99";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);

        // Non-projection edits (e.g. Gamma) do not rebuild FilteredRoomGroups.
        var groupCollectionChanges = 0;
        page.FilteredRoomGroups.CollectionChanged += (_, _) => groupCollectionChanges++;
        monitorStrip.Gamma = 1.5;
        UiHarness.Pump();
        Assert.Equal(0, groupCollectionChanges);
        Assert.Same(monitorStrip, page.SelectedDevice);

        // Editing SearchQuery releases the pin and refreshes the filtered list cleanly.
        page.SearchQuery = "Desk";
        UiHarness.Pump();
        Assert.Equal(["Desk"], page.FilteredRoomGroups.Select(g => g.Name).ToArray());
        Assert.Same(deskBars, Assert.Single(page.FilteredRoomGroups[0].Devices));
        Assert.Same(deskBars, page.SelectedDevice);

        // Changing selection also releases a pin and removes the non-matching light from the filtered list.
        monitorStrip.Room = "Desk";
        UiHarness.Pump();
        page.SelectedDevice = monitorStrip;
        UiHarness.Pump();
        monitorStrip.Room = "Studio";
        UiHarness.Pump();
        Assert.Same(monitorStrip, page.SelectedDevice);
        Assert.Equal(["Desk", "Studio"], page.FilteredRoomGroups.Select(g => g.Name).ToArray());

        page.SelectedDevice = deskBars;
        UiHarness.Pump();
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.Equal(["Desk"], page.FilteredRoomGroups.Select(g => g.Name).ToArray());
        Assert.Same(deskBars, Assert.Single(page.FilteredRoomGroups[0].Devices));
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Search_filter_matches_human_readable_model_name_in_flat_and_grouped_views()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        var deskBars = ui.Main.Devices[0];
        var monitorStrip = ui.Main.Devices[1];
        var cornerLamp = ui.Main.Devices[4];

        // Flat list view (no rooms assigned)
        Assert.True(page.ShowFlatList);
        page.SearchQuery = "DreamView T1";
        UiHarness.Pump();
        Assert.Same(monitorStrip, Assert.Single(page.FilteredDevices));
        Assert.Same(monitorStrip, page.SelectedDevice);

        page.SearchQuery = "Smart LED Bulb";
        UiHarness.Pump();
        Assert.Same(cornerLamp, Assert.Single(page.FilteredDevices));
        Assert.Same(cornerLamp, page.SelectedDevice);

        // Grouped view (rooms assigned)
        page.ClearSearchCommand.Execute(null);
        deskBars.Room = "Desk";
        monitorStrip.Room = "Desk";
        UiHarness.Pump();
        Assert.True(page.ShowRoomGroups);

        page.SearchQuery = "Flow Plus";
        UiHarness.Pump();
        var deskGroup = Assert.Single(page.FilteredRoomGroups);
        Assert.Equal("Desk", deskGroup.Name);
        Assert.Same(deskBars, Assert.Single(deskGroup.Devices));
        Assert.Same(deskBars, page.SelectedDevice);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Filtered_room_toggle_updates_only_visible_matching_lights_in_one_batch_and_labels_scope()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        var deskBars = ui.Main.Devices[0];
        var monitorStrip = ui.Main.Devices[1];
        var wallLeft = ui.Main.Devices[2];
        var wallRight = ui.Main.Devices[3];
        deskBars.Room = "Desk";
        monitorStrip.Room = "Desk";
        wallLeft.Room = "Wall";
        wallRight.Room = "Wall";
        ui.Main.FlushSave();
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        var unfilteredDesk = page.FilteredRoomGroups.Single(g => g.Name == "Desk");
        Assert.False(unfilteredDesk.IsFiltered);
        Assert.Equal(2, unfilteredDesk.TotalRoomCount);
        Assert.Equal("2 lights", unfilteredDesk.CountSummary);
        Assert.Equal("Turn off all lights in Desk", unfilteredDesk.ToggleToolTip);
        Assert.Equal("Toggle all lights in Desk", unfilteredDesk.ToggleAutomationName);

        // Filter so only Monitor Strip is visible in Desk; Desk Bars is hidden.
        page.SearchQuery = "Monitor";
        UiHarness.Pump();

        var filteredDesk = Assert.Single(page.FilteredRoomGroups);
        Assert.True(filteredDesk.IsFiltered);
        Assert.Equal(2, filteredDesk.TotalRoomCount);
        Assert.Equal("1 of 2 lights", filteredDesk.CountSummary);
        Assert.Equal("1/1", filteredDesk.CompactCount);
        Assert.Contains("1/1", ui.VisibleTexts());
        Assert.Same(monitorStrip, Assert.Single(filteredDesk.Devices));
        Assert.Equal("Turn off matching lights in Desk", filteredDesk.ToggleToolTip);
        Assert.Equal("Toggle matching lights in Desk", filteredDesk.ToggleAutomationName);

        var deskToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Toggle matching lights in Desk");
        Assert.Equal("Turn off matching lights in Desk", ToolTip.GetTip(deskToggle));
        Assert.True(deskToggle.IsChecked);
        ui.Screenshot("lights-filtered-room-toggle");

        var saveTransitions = 0;
        ui.Main.SaveStateChanged += () => saveTransitions++;

        // Turning off the filtered room toggle disables only the visible matching light in one batch.
        deskToggle.IsChecked = false;
        UiHarness.Pump();

        Assert.False(monitorStrip.Enabled);
        Assert.True(deskBars.Enabled);
        Assert.True(wallLeft.Enabled);
        Assert.True(wallRight.Enabled);
        Assert.Equal(1, saveTransitions);
        Assert.Equal("Turn on matching lights in Desk", filteredDesk.ToggleToolTip);

        // Turning it back on re-enables only the visible matching light in one batch.
        ui.Main.FlushSave();
        saveTransitions = 0;
        deskToggle.IsChecked = true;
        UiHarness.Pump();

        Assert.True(monitorStrip.Enabled);
        Assert.True(deskBars.Enabled);
        Assert.Equal(1, saveTransitions);
        Assert.Equal("Turn off matching lights in Desk", filteredDesk.ToggleToolTip);

        // Clearing the filter restores unfiltered scope, totals, and labels.
        page.ClearSearchCommand.Execute(null);
        UiHarness.Pump();
        var restoredDesk = page.FilteredRoomGroups.Single(g => g.Name == "Desk");
        Assert.False(restoredDesk.IsFiltered);
        Assert.Equal(2, restoredDesk.TotalRoomCount);
        Assert.Equal("2 lights", restoredDesk.CountSummary);
        Assert.Equal("Turn off all lights in Desk", restoredDesk.ToggleToolTip);
        Assert.Equal("Toggle all lights in Desk", restoredDesk.ToggleAutomationName);

        monitorStrip.Enabled = false;
        UiHarness.Pump();
        Assert.Equal("1 of 2 on", restoredDesk.CountSummary);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Filtered_room_brightness_dims_only_the_matching_lights()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[0].Name = "Alpha";
        ui.Main.Devices[1].Name = "Beta";
        ui.Main.Devices[0].BrightnessPercent = 100;
        ui.Main.Devices[1].BrightnessPercent = 100;
        ui.Main.LightsPage.SearchQuery = "Alpha";

        var desk = ui.Main.LightsPage.FilteredRoomGroups.Single(g => g.Name == "Desk");
        Assert.Equal("Light cap for matching enabled lights in Desk", desk.BrightnessToolTip);
        desk.BrightnessPercent = 30;

        Assert.Equal(30, ui.Main.Devices.Single(d => d.Name == "Alpha").BrightnessPercent);
        Assert.Equal(100, ui.Main.Devices.Single(d => d.Name == "Beta").BrightnessPercent);
    }

    [AvaloniaFact]
    public async Task Room_brightness_follows_a_single_light_slider_on_every_page()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[0].BrightnessPercent = 100;
        ui.Main.Devices[1].BrightnessPercent = 100;

        var main = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        var lights = ui.Main.LightsPage.FilteredRoomGroups.Single(g => g.Name == "Desk");
        var notified = 0;
        main.PropertyChanged += (_, e) => notified += e.PropertyName == nameof(DeviceRoomGroupViewModel.BrightnessPercent) ? 1 : 0;
        lights.PropertyChanged += (_, e) => notified += e.PropertyName == nameof(DeviceRoomGroupViewModel.BrightnessPercent) ? 1 : 0;

        ui.Main.Devices[0].BrightnessPercent = 50;

        Assert.Equal(75, main.BrightnessPercent);
        Assert.Equal(75, lights.BrightnessPercent);
        Assert.Equal(2, notified);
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
            s => AutomationProperties.GetName(s) == "Light cap for Desk");
        Assert.Equal("Light cap for enabled lights in Desk", ToolTip.GetTip(syncDeskSlider));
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
            s => AutomationProperties.GetName(s) == "Light cap for Wall");
        Assert.Equal("Light cap for enabled lights in Wall", ToolTip.GetTip(lightsWallSlider));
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
                s => AutomationProperties.GetName(s) == "Light cap for Desk");
            Assert.Equal("Light cap for enabled lights in Desk", ToolTip.GetTip(trayDeskSlider));
            Assert.Equal(75, trayDeskSlider.Value);
            Assert.True(trayDeskSlider.IsEnabled);

            trayDeskSlider.Value = 65;
            UiHarness.Pump();
            Assert.Equal(65, deskBars.BrightnessPercent);
            Assert.Equal(65, monitorStrip.BrightnessPercent);
            UiHarness.Screenshot(flyoutWindow, "rooms-tray-brightness");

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

    [AvaloniaFact]
    public async Task Room_brightness_updates_only_enabled_lights_and_preserves_disabled_light_caps()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        var monitorBacklight = ui.Main.Devices[0];
        var deskLamp = ui.Main.Devices[1];
        var floorCornerBar = ui.Main.Devices[2];

        monitorBacklight.Room = "Living Room Entertainment";
        deskLamp.Room = "Living Room Entertainment";
        floorCornerBar.Room = "Living Room Entertainment";
        monitorBacklight.Name = "Monitor Backlight";
        deskLamp.Name = "Desk Lamp";
        floorCornerBar.Name = "Floor Corner Bar";

        monitorBacklight.BrightnessPercent = 80;
        deskLamp.BrightnessPercent = 70;
        floorCornerBar.BrightnessPercent = 45;
        floorCornerBar.Enabled = false;
        ui.Main.FlushSave();
        UiHarness.Pump();

        var room = Assert.Single(ui.Main.RoomGroups, g => g.Name == "Living Room Entertainment");
        Assert.Equal("Light cap for enabled lights in Living Room Entertainment", room.BrightnessToolTip);
        Assert.Equal(75, room.BrightnessPercent);

        // Dragging the room slider updates only enabled lights; the disabled light keeps its saved 45% cap.
        var saveTransitions = 0;
        ui.Main.SaveStateChanged += () => saveTransitions++;
        room.BrightnessPercent = 30;
        UiHarness.Pump();

        Assert.Equal(30, monitorBacklight.BrightnessPercent);
        Assert.Equal(30, deskLamp.BrightnessPercent);
        Assert.Equal(45, floorCornerBar.BrightnessPercent);
        Assert.Equal(30, room.BrightnessPercent);
        Assert.Equal(1, saveTransitions);

        // Filtered Lights sidebar room slider also skips disabled matching lights.
        monitorBacklight.Name = "Monitor Bar";
        ui.Main.LightsPage.SearchQuery = "Bar"; // matches Monitor Bar (enabled) and Floor Corner Bar (disabled), not Desk Lamp
        UiHarness.Pump();
        var filteredRoom = Assert.Single(ui.Main.LightsPage.FilteredRoomGroups, g => g.Name == "Living Room Entertainment");
        Assert.Equal(2, filteredRoom.Devices.Count);
        Assert.Equal("Light cap for matching enabled lights in Living Room Entertainment", filteredRoom.BrightnessToolTip);
        filteredRoom.BrightnessPercent = 55;
        UiHarness.Pump();

        Assert.Equal(55, monitorBacklight.BrightnessPercent);
        Assert.Equal(30, deskLamp.BrightnessPercent);
        Assert.Equal(45, floorCornerBar.BrightnessPercent);

        // Re-enabling the disabled light restores it at its preserved 45% cap.
        ui.Main.LightsPage.ClearSearchCommand.Execute(null);
        floorCornerBar.Enabled = true;
        UiHarness.Pump();
        Assert.Equal(45, floorCornerBar.BrightnessPercent);

        // When all lights in a room are disabled, SetRoomBrightness / SetDevicesBrightness makes no changes.
        monitorBacklight.Enabled = false;
        deskLamp.Enabled = false;
        floorCornerBar.Enabled = false;
        ui.Main.FlushSave();
        saveTransitions = 0;

        ui.Main.SetRoomBrightness(room.Key, 15);
        ui.Main.SetDevicesBrightness(room.Devices, 15);
        UiHarness.Pump();

        Assert.Equal(55, monitorBacklight.BrightnessPercent);
        Assert.Equal(30, deskLamp.BrightnessPercent);
        Assert.Equal(45, floorCornerBar.BrightnessPercent);
        Assert.Equal(0, saveTransitions);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_group_headers_show_light_cap_label_name_tooltip_and_stack_compact_headers_in_two_rows()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Living Room Entertainment";
        ui.Main.Devices[1].Room = "Living Room Entertainment";
        ui.Main.Devices[2].Room = "Living Room Entertainment";
        ui.Main.Devices[3].Room = "Desk & Studio";
        ui.Main.Devices[4].Room = "Desk & Studio";
        ui.Main.Devices[0].Name = "Monitor Backlight";
        ui.Main.Devices[1].Name = "Desk Lamp";
        ui.Main.Devices[2].Name = "Floor Corner Bar";
        ui.Main.Devices[3].Name = "Studio Key Light";
        ui.Main.Devices[4].Name = "Shelf Strip";
        ui.Main.Devices[0].BrightnessPercent = 80;
        ui.Main.Devices[1].BrightnessPercent = 70;
        ui.Main.Devices[2].BrightnessPercent = 45;
        ui.Main.Devices[2].Enabled = false;
        ui.Main.Devices[3].BrightnessPercent = 90;
        ui.Main.Devices[4].BrightnessPercent = 90;
        UiHarness.Pump();

        // 1. Full header on SyncPage stays single-row with visible "Light cap" label and room name tooltip.
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        var syncHeader = ui.Window.GetVisualDescendants().OfType<RoomGroupHeader>()
            .Single(h => h.IsEffectivelyVisible && ((DeviceRoomGroupViewModel)h.DataContext!).Name == "Living Room Entertainment");
        var syncNameText = syncHeader.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("roomHeaderName"));
        var syncCapLabel = syncHeader.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Light cap");
        var syncSlider = syncHeader.GetVisualDescendants().OfType<Slider>().Single();
        Assert.Equal("Living Room Entertainment", ToolTip.GetTip(syncNameText));
        Assert.True(syncCapLabel.IsEffectivelyVisible);
        Assert.True(Math.Abs(WindowRect(ui.Window, syncSlider).Center.Y - WindowRect(ui.Window, syncNameText).Center.Y) < 6.0,
            "Full RoomGroupHeader should keep room name and Light cap slider on a single row.");

        // 2. Compact header on Lights page stacks into two rows without clipping.
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();
        var lightsHeaders = ui.Window.GetVisualDescendants().OfType<RoomGroupHeader>()
            .Where(h => h.IsEffectivelyVisible)
            .ToList();
        Assert.Equal(2, lightsHeaders.Count);
        foreach (var header in lightsHeaders)
        {
            var vm = (DeviceRoomGroupViewModel)header.DataContext!;
            var headerRect = WindowRect(ui.Window, header);
            var nameText = header.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("roomHeaderName"));
            var capLabel = header.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Light cap");
            var slider = header.GetVisualDescendants().OfType<Slider>().Single();
            var toggle = header.GetVisualDescendants().OfType<ToggleSwitch>().Single();

            Assert.Equal(vm.Name, ToolTip.GetTip(nameText));
            Assert.True(capLabel.IsEffectivelyVisible);
            Assert.Equal($"Light cap for {vm.Name}", AutomationProperties.GetName(slider));

            var nameRect = WindowRect(ui.Window, nameText);
            var capLabelRect = WindowRect(ui.Window, capLabel);
            var sliderRect = WindowRect(ui.Window, slider);
            var toggleRect = WindowRect(ui.Window, toggle);

            Assert.True(sliderRect.Top >= nameRect.Bottom - 2.0,
                $"Compact header '{vm.Name}' slider {sliderRect} should sit on row 1 below room name {nameRect}");
            Assert.True(capLabelRect.Left >= headerRect.Left - 0.5 && sliderRect.Right <= headerRect.Right + 0.5,
                $"Compact header '{vm.Name}' cap row overflows header {headerRect}");
            Assert.True(toggleRect.Right <= headerRect.Right + 0.5,
                $"Compact header '{vm.Name}' toggle {toggleRect} overflows header {headerRect}");
            Assert.True(sliderRect.Width >= 120,
                $"Compact header '{vm.Name}' slider width {sliderRect.Width:F1} should stretch across row 1");
        }

        ui.Screenshot("rooms-lights-compact-stacked");

        // 3. Compact header in TrayFlyoutView also stacks into two rows with CompactCount and no clipping.
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();
        try
        {
            var trayHeader = flyoutView.GetVisualDescendants().OfType<RoomGroupHeader>()
                .Single(h => ((DeviceRoomGroupViewModel)h.DataContext!).Name == "Living Room Entertainment");
            var trayHeaderRect = WindowRect(flyoutWindow, trayHeader);
            var trayName = trayHeader.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("roomHeaderName"));
            var traySlider = trayHeader.GetVisualDescendants().OfType<Slider>().Single();
            Assert.Equal("Living Room Entertainment", ToolTip.GetTip(trayName));
            Assert.Equal("2/3", trayHeader.CountText);
            Assert.True(WindowRect(flyoutWindow, traySlider).Top >= WindowRect(flyoutWindow, trayName).Bottom - 2.0,
                "Tray compact RoomGroupHeader should stack the Light cap slider on row 1 below the room name.");
            Assert.True(WindowRect(flyoutWindow, traySlider).Right <= trayHeaderRect.Right + 0.5,
                "Tray compact RoomGroupHeader slider should not overflow the header.");
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Mixed_mode_batch_room_toggle_updates_sync_ambient_and_tray_indicators_in_one_batch()
    {
        var timeout = TimeSpan.FromSeconds(5);
        await using var ui = UiHarness.Create(MultiLightConfig());

        // Desk holds the only screen-sync lights; Wall holds ambient-overridden lights; Corner Lamp is off.
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.Main.Devices[4].Enabled = false;

        var ambientOverride = new LightingSettings
        {
            Mode = LightingMode.SolidColor,
            SolidColor = new Rgb(255, 180, 90),
            Brightness = 0.80,
        };
        ui.Main.Devices[2].SetLightingOverride(ambientOverride.Clone());
        ui.Main.Devices[3].SetLightingOverride(ambientOverride.Clone());
        UiHarness.Pump();

        await ui.Main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(
            () => ui.Main.IsSyncing && ui.Main.IsMixedMode && ui.Main.IsScreenSyncActive && ui.Main.IsAmbientActive,
            timeout));

        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();

        var syncDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SyncActiveDot");
        var ambientDot = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AmbientActiveDot");
        var syncPowerButton = ui.Window.GetVisualDescendants().OfType<SyncPowerButton>().Single();
        var turnOffButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Stop lighting");

        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();
        var flyoutNotified = new HashSet<string>(StringComparer.Ordinal);
        flyoutVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                flyoutNotified.Add(e.PropertyName);
            }
        };

        try
        {
            Assert.True(syncDot.IsVisible);
            Assert.True(ambientDot.IsVisible);
            Assert.False(turnOffButton.IsVisible);
            Assert.Equal("Mixed on", ui.Main.PowerButtonText);
            Assert.Contains("Mixed on", UiHarness.VisibleTexts(syncPowerButton));
            Assert.True(flyoutVm.IsMixedMode);

            ui.Main.FlushSave();
            var saveTransitions = 0;
            ui.Main.SaveStateChanged += () => saveTransitions++;
            flyoutNotified.Clear();

            // Toggle Desk off in one batch: only ambient Wall lights remain active.
            var desk = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
            desk.ToggleRoomCommand.Execute(null);
            UiHarness.Pump();

            Assert.Equal(1, saveTransitions);
            Assert.True(ui.Main.HasPendingSave);
            Assert.False(ui.Main.IsScreenSyncActive);
            Assert.True(ui.Main.IsAmbientActive);
            Assert.True(ui.Main.IsAmbientOnlyActive);
            Assert.False(ui.Main.IsMixedMode);

            Assert.False(syncDot.IsVisible);
            Assert.True(ambientDot.IsVisible);
            Assert.True(turnOffButton.IsVisible);
            Assert.Equal("Switch to sync", ui.Main.PowerButtonText);
            Assert.Contains("Switch to sync", UiHarness.VisibleTexts(syncPowerButton));
            Assert.Equal("Ambient lighting is active", ui.Main.SyncPreviewOverlayTitle);
            Assert.Contains("Ambient lighting is active", ui.VisibleTexts());
            Assert.Equal("Ambient on", ui.Main.AmbientPage.AmbientPowerText);
            Assert.Equal("Ambient on", flyoutVm.PowerButtonText);
            Assert.Equal("Turn ambient lighting on or off. When it is off your lights go back to normal.", flyoutVm.PowerButtonToolTip);
            Assert.Equal("How bright the ambient lighting is", flyoutVm.BrightnessToolTip);

            Assert.False(flyoutVm.IsMixedMode);
            Assert.Contains(nameof(TrayFlyoutViewModel.IsMixedMode), flyoutNotified);
            Assert.Contains(nameof(TrayFlyoutViewModel.PowerButtonText), flyoutNotified);
            Assert.Contains(nameof(TrayFlyoutViewModel.PowerButtonToolTip), flyoutNotified);
            Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessToolTip), flyoutNotified);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
            await ui.Main.StopSyncAsync();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Mode_changes_and_room_toggles_notify_tray_power_and_brightness_tooltips()
    {
        var timeout = TimeSpan.FromSeconds(5);
        await using var ui = UiHarness.Create(MultiLightConfig());

        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.Main.Devices[4].Enabled = false;
        UiHarness.Pump();

        using var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var notified = new HashSet<string>(StringComparer.Ordinal);
        flyoutVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                notified.Add(e.PropertyName);
            }
        };

        try
        {
            // 1. Lighting mode transition raises all three tray label/tooltip properties.
            await ui.Main.SetLightingModeAsync(LightingMode.SolidColor, startIfStopped: true);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsAmbientOnlyActive, timeout));
            UiHarness.Pump();

            Assert.Contains(nameof(TrayFlyoutViewModel.PowerButtonText), notified);
            Assert.Contains(nameof(TrayFlyoutViewModel.PowerButtonToolTip), notified);
            Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessToolTip), notified);
            Assert.Equal("Ambient on", flyoutVm.PowerButtonText);
            Assert.Equal("Turn ambient lighting on or off. When it is off your lights go back to normal.", flyoutVm.PowerButtonToolTip);
            Assert.Equal("How bright the ambient lighting is", flyoutVm.BrightnessToolTip);

            // 2. Switch back to mixed mode (Desk = screen sync, Wall = solid color), then toggle Desk off.
            await ui.Main.SetLightingModeAsync(LightingMode.ScreenSync, startIfStopped: true);
            Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsScreenSyncActive, timeout));
            var solidOverride = new LightingSettings { Mode = LightingMode.SolidColor, SolidColor = new Rgb(255, 160, 80) };
            ui.Main.Devices[2].SetLightingOverride(solidOverride.Clone());
            ui.Main.Devices[3].SetLightingOverride(solidOverride.Clone());
            UiHarness.Pump();
            Assert.True(ui.Main.IsMixedMode);

            notified.Clear();
            ui.Main.SetRoomEnabled("Desk", false);
            UiHarness.Pump();

            Assert.Contains(nameof(TrayFlyoutViewModel.PowerButtonText), notified);
            Assert.Contains(nameof(TrayFlyoutViewModel.PowerButtonToolTip), notified);
            Assert.Contains(nameof(TrayFlyoutViewModel.BrightnessToolTip), notified);
            Assert.Equal("Ambient on", flyoutVm.PowerButtonText);
            Assert.Equal("Turn ambient lighting on or off. When it is off your lights go back to normal.", flyoutVm.PowerButtonToolTip);
            Assert.Equal("How bright the ambient lighting is", flyoutVm.BrightnessToolTip);
        }
        finally
        {
            await ui.Main.StopSyncAsync();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Partial_room_sets_partial_class_tooltip_accessible_name_and_clears_on_toggle_across_all_views()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());

        // Desk: 1 of 2 enabled (partial). Studio: 0 of 1 enabled (all off). Wall: 2 of 2 enabled (all on).
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.Main.Devices[4].Room = "Studio";
        ui.Main.Devices[1].Enabled = false;
        ui.Main.Devices[4].Enabled = false;
        ui.Main.FlushSave();
        UiHarness.Pump();

        var desk = ui.Main.RoomGroups.Single(g => g.Name == "Desk");
        var wall = ui.Main.RoomGroups.Single(g => g.Name == "Wall");
        var studio = ui.Main.RoomGroups.Single(g => g.Name == "Studio");

        Assert.True(desk.IsPartiallyEnabled);
        Assert.False(desk.IsAllEnabled);
        Assert.True(desk.AnyEnabled);
        Assert.Contains("1 of 2", desk.ToggleToolTip);
        Assert.Contains("turn on all lights in Desk", desk.ToggleToolTip);
        Assert.Contains("1 of 2", desk.ToggleAutomationName);
        Assert.Contains("turns all on", desk.ToggleAutomationName);

        Assert.False(wall.IsPartiallyEnabled);
        Assert.True(wall.IsAllEnabled);
        Assert.Equal("Toggle all lights in Wall", wall.ToggleAutomationName);

        Assert.False(studio.IsPartiallyEnabled);
        Assert.False(studio.IsAllEnabled);
        Assert.Equal("Toggle all lights in Studio", studio.ToggleAutomationName);

        // 1. LightCardList on SyncPage
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        var syncSwitches = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Where(t => t.DataContext is DeviceRoomGroupViewModel)
            .ToList();
        var syncDeskSwitch = syncSwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Desk");
        var syncWallSwitch = syncSwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Wall");
        var syncStudioSwitch = syncSwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Studio");

        Assert.Contains("partial", syncDeskSwitch.Classes);
        Assert.False(syncDeskSwitch.IsChecked);
        Assert.Equal(desk.ToggleToolTip, ToolTip.GetTip(syncDeskSwitch));
        Assert.Equal(desk.ToggleAutomationName, AutomationProperties.GetName(syncDeskSwitch));
        Assert.DoesNotContain("partial", syncWallSwitch.Classes);
        Assert.True(syncWallSwitch.IsChecked);
        Assert.DoesNotContain("partial", syncStudioSwitch.Classes);
        Assert.False(syncStudioSwitch.IsChecked);

        // Verify partial-state template brushes differ from all-off switch.
        var deskOuter = syncDeskSwitch.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "OuterBorder");
        var studioOuter = syncStudioSwitch.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "OuterBorder");
        var deskKnob = syncDeskSwitch.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "SwitchKnobOff");
        var studioKnob = syncStudioSwitch.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "SwitchKnobOff");
        Assert.NotEqual(studioOuter.BorderBrush, deskOuter.BorderBrush);
        Assert.NotEqual(studioOuter.Background, deskOuter.Background);
        Assert.NotEqual(studioKnob.Fill, deskKnob.Fill);
        ui.Screenshot("rooms-partial-sync-page");

        // 2. DevicesPage
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();
        var lightsSwitches = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Where(t => t.DataContext is DeviceRoomGroupViewModel)
            .ToList();
        var lightsDeskSwitch = lightsSwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Desk");
        var lightsWallSwitch = lightsSwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Wall");
        var lightsStudioSwitch = lightsSwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Studio");

        Assert.Contains("partial", lightsDeskSwitch.Classes);
        Assert.Equal(desk.ToggleToolTip, ToolTip.GetTip(lightsDeskSwitch));
        Assert.Equal(desk.ToggleAutomationName, AutomationProperties.GetName(lightsDeskSwitch));
        Assert.DoesNotContain("partial", lightsWallSwitch.Classes);
        Assert.DoesNotContain("partial", lightsStudioSwitch.Classes);
        ui.Screenshot("rooms-partial-devices-page");

        // 3. TrayFlyoutView
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();
        try
        {
            var traySwitches = flyoutView.GetVisualDescendants().OfType<ToggleSwitch>()
                .Where(t => t.DataContext is DeviceRoomGroupViewModel)
                .ToList();
            var trayDeskSwitch = traySwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Desk");
            var trayWallSwitch = traySwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Wall");
            var trayStudioSwitch = traySwitches.Single(t => ((DeviceRoomGroupViewModel)t.DataContext!).Name == "Studio");

            Assert.Contains("partial", trayDeskSwitch.Classes);
            Assert.Equal(desk.ToggleToolTip, ToolTip.GetTip(trayDeskSwitch));
            Assert.Equal(desk.ToggleAutomationName, AutomationProperties.GetName(trayDeskSwitch));
            Assert.DoesNotContain("partial", trayWallSwitch.Classes);
            Assert.DoesNotContain("partial", trayStudioSwitch.Classes);
            UiHarness.Screenshot(flyoutWindow, "rooms-partial-tray-flyout");

            // Toggling the partial room on enables all lights in one save transition and clears partial state.
            var saveTransitions = 0;
            ui.Main.SaveStateChanged += () => saveTransitions++;
            trayDeskSwitch.IsChecked = true;
            UiHarness.Pump();

            Assert.Equal(1, saveTransitions);
            Assert.True(ui.Main.Devices[0].Enabled);
            Assert.True(ui.Main.Devices[1].Enabled);
            Assert.True(desk.IsAllEnabled);
            Assert.False(desk.IsPartiallyEnabled);
            Assert.DoesNotContain("partial", trayDeskSwitch.Classes);
            Assert.DoesNotContain("partial", lightsDeskSwitch.Classes);
            Assert.Equal("Toggle all lights in Desk", desk.ToggleAutomationName);
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_grouped_light_cards_use_responsive_grid_align_flush_right_and_avoid_narrow_clipping()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());

        // 3 lights in Desk (full 3-col row at 1280px, 2+1 at 1000px), 1 in Wall, 1 Ungrouped.
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Desk";
        ui.Main.Devices[3].Room = "Wall";
        UiHarness.Pump();

        Assert.True(ui.Main.HasRoomGroups);
        Assert.Equal(["Desk", "Wall", "Ungrouped"], ui.Main.RoomGroups.Select(g => g.Name).ToArray());

        foreach (var page in new[] { AppPage.Sync, AppPage.Ambient })
        {
            ui.ShowPage(page);

            foreach (var (width, expectedColumns) in new[] { (1280.0, 3), (1000.0, 2) })
            {
                ui.Window.Width = width;
                UiHarness.Pump();

                var list = Assert.Single(ui.Window.GetVisualDescendants().OfType<LightCardList>());
                Assert.DoesNotContain(list.GetVisualDescendants(), v => v is WrapPanel);

                var grids = list.GetVisualDescendants()
                    .OfType<ResponsiveUniformGrid>()
                    .Where(g => g.IsEffectivelyVisible)
                    .ToList();
                Assert.Equal(3, grids.Count);
                Assert.All(grids, g => Assert.Equal(expectedColumns, g.Columns));

                var listRect = WindowRect(ui.Window, list);
                var deskCards = grids[0].GetVisualDescendants().OfType<LightCardControl>().ToList();
                Assert.Equal(3, deskCards.Count);

                var firstRowCards = deskCards.Take(expectedColumns).Select(c => WindowRect(ui.Window, c)).ToList();
                for (var i = 1; i < firstRowCards.Count; i++)
                {
                    Assert.True(Math.Abs(firstRowCards[i].Width - firstRowCards[0].Width) < 1.5,
                        $"{page} @ {width}: unequal Desk card widths {firstRowCards[0].Width:F1} vs {firstRowCards[i].Width:F1}");
                }

                // Full row aligns flush right with LightCardList and the room header row containing the ToggleSwitch.
                Assert.True(Math.Abs(firstRowCards[^1].Right - listRect.Right) < 2.0,
                    $"{page} @ {width}: right edge {firstRowCards[^1].Right:F1} != list right {listRect.Right:F1}");

                var deskToggle = list.GetVisualDescendants().OfType<ToggleSwitch>()
                    .Single(t => AutomationProperties.GetName(t) == "Toggle all lights in Desk");
                var deskHeaderGrid = deskToggle.GetVisualAncestors().OfType<Grid>().First();
                var deskHeaderRect = WindowRect(ui.Window, deskHeaderGrid);
                Assert.True(Math.Abs(firstRowCards[^1].Right - deskHeaderRect.Right) < 2.0,
                    $"{page} @ {width}: right edge {firstRowCards[^1].Right:F1} != header right {deskHeaderRect.Right:F1}");

                // Single-light room keeps the same column width rather than stretching across the full row.
                var wallCard = Assert.Single(grids[1].GetVisualDescendants().OfType<LightCardControl>());
                var wallRect = WindowRect(ui.Window, wallCard);
                Assert.True(Math.Abs(wallRect.Width - firstRowCards[0].Width) < 1.5,
                    $"{page} @ {width}: single-card room width {wallRect.Width:F1} != column width {firstRowCards[0].Width:F1}");

                if (page == AppPage.Sync)
                {
                    ui.Screenshot($"rooms-sync-grid-{(int)width}");
                }
            }
        }

        // Narrow host below 2 columns (and narrower than the old hardcoded 356px card width) clamps to 1 column without clipping.
        var narrowList = new LightCardList { Main = ui.Main };
        var narrowWindow = new Window
        {
            Width = 340,
            Height = 760,
            Content = new ScrollViewer { Content = narrowList },
        };
        narrowWindow.Show();
        UiHarness.Pump();
        try
        {
            var grids = narrowList.GetVisualDescendants()
                .OfType<ResponsiveUniformGrid>()
                .Where(g => g.IsEffectivelyVisible)
                .ToList();
            Assert.Equal(3, grids.Count);
            Assert.All(grids, g => Assert.Equal(1, g.Columns));

            var listRect = WindowRect(narrowWindow, narrowList);
            var cards = narrowList.GetVisualDescendants().OfType<LightCardControl>().ToList();
            Assert.Equal(5, cards.Count);
            foreach (var card in cards)
            {
                var cardRect = WindowRect(narrowWindow, card);
                Assert.True(cardRect.Left >= listRect.Left - 0.5 && cardRect.Right <= listRect.Right + 0.5,
                    $"Narrow card {cardRect} clipped outside list {listRect}");
                Assert.True(cardRect.Width <= narrowWindow.Width + 0.5,
                    $"Narrow card width {cardRect.Width:F1} exceeds window width {narrowWindow.Width:F1}");
            }

            // Room switches stay inside header and list bounds with no negative right margin or scrollbar overlap at 340px.
            foreach (var header in narrowList.GetVisualDescendants().OfType<RoomGroupHeader>())
            {
                var headerRect = WindowRect(narrowWindow, header);
                var toggle = Assert.Single(header.GetVisualDescendants().OfType<ToggleSwitch>());
                var toggleRect = WindowRect(narrowWindow, toggle);
                Assert.True(toggle.Margin.Right >= 0, $"Room switch has negative right margin {toggle.Margin}");
                Assert.True(toggleRect.Right <= headerRect.Right + 0.5 && toggleRect.Right <= listRect.Right + 0.5,
                    $"Narrow room switch {toggleRect} overflows header {headerRect} / list {listRect}");
            }

            UiHarness.Screenshot(narrowWindow, "rooms-light-cards-narrow-340");
        }
        finally
        {
            narrowWindow.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Bare_toggle_switches_have_no_negative_margin_and_fit_within_containers_across_all_views()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.Main.Devices[1].Room = "Desk";
        ui.Main.Devices[2].Room = "Wall";
        ui.Main.Devices[3].Room = "Wall";
        ui.Main.Devices[1].Enabled = false;
        UiHarness.Pump();

        static void AssertBareToggleBounds(Window window, Control container, ToggleSwitch toggle, string context)
        {
            Assert.True(toggle.Margin.Right >= 0, $"{context}: negative right margin {toggle.Margin}");
            Assert.True(toggle.Bounds.Width <= 40.5, $"{context}: bare toggle width {toggle.Bounds.Width:F1} exceeds 40px");
            var containerRect = WindowRect(window, container);
            var toggleRect = WindowRect(window, toggle);
            Assert.True(toggleRect.Left >= containerRect.Left - 0.5 && toggleRect.Right <= containerRect.Right + 0.5,
                $"{context}: toggle {toggleRect} overflows container {containerRect}");
        }

        // 1. SyncPage: RoomGroupHeader and LightCardControl switches
        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        foreach (var header in ui.Window.GetVisualDescendants().OfType<RoomGroupHeader>())
        {
            var toggle = Assert.Single(header.GetVisualDescendants().OfType<ToggleSwitch>());
            AssertBareToggleBounds(ui.Window, header, toggle, "SyncPage RoomGroupHeader");
        }

        foreach (var card in ui.Window.GetVisualDescendants().OfType<LightCardControl>())
        {
            var toggle = Assert.Single(card.GetVisualDescendants().OfType<ToggleSwitch>());
            AssertBareToggleBounds(ui.Window, card, toggle, "SyncPage LightCardControl");
        }

        // 2. DevicesPage: RoomGroupHeader switches
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();
        foreach (var header in ui.Window.GetVisualDescendants().OfType<RoomGroupHeader>().Where(h => h.IsEffectivelyVisible))
        {
            var toggle = Assert.Single(header.GetVisualDescendants().OfType<ToggleSwitch>());
            AssertBareToggleBounds(ui.Window, header, toggle, "DevicesPage RoomGroupHeader");
        }

        // 3. AmbientPage: AmbientToggleTile switches in Scene, Gradient, and Hardware modes
        await ui.Main.SetLightingModeAsync(LightingMode.Scene, startIfStopped: false);
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();
        var spatialToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.Name == "SpatialScenesToggle");
        var spatialTile = spatialToggle.GetVisualAncestors().OfType<Border>().First();
        AssertBareToggleBounds(ui.Window, spatialTile, spatialToggle, "AmbientPage SpatialScenesToggle");
        Assert.True(WindowRect(ui.Window, spatialToggle).Right <= WindowRect(ui.Window, spatialTile).Right - spatialTile.Padding.Right + 0.5,
            "AmbientPage SpatialScenesToggle bleeds into Border.sceneControlTile right padding");
        ui.Screenshot("ambient-spatial-toggle");

        await ui.Main.SetLightingModeAsync(LightingMode.Gradient, startIfStopped: false);
        UiHarness.Pump();
        var gradientToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.Name == "GradientSpatialToggle");
        var gradientTile = gradientToggle.GetVisualAncestors().OfType<Border>().First();
        AssertBareToggleBounds(ui.Window, gradientTile, gradientToggle, "AmbientPage GradientSpatialToggle");
        Assert.True(WindowRect(ui.Window, gradientToggle).Right <= WindowRect(ui.Window, gradientTile).Right - gradientTile.Padding.Right + 0.5,
            "AmbientPage GradientSpatialToggle bleeds into Border.sceneControlTile right padding");
        ui.Screenshot("ambient-gradient-toggle");

        await ui.Main.SetLightingModeAsync(LightingMode.HardwareMetric, startIfStopped: false);
        UiHarness.Pump();
        var hardwareToggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(t => t.Name == "HardwareCriticalPulseToggle");
        var hardwareTile = hardwareToggle.GetVisualAncestors().OfType<Border>().First();
        AssertBareToggleBounds(ui.Window, hardwareTile, hardwareToggle, "AmbientPage HardwareCriticalPulseToggle");
        Assert.True(WindowRect(ui.Window, hardwareToggle).Right <= WindowRect(ui.Window, hardwareTile).Right - hardwareTile.Padding.Right + 0.5,
            "AmbientPage HardwareCriticalPulseToggle bleeds into Border.sceneControlTile right padding");
        ui.Screenshot("ambient-hardware-toggle");

        // 4. TrayFlyoutView: RoomGroupHeader and per-device switches
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new Window { Width = 380, SizeToContent = SizeToContent.Height, Content = flyoutView };
        flyoutWindow.Show();
        UiHarness.Pump();
        try
        {
            foreach (var header in flyoutView.GetVisualDescendants().OfType<RoomGroupHeader>())
            {
                var toggle = Assert.Single(header.GetVisualDescendants().OfType<ToggleSwitch>());
                AssertBareToggleBounds(flyoutWindow, header, toggle, "TrayFlyoutView RoomGroupHeader");
            }

            foreach (var toggle in flyoutView.GetVisualDescendants().OfType<ToggleSwitch>().Where(t => t.Classes.Contains("bare")))
            {
                var parentGrid = toggle.GetVisualAncestors().OfType<Grid>().First();
                AssertBareToggleBounds(flyoutWindow, parentGrid, toggle, "TrayFlyoutView ToggleSwitch.bare");
            }
        }
        finally
        {
            flyoutWindow.Close();
            flyoutVm.Dispose();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Typing_room_draft_defers_commits_keeps_suggestions_stable_and_commits_once_on_enter_or_apply()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        var deskBars = ui.Main.Devices[0];
        var monitorStrip = ui.Main.Devices[1];
        var bedsideLamp = ui.Main.Devices[2];
        var cornerLamp = ui.Main.Devices[4];
        deskBars.Room = "Desk";
        monitorStrip.Room = "Desk";
        bedsideLamp.Room = "Bedroom";
        ui.Main.FlushSave();
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        page.SelectedDevice = cornerLamp;
        UiHarness.Pump();

        var editor = Assert.IsType<DeviceEditorViewModel>(page.Editor);
        Assert.Equal(string.Empty, editor.RoomDraft);
        Assert.False(editor.HasPendingRoomChange);
        Assert.Equal(["Bedroom", "Desk"], page.RoomSuggestions);

        var roomBox = ui.Window.GetVisualDescendants().OfType<AutoCompleteBox>()
            .Single(b => b.Name == "RoomAutoCompleteBox");
        var applyButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "RoomApplyButton");
        var revertButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "RoomRevertButton");
        var pendingHint = ui.Window.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Name == "RoomPendingHint");

        Assert.False(applyButton.IsVisible);
        Assert.False(revertButton.IsVisible);
        Assert.False(pendingHint.IsVisible);

        var roomPropertyChanges = 0;
        var mainGroupChanges = 0;
        var filteredGroupChanges = 0;
        var saveTransitions = 0;
        cornerLamp.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceViewModel.Room))
            {
                roomPropertyChanges++;
            }
        };
        ui.Main.RoomGroups.CollectionChanged += (_, _) => mainGroupChanges++;
        page.FilteredRoomGroups.CollectionChanged += (_, _) => filteredGroupChanges++;
        ui.Main.SaveStateChanged += () => saveTransitions++;

        roomBox.Focus();
        UiHarness.Pump();

        // Type "  Living room  " one character at a time (15 chars): zero commits, zero group rebuilds, zero auto-saves.
        var typed = string.Empty;
        foreach (var ch in "  Living room  ")
        {
            typed += ch;
            roomBox.Text = typed;
            UiHarness.Pump();

            Assert.Equal(string.Empty, cornerLamp.Room);
            Assert.Equal(0, roomPropertyChanges);
            Assert.Equal(0, mainGroupChanges);
            Assert.Equal(0, filteredGroupChanges);
            Assert.Equal(0, saveTransitions);
            Assert.False(ui.Main.HasPendingSave);
            Assert.Equal(["Bedroom", "Desk"], page.RoomSuggestions);

            if (typed == "  Liv")
            {
                Assert.True(editor.HasPendingRoomChange);
                Assert.True(applyButton.IsVisible);
                Assert.True(revertButton.IsVisible);
                Assert.True(pendingHint.IsVisible);
                Assert.Contains("Enter to apply", pendingHint.Text, StringComparison.Ordinal);
                pendingHint.BringIntoView();
                UiHarness.Pump();
                ui.Screenshot("rooms-draft-pending");
            }
        }

        Assert.Equal("  Living room  ", editor.RoomDraft);
        Assert.True(editor.HasPendingRoomChange);
        Assert.Equal(["Bedroom", "Desk", "Ungrouped"], ui.Main.RoomGroups.Select(g => g.Name).ToArray());

        // Pressing Enter commits the trimmed value once and updates Lights, Sync, and Ambient views atomically.
        ui.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        UiHarness.Pump();

        Assert.Equal("Living room", cornerLamp.Room);
        Assert.Equal("Living room", editor.RoomDraft);
        Assert.False(editor.HasPendingRoomChange);
        Assert.False(applyButton.IsVisible);
        Assert.False(revertButton.IsVisible);
        Assert.False(pendingHint.IsVisible);
        Assert.Equal(1, roomPropertyChanges);
        Assert.Equal(1, saveTransitions);
        Assert.True(ui.Main.HasPendingSave);
        Assert.Equal(["Bedroom", "Desk", "Living room"], page.RoomSuggestions);
        Assert.Contains(ui.Main.RoomGroups, g => g.Name == "Living room" && g.Devices.Contains(cornerLamp));
        Assert.Contains(page.FilteredRoomGroups, g => g.Name == "Living room" && g.Devices.Contains(cornerLamp));
        Assert.Contains(ui.Main.AmbientPage.Targets, t => t.Label == "Room: Living room");

        // Clicking Apply commits once as well.
        ui.Main.FlushSave();
        roomPropertyChanges = 0;
        saveTransitions = 0;
        roomBox.Text = "  Studio  ";
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomChange);
        Assert.True(applyButton.IsVisible);
        Assert.Equal(0, roomPropertyChanges);

        applyButton.Focus();
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomChange);
        Assert.Equal(0, roomPropertyChanges);

        applyButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.Equal("Studio", cornerLamp.Room);
        Assert.Equal("Studio", editor.RoomDraft);
        Assert.False(editor.HasPendingRoomChange);
        Assert.False(applyButton.IsVisible);
        Assert.Equal(1, roomPropertyChanges);
        Assert.Equal(1, saveTransitions);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_draft_commits_on_dropdown_selection_lost_focus_selection_switch_and_page_leave()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        var deskBars = ui.Main.Devices[0];
        var bedsideLamp = ui.Main.Devices[2];
        var cornerLamp = ui.Main.Devices[4];
        deskBars.Room = "Desk";
        bedsideLamp.Room = "Bedroom";
        ui.Main.FlushSave();
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        page.SelectedDevice = cornerLamp;
        UiHarness.Pump();

        var roomBox = ui.Window.GetVisualDescendants().OfType<AutoCompleteBox>()
            .Single(b => b.Name == "RoomAutoCompleteBox");

        // 1. Autocomplete dropdown selection commits immediately when dropdown closes with SelectedItem matching Text.
        roomBox.Focus();
        roomBox.IsDropDownOpen = true;
        UiHarness.Pump();
        roomBox.SelectedItem = "Desk";
        roomBox.Text = "Desk";
        roomBox.IsDropDownOpen = false;
        UiHarness.Pump();

        Assert.Equal("Desk", cornerLamp.Room);
        Assert.False(page.Editor!.HasPendingRoomChange);

        // 2. LostFocus commits the pending draft once.
        ui.Main.FlushSave();
        var saveTransitions = 0;
        ui.Main.SaveStateChanged += () => saveTransitions++;

        roomBox.Focus();
        roomBox.Text = "  Office  ";
        UiHarness.Pump();
        Assert.Equal("Desk", cornerLamp.Room);
        Assert.Equal(0, saveTransitions);

        ui.Window.FocusManager?.Focus(null);
        UiHarness.Pump();
        Assert.Equal("Office", cornerLamp.Room);
        Assert.Equal("Office", page.Editor.RoomDraft);
        Assert.False(page.Editor.HasPendingRoomChange);
        Assert.Equal(1, saveTransitions);

        // 3. Switching SelectedDevice commits the previous device's draft once.
        ui.Main.FlushSave();
        saveTransitions = 0;
        roomBox.Focus();
        roomBox.Text = "Hallway";
        UiHarness.Pump();
        Assert.Equal("Office", cornerLamp.Room);
        Assert.Equal(0, saveTransitions);

        page.SelectedDevice = bedsideLamp;
        UiHarness.Pump();
        Assert.Equal("Hallway", cornerLamp.Room);
        Assert.Equal("Bedroom", page.Editor!.RoomDraft);
        Assert.False(page.Editor.HasPendingRoomChange);
        Assert.Equal(1, saveTransitions);

        // 4. Leaving DevicesPage commits the pending draft once.
        ui.Main.FlushSave();
        saveTransitions = 0;
        page.Editor.RoomDraft = "Garage";
        UiHarness.Pump();
        Assert.Equal("Bedroom", bedsideLamp.Room);
        Assert.Equal(0, saveTransitions);

        ui.ShowPage(AppPage.Sync);
        UiHarness.Pump();
        Assert.Equal("Garage", bedsideLamp.Room);
        Assert.Contains(ui.Main.RoomGroups, g => g.Name == "Garage" && g.Devices.Contains(bedsideLamp));
        Assert.Equal(1, saveTransitions);

        // 5. Detaching DevicesPage from the visual tree commits any pending draft once.
        var detachedWindow = new Window
        {
            Width = 1100,
            Height = 760,
            Content = new DevicesPage { DataContext = page },
        };
        detachedWindow.Show();
        UiHarness.Pump();
        try
        {
            ui.Main.FlushSave();
            saveTransitions = 0;
            page.Editor!.RoomDraft = "Attic";
            UiHarness.Pump();
            Assert.Equal("Garage", bedsideLamp.Room);
            Assert.Equal(0, saveTransitions);

            detachedWindow.Content = null;
            UiHarness.Pump();
            Assert.Equal("Attic", bedsideLamp.Room);
            Assert.Equal(1, saveTransitions);
        }
        finally
        {
            detachedWindow.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Room_draft_reverts_on_escape_and_revert_button_without_side_effects_and_syncs_external_changes()
    {
        await using var ui = UiHarness.Create(MultiLightConfig());
        var deskBars = ui.Main.Devices[0];
        var cornerLamp = ui.Main.Devices[4];
        deskBars.Room = "Desk";
        cornerLamp.Room = "Desk";
        ui.Main.FlushSave();
        ui.ShowPage(AppPage.Lights);

        var page = ui.Main.LightsPage;
        page.SelectedDevice = cornerLamp;
        UiHarness.Pump();

        var editor = Assert.IsType<DeviceEditorViewModel>(page.Editor);
        var roomBox = ui.Window.GetVisualDescendants().OfType<AutoCompleteBox>()
            .Single(b => b.Name == "RoomAutoCompleteBox");
        var revertButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "RoomRevertButton");

        var roomPropertyChanges = 0;
        var mainGroupChanges = 0;
        var saveTransitions = 0;
        cornerLamp.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceViewModel.Room))
            {
                roomPropertyChanges++;
            }
        };
        ui.Main.RoomGroups.CollectionChanged += (_, _) => mainGroupChanges++;
        ui.Main.SaveStateChanged += () => saveTransitions++;

        // 1. Escape reverts RoomDraft with zero side effects.
        roomBox.Focus();
        roomBox.Text = "Temporary";
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomChange);

        ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        UiHarness.Pump();

        Assert.Equal("Desk", cornerLamp.Room);
        Assert.Equal("Desk", editor.RoomDraft);
        Assert.False(editor.HasPendingRoomChange);
        Assert.Equal(0, roomPropertyChanges);
        Assert.Equal(0, mainGroupChanges);
        Assert.Equal(0, saveTransitions);

        // 2. Focusing and clicking Revert does not trigger LostFocus commit and restores Desk cleanly.
        roomBox.Focus();
        roomBox.Text = "Temporary2";
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomChange);
        Assert.True(revertButton.IsVisible);

        revertButton.Focus();
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomChange);
        Assert.Equal(0, roomPropertyChanges);

        revertButton.Command!.Execute(null);
        UiHarness.Pump();

        Assert.Equal("Desk", cornerLamp.Room);
        Assert.Equal("Desk", editor.RoomDraft);
        Assert.False(editor.HasPendingRoomChange);
        Assert.False(revertButton.IsVisible);
        Assert.Equal(0, roomPropertyChanges);
        Assert.Equal(0, mainGroupChanges);
        Assert.Equal(0, saveTransitions);

        // 3. External Room change syncs RoomDraft and clears pending state.
        roomBox.Text = "Uncommitted";
        UiHarness.Pump();
        Assert.True(editor.HasPendingRoomChange);

        cornerLamp.Room = "Bedroom";
        UiHarness.Pump();
        Assert.Equal("Bedroom", editor.RoomDraft);
        Assert.False(editor.HasPendingRoomChange);

        // 4. ReloadFromHostConfigAsync syncs the new editor's RoomDraft cleanly without committing stale edits.
        page.Editor!.RoomDraft = "UnsavedBeforeReload";
        UiHarness.Pump();
        Assert.True(page.Editor.HasPendingRoomChange);

        await ui.Main.ReloadFromHostConfigAsync();
        UiHarness.Pump();
        Assert.NotNull(page.Editor);
        Assert.Equal(page.Editor.Device.Room, page.Editor.RoomDraft);
        Assert.False(page.Editor.HasPendingRoomChange);
        Assert.Equal("Bedroom", ui.Main.Devices.Single(d => d.Id == "corner-lamp").Room);
        Assert.Empty(ui.BindingErrors);
    }

    private static Rect WindowRect(Window window, Control control)
    {
        var origin = control.TranslatePoint(default, window)
            ?? throw new InvalidOperationException($"Failed to translate {control.GetType().Name} to window coordinates.");
        return new Rect(origin, control.Bounds.Size);
    }
}

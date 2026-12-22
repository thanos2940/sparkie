using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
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
        var turnOffButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Turn off");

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
            Assert.Equal("Sync on", ui.Main.PowerButtonText);
            Assert.Contains("Sync on", UiHarness.VisibleTexts(syncPowerButton));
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
            Assert.Equal("Ambient on", ui.Main.TrayPowerButtonText);
            Assert.Equal("Turn ambient lighting off and return your lights to normal.", ui.Main.TrayPowerButtonToolTip);
            Assert.Equal("How bright the ambient lighting is", ui.Main.ActiveBrightnessToolTip);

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

        var notified = new HashSet<string>(StringComparer.Ordinal);
        ui.Main.PropertyChanged += (_, e) =>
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

            Assert.Contains(nameof(MainViewModel.TrayPowerButtonText), notified);
            Assert.Contains(nameof(MainViewModel.TrayPowerButtonToolTip), notified);
            Assert.Contains(nameof(MainViewModel.ActiveBrightnessToolTip), notified);
            Assert.Equal("Ambient on", ui.Main.TrayPowerButtonText);
            Assert.Equal("Turn ambient lighting off and return your lights to normal.", ui.Main.TrayPowerButtonToolTip);
            Assert.Equal("How bright the ambient lighting is", ui.Main.ActiveBrightnessToolTip);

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

            Assert.Contains(nameof(MainViewModel.TrayPowerButtonText), notified);
            Assert.Contains(nameof(MainViewModel.TrayPowerButtonToolTip), notified);
            Assert.Contains(nameof(MainViewModel.ActiveBrightnessToolTip), notified);
            Assert.Equal("Ambient on", ui.Main.TrayPowerButtonText);
            Assert.Equal("Turn ambient lighting off and return your lights to normal.", ui.Main.TrayPowerButtonToolTip);
            Assert.Equal("How bright the ambient lighting is", ui.Main.ActiveBrightnessToolTip);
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
            ui.Screenshot(flyoutWindow, "rooms-partial-tray-flyout");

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
}

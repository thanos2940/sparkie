using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Color;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Verifies shared :focus-visible styles, accessible names across all views, and MainWindow keyboard shortcuts.</summary>
public sealed class AccessibilityAndShortcutsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task Focus_visible_styles_apply_on_keyboard_focus_without_layout_shift_or_pointer_persistence()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        var app = Application.Current!;
        Assert.True(app.TryFindResource("FocusRingBrush", out var resource));
        var focusRingBrush = Assert.IsType<SolidColorBrush>(resource);
        Assert.True(app.TryFindResource("FocusRingShadow", out var shadowResource));
        var focusRingShadow = Assert.IsType<BoxShadows>(shadowResource);
        Assert.True(app.TryFindResource("OuterFocusRingShadow", out var outerShadowResource));
        var outerFocusRingShadow = Assert.IsType<BoxShadows>(outerShadowResource);

        // SyncPage: RadioButton.segment (checked and unchecked), Button.power, ToggleButton.chip, ToggleButton.lightCard, Button.cardIcon, Button.link
        ui.ShowPage(AppPage.Sync);

        var partRadio = ui.Window.GetVisualDescendants().OfType<RadioButton>()
            .Single(r => r.Classes.Contains("segment") && AutomationProperties.GetName(r) == "Part");
        var allRadio = ui.Window.GetVisualDescendants().OfType<RadioButton>()
            .Single(r => r.Classes.Contains("segment") && AutomationProperties.GetName(r) == "All");
        Assert.True(partRadio.IsChecked);
        Assert.False(allRadio.IsChecked);
        AssertFocusVisibleOnSegmentRadio(partRadio, focusRingBrush, outerFocusRingShadow);
        ui.Screenshot("a11y-focus-sync-part-card");
        AssertFocusVisibleOnSegmentRadio(allRadio, focusRingBrush, focusRingShadow);

        var powerButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        AssertFocusVisibleOnTemplatedControl(powerButton, focusRingBrush, expectBorderBrush: true);
        ui.Screenshot("a11y-focus-sync-power-button");

        var detailsChip = ui.Window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("chip"));
        AssertFocusVisibleOnTemplatedControl(detailsChip, focusRingBrush, expectBorderBrush: true);

        var lightCard = ui.Window.GetVisualDescendants().OfType<ToggleButton>().First(b => b.Classes.Contains("lightCard"));
        AssertFocusVisibleOnTemplatedControl(lightCard, focusRingBrush, expectBorderBrush: true);

        var cardIcon = ui.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("cardIcon"));
        AssertFocusVisibleOnTemplatedControl(cardIcon, focusRingBrush, expectBorderBrush: true);

        var linkButton = ui.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("link"));
        AssertFocusVisibleOnTemplatedControl(linkButton, focusRingBrush, expectBorderBrush: false, expectedShadow: outerFocusRingShadow);
        ui.Screenshot("a11y-focus-sync-link-button");

        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        UiHarness.Pump();
        var syncAccentButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("accent") && b.IsEffectivelyVisible);
        AssertFocusVisibleOnTemplatedControl(syncAccentButton, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);
        ui.Screenshot("a11y-focus-sync-accent-button");

        // MainWindow: ListBox.nav ListBoxItem
        var navList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("nav"));
        var navItem = navList.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(navItem, focusRingBrush, expectBorderBrush: true);

        // DevicesPage: ListBox.lightRows ListBoxItem, ListBox.tabs ListBoxItem, Button.swatch, and Button.danger
        ui.ShowPage(AppPage.Lights);
        var lightRows = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("lightRows"));
        var lightRowItem = lightRows.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(lightRowItem, focusRingBrush, expectBorderBrush: true);

        var tabsList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("tabs"));
        var tabItem = tabsList.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(tabItem, focusRingBrush, expectBorderBrush: false);

        ui.Main.LightsPage.SelectedDetailTab = 0;
        UiHarness.Pump();
        var findLightsButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("accent") && b.IsEffectivelyVisible);
        AssertFocusVisibleOnTemplatedControl(findLightsButton, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);

        var swatchButton = ui.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("swatch"));
        Assert.DoesNotContain("selected", swatchButton.Classes);
        AssertFocusVisibleOnTemplatedControl(swatchButton, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);

        var rainbowTestButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("testOption") && string.Equals(b.Content as string, "Rainbow", StringComparison.Ordinal));
        Assert.DoesNotContain("selected", rainbowTestButton.Classes);
        AssertFocusVisibleOnTemplatedControl(rainbowTestButton, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);

        await ui.Main.LightsPage.TestCommand.ExecuteAsync("Red");
        UiHarness.Pump();
        Assert.Contains("selected", swatchButton.Classes);
        AssertFocusVisibleOnTemplatedControl(swatchButton, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);
        ui.Screenshot("a11y-focus-devices-selected-swatch");

        await ui.Main.LightsPage.TestCommand.ExecuteAsync("Rainbow");
        UiHarness.Pump();
        Assert.Contains("selected", rainbowTestButton.Classes);
        AssertFocusVisibleOnTemplatedControl(rainbowTestButton, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);
        ui.Screenshot("a11y-focus-devices-selected-test-option");

        await ui.Main.LightsPage.TestCommand.ExecuteAsync("Off");
        UiHarness.Pump();

        ui.Main.LightsPage.SelectedDetailTab = 1;
        UiHarness.Pump();
        var dangerButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("danger") && b.IsEffectivelyVisible);
        AssertFocusVisibleOnTemplatedControl(dangerButton, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);

        // LayoutPage: ListBox.chips ListBoxItem, Button.step, and Button.regionPreset
        ui.ShowPage(AppPage.Layout);
        var chipsList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("chips"));
        var chipItem = chipsList.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(chipItem, focusRingBrush, expectBorderBrush: true);

        var stepButton = ui.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("step"));
        AssertFocusVisibleOnTemplatedControl(stepButton, focusRingBrush, expectBorderBrush: true);

        ui.Main.LayoutPage.GoToStepCommand.Execute("ScreenAreas");
        ui.Main.LayoutPage.SelectAllSegmentsCommand.Execute(null);
        UiHarness.Pump();
        var regionPreset = ui.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("regionPreset"));
        AssertFocusVisibleOnTemplatedControl(regionPreset, focusRingBrush, expectBorderBrush: true);

        var saveLayoutButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("accent") && b.IsEffectivelyVisible);
        AssertFocusVisibleOnTemplatedControl(saveLayoutButton, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);

        // SettingsPage: plain Button
        ui.ShowPage(AppPage.Settings);
        var plainButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .First(b => string.Equals(b.Content as string, "Open settings folder", StringComparison.Ordinal));
        AssertFocusVisibleOnTemplatedControl(plainButton, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);
        ui.Screenshot("a11y-focus-settings-plain-button");

        // LogPage: ListBox.log ListBoxItem
        ui.Host.Log.Info("Test", "Focus ring verification entry");
        ui.ShowPage(AppPage.Log);
        var logList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("log"));
        Assert.Null(logList.FocusAdorner);
        var logItem = logList.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(logItem, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);

        // TrayFlyoutView: Button.traySwatch (unselected & selected) and Button.trayPill (unselected & selected)
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new TrayFlyoutWindow { Content = flyoutView };
        flyoutWindow.Show();
        try
        {
            flyoutVm.IsSolidColorMode = true;
            UiHarness.Pump();
            var traySwatches = flyoutView.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("traySwatch"))
                .ToList();
            Assert.True(traySwatches.Count >= 2);
            flyoutVm.QuickSwatches[0].SelectCommand.Execute(null);
            UiHarness.Pump();
            var selectedSwatch = traySwatches.First(b => b.Classes.Contains("selected"));
            var unselectedSwatch = traySwatches.First(b => !b.Classes.Contains("selected"));
            AssertFocusVisibleOnTemplatedControl(unselectedSwatch, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);
            AssertFocusVisibleOnTemplatedControl(selectedSwatch, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);

            var trayLink = flyoutView.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("link") && b.IsEffectivelyVisible);
            AssertFocusVisibleOnTemplatedControl(trayLink, focusRingBrush, expectBorderBrush: false, expectedShadow: outerFocusRingShadow);

            flyoutVm.IsSceneMode = true;
            UiHarness.Pump();
            var trayPills = flyoutView.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("trayPill"))
                .ToList();
            Assert.True(trayPills.Count >= 2);
            flyoutVm.QuickScenes[0].SelectCommand.Execute(null);
            UiHarness.Pump();
            var selectedPill = trayPills.First(b => b.Classes.Contains("selected"));
            var unselectedPill = trayPills.First(b => !b.Classes.Contains("selected"));
            AssertFocusVisibleOnTemplatedControl(unselectedPill, focusRingBrush, expectBorderBrush: true, expectedShadow: focusRingShadow);
            AssertFocusVisibleOnTemplatedControl(selectedPill, focusRingBrush, expectBorderBrush: true, expectedShadow: outerFocusRingShadow);
        }
        finally
        {
            flyoutWindow.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Danger_button_preserves_error_foreground_and_surface_feedback_on_pointer_states()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        var app = Application.Current!;
        Assert.True(app.TryFindResource("ErrorBrush", out var errorResource));
        var errorBrush = Assert.IsType<SolidColorBrush>(errorResource);
        Assert.True(app.TryFindResource("BannerErrorBackgroundBrush", out var errorBgResource));
        var errorBgBrush = Assert.IsType<SolidColorBrush>(errorBgResource);
        Assert.True(app.TryFindResource("BannerErrorBorderBrush", out var errorBorderResource));
        var errorBorderBrush = Assert.IsType<SolidColorBrush>(errorBorderResource);

        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDetailTab = 1;
        UiHarness.Pump();

        var dangerButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("danger") && b.IsEffectivelyVisible);
        var presenter = dangerButton.GetTemplateDescendants().OfType<ContentPresenter>()
            .Single(p => p.Name == "PART_ContentPresenter");

        // Rest state: red text with neutral button surface
        Assert.Equal(errorBrush.Color, Assert.IsType<SolidColorBrush>(presenter.Foreground).Color);
        var restBackground = Assert.IsType<SolidColorBrush>(presenter.Background).Color;
        var restBorder = Assert.IsType<SolidColorBrush>(presenter.BorderBrush).Color;
        Assert.NotEqual(errorBgBrush.Color, restBackground);
        Assert.NotEqual(errorBorderBrush.Color, restBorder);

        dangerButton.BringIntoView();
        UiHarness.Pump();

        var center = dangerButton.TranslatePoint(
            new Point(dangerButton.Bounds.Width / 2, dangerButton.Bounds.Height / 2),
            ui.Window)!.Value;

        // Pointerover state: keeps ErrorBrush foreground and applies subtle error-tinted surface
        ui.Window.MouseMove(center);
        UiHarness.Pump();
        Assert.True(dangerButton.IsPointerOver);
        Assert.Equal(errorBrush.Color, Assert.IsType<SolidColorBrush>(presenter.Foreground).Color);
        Assert.Equal(errorBgBrush.Color, Assert.IsType<SolidColorBrush>(presenter.Background).Color);
        Assert.Equal(errorBorderBrush.Color, Assert.IsType<SolidColorBrush>(presenter.BorderBrush).Color);
        ui.Screenshot("a11y-danger-button-hover");

        // Pressed state: keeps ErrorBrush foreground and error-tinted surface with stronger border
        ui.Window.MouseDown(center, MouseButton.Left);
        UiHarness.Pump();
        Assert.True(dangerButton.IsPressed);
        Assert.Equal(errorBrush.Color, Assert.IsType<SolidColorBrush>(presenter.Foreground).Color);
        Assert.Equal(errorBgBrush.Color, Assert.IsType<SolidColorBrush>(presenter.Background).Color);
        Assert.Equal(errorBrush.Color, Assert.IsType<SolidColorBrush>(presenter.BorderBrush).Color);
        ui.Screenshot("a11y-danger-button-pressed");

        // Releasing pointer click must not leave :focus-visible active
        ui.Window.MouseUp(center, MouseButton.Left);
        UiHarness.Pump();
        Assert.DoesNotContain(":focus-visible", dangerButton.Classes);

        // Also verify pointer click on Button.link does not leave :focus-visible active
        ui.ShowPage(AppPage.Sync);
        var linkButton = ui.Window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("link") && b.IsEffectivelyVisible);
        var linkCenter = linkButton.TranslatePoint(
            new Point(linkButton.Bounds.Width / 2, linkButton.Bounds.Height / 2),
            ui.Window)!.Value;
        ui.Window.MouseMove(linkCenter);
        ui.Window.MouseDown(linkCenter, MouseButton.Left);
        ui.Window.MouseUp(linkCenter, MouseButton.Left);
        UiHarness.Pump();
        Assert.DoesNotContain(":focus-visible", linkButton.Classes);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Every_interactive_input_across_all_views_has_an_accessible_name()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        // MainWindow navigation rail
        var navList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("nav"));
        AssertHasAccessibleName(navList, "MainWindow ListBox.nav");
        var navItems = navList.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Equal(6, navItems.Count);
        foreach (var item in navItems)
        {
            AssertHasAccessibleName(item, "MainWindow ListBox.nav ListBoxItem");
        }

        // 1. SyncPage (including Smooth blend so Ignore small changes slider is visible)
        ui.ShowPage(AppPage.Sync);
        ui.Main.SettingsPage.IsBlendTransition = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "SyncPage");

        // 2. AmbientPage (Solid colour + Gradient + Scenes & effects + Hardware)
        ui.ShowPage(AppPage.Ambient);
        ui.Main.AmbientPage.IsSolidMode = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "AmbientPage (Solid)");
        ui.Main.AmbientPage.IsGradientMode = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "AmbientPage (Gradient)");
        ui.Main.AmbientPage.IsSceneMode = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "AmbientPage (Scenes)");
        ui.Main.AmbientPage.IsHardwareMode = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "AmbientPage (Hardware)");

        // 3. DevicesPage (Overview + NameImport, Connection LAN + BLE, Colour + GuidedCalibration)
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.ShowNameImport = true;
        ui.Main.LightsPage.SelectedDetailTab = 0;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "DevicesPage (Overview)");
        var tabsList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("tabs"));
        foreach (var tab in tabsList.GetVisualDescendants().OfType<ListBoxItem>())
        {
            AssertHasAccessibleName(tab, "DevicesPage ListBox.tabs ListBoxItem");
        }

        // Connection tab for Wi-Fi device (with More Wi-Fi options expanded)
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices.First(d => d.IsLan);
        ui.Main.LightsPage.SelectedDetailTab = 1;
        UiHarness.Pump();
        foreach (var expander in ui.Window.GetVisualDescendants().OfType<Expander>())
        {
            expander.IsExpanded = true;
        }
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "DevicesPage (Connection Wi-Fi)");

        // Connection tab for Bluetooth device
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices.First(d => d.IsBle);
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "DevicesPage (Connection BLE)");

        // Colour tab (normal + Guided Calibration)
        ui.Main.LightsPage.SelectedDetailTab = 2;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "DevicesPage (Colour)");
        await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "DevicesPage (GuidedCalibration)");
        await ui.Main.LightsPage.CloseCalibrationAsync();
        UiHarness.Pump();

        // 4. LayoutPage (Steps 1, 2, 3 + Advanced expanded)
        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.ShowAdvanced = true;
        ui.Main.LayoutPage.GoToStepCommand.Execute("Shape");
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "LayoutPage (Shape)");
        ui.Main.LayoutPage.GoToStepCommand.Execute("Orientation");
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "LayoutPage (Orientation)");
        ui.Main.LayoutPage.GoToStepCommand.Execute("ScreenAreas");
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "LayoutPage (ScreenAreas)");

        // 5. SettingsPage (with Smooth blend enabled)
        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.IsBlendTransition = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "SettingsPage");

        // 6. LogPage
        ui.ShowPage(AppPage.Log);
        AssertAllInteractiveInputsNamed(ui.Window, "LogPage");

        // 7. TrayFlyoutView
        var flyoutVm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var flyoutView = new TrayFlyoutView { DataContext = flyoutVm };
        var flyoutWindow = new TrayFlyoutWindow { Content = flyoutView };
        flyoutWindow.Show();
        try
        {
            UiHarness.Pump();
            AssertAllInteractiveInputsNamed(flyoutView, "TrayFlyoutView");
        }
        finally
        {
            flyoutWindow.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Window_shortcuts_switch_pages_toggle_sync_toggle_details_and_match_tooltips()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Sync);

        // Verify tooltip shortcut hints on nav rail items and sync controls
        var navItems = ui.Window.GetVisualDescendants().OfType<ListBox>()
            .Single(l => l.Classes.Contains("nav"))
            .GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Equal(6, navItems.Count);
        for (var i = 0; i < 6; i++)
        {
            var tip = Assert.IsType<string>(ToolTip.GetTip(navItems[i]));
            Assert.Contains($"(Ctrl+{i + 1})", tip);
        }

        var powerButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("power"));
        Assert.Contains("(Ctrl+Shift+S)", Assert.IsType<string>(ToolTip.GetTip(powerButton)));

        var detailsToggle = ui.Window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("chip"));
        Assert.Contains("(Ctrl+Shift+D)", Assert.IsType<string>(ToolTip.GetTip(detailsToggle)));

        // Ctrl+1..Ctrl+6 switch MainViewModel.CurrentPage
        ui.Window.KeyPress(Key.D2, RawInputModifiers.Control, PhysicalKey.Digit2, null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Ambient, ui.Main.CurrentPage);

        ui.Window.KeyPress(Key.D3, RawInputModifiers.Control, PhysicalKey.Digit3, null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Lights, ui.Main.CurrentPage);

        ui.Window.KeyPress(Key.D4, RawInputModifiers.Control, PhysicalKey.Digit4, null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Layout, ui.Main.CurrentPage);

        ui.Window.KeyPress(Key.D5, RawInputModifiers.Control, PhysicalKey.Digit5, null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Settings, ui.Main.CurrentPage);

        ui.Window.KeyPress(Key.D6, RawInputModifiers.Control, PhysicalKey.Digit6, null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Log, ui.Main.CurrentPage);

        ui.Window.KeyPress(Key.D1, RawInputModifiers.Control, PhysicalKey.Digit1, null);
        UiHarness.Pump();
        Assert.Equal(AppPage.Sync, ui.Main.CurrentPage);

        // Ctrl+Shift+D toggles SyncPage.ShowDetails on AppPage.Sync, including when focus is on the navigation rail
        Assert.False(ui.Main.SyncPage.ShowDetails);
        navItems[0].Focus();
        UiHarness.Pump();
        ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
        UiHarness.Pump();
        Assert.True(ui.Main.SyncPage.ShowDetails);
        ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
        UiHarness.Pump();
        Assert.False(ui.Main.SyncPage.ShowDetails);

        // Ctrl+Shift+D does nothing on non-Sync pages (leaving ShowDetails unchanged whether false or true)
        foreach (var nonSyncPage in new[] { AppPage.Ambient, AppPage.Lights, AppPage.Layout, AppPage.Settings, AppPage.Log })
        {
            ui.ShowPage(nonSyncPage);
            ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
            UiHarness.Pump();
            Assert.False(ui.Main.SyncPage.ShowDetails);
        }

        ui.ShowPage(AppPage.Sync);
        ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
        UiHarness.Pump();
        Assert.True(ui.Main.SyncPage.ShowDetails);

        foreach (var nonSyncPage in new[] { AppPage.Ambient, AppPage.Lights, AppPage.Layout, AppPage.Settings, AppPage.Log })
        {
            ui.ShowPage(nonSyncPage);
            ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
            UiHarness.Pump();
            Assert.True(ui.Main.SyncPage.ShowDetails);
        }

        ui.ShowPage(AppPage.Sync);
        ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
        UiHarness.Pump();
        Assert.False(ui.Main.SyncPage.ShowDetails);

        // Ctrl+Shift+S toggles sync on and off
        Assert.False(ui.Main.IsSyncing);
        ui.Window.KeyPress(Key.S, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.S, null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.IsSyncing, Timeout));

        ui.Window.KeyPress(Key.S, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.S, null);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Main.IsSyncing, Timeout));

        // Verify LayoutPage zoom (Ctrl++ / Ctrl+-) still works without conflict
        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.GoToStepCommand.Execute("Orientation");
        ui.Main.LayoutPage.StartArrangeCommand.Execute(null);
        UiHarness.Pump();
        var arrangeView = ui.Window.GetVisualDescendants().OfType<Controls.DeviceShapeView>()
            .Single(v => v.Name == "ArrangeView");
        arrangeView.Focus();
        UiHarness.Pump();
        var initialZoom = ui.Main.LayoutPage.ArrangeZoom;
        ui.Window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, null);
        UiHarness.Pump();
        Assert.True(ui.Main.LayoutPage.ArrangeZoom > initialZoom);
        ui.Window.KeyPress(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus, null);
        UiHarness.Pump();
        Assert.Equal(initialZoom, ui.Main.LayoutPage.ArrangeZoom, 3);

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task DevicesPage_CtrlF_focuses_search_box_SyncPage_shows_Custom_badge_and_sliders_double_click_reset()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        // 1. Ctrl+F on DevicesPage focuses LightsSearchBox even when focus starts on the nav rail.
        ui.ShowPage(AppPage.Lights);
        var navList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("nav"));
        navList.Focus();
        UiHarness.Pump();

        var searchBox = ui.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "LightsSearchBox");
        Assert.False(searchBox.IsFocused);
        ui.Window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        UiHarness.Pump();
        Assert.True(searchBox.IsFocused);

        // 2. Double-clicking calibration sliders resets them to their defaults.
        ui.Main.LightsPage.SelectedDetailTab = 2;
        UiHarness.Pump();
        var device = ui.Main.LightsPage.SelectedDevice!;
        device.ColorTemperatureK = 3500;
        device.Gamma = 2.1;
        device.RedGainPercent = 65;
        UiHarness.Pump();

        var calSliders = ui.Window.GetVisualDescendants().OfType<Controls.DeviceCalibrationSliders>().First();
        var warmthSlider = calSliders.GetVisualDescendants().OfType<Slider>()
            .Single(s => AutomationProperties.GetName(s) == "Warmth");
        var gammaSlider = calSliders.GetVisualDescendants().OfType<Slider>()
            .Single(s => AutomationProperties.GetName(s) == "Gamma");
        var redSlider = calSliders.GetVisualDescendants().OfType<Slider>()
            .Single(s => AutomationProperties.GetName(s) == "Red");

        RaiseDoubleTapped(warmthSlider);
        RaiseDoubleTapped(gammaSlider);
        RaiseDoubleTapped(redSlider);
        UiHarness.Pump();

        Assert.Equal(6500, device.ColorTemperatureK);
        Assert.Equal(1.0, device.Gamma, precision: 2);
        Assert.Equal(100, device.RedGainPercent);

        // 3. SyncPage shows the Custom badge when tweaking away from a built-in preset and hides it when reapplying a preset.
        ui.ShowPage(AppPage.Sync);
        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Movie);
        UiHarness.Pump();
        var customBadge = ui.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "CustomPresetBadge");
        Assert.False(ui.Main.SettingsPage.IsCustomPreset);
        Assert.False(customBadge.IsVisible);

        ui.Main.SettingsPage.SaturationPercent = 180;
        UiHarness.Pump();
        Assert.True(ui.Main.SettingsPage.IsCustomPreset);
        Assert.True(customBadge.IsVisible);

        // Double-clicking SyncPage Saturation slider resets it to 125%.
        var syncSaturationSlider = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Single(s => AutomationProperties.GetName(s) == "Saturation");
        RaiseDoubleTapped(syncSaturationSlider);
        UiHarness.Pump();
        Assert.Equal(125, ui.Main.SettingsPage.SaturationPercent);

        ui.Main.SettingsPage.ApplyPresetCommand.Execute(SyncPresetKind.Game);
        UiHarness.Pump();
        Assert.False(ui.Main.SettingsPage.IsCustomPreset);
        Assert.False(customBadge.IsVisible);

        Assert.Empty(ui.BindingErrors);
    }

    private static void RaiseDoubleTapped(Slider slider)
    {
        var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var args = new TappedEventArgs(InputElement.DoubleTappedEvent, new PointerPressedEventArgs(
            slider,
            pointer,
            slider,
            new Point(slider.Bounds.Width / 2, slider.Bounds.Height / 2),
            0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None,
            clickCount: 2));
        slider.RaiseEvent(args);
    }

    private static void ClearControlFocus(Control control)
    {
        TopLevel.GetTopLevel(control)?.FocusManager?.Focus(null);
        UiHarness.Pump();
    }

    private static void AssertFocusVisibleOnSegmentRadio(RadioButton radio, SolidColorBrush focusRingBrush, BoxShadows expectedShadow)
    {
        Assert.Null(radio.FocusAdorner);
        var boundsBefore = radio.Bounds;

        // Pointer focus must NOT trigger :focus-visible
        ClearControlFocus(radio);
        radio.Focus(NavigationMethod.Pointer);
        UiHarness.Pump();
        Assert.DoesNotContain(":focus-visible", radio.Classes);

        // Keyboard Tab focus MUST trigger :focus-visible without layout shift
        ClearControlFocus(radio);
        radio.Focus(NavigationMethod.Tab);
        UiHarness.Pump();
        Assert.Contains(":focus-visible", radio.Classes);
        Assert.Equal(boundsBefore, radio.Bounds);

        var border = radio.GetTemplateDescendants().OfType<Border>().Single(b => b.Name == "SegmentBorder");
        Assert.Equal(focusRingBrush.Color, Assert.IsType<SolidColorBrush>(border.BorderBrush).Color);
        Assert.Equal(expectedShadow, border.BoxShadow);
    }

    private static void AssertFocusVisibleOnTemplatedControl(
        TemplatedControl control,
        SolidColorBrush focusRingBrush,
        bool expectBorderBrush,
        BoxShadows? expectedShadow = null)
    {
        Assert.Null(control.FocusAdorner);
        var boundsBefore = control.Bounds;

        // Pointer focus must NOT trigger :focus-visible
        ClearControlFocus(control);
        control.Focus(NavigationMethod.Pointer);
        UiHarness.Pump();
        Assert.DoesNotContain(":focus-visible", control.Classes);

        // Keyboard Tab focus MUST trigger :focus-visible without layout shift
        ClearControlFocus(control);
        control.Focus(NavigationMethod.Tab);
        UiHarness.Pump();
        Assert.Contains(":focus-visible", control.Classes);
        Assert.Equal(boundsBefore, control.Bounds);

        var presenter = control.GetTemplateDescendants().OfType<ContentPresenter>()
            .Single(p => p.Name == "PART_ContentPresenter");
        if (expectedShadow.HasValue)
        {
            Assert.Equal(expectedShadow.Value, presenter.BoxShadow);
        }
        else
        {
            Assert.NotEqual(default, presenter.BoxShadow);
        }
        if (expectBorderBrush)
        {
            Assert.Equal(focusRingBrush.Color, Assert.IsType<SolidColorBrush>(presenter.BorderBrush).Color);
        }
    }

    private static void AssertAllInteractiveInputsNamed(Visual root, string context)
    {
        var controls = root.GetVisualDescendants().OfType<Control>()
            .Where(c => c is Slider or ComboBox or TextBox or ListBox or NumericUpDown
                        || (c is RadioButton rb && rb.Classes.Contains("segment")))
            .ToList();

        Assert.NotEmpty(controls);

        foreach (var control in controls)
        {
            // Skip internal template TextBoxes inside NumericUpDown or ComboBox; the parent control is the interactive element.
            if (control is TextBox && control.GetVisualAncestors().Any(a => a is NumericUpDown or ComboBox))
            {
                continue;
            }

            AssertHasAccessibleName(control, $"{context} -> {control.GetType().Name} (Name={control.Name})");
        }
    }

    private static void AssertHasAccessibleName(Control control, string description)
    {
        var propName = AutomationProperties.GetName(control);
        var peerName = ControlAutomationPeer.CreatePeerForElement(control).GetName();
        Assert.False(string.IsNullOrWhiteSpace(propName), $"Missing AutomationProperties.Name on {description}");
        Assert.False(string.IsNullOrWhiteSpace(peerName), $"Empty AutomationPeer.GetName() on {description}");
    }
}

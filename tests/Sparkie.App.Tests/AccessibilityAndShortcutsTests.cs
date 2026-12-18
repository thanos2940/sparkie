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

        Assert.True(Application.Current!.TryFindResource("FocusRingBrush", out var resource));
        var focusRingBrush = Assert.IsType<SolidColorBrush>(resource);

        // SyncPage: RadioButton.segment, Button.power, ToggleButton.chip, ToggleButton.lightCard, Button.cardIcon, Button.link
        ui.ShowPage(AppPage.Sync);

        var partRadio = ui.Window.GetVisualDescendants().OfType<RadioButton>()
            .Single(r => r.Classes.Contains("segment") && AutomationProperties.GetName(r) == "Part");
        AssertFocusVisibleOnSegmentRadio(partRadio, focusRingBrush);
        ui.Screenshot("a11y-focus-sync-part-card");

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
        AssertFocusVisibleOnTemplatedControl(linkButton, focusRingBrush, expectBorderBrush: false);

        // MainWindow: ListBox.nav ListBoxItem
        var navList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("nav"));
        var navItem = navList.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(navItem, focusRingBrush, expectBorderBrush: true);

        // DevicesPage: ListBox.lightRows ListBoxItem and ListBox.tabs ListBoxItem
        ui.ShowPage(AppPage.Lights);
        var lightRows = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("lightRows"));
        var lightRowItem = lightRows.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(lightRowItem, focusRingBrush, expectBorderBrush: true);

        var tabsList = ui.Window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("tabs"));
        var tabItem = tabsList.GetVisualDescendants().OfType<ListBoxItem>().First();
        AssertFocusVisibleOnTemplatedControl(tabItem, focusRingBrush, expectBorderBrush: false);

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

        // 2. AmbientPage (Solid colour + Scenes & effects)
        ui.ShowPage(AppPage.Ambient);
        ui.Main.AmbientPage.IsSolidMode = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "AmbientPage (Solid)");
        ui.Main.AmbientPage.IsSceneMode = true;
        UiHarness.Pump();
        AssertAllInteractiveInputsNamed(ui.Window, "AmbientPage (Scenes)");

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

        // Ctrl+Shift+D toggles SyncPage.ShowDetails
        Assert.False(ui.Main.SyncPage.ShowDetails);
        ui.Window.KeyPress(Key.D, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.D, null);
        UiHarness.Pump();
        Assert.True(ui.Main.SyncPage.ShowDetails);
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

    private static void ClearControlFocus(Control control)
    {
        TopLevel.GetTopLevel(control)?.FocusManager?.Focus(null);
        UiHarness.Pump();
    }

    private static void AssertFocusVisibleOnSegmentRadio(RadioButton radio, SolidColorBrush focusRingBrush)
    {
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
        Assert.NotEqual(default, border.BoxShadow);
    }

    private static void AssertFocusVisibleOnTemplatedControl(TemplatedControl control, SolidColorBrush focusRingBrush, bool expectBorderBrush)
    {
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
        Assert.NotEqual(default, presenter.BoxShadow);
        if (expectBorderBrush)
        {
            Assert.Equal(focusRingBrush.Color, Assert.IsType<SolidColorBrush>(presenter.BorderBrush).Color);
        }
    }

    private static void AssertAllInteractiveInputsNamed(Visual root, string context)
    {
        var controls = root.GetVisualDescendants().OfType<Control>()
            .Where(c => c is Slider or ComboBox or TextBox or ListBox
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

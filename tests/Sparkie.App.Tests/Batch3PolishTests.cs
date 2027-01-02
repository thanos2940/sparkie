using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Cloud;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Telemetry;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Save status in the Layout footer, power-off claims, keyboard access and the edge cases around them.</summary>
public sealed class Batch3PolishTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static AppConfig TwoBleLights() => new()
    {
        Devices =
        [
            new DeviceConfig { Id = "ble-1", Name = "Slow Bulb", Transport = TransportKind.Ble, Address = "A4:C1:38:CC:00:01", Room = "Desk", Enabled = true },
            new DeviceConfig { Id = "ble-2", Name = "Other Bulb", Transport = TransportKind.Ble, Address = "A4:C1:38:CC:00:02", Room = "Shelf", Enabled = true },
        ],
    };

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Layout_footer_reports_a_failed_save_until_a_later_one_succeeds(bool manualSave)
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        UiHarness.Pump();
        var footer = ui.Window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "FooterSaveStatusText");

        await layout.SaveLayoutCommand.ExecuteAsync(null);
        Assert.Equal("Layout saved.", footer.Text);

        // A directory in the way of the temporary file makes every save fail, on every platform.
        var blocker = ui.ConfigPath + ".tmp";
        Directory.CreateDirectory(blocker);
        try
        {
            ui.Main.ConfigChanged();
            Assert.Equal("Saving changes…", layout.FooterSaveStatus);
            if (manualSave)
            {
                await layout.SaveLayoutCommand.ExecuteAsync(null);
            }
            else
            {
                Assert.False(await ui.Main.FlushSaveAsync());
            }

            UiHarness.Pump();
            Assert.False(ui.Main.IsSavePending);
            Assert.True(ui.Main.HasSaveError);
            Assert.Equal("Couldn't save changes", footer.Text);
            Assert.Contains("error", footer.Classes);

            // Dismissing the banner doesn't save anything, so the footer keeps saying so.
            ui.Main.DismissNoticeCommand.Execute(null);
            UiHarness.Pump();
            Assert.False(ui.Main.HasBanner);
            Assert.Equal("Couldn't save changes", footer.Text);
        }
        finally
        {
            Directory.Delete(blocker, recursive: true);
        }

        ui.Main.ConfigChanged();
        UiHarness.Pump();
        Assert.Equal("Saving changes…", footer.Text);
        Assert.DoesNotContain("error", footer.Classes);
        Assert.True(await ui.Main.FlushSaveAsync());
        UiHarness.Pump();
        Assert.False(ui.Main.HasSaveError);
        Assert.Equal("Saved automatically", footer.Text);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Power_off_claims_its_lights_before_test_teardown_so_a_second_click_does_nothing(bool all)
    {
        await using var ui = UiHarness.Create(TwoBleLights());
        var bulb = ui.Main.Devices[0];
        await ui.Main.RunTestAsync(bulb, TestPattern.Red);
        Assert.True(await UiHarness.WaitUntilAsync(() => !ui.Bluetooth.ConnectedAddresses.IsEmpty, Timeout));
        ui.Bluetooth.DisposeDelay = TimeSpan.FromMilliseconds(300);

        var ct = TestContext.Current.CancellationToken;
        Task Start() => all ? ui.Main.PowerOffAllLightsAsync(ct) : ui.Main.PowerOffLightAsync(bulb, ct);
        var first = Start();

        // Nothing has been awaited here: the claim has to be visible as soon as the first call returns.
        Assert.False(first.IsCompleted);
        Assert.True(bulb.IsPoweringOff);
        Assert.False(bulb.CanPowerOff);
        Assert.Equal(all, ui.Main.IsBusy);
        Assert.False(ui.Main.CanPowerOffAllLights);
        Assert.Equal("Powering off lights…", ui.Main.PowerOffAllToolTip);
        Assert.True(Start().IsCompletedSuccessfully);

        await first;
        Assert.False(ui.Main.IsBusy);
        Assert.False(ui.Main.IsPoweringOffAny);
        Assert.True(ui.Main.CanPowerOffAllLights);
        Assert.Null(ui.Main.TestingDevice);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Power_off_failure_retry_waits_for_a_power_off_already_running()
    {
        await using var ui = UiHarness.Create(TwoBleLights());
        ui.Main.PowerOffTimeout = TimeSpan.FromSeconds(30);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Bluetooth.OnConnectAsync = (address, ct) => address.EndsWith("02", StringComparison.Ordinal)
            ? gate.Task.WaitAsync(ct)
            : Task.FromException(new InvalidOperationException("no answer"));

        var ct = TestContext.Current.CancellationToken;
        await ui.Main.PowerOffLightAsync(ui.Main.Devices[0], ct);
        Assert.True(ui.Main.Devices[0].HasPowerOffError);
        Assert.True(ui.Main.CanRetryNotice);

        var notified = 0;
        ui.Main.PropertyChanged += (_, e) => notified += e.PropertyName == nameof(MainViewModel.CanRetryNotice) ? 1 : 0;
        var other = ui.Main.PowerOffLightAsync(ui.Main.Devices[1], ct);
        Assert.False(ui.Main.CanRetryNotice);
        Assert.True(notified > 0);

        gate.SetResult();
        await other;
        Assert.True(ui.Main.CanRetryNotice);
    }

    [AvaloniaFact]
    public async Task Every_power_off_button_explains_itself_while_disabled()
    {
        var config = new AppConfig
        {
            Devices = [new DeviceConfig { Id = "no-addr", Name = "New Light", Transport = TransportKind.Lan, Address = "", Room = "Office", Enabled = true }],
        };
        await using var ui = UiHarness.Create(config);
        using var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyout = new Window { Width = 380, Height = 700, Content = new TrayFlyoutView { DataContext = flyoutVm } };
        flyout.Show();
        try
        {
            // Checked page by page: leaving a page detaches its buttons. Sync has the navigation, room and light card buttons,
            // Lights the navigation, room and light editor buttons, and the tray flyout its own two.
            ui.ShowPage(AppPage.Sync);
            AssertExplained(PowerOffButtons(ui.Window), atLeast: 3);
            ui.ShowPage(AppPage.Lights);
            AssertExplained(PowerOffButtons(ui.Window), atLeast: 3);
            AssertExplained(PowerOffButtons(flyout), atLeast: 2);
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyout.Close();
        }
    }

    private static void AssertExplained(List<Button> buttons, int atLeast)
    {
        Assert.True(buttons.Count >= atLeast, $"Found only {buttons.Count} power-off buttons.");
        Assert.All(buttons, button =>
        {
            Assert.False(button.IsEffectivelyEnabled);
            Assert.True(ToolTip.GetShowOnDisabled(button));
            Assert.Contains("address", Assert.IsType<string>(ToolTip.GetTip(button)), StringComparison.Ordinal);
        });
    }

    private static List<Button> PowerOffButtons(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Where(b =>
            AutomationProperties.GetName(b)?.StartsWith("Power off", StringComparison.Ordinal) == true).ToList();

    [AvaloniaFact]
    public async Task S_skips_a_segment_while_placing_but_not_while_typing()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        await layout.StartArrangeCommand.ExecuteAsync(null);
        UiHarness.Pump();
        layout.StartPlacingCommand.Execute(null);
        UiHarness.Pump();
        Assert.Equal([0], layout.SelectedSegments);

        ui.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        UiHarness.Pump();
        Assert.Equal([1], layout.SelectedSegments);

        // Ctrl+S isn't the shortcut, and a letter typed in a box is only text.
        ui.Window.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, null);
        var box = ui.Window.GetVisualDescendants().OfType<TextBox>().First(t => t.FindAncestorOfType<LayoutPage>() is not null);
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, Source = box });
        UiHarness.Pump();
        Assert.Equal([1], layout.SelectedSegments);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Bare_switches_show_a_focus_ring_only_for_keyboard_focus_without_changing_size()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Main.Devices[0].Room = "Desk";
        ui.ShowPage(AppPage.Lights);
        var toggle = ui.Window.GetVisualDescendants().OfType<ToggleSwitch>()
            .First(t => t.Classes.Contains("bare") && t.Focusable && t.IsEffectivelyVisible);
        var ring = toggle.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FocusRing");
        var size = toggle.Bounds.Size;

        toggle.Focus(NavigationMethod.Pointer);
        UiHarness.Pump();
        Assert.Equal(0, ring.Opacity);

        ui.Window.FocusManager!.Focus(null);
        toggle.Focus(NavigationMethod.Tab);
        UiHarness.Pump();
        Assert.Equal(1, ring.Opacity);
        Assert.Equal(size, toggle.Bounds.Size);
        ui.Screenshot("bare-toggle-focus-ring");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Sliders_that_lacked_a_default_reset_with_Delete()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Main.Devices[0].Room = "Desk";

        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.RegionDepthPercent = 41;
        AssertDeleteResets(ui.Window, "Depth", LayoutPageViewModel.DefaultRegionDepthPercent);

        ui.ShowPage(AppPage.Sync);
        ui.Main.Devices[0].BrightnessPercent = 40;
        AssertDeleteResets(ui.Window, "Light cap for Desk", 100);
        Assert.Equal(100, ui.Main.Devices[0].BrightnessPercent);

        // The guided calibration's shared sliders use the same defaults as the matching ones in Settings.
        ui.ShowPage(AppPage.Lights);
        ui.Main.LightsPage.SelectedDevice = ui.Main.Devices[0];
        ui.Main.LightsPage.StartCalibrationCommand.Execute(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => ui.Main.LightsPage.Calibration is not null, Timeout));
        var settings = ui.Main.SettingsPage;
        settings.BlackThreshold = 33;
        settings.MinBrightnessPercent = 9;
        settings.SaturationPercent = 77;
        UiHarness.Pump();
        AssertDeleteResets(ui.Window, "Black threshold", 10);
        AssertDeleteResets(ui.Window, "Min brightness", 0);
        AssertDeleteResets(ui.Window, "Saturation", 125);
        Assert.Equal(10, settings.BlackThreshold);
        Assert.Equal(125, settings.SaturationPercent);
        Assert.Empty(ui.BindingErrors);
    }

    private static void AssertDeleteResets(Window window, string name, double expected)
    {
        UiHarness.Pump();
        var slider = window.GetVisualDescendants().OfType<Slider>()
            .First(s => AutomationProperties.GetName(s) == name && SliderReset.GetDefaultValue(s) is not null);
        Assert.NotEqual(expected, slider.Value);
        slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete, Source = slider });
        UiHarness.Pump();
        Assert.Equal(expected, slider.Value);
    }

    [AvaloniaFact]
    public async Task Room_draft_is_kept_on_Enter_with_the_list_open_hiding_the_window_and_detaching_the_page()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Main.Devices[1].Room = "Living room";
        ui.ShowPage(AppPage.Lights);
        var page = ui.Main.LightsPage;
        var light = ui.Main.Devices[0];
        page.SelectedDevice = light;
        UiHarness.Pump();
        var box = ui.Window.GetVisualDescendants().OfType<AutoCompleteBox>().Single(b => b.Name == "RoomAutoCompleteBox");

        // "Liv" only filters the list; Enter still saves what was typed, as the hint under the box says.
        box.Focus();
        box.Text = "Liv";
        box.IsDropDownOpen = true;
        UiHarness.Pump();
        ui.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        UiHarness.Pump();
        Assert.Equal("Liv", light.Room);
        Assert.False(box.IsDropDownOpen);

        box.Text = "Temporary";
        box.IsDropDownOpen = true;
        UiHarness.Pump();
        ui.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        UiHarness.Pump();
        Assert.Equal("Liv", light.Room);
        Assert.Equal("Liv", page.Editor!.RoomDraft);

        page.Editor.RoomDraft = "Office";
        ui.Main.IsWindowVisible = false;
        Assert.Equal("Office", light.Room);
        ui.Main.IsWindowVisible = true;

        var second = new Window { Width = 1100, Height = 760, Content = new DevicesPage { DataContext = page } };
        second.Show();
        UiHarness.Pump();
        page.Editor.RoomDraft = "Attic";
        second.Content = null;
        UiHarness.Pump();
        second.Close();
        Assert.Equal("Attic", light.Room);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Reloading_settings_drops_a_room_draft_without_queueing_a_save()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Lights);
        var page = ui.Main.LightsPage;
        var old = page.Editor!.Device;
        page.Editor.RoomDraft = "Never saved";

        await ui.Main.ReloadFromHostConfigAsync();
        UiHarness.Pump();

        Assert.NotSame(old, page.Editor!.Device);
        Assert.Equal(string.Empty, old.Room);
        Assert.Equal(string.Empty, page.Editor.RoomDraft);
        Assert.False(ui.Main.HasPendingSave);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Undo_during_start_is_kept_until_the_running_state_can_be_restored()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var light = ui.Main.Devices[0];
        light.SetLightingOverride(new LightingSettings { Mode = LightingMode.Scene, SceneId = "sunset" });
        var snapshot = ui.Main.CaptureOverridesSnapshot(previousSharedMode: null);
        light.ClearLightingOverride();
        ui.Main.SetOverrideUndoSnapshot(snapshot);

        var tried = false;
        var start = false;
        ui.Main.PropertyChanged += (_, e) =>
        {
            if (!start && e.PropertyName == nameof(MainViewModel.IsBusy) && ui.Main.IsBusy)
            {
                start = true;
                tried = ui.Main.UndoClearedOverrides();
            }
        };
        await ui.Main.StartSyncAsync();
        Assert.True(start);
        Assert.False(tried);
        Assert.True(ui.Main.IsOverrideUndoVisible);

        await ui.Main.UndoClearedOverridesAsync();
        Assert.True(light.HasLightingOverride);
        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsOverrideUndoVisible);
    }

    [AvaloniaFact]
    public async Task Ambient_overlay_names_the_sensor_the_lights_show_rather_than_the_shared_one()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.Host.Config.Lighting.Mode = LightingMode.HardwareMetric;
        ui.Host.Config.Lighting.HardwareMetric = new HardwareMetricSettings { Metric = HardwareMetricKind.GpuTemperature };
        foreach (var device in ui.Main.Devices)
        {
            device.SetLightingOverride(new LightingSettings
            {
                Mode = LightingMode.HardwareMetric,
                HardwareMetric = new HardwareMetricSettings { Metric = HardwareMetricKind.CpuLoad },
            });
        }

        await ui.Main.StartSyncAsync();
        Assert.Equal(LightingMode.HardwareMetric, ui.Main.ActiveLightingMode);
        Assert.Contains(HardwareMetricSettings.GetDisplayName(HardwareMetricKind.CpuLoad), ui.Main.AmbientPreviewOverlayText, StringComparison.Ordinal);

        ui.Main.Devices[0].ClearLightingOverride();
        Assert.Contains("hardware sensors", ui.Main.AmbientPreviewOverlayText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Settings_transfer_banners_name_files_but_never_folders()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Settings);
        var settings = ui.Main.SettingsPage;
        var exported = Path.Combine(ui.Directory, "my-lights.json");
        settings.PickExportPathAsync = () => Task.FromResult<string?>(exported);
        settings.PickImportPathAsync = () => Task.FromResult<string?>(exported);

        void AssertPlain(string? text, string expected)
        {
            Assert.NotNull(text);
            Assert.Contains(expected, text, StringComparison.Ordinal);
            Assert.DoesNotContain(ui.Directory, text, StringComparison.OrdinalIgnoreCase);
        }

        await settings.ExportSettingsCommand.ExecuteAsync(null);
        AssertPlain(settings.ConfigTransferStatus, "my-lights.json");

        await settings.ImportSettingsCommand.ExecuteAsync(null);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);
        AssertPlain(settings.ConfigTransferStatus, "config.json.bak");

        await settings.RestoreBackupSettingsCommand.ExecuteAsync(null);
        await settings.ConfirmImportSettingsCommand.ExecuteAsync(null);
        AssertPlain(settings.ConfigTransferStatus, "restored");

        // A directory in the way of the temporary file makes the export fail with an error that names the full path.
        Directory.CreateDirectory(exported + ".tmp");
        await settings.ExportSettingsCommand.ExecuteAsync(null);
        AssertPlain(settings.ConfigTransferError, "Couldn't export settings to my-lights.json");
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Partial_power_off_blocks_StartSyncAsync_and_sync_start_buttons_while_keeping_IsBusy_false()
    {
        await using var ui = UiHarness.Create(TwoBleLights());
        ui.Main.PowerOffTimeout = TimeSpan.FromSeconds(30);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Bluetooth.OnConnectAsync = (address, ct) =>
        {
            if (address.EndsWith("01", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                return gate.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        using var flyoutVm = new TrayFlyoutViewModel(ui.Main, static () => { }, static () => { });
        var flyout = new Window { Width = 380, Height = 700, Content = new TrayFlyoutView { DataContext = flyoutVm } };
        flyout.Show();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var powerOffTask = ui.Main.PowerOffLightAsync(ui.Main.Devices[0], ct);
            await entered.Task.WaitAsync(Timeout, ct);
            UiHarness.Pump();

            Assert.False(ui.Main.IsBusy);
            Assert.True(ui.Main.IsPoweringOffAny);
            Assert.False(ui.Main.CanStartOrToggleSync);

            ui.ShowPage(AppPage.Sync);
            UiHarness.Pump();
            var syncPowerButton = ui.Window.GetVisualDescendants().OfType<SyncPowerButton>().Single()
                .GetVisualDescendants().OfType<Button>().Single();
            var syncAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SyncAllButton");
            Assert.False(syncPowerButton.IsEnabled);
            Assert.False(syncAllButton.IsEnabled);

            ui.ShowPage(AppPage.Ambient);
            UiHarness.Pump();
            var ambientPowerButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AmbientPowerButton");
            var ambientAllButton = ui.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AmbientAllButton");
            Assert.False(ambientPowerButton.IsEnabled);
            Assert.False(ambientAllButton.IsEnabled);

            var trayPowerButton = flyout.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("power"));
            Assert.False(trayPowerButton.IsEnabled);

            await ui.Main.StartSyncAsync();
            Assert.False(ui.Main.IsSyncing);
            Assert.False(ui.Host.Engine.IsRunning);

            gate.SetResult();
            await powerOffTask;
            UiHarness.Pump();

            Assert.False(ui.Main.IsPoweringOffAny);
            Assert.True(ui.Main.CanStartOrToggleSync);
            Assert.True(ambientPowerButton.IsEnabled);
            Assert.True(trayPowerButton.IsEnabled);

            await ui.Main.StartSyncAsync();
            Assert.True(ui.Main.IsSyncing);
            await ui.Main.StopSyncAsync();
            Assert.Empty(ui.BindingErrors);
        }
        finally
        {
            flyout.Close();
        }
    }

    [AvaloniaFact]
    public async Task Stopping_active_sync_remains_allowed_during_partial_power_off_and_handles_faulted_idle_power_off()
    {
        var config = TwoBleLights();
        config.Devices[1].Enabled = false;
        await using var ui = UiHarness.Create(config);
        ui.Main.PowerOffTimeout = TimeSpan.FromSeconds(30);

        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Bluetooth.OnConnectAsync = (address, ct) =>
        {
            if (address.EndsWith("02", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                return gate.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        var ct = TestContext.Current.CancellationToken;
        var powerOffTask = ui.Main.PowerOffLightAsync(ui.Main.Devices[1], ct);
        await entered.Task.WaitAsync(Timeout, ct);
        UiHarness.Pump();

        Assert.True(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsBusy);
        Assert.True(ui.Main.IsPoweringOffAny);
        Assert.True(ui.Main.CanStartOrToggleSync);

        // Stop active sync while the idle power-off is still in flight, then fault the idle power-off.
        var stopTask = ui.Main.StopSyncAsync();
        gate.SetException(new InvalidOperationException("radio lost"));

        await Task.WhenAll(powerOffTask, stopTask).WaitAsync(Timeout, ct);
        UiHarness.Pump();

        Assert.False(ui.Main.IsSyncing);
        Assert.False(ui.Main.IsPoweringOffAny);
        Assert.True(ui.Main.CanStartOrToggleSync);

        // Future sync starts must not be blocked permanently after a faulted idle power-off.
        ui.Bluetooth.OnConnectAsync = null;
        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);
        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task WakeLightAsync_ignores_a_light_while_its_power_off_is_still_in_flight()
    {
        var config = TwoBleLights();
        config.Devices[0].LightingOverride = new LightingSettings { Mode = LightingMode.DeviceScene };
        await using var ui = UiHarness.Create(config);
        ui.Main.PowerOffTimeout = TimeSpan.FromSeconds(30);

        await ui.Main.StartSyncAsync();
        Assert.True(ui.Main.IsSyncing);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Bluetooth.OnConnectAsync = (address, ct) =>
        {
            if (address.EndsWith("01", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                return gate.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        var ct = TestContext.Current.CancellationToken;
        var bulb = ui.Main.Devices[0];
        var powerOffTask = ui.Main.PowerOffLightAsync(bulb, ct);
        await entered.Task.WaitAsync(Timeout, ct);
        UiHarness.Pump();

        Assert.True(bulb.IsPoweringOff);
        Assert.True(bulb.IsSessionPoweredOff);
        Assert.False(bulb.ShowWakeButton);

        await ui.Main.WakeLightAsync(bulb);
        Assert.True(bulb.IsSessionPoweredOff);

        gate.SetResult();
        await powerOffTask;
        UiHarness.Pump();

        Assert.False(bulb.IsPoweringOff);
        Assert.True(bulb.IsSessionPoweredOff);
        Assert.True(bulb.ShowWakeButton);

        await ui.Main.WakeLightAsync(bulb);
        Assert.False(bulb.IsSessionPoweredOff);

        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task SelectDeviceSceneAsync_skips_lights_that_are_currently_powering_off()
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig
                {
                    Id = "desk-bars",
                    Name = "Desk Bars",
                    Sku = "H6056",
                    LanDeviceId = "AA:BB:CC:DD:EE:FF:00:11",
                    Address = "LAN",
                    Transport = TransportKind.Lan,
                    Room = "Desk",
                    Enabled = true,
                    SegmentCount = 10,
                },
                new DeviceConfig
                {
                    Id = "desk-ble",
                    Name = "Desk Bulb",
                    Sku = "H6008",
                    Address = "A4:C1:38:CC:00:11",
                    Transport = TransportKind.Ble,
                    Room = "Desk",
                    Enabled = true,
                    SegmentCount = 1,
                },
                new DeviceConfig
                {
                    Id = "shelf-ble",
                    Name = "Shelf Bulb",
                    Sku = "H6008",
                    Address = "A4:C1:38:CC:00:22",
                    Transport = TransportKind.Ble,
                    Room = "Shelf",
                    Enabled = true,
                    SegmentCount = 1,
                },
            ],
        };
        config.Devices[1].LightingOverride = new LightingSettings { Mode = LightingMode.DeviceScene };

        var secrets = new InMemorySecretStore();
        secrets.Save(ISecretStore.GoveeApiKeyName, "govee-test-key");
        await using var ui = UiHarness.Create(config, secretStore: secrets);
        ui.Main.PowerOffTimeout = TimeSpan.FromSeconds(30);
        ui.Cloud.RespondRequest = (_, uri, _) =>
        {
            if (uri == GoveeCloudClient.DevicesUri)
            {
                return (HttpStatusCode.OK, FakeGoveeCloud.DevicesJson(("AA:BB:CC:DD:EE:FF:00:11", "H6056", "Desk Bars")));
            }

            if (uri == GoveeCloudClient.DeviceScenesUri)
            {
                return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson("H6056", "AA:BB:CC:DD:EE:FF:00:11", ("Sunrise", 3853, 4280)));
            }

            if (uri == GoveeCloudClient.DeviceDiyScenesUri)
            {
                return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson("H6056", "AA:BB:CC:DD:EE:FF:00:11"));
            }

            if (uri == GoveeCloudClient.DeviceControlUri)
            {
                return (HttpStatusCode.OK, """{"code":200,"message":"success"}""");
            }

            return (HttpStatusCode.NotFound, "{}");
        };

        ui.ShowPage(AppPage.Ambient);
        var ambient = ui.Main.AmbientPage;
        ambient.IsDeviceSceneMode = true;
        Assert.True(await UiHarness.WaitUntilAsync(() => ambient.FilteredDeviceScenes.Count > 0, Timeout));
        var sunrise = ambient.FilteredDeviceScenes.Single(s => s.Name == "Sunrise");

        var deskBars = ui.Main.Devices[0];
        deskBars.SetLightingOverride(new LightingSettings { Mode = LightingMode.DeviceScene });
        await ui.Main.StartSyncAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Bluetooth.OnConnectAsync = (address, ct) =>
        {
            if (address.EndsWith("11", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                return gate.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        var ct = TestContext.Current.CancellationToken;
        var powerOffTask = ui.Main.PowerOffRoomAsync("Desk", ct);
        await entered.Task.WaitAsync(Timeout, ct);
        UiHarness.Pump();

        Assert.True(deskBars.IsPoweringOff);
        Assert.True(deskBars.IsSessionPoweredOff);

        await ambient.SelectDeviceSceneAsync(sunrise);
        UiHarness.Pump();

        Assert.True(deskBars.IsSessionPoweredOff);
        Assert.DoesNotContain(ui.Cloud.DetailedRequests, r => r.Uri == GoveeCloudClient.DeviceControlUri);

        gate.SetResult();
        await powerOffTask;
        await ui.Main.StopSyncAsync();
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Idle_power_off_tracks_endpoint_in_SyncEngine_so_replacement_connection_waits_for_completion(bool faultPowerOff)
    {
        var config = new AppConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "ble-1", Name = "Slow Bulb", Transport = TransportKind.Ble, Address = "A4:C1:38:CC:00:01", Room = "Desk", Enabled = true },
            ],
        };
        await using var ui = UiHarness.Create(config);
        ui.Main.PowerOffTimeout = TimeSpan.FromSeconds(30);

        var powerOffEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var powerOffGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectCalls = 0;

        ui.Bluetooth.OnConnectAsync = (_, ct) =>
        {
            var call = Interlocked.Increment(ref connectCalls);
            if (call == 1)
            {
                powerOffEntered.TrySetResult();
                return powerOffGate.Task.WaitAsync(ct);
            }

            replacementConnected.TrySetResult();
            return Task.CompletedTask;
        };

        var ct = TestContext.Current.CancellationToken;
        var powerOffTask = ui.Main.PowerOffLightAsync(ui.Main.Devices[0], ct);
        await powerOffEntered.Task.WaitAsync(Timeout, ct);

        // Even if SyncEngine.Start is invoked directly for the same BLE endpoint, ApplyLocked must wait for the
        // tracked idle power-off to finish before opening a replacement connection.
        ui.Host.Engine.Start(ui.Main.BuildEngineConfigSnapshot());
        await Task.Delay(120, ct);
        Assert.Equal(1, Volatile.Read(ref connectCalls));
        Assert.False(replacementConnected.Task.IsCompleted);

        if (faultPowerOff)
        {
            powerOffGate.SetException(new InvalidOperationException("power off failed"));
        }
        else
        {
            powerOffGate.SetResult();
        }

        await powerOffTask.WaitAsync(Timeout, ct);
        await replacementConnected.Task.WaitAsync(Timeout, ct);
        Assert.Equal(2, Volatile.Read(ref connectCalls));

        await ui.Host.Engine.StopAsync().WaitAsync(Timeout, ct);
    }
}

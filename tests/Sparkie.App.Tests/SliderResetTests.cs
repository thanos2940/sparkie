using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.App.Views;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class SliderResetTests
{
    private sealed class DynamicTipSource : INotifyPropertyChanged
    {
        private string? _tip;

        public string? Tip
        {
            get => _tip;
            set
            {
                if (_tip == value)
                {
                    return;
                }

                _tip = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tip)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    [AvaloniaFact]
    public void Double_click_resets_value_and_clamps_to_slider_bounds()
    {
        var slider = new Slider { Minimum = 10, Maximum = 50, Value = 35 };
        SliderReset.SetDefaultValue(slider, 25);

        RaiseDoubleTapped(slider);
        Assert.Equal(25, slider.Value);

        // Above Maximum clamps to Maximum.
        SliderReset.SetDefaultValue(slider, 120);
        slider.Value = 20;
        RaiseDoubleTapped(slider);
        Assert.Equal(50, slider.Value);

        // Below Minimum clamps to Minimum via PointerPressed double-click as well.
        SliderReset.SetDefaultValue(slider, -5);
        slider.Value = 30;
        RaiseLeftDoublePointerPressed(slider);
        Assert.Equal(10, slider.Value);

        // Disabled slider does not reset.
        slider.Value = 33;
        slider.IsEnabled = false;
        RaiseDoubleTapped(slider);
        Assert.Equal(33, slider.Value);
    }

    [AvaloniaFact]
    public void Composes_static_and_unset_tooltips_without_duplicating_reset_hint()
    {
        // Unset tooltip gets standalone default hint.
        var bareSlider = new Slider { Minimum = 0, Maximum = 100 };
        SliderReset.SetDefaultValue(bareSlider, 50);
        Assert.Equal(SliderReset.DefaultResetHint, ToolTip.GetTip(bareSlider));

        // Static tooltip without trailing punctuation.
        var phraseSlider = new Slider { Minimum = 0, Maximum = 100 };
        ToolTip.SetTip(phraseSlider, "Per-light brightness");
        SliderReset.SetDefaultValue(phraseSlider, 100);
        Assert.Equal($"Per-light brightness {SliderReset.ResetHintSuffix}", ToolTip.GetTip(phraseSlider));

        // Static tooltip ending in a period strips trailing period before suffix.
        var sentenceSlider = new Slider { Minimum = 0, Maximum = 100 };
        ToolTip.SetTip(sentenceSlider, "Applies to all synced lights.");
        SliderReset.SetDefaultValue(sentenceSlider, 10);
        Assert.Equal($"Applies to all synced lights {SliderReset.ResetHintSuffix}", ToolTip.GetTip(sentenceSlider));

        // Already-hinted tooltip is not duplicated.
        var preHintedSlider = new Slider { Minimum = 0, Maximum = 100 };
        ToolTip.SetTip(preHintedSlider, $"Custom tip {SliderReset.ResetHintSuffix}");
        SliderReset.SetDefaultValue(preHintedSlider, 10);
        Assert.Equal($"Custom tip {SliderReset.ResetHintSuffix}", ToolTip.GetTip(preHintedSlider));

        // Non-string tooltip control is left untouched.
        var customTip = new TextBlock { Text = "Rich tooltip" };
        var richSlider = new Slider { Minimum = 0, Maximum = 100 };
        ToolTip.SetTip(richSlider, customTip);
        SliderReset.SetDefaultValue(richSlider, 10);
        Assert.Same(customTip, ToolTip.GetTip(richSlider));
    }

    [AvaloniaFact]
    public void Preserves_dynamic_tooltip_binding_and_cleans_up_when_default_cleared()
    {
        // Case 1: Binding attached before DefaultValue.
        var source1 = new DynamicTipSource { Tip = "How bright the synced colours are" };
        var slider1 = new Slider { Minimum = 5, Maximum = 100, DataContext = source1 };
        slider1.Bind(ToolTip.TipProperty, new Binding(nameof(DynamicTipSource.Tip)));
        SliderReset.SetDefaultValue(slider1, 100);

        Assert.Equal($"How bright the synced colours are {SliderReset.ResetHintSuffix}", ToolTip.GetTip(slider1));

        // Bound property updates -> composed tooltip updates cleanly with one hint.
        source1.Tip = "How bright the ambient lighting is";
        Assert.Equal($"How bright the ambient lighting is {SliderReset.ResetHintSuffix}", ToolTip.GetTip(slider1));

        // Clearing DefaultValue restores raw bound value AND keeps the binding alive.
        SliderReset.SetDefaultValue(slider1, null);
        Assert.Equal("How bright the ambient lighting is", ToolTip.GetTip(slider1));

        source1.Tip = "Updated after reset cleared";
        Assert.Equal("Updated after reset cleared", ToolTip.GetTip(slider1));

        // Case 2: DefaultValue attached before Binding.
        var source2 = new DynamicTipSource { Tip = "Light cap for enabled lights in Desk" };
        var slider2 = new Slider { Minimum = 0, Maximum = 100, DataContext = source2 };
        SliderReset.SetDefaultValue(slider2, 100);
        Assert.Equal(SliderReset.DefaultResetHint, ToolTip.GetTip(slider2));

        slider2.Bind(ToolTip.TipProperty, new Binding(nameof(DynamicTipSource.Tip)));
        Assert.Equal($"Light cap for enabled lights in Desk {SliderReset.ResetHintSuffix}", ToolTip.GetTip(slider2));

        source2.Tip = "Light cap for matching enabled lights in Desk";
        Assert.Equal($"Light cap for matching enabled lights in Desk {SliderReset.ResetHintSuffix}", ToolTip.GetTip(slider2));

        // Non-finite DefaultValue cleans up hint and stops reset behavior.
        SliderReset.SetDefaultValue(slider2, double.NaN);
        Assert.Equal("Light cap for matching enabled lights in Desk", ToolTip.GetTip(slider2));

        slider2.Value = 42;
        RaiseDoubleTapped(slider2);
        Assert.Equal(42, slider2.Value);

        // Case 3: Unset tooltip clears back to null when DefaultValue is removed.
        var slider3 = new Slider { Minimum = 0, Maximum = 100 };
        SliderReset.SetDefaultValue(slider3, 50);
        Assert.Equal(SliderReset.DefaultResetHint, ToolTip.GetTip(slider3));

        slider3.ClearValue(SliderReset.DefaultValueProperty);
        Assert.Null(ToolTip.GetTip(slider3));
    }

    [AvaloniaFact]
    public async Task SyncPage_and_SettingsPage_sliders_reset_and_show_single_hint()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());

        // --- SyncPage ---
        ui.ShowPage(AppPage.Sync);
        ui.Main.SettingsPage.IsBlendTransition = true;
        UiHarness.Pump();

        var syncSliders = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Where(s => s.FindAncestorOfType<SyncPage>() is not null && s.FindAncestorOfType<LightCardControl>() is null && s.FindAncestorOfType<RoomGroupHeader>() is null)
            .ToList();

        var reactionSlider = syncSliders.Single(s => AutomationProperties.GetName(s) == "Reaction speed");
        var brightnessSlider = syncSliders.Single(s => AutomationProperties.GetName(s) == "Brightness");
        var relBrightnessSlider = syncSliders.Single(s => AutomationProperties.GetName(s) == "Relative brightness");
        var saturationSlider = syncSliders.Single(s => AutomationProperties.GetName(s) == "Saturation");
        var ignoreSmallSlider = syncSliders.Single(s => AutomationProperties.GetName(s) == "Ignore small changes");

        foreach (var slider in new[] { reactionSlider, brightnessSlider, relBrightnessSlider, saturationSlider, ignoreSmallSlider })
        {
            AssertSingleResetHint(slider);
        }

        ui.Main.SettingsPage.ReactionSpeed = 15;
        ui.Main.SettingsPage.IgnoreSmallChanges = 85;
        UiHarness.Pump();

        RaiseDoubleTapped(reactionSlider);
        RaiseDoubleTapped(ignoreSmallSlider);
        UiHarness.Pump();

        Assert.Equal(90.0, ui.Host.Config.Color.SmoothingMs, precision: 1);
        Assert.Equal(ColorSettings.DefaultBlendDeadband, ui.Host.Config.Color.BlendDeadband, precision: 4);

        // --- LightCardControl ---
        var cardSlider = ui.Window.GetVisualDescendants().OfType<LightCardControl>()
            .First()
            .GetVisualDescendants().OfType<Slider>().Single();
        AssertSingleResetHint(cardSlider);
        cardSlider.Value = 40;
        UiHarness.Pump();
        RaiseDoubleTapped(cardSlider);
        UiHarness.Pump();
        Assert.Equal(100, cardSlider.Value);

        // --- SettingsPage ---
        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.ShowAdvancedColour = true;
        UiHarness.Pump();

        var settingsSliders = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Where(s => s.FindAncestorOfType<SettingsPage>() is not null)
            .ToList();

        var fpsSlider = settingsSliders.Single(s => AutomationProperties.GetName(s) == "Frames per second");
        Assert.Equal(30, SliderReset.GetDefaultValue(fpsSlider));
        AssertSingleResetHint(fpsSlider);

        ui.Main.SettingsPage.TargetFps = 60;
        UiHarness.Pump();
        RaiseDoubleTapped(fpsSlider);
        UiHarness.Pump();
        Assert.Equal(30, ui.Main.SettingsPage.TargetFps);

        var advancedNames = new[]
        {
            "Gamma",
            "Black level",
            "Minimum brightness",
            "Snap on scene change",
            "Chroma-weighted sampling",
            "Spatial segment blend",
            "Screen edge inset",
        };
        foreach (var name in advancedNames)
        {
            var advSlider = settingsSliders.Single(s => AutomationProperties.GetName(s) == name);
            Assert.NotNull(SliderReset.GetDefaultValue(advSlider));
            AssertSingleResetHint(advSlider);
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task AmbientPage_LayoutPage_RoomGroupHeader_DevicesPage_and_TrayFlyout_wire_defaults_and_exclusions()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].Room = "Desk";
        config.Devices[1].Room = "Desk";
        await using var ui = UiHarness.Create(config);

        // --- RoomGroupHeader (dynamic BrightnessToolTip) ---
        ui.ShowPage(AppPage.Lights);
        UiHarness.Pump();

        var roomHeader = ui.Window.GetVisualDescendants().OfType<RoomGroupHeader>().First();
        var roomSlider = roomHeader.GetVisualDescendants().OfType<Slider>().Single();
        Assert.Equal(100, SliderReset.GetDefaultValue(roomSlider));
        AssertSingleResetHint(roomSlider);
        Assert.StartsWith("Light cap for enabled lights in", Assert.IsType<string>(ToolTip.GetTip(roomSlider)));

        roomSlider.Value = 55;
        UiHarness.Pump();
        RaiseDoubleTapped(roomSlider);
        UiHarness.Pump();
        Assert.Equal(100, roomSlider.Value);

        // --- DeviceCalibrationSliders (no duplicated reset phrases) ---
        ui.Main.LightsPage.SelectedDetailTab = 2;
        UiHarness.Pump();
        var calSliders = ui.Window.GetVisualDescendants().OfType<DeviceCalibrationSliders>()
            .First()
            .GetVisualDescendants().OfType<Slider>()
            .ToList();
        Assert.Equal(7, calSliders.Count);
        foreach (var calSlider in calSliders)
        {
            AssertSingleResetHint(calSlider);
        }

        // --- DevicesPage inline global sliders (Guided Calibration) ---
        await ui.Main.LightsPage.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        try
        {
            var devicesPageSliders = ui.Window.GetVisualDescendants().OfType<Slider>()
                .Where(s => s.FindAncestorOfType<DevicesPage>() is not null)
                .ToList();
            var blackSlider = devicesPageSliders.Single(s => AutomationProperties.GetName(s) == "Black threshold");
            var minBrightSlider = devicesPageSliders.Single(s => AutomationProperties.GetName(s) == "Min brightness");
            var globalSatSlider = devicesPageSliders.Single(s => AutomationProperties.GetName(s) == "Saturation");
            Assert.Equal(10, SliderReset.GetDefaultValue(blackSlider));
            Assert.Equal(0, SliderReset.GetDefaultValue(minBrightSlider));
            Assert.Equal(125, SliderReset.GetDefaultValue(globalSatSlider));
            AssertSingleResetHint(blackSlider);
            AssertSingleResetHint(minBrightSlider);
            AssertSingleResetHint(globalSatSlider);

            blackSlider.Value = 35;
            minBrightSlider.Value = 15;
            globalSatSlider.Value = 180;
            UiHarness.Pump();
            RaiseDoubleTapped(blackSlider);
            RaiseDoubleTapped(minBrightSlider);
            RaiseDoubleTapped(globalSatSlider);
            UiHarness.Pump();
            Assert.Equal(10, blackSlider.Value);
            Assert.Equal(0, minBrightSlider.Value);
            Assert.Equal(125, globalSatSlider.Value);
        }
        finally
        {
            if (ui.Main.LightsPage.Calibration is { } cal)
            {
                await cal.CancelCommand.ExecuteAsync(null);
                UiHarness.Pump();
            }
        }

        // --- AmbientPage ---
        ui.ShowPage(AppPage.Ambient);
        UiHarness.Pump();

        var ambientSliders = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Where(s => s.FindAncestorOfType<AmbientPage>() is not null)
            .ToList();

        var kelvinSlider = ambientSliders.Single(s => s.Name == "KelvinSlider");
        var gradientAngleSlider = ambientSliders.Single(s => s.Name == "GradientAngleSlider");
        var sceneDirectionSlider = ambientSliders.Single(s => s.Name == "SceneDirectionSlider");
        var effectSpeedSlider = ambientSliders.Single(s => AutomationProperties.GetName(s) == "Effect speed");
        var ambientBrightnessSliders = ambientSliders
            .Where(s => AutomationProperties.GetName(s) == "Ambient brightness")
            .ToList();

        Assert.Equal(4, ambientBrightnessSliders.Count);
        foreach (var bSlider in ambientBrightnessSliders)
        {
            Assert.Equal(85, SliderReset.GetDefaultValue(bSlider));
            AssertSingleResetHint(bSlider);
        }

        Assert.Equal(6500, SliderReset.GetDefaultValue(kelvinSlider));
        Assert.Equal(0, SliderReset.GetDefaultValue(gradientAngleSlider));
        Assert.Equal(0, SliderReset.GetDefaultValue(sceneDirectionSlider));
        Assert.Equal(100, SliderReset.GetDefaultValue(effectSpeedSlider));
        AssertSingleResetHint(kelvinSlider);
        AssertSingleResetHint(gradientAngleSlider);
        AssertSingleResetHint(sceneDirectionSlider);
        AssertSingleResetHint(effectSpeedSlider);

        // Excluded freeform colour pickers must remain unwired.
        Assert.Null(SliderReset.GetDefaultValue(ambientSliders.Single(s => s.Name == "HueSlider")));
        Assert.Null(SliderReset.GetDefaultValue(ambientSliders.Single(s => s.Name == "SaturationSlider")));
        Assert.Null(SliderReset.GetDefaultValue(ambientSliders.Single(s => s.Name == "GradientHueSlider")));
        Assert.Null(SliderReset.GetDefaultValue(ambientSliders.Single(s => s.Name == "GradientSaturationSlider")));

        // Verify double-click reset on KelvinSlider and Ambient brightness.
        kelvinSlider.Value = 3200;
        ambientBrightnessSliders[0].Value = 40;
        UiHarness.Pump();
        RaiseDoubleTapped(kelvinSlider);
        RaiseDoubleTapped(ambientBrightnessSliders[0]);
        UiHarness.Pump();
        Assert.Equal(6500, kelvinSlider.Value);
        Assert.Equal(85, ambientBrightnessSliders[0].Value);

        // --- LayoutPage ---
        ui.ShowPage(AppPage.Layout);
        ui.Main.LayoutPage.CurrentStep = LayoutStep.ScreenAreas;
        ui.Main.LayoutPage.ShowAreaDetails = true;
        UiHarness.Pump();

        var layoutSliders = ui.Window.GetVisualDescendants().OfType<Slider>()
            .Where(s => s.FindAncestorOfType<LayoutPage>() is not null)
            .ToList();
        var depthSlider = layoutSliders.First(s => AutomationProperties.GetName(s) == "Depth");
        Assert.Equal(LayoutPageViewModel.DefaultRegionDepthPercent, SliderReset.GetDefaultValue(depthSlider));
        AssertSingleResetHint(depthSlider);

        depthSlider.Value = 45;
        UiHarness.Pump();
        RaiseDoubleTapped(depthSlider);
        UiHarness.Pump();
        Assert.Equal(20, depthSlider.Value);

        // Excluded exact-position sliders must remain unwired.
        foreach (var coordName in new[] { "Area left", "Area top", "Area width", "Area height" })
        {
            var coordSlider = layoutSliders.Single(s => AutomationProperties.GetName(s) == coordName);
            Assert.Null(SliderReset.GetDefaultValue(coordSlider));
        }

        // --- TrayFlyoutView ---
        var trayVm = new TrayFlyoutViewModel(ui.Main, () => { }, () => { });
        var trayView = new TrayFlyoutView { DataContext = trayVm };
        var trayWindow = new Window { Content = trayView, Width = 380, Height = 640 };
        trayWindow.Show();
        UiHarness.Pump();
        try
        {
            var globalSlider = trayView.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "GlobalBrightnessSlider");
            var ambientSlider = trayView.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "AmbientBrightnessSlider");
            Assert.Equal(100, SliderReset.GetDefaultValue(globalSlider));
            Assert.Equal(85, SliderReset.GetDefaultValue(ambientSlider));
            AssertSingleResetHint(globalSlider);
            AssertSingleResetHint(ambientSlider);

            globalSlider.Value = 45;
            UiHarness.Pump();
            RaiseDoubleTapped(globalSlider);
            UiHarness.Pump();
            Assert.Equal(100, globalSlider.Value);
        }
        finally
        {
            trayWindow.Close();
        }

        Assert.Empty(ui.BindingErrors);
    }

    private static void AssertSingleResetHint(Slider slider)
    {
        var tip = Assert.IsType<string>(ToolTip.GetTip(slider));
        var firstIdx = tip.IndexOf(SliderReset.DefaultResetHint, StringComparison.OrdinalIgnoreCase);
        Assert.True(firstIdx >= 0, $"Expected reset hint in tooltip '{tip}' for slider '{AutomationProperties.GetName(slider)}'.");
        var secondIdx = tip.IndexOf(SliderReset.DefaultResetHint, firstIdx + 1, StringComparison.OrdinalIgnoreCase);
        Assert.True(secondIdx < 0, $"Found duplicated reset hint in tooltip '{tip}' for slider '{AutomationProperties.GetName(slider)}'.");
    }

    private static void RaiseDoubleTapped(Slider slider)
    {
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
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

    private static void RaiseLeftDoublePointerPressed(Slider slider)
    {
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var args = new PointerPressedEventArgs(
            slider,
            pointer,
            slider,
            new Point(slider.Bounds.Width / 2, slider.Bounds.Height / 2),
            0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None,
            clickCount: 2);
        slider.RaiseEvent(args);
    }
}

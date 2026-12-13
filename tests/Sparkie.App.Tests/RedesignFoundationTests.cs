using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>The shared view-model and drawing pieces the redesigned pages build on.</summary>
public sealed class RedesignFoundationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [AvaloniaFact]
    public async Task ReactionSpeed_maps_onto_smoothing_and_follows_smoothing_changes()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var settings = ui.Main.SettingsPage;

        // The 90 ms default reads as "Balanced".
        Assert.Equal("Balanced", settings.ReactionSpeedText);

        settings.ReactionSpeed = 100;
        Assert.Equal(0, ui.Host.Config.Color.SmoothingMs);
        Assert.Equal("Instant", settings.ReactionSpeedText);

        settings.ReactionSpeed = 0;
        Assert.Equal(500, ui.Host.Config.Color.SmoothingMs);
        Assert.Equal("Calm", settings.ReactionSpeedText);

        var raised = new List<string?>();
        PropertyChangedEventHandler handler = (_, e) => raised.Add(e.PropertyName);
        settings.PropertyChanged += handler;
        settings.SmoothingMs = 200;
        settings.PropertyChanged -= handler;
        Assert.Contains(nameof(SettingsPageViewModel.ReactionSpeed), raised);
        Assert.Contains(nameof(SettingsPageViewModel.ReactionSpeedText), raised);
        Assert.Equal(200, ui.Host.Config.Color.SmoothingMs);

        raised.Clear();
        settings.PropertyChanged += handler;
        settings.ReactionSpeed = 80;
        settings.PropertyChanged -= handler;
        Assert.Contains(nameof(SettingsPageViewModel.SmoothingMs), raised);
        Assert.Equal(ReactionSpeedScale.ToSmoothingMs(80), ui.Host.Config.Color.SmoothingMs);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task SyncMode_radio_properties_switch_and_save_the_mode()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var settings = ui.Main.SettingsPage;
        Assert.True(settings.IsPartMode);
        Assert.False(settings.IsAllMode);
        Assert.Equal("Each segment follows the part of the screen beside it.", settings.SyncModeCaption);

        settings.IsAllMode = true;
        Assert.Equal(SyncMode.All, ui.Host.Config.Color.SyncMode);
        Assert.True(settings.IsAllMode);
        Assert.False(settings.IsPartMode);
        Assert.Equal("Every light shows the screen's average colour.", settings.SyncModeCaption);

        ui.Main.FlushSave();
        var saved = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal(SyncMode.All, saved.Color.SyncMode);

        // A radio button being unchecked never decides the mode on its own.
        settings.IsAllMode = false;
        Assert.Equal(SyncMode.All, ui.Host.Config.Color.SyncMode);
        settings.IsPartMode = false;
        Assert.Equal(SyncMode.All, ui.Host.Config.Color.SyncMode);

        settings.IsPartMode = true;
        Assert.Equal(SyncMode.Part, ui.Host.Config.Color.SyncMode);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task SaturationPercent_wraps_the_saturation_multiplier()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var settings = ui.Main.SettingsPage;
        Assert.Equal(125, settings.SaturationPercent);

        var raised = new List<string?>();
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        settings.SaturationPercent = 160;
        Assert.Equal(1.6, ui.Host.Config.Color.Saturation, 6);
        Assert.Equal(160, settings.SaturationPercent);
        Assert.Contains(nameof(SettingsPageViewModel.SaturationPercent), raised);

        settings.SaturationPercent = 500;
        Assert.Equal(2.0, ui.Host.Config.Color.Saturation, 6);
        settings.SaturationPercent = 10;
        Assert.Equal(0.5, ui.Host.Config.Color.Saturation, 6);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Headlines_power_text_and_stale_lights_follow_the_sync_state()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var main = ui.Main;
        Assert.Equal("Off — your lights are back to normal", main.SyncHeadline);
        Assert.Equal("Off · your lights are back to normal", main.TrayHeadline);
        Assert.Equal("Sync off", main.PowerButtonText);
        Assert.Equal("Start sync", main.SyncButtonText);

        await main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(main.IsSyncing);
        Assert.Equal("Sync on", main.PowerButtonText);
        Assert.Equal("Stop sync", main.SyncButtonText);

        Assert.True(
            await UiHarness.WaitUntilAsync(() => main.SyncHeadline == "3 lights following your screen", Timeout),
            "Headline: " + main.SyncHeadline);
        Assert.StartsWith("On · ", main.TrayHeadline);
        Assert.All(main.Devices, d => Assert.False(d.HasProblem));
        var bars = main.Devices[0];
        Assert.True(
            await UiHarness.WaitUntilAsync(() => bars.UpdatesText.EndsWith(" updates/s", StringComparison.Ordinal) || bars.UpdatesText == "Up to date", Timeout),
            "Updates: " + bars.UpdatesText);
        Assert.StartsWith(bars.ModelName + " · Wi-Fi · ", bars.DetailsLine);

        // Turning a light off on its card drops it from the running sync: it must not keep looking connected.
        var tv = main.Devices[1];
        Assert.Equal(OutputState.Running, tv.State);
        tv.Enabled = false;
        Assert.True(
            await UiHarness.WaitUntilAsync(() => tv.State is null && tv.StatusText == "Turned off in Sparkie" && tv.VisualColors.Count == 0, Timeout),
            $"State {tv.State}, status '{tv.StatusText}', {tv.VisualColors.Count} colours");
        Assert.False(tv.HasProblem);
        Assert.True(
            await UiHarness.WaitUntilAsync(() => main.SyncHeadline == "2 lights following your screen", Timeout),
            "Headline: " + main.SyncHeadline);

        await main.StopSyncAsync();
        Assert.Equal("Off — your lights are back to normal", main.SyncHeadline);
        Assert.Equal("Off · your lights are back to normal", main.TrayHeadline);
        Assert.Equal("Sync off", main.PowerButtonText);
        Assert.Null(main.Preview.ScreenAverage);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Lights_page_receives_visual_colours_and_previews_receive_the_screen_average()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var main = ui.Main;
        ui.ShowPage(AppPage.Sync);
        await main.ToggleSyncCommand.ExecuteAsync(null);
        Assert.True(await UiHarness.WaitUntilAsync(() => main.Preview.ScreenAverage is not null, Timeout), "No screen average was published.");

        ui.ShowPage(AppPage.Lights);
        var bars = main.Devices[0];
        Assert.True(await UiHarness.WaitUntilAsync(() => bars.VisualColors.Count == 12, Timeout), $"{bars.VisualColors.Count} visual colours");
        Assert.Equal(main.GetVisualColors(bars.Id), bars.VisualColors);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public async Task Device_problem_and_details_text_follow_the_runtime_state()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var bars = ui.Main.Devices[0];
        Assert.Equal(ModelCatalog.Find("H6056")!.Name, bars.ModelName);

        var raised = new List<string?>();
        bars.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        // First connection: not a problem yet.
        bars.ApplyRuntime(OutputState.Connecting, "Connecting");
        Assert.False(bars.HasProblem);
        Assert.Contains(nameof(DeviceViewModel.HasProblem), raised);
        Assert.Contains(nameof(DeviceViewModel.DetailsLine), raised);

        bars.ApplyRuntime(new Core.Engine.DeviceSnapshot(bars.Id, bars.Title, [], [], OutputState.Running, "Streaming", 29.6, 30, []));
        Assert.Equal(30, Math.Round(bars.FramesPerSecond));
        Assert.Equal("30 updates/s", bars.UpdatesText);
        Assert.Equal($"{bars.ModelName} · Wi-Fi · 30 updates/s", bars.DetailsLine);
        Assert.False(bars.HasProblem);

        // Connecting again after it had been running is a reconnect, which is worth showing.
        bars.ApplyRuntime(OutputState.Connecting, "Connecting");
        Assert.True(bars.HasProblem);
        Assert.False(bars.IsProblemError);
        Assert.Equal("Reconnecting…", bars.ProblemText);
        Assert.Equal("—", bars.UpdatesText);

        bars.ApplyRuntime(OutputState.Unavailable, "The light isn't answering");
        Assert.True(bars.HasProblem);
        Assert.True(bars.IsProblemError);
        Assert.Equal("The light isn't answering", bars.ProblemText);

        // A light that is turned off is never a problem.
        raised.Clear();
        bars.Enabled = false;
        Assert.False(bars.HasProblem);
        Assert.Contains(nameof(DeviceViewModel.HasProblem), raised);
        bars.Enabled = true;

        bars.ApplyVisualColors([new Rgb(1, 2, 3)]);
        bars.ClearRuntime("Not syncing");
        Assert.Empty(bars.VisualColors);
        Assert.Null(bars.State);
        Assert.False(bars.HasProblem);

        // After a clear, the next first connection is again not a problem.
        bars.ApplyRuntime(OutputState.Connecting, "Connecting");
        Assert.False(bars.HasProblem);

        raised.Clear();
        bars.Sku = "H9999";
        Assert.Equal("H9999", bars.ModelName);
        Assert.Contains(nameof(DeviceViewModel.ModelName), raised);
        Assert.Contains(nameof(DeviceViewModel.DetailsLine), raised);
        AssertNoBindingErrors(ui);
    }

    [AvaloniaFact]
    public void DeviceShapeView_first_segment_marker_draws_on_top_and_tolerates_tiny_sizes()
    {
        var bars = UiTests.DemoConfig().Devices[0];
        var layout = DeviceGeometryBuilder.Build(bars);
        var colors = Enumerable.Repeat(new Rgb(20, 40, 200), layout.Nodes.Count).ToArray();

        var without = RenderShape(layout, colors, marker: false, compact: false, 360, 240);
        var with = RenderShape(layout, colors, marker: true, compact: false, 360, 240);
        Assert.Equal(without.Length, with.Length);
        Assert.False(without.AsSpan().SequenceEqual(with), "The segment 1 marker changed nothing on screen.");

        // Compact thumbnails, tiny controls and very long lights must draw without throwing.
        var lamp = new DeviceConfig { Name = "Floor lamp", Sku = "H607C", SegmentCount = 174, Runs = [LayoutBuilder.EdgeRun(EdgePreset.Left, 174)] };
        var lampLayout = DeviceGeometryBuilder.Build(lamp);
        Assert.NotEmpty(RenderShape(lampLayout, null, marker: true, compact: true, 64, 64));
        Assert.NotEmpty(RenderShape(layout, colors, marker: true, compact: true, 18, 18));
        Assert.NotEmpty(RenderShape(layout, colors, marker: true, compact: true, 40, 28));
    }

    private static byte[] RenderShape(DevicePhysicalLayout layout, IReadOnlyList<Rgb>? colors, bool marker, bool compact, double width, double height)
    {
        var view = new DeviceShapeView
        {
            Layout = layout,
            Colors = colors,
            Compact = compact,
            Interactive = false,
            ShowFirstSegmentMarker = marker,
        };
        var window = new Window { Content = view, Width = width, Height = height };
        window.Show();
        UiHarness.Pump();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        window.Close();
        return Pixels(frame);
    }

    private static byte[] Pixels(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        var bytes = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void AssertNoBindingErrors(UiHarness ui) =>
        Assert.True(ui.BindingErrors.Count == 0, "Binding errors:\n" + string.Join("\n", ui.BindingErrors.Distinct()));
}

using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Sparkie.App.Controls;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class SharedHelpersTests
{
    [Fact]
    public void BrushCache_reuses_brushes_for_matching_colors_and_differentiates_alpha()
    {
        var cache = new BrushCache();

        var first = cache.Get(0xFF, 0x12, 0x34, 0x56);
        var second = cache.Get(0xFF, 0x12, 0x34, 0x56);
        var fromRgb = cache.Get(new Rgb(0x12, 0x34, 0x56));
        var translucent = cache.Get(0x80, 0x12, 0x34, 0x56);

        Assert.Same(first, second);
        Assert.Same(first, fromRgb);
        Assert.NotSame(first, translucent);
        Assert.Equal(Color.FromArgb(0xFF, 0x12, 0x34, 0x56), first.Color);
        Assert.Equal(Color.FromArgb(0x80, 0x12, 0x34, 0x56), translucent.Color);
    }

    [Fact]
    public void BrushCache_resets_after_512_entries()
    {
        var cache = new BrushCache();

        var initial = cache.Get(0xFF, 0, 0, 0);
        for (var i = 1; i < 512; i++)
        {
            _ = cache.Get(0xFF, (byte)(i >> 8), (byte)(i & 0xFF), 0);
        }

        // At capacity (512 entries), the initial entry is still cached.
        Assert.Same(initial, cache.Get(0xFF, 0, 0, 0));

        // Adding a 513th distinct colour clears the cache first.
        var overflow = cache.Get(0xFF, 0x02, 0x00, 0x01);
        Assert.Equal(Color.FromArgb(0xFF, 0x02, 0x00, 0x01), overflow.Color);

        var recreated = cache.Get(0xFF, 0, 0, 0);
        Assert.NotSame(initial, recreated);
        Assert.Equal(initial.Color, recreated.Color);
    }

    [Fact]
    public void PreviewDrawing_MapRect_maps_coordinates_and_applies_optional_min_size()
    {
        var target = new Rect(10, 20, 200, 100);
        var normal = new RectN(0.25, 0.5, 0.5, 0.25);

        Assert.Equal(new Rect(60, 70, 100, 25), PreviewDrawing.MapRect(normal, target));
        Assert.Equal(new Rect(60, 70, 100, 25), PreviewDrawing.MapRect(normal, target, minSize: 1.0));

        var tiny = new RectN(0.1, 0.2, 0.001, 0.0);
        var exact = PreviewDrawing.MapRect(tiny, target);
        Assert.Equal(30, exact.X, precision: 6);
        Assert.Equal(40, exact.Y, precision: 6);
        Assert.Equal(0.2, exact.Width, precision: 6);
        Assert.Equal(0.0, exact.Height, precision: 6);

        var clamped = PreviewDrawing.MapRect(tiny, target, minSize: 1.0);
        Assert.Equal(30, clamped.X, precision: 6);
        Assert.Equal(40, clamped.Y, precision: 6);
        Assert.Equal(1.0, clamped.Width, precision: 6);
        Assert.Equal(1.0, clamped.Height, precision: 6);

        Assert.Equal(Color.FromRgb(0xFF, 0xA9, 0x4D), PreviewDrawing.AccentColor);
    }

    [Theory]
    [InlineData(false, false, 30.0, 40.0)]
    [InlineData(true, false, 140.0, 40.0)]
    [InlineData(false, true, 30.0, 100.0)]
    [InlineData(true, true, 140.0, 100.0)]
    public void PreviewDrawing_SegmentLocalRect_mirrors_for_all_flip_combinations_and_matches_MapLocalPoint(
        bool flipX,
        bool flipY,
        double expectedX,
        double expectedY)
    {
        // localRect = (10, 20, 200, 120); node bounds = (0.1, 1/6, 0.25, 1/6) -> size (50, 20).
        var localRect = new Rect(10, 20, 200, 120);
        var bounds = new RectN(0.1, 1.0 / 6.0, 0.25, 1.0 / 6.0);
        var node = new SegmentNode(0, bounds, SegmentPrimitive.RoundedRect, "Strip");
        var transform = new RoomTransform(0.5, 0.5, 1.0, 0.0, FlipX: flipX, FlipY: flipY);

        var rect = PreviewDrawing.SegmentLocalRect(node, transform, localRect);
        Assert.Equal(expectedX, rect.X, precision: 6);
        Assert.Equal(expectedY, rect.Y, precision: 6);
        Assert.Equal(50.0, rect.Width, precision: 6);
        Assert.Equal(20.0, rect.Height, precision: 6);

        // Verify center matches RoomPlacement.MapLocalPoint normalized projection when unrotated.
        var layout = new DevicePhysicalLayout(DeviceShapeKind.LedStrip, 2.0, [node], []);
        var screenAspect = 16.0 / 9.0;
        var (baseW, baseH) = RoomPlacement.BaseFootprint(layout, screenAspect);
        var monitor = new Rect(0, 0, 160, 90);
        var footLocal = new Rect(
            monitor.Center.X - (baseW * monitor.Height * 0.5),
            monitor.Center.Y - (baseH * monitor.Height * 0.5),
            baseW * monitor.Height,
            baseH * monitor.Height);
        var mappedSeg = PreviewDrawing.SegmentLocalRect(node, transform, footLocal, minSize: 0);
        var (mx, my) = RoomPlacement.MapLocalPoint(
            layout,
            transform,
            bounds.X + (bounds.W * 0.5),
            bounds.Y + (bounds.H * 0.5),
            screenAspect);
        Assert.Equal(monitor.X + (mx * monitor.Width), mappedSeg.Center.X, precision: 6);
        Assert.Equal(monitor.Y + (my * monitor.Height), mappedSeg.Center.Y, precision: 6);
    }

    [Fact]
    public void PreviewDrawing_SegmentLocalRect_clamps_tiny_dimensions_to_minSize()
    {
        var localRect = new Rect(0, 0, 100, 100);
        var tinyNode = new SegmentNode(0, new RectN(0.1, 0.2, 0.01, 0.01), SegmentPrimitive.RoundedRect, "Strip");
        var transform = new RoomTransform(0.5, 0.5, 1.0, 0.0, FlipX: true, FlipY: true);

        var defaultMin = PreviewDrawing.SegmentLocalRect(tinyNode, transform, localRect);
        Assert.Equal(3.0, defaultMin.Width, precision: 6);
        Assert.Equal(3.0, defaultMin.Height, precision: 6);

        var customMin = PreviewDrawing.SegmentLocalRect(tinyNode, transform, localRect, minSize: 3.5);
        Assert.Equal(3.5, customMin.Width, precision: 6);
        Assert.Equal(3.5, customMin.Height, precision: 6);
    }

    [Fact]
    public void ViewModelBase_Set_notifies_and_calls_OnModelChanged_only_when_value_changes()
    {
        var vm = new TestModelViewModel();
        var events = new List<string>();
        vm.PropertyChanged += (_, e) => events.Add($"prop:{e.PropertyName}");
        vm.ModelChanged += () => events.Add("model-changed");

        vm.Value = 1;
        Assert.Empty(events);
        Assert.Equal(0, vm.AssignCount);

        vm.Value = 42;
        Assert.Equal(42, vm.Value);
        Assert.Equal(1, vm.AssignCount);
        Assert.Equal(["prop:Value", "prop:DerivedA", "prop:DerivedB", "model-changed"], events);
    }

    [Fact]
    public async Task WizardLifetime_TryClose_cancels_once_and_ignores_subsequent_closes()
    {
        using var lifetime = new WizardLifetime();
        var token = lifetime.Token;

        Assert.False(lifetime.IsClosed);
        Assert.False(lifetime.IsDisposed);
        Assert.False(token.IsCancellationRequested);

        Assert.True(lifetime.TryClose());
        Assert.True(lifetime.IsClosed);
        Assert.False(lifetime.IsDisposed);
        Assert.True(token.IsCancellationRequested);

        Assert.False(lifetime.TryClose());
        Assert.False(await lifetime.TryCloseAsync());
    }

    [Fact]
    public async Task WizardLifetime_TryCloseAsync_cancels_once_and_ignores_subsequent_closes()
    {
        using var lifetime = new WizardLifetime();
        var token = lifetime.Token;

        Assert.True(await lifetime.TryCloseAsync());
        Assert.True(lifetime.IsClosed);
        Assert.False(lifetime.IsDisposed);
        Assert.True(token.IsCancellationRequested);

        Assert.False(await lifetime.TryCloseAsync());
        Assert.False(lifetime.TryClose());
    }

    [Fact]
    public async Task WizardLifetime_Dispose_runs_cleanup_before_cancel_and_is_idempotent()
    {
        var lifetime = new WizardLifetime();
        var token = lifetime.Token;
        var events = new List<string>();
        using var registration = token.Register(() => events.Add("cancelled"));

        lifetime.Dispose(() =>
        {
            Assert.True(lifetime.IsClosed);
            Assert.True(lifetime.IsDisposed);
            Assert.False(token.IsCancellationRequested);
            events.Add("cleanup");
        });

        Assert.Equal(["cleanup", "cancelled"], events);
        Assert.True(lifetime.IsClosed);
        Assert.True(lifetime.IsDisposed);
        Assert.True(token.IsCancellationRequested);

        // Repeated Dispose and post-dispose close calls must be idempotent and never throw ObjectDisposedException.
        lifetime.Dispose(() => events.Add("cleanup-again"));
        lifetime.Dispose();
        Assert.False(lifetime.TryClose());
        Assert.False(await lifetime.TryCloseAsync());
        Assert.Equal(["cleanup", "cancelled"], events);
    }

    [AvaloniaFact]
    public async Task SettingsPageViewModel_raises_all_five_preset_notifications_before_ConfigChanged()
    {
        var config = CreateConfig();
        await using var ui = UiHarness.Create(config);
        var settings = ui.Main.SettingsPage;

        settings.ApplyPresetCommand.Execute(SyncPresetKind.Movie);

        var raised = new List<string>();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                raised.Add(e.PropertyName);
            }
        };

        // Non-color setting edits do not change the active preset and must not broadcast preset notifications.
        var original = settings.TargetFps;
        settings.TargetFps = original == 30 ? 45 : 30;
        Assert.Equal([nameof(SettingsPageViewModel.TargetFps)], raised);

        // A color edit that changes the active preset (Movie -> Custom) raises all preset notifications.
        raised.Clear();
        settings.EyeComfortDamping = !settings.EyeComfortDamping;

        Assert.Equal(
            [
                nameof(SettingsPageViewModel.EyeComfortDamping),
                nameof(SettingsPageViewModel.ActivePreset),
                nameof(SettingsPageViewModel.IsMoviePreset),
                nameof(SettingsPageViewModel.IsGamePreset),
                nameof(SettingsPageViewModel.IsRelaxPreset),
                nameof(SettingsPageViewModel.IsAccuratePreset),
                nameof(SettingsPageViewModel.IsCustomPreset),
            ],
            raised);
    }

    [AvaloniaFact]
    public async Task LayoutPageViewModel_formats_unsorted_and_duplicate_segment_ranges_cleanly()
    {
        Assert.Equal("1–3, 5", SegmentGroups.Ranges([4, 2, 0, 2, 1, 4]));

        var config = CreateConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Layout);

        ui.Main.LayoutPage.SelectedSegments = [4, 2, 0, 2, 1, 4];

        Assert.Equal("Selected: 1–3, 5 (4 of 12)", ui.Main.LayoutPage.SelectionSummary);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task ColorStrip_renders_multiple_frames_without_errors()
    {
        var config = CreateConfig();
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Lights);

        var strip = new ColorStrip
        {
            Width = 120,
            Height = 16,
            Colors = [new Rgb(255, 0, 0), new Rgb(0, 255, 0), new Rgb(0, 0, 255), new Rgb(255, 0, 0)],
        };
        ui.Window.Content = strip;
        UiHarness.Pump();

        strip.Colors = [new Rgb(255, 0, 0), new Rgb(255, 255, 0), new Rgb(0, 255, 255)];
        UiHarness.Pump();

        Assert.Empty(ui.BindingErrors);
    }

    private static AppConfig CreateConfig() => new()
    {
        Capture = { Backend = Sparkie.Core.Capture.CaptureBackendKind.TestEdges },
        Devices =
        [
            new DeviceConfig
            {
                Id = "bars",
                Name = "Flow Plus bars",
                Sku = "H6056",
                Transport = TransportKind.Lan,
                Address = "LAN",
                SegmentCount = 12,
                Runs = LayoutBuilder.Perimeter(3, 3, 3, 3, StartCorner.BottomLeft, clockwise: true, depth: 0.14),
            },
        ],
    };

    private sealed class TestModelViewModel : ViewModelBase
    {
        private int _value = 1;

        public event Action? ModelChanged;

        public int AssignCount { get; private set; }

        public int Value
        {
            get => _value;
            set => Set(_value, value, v => { _value = v; AssignCount++; }, [nameof(DerivedA), nameof(DerivedB)]);
        }

        public int DerivedA => _value * 2;

        public int DerivedB => _value * 3;

        protected override void OnModelChanged() => ModelChanged?.Invoke();
    }
}

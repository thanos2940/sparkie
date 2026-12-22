using Avalonia.Headless.XUnit;
using Sparkie.App.ViewModels;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Headless UI tests for async shutdown, calibration teardown, and view-model disposal.</summary>
public sealed class LifecycleDisposalTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public async Task MainViewModel_DisposeAsync_AwaitsActiveCalibrationOutputTeardown_AndIsIdempotent()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeOutput = new StubCalibrationOutput(ui.Main.Devices[0].Model, async () =>
        {
            disposeStarted.TrySetResult();
            await releaseDispose.Task.ConfigureAwait(false);
        });

        ui.Main.SetCalibrationOutputForTesting(fakeOutput);

        var disposeTask = ui.Main.DisposeAsync().AsTask();
        await disposeStarted.Task.WaitAsync(Timeout);
        Assert.False(disposeTask.IsCompleted);

        releaseDispose.TrySetResult();
        await disposeTask.WaitAsync(Timeout);

        Assert.Equal(1, fakeOutput.DisposeCount);

        // Repeated async and sync disposal must be idempotent and never invoke DisposeAsync again.
        await ui.Main.DisposeAsync();
        ui.Main.Dispose();
        Assert.Equal(1, fakeOutput.DisposeCount);
    }

    [AvaloniaFact]
    public async Task MainViewModel_SyncDispose_ObservesCalibrationDisposeFaultViaLogging()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warningLogged = new TaskCompletionSource<LogEntry>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnLog(LogEntry entry)
        {
            if (entry.Level == LogLevel.Warning && entry.Message.Contains("Error stopping calibration output", StringComparison.Ordinal))
            {
                warningLogged.TrySetResult(entry);
            }
        }

        ui.Host.Log.EntryAdded += OnLog;
        try
        {
            var fakeOutput = new StubCalibrationOutput(ui.Main.Devices[0].Model, async () =>
            {
                await releaseDispose.Task.ConfigureAwait(false);
                throw new InvalidOperationException("Simulated calibration teardown fault");
            });

            ui.Main.SetCalibrationOutputForTesting(fakeOutput);
            ui.Main.Dispose();

            releaseDispose.TrySetResult();
            var entry = await warningLogged.Task.WaitAsync(Timeout);
            Assert.Contains("Simulated calibration teardown fault", entry.Message, StringComparison.Ordinal);
            Assert.Equal(1, fakeOutput.DisposeCount);
        }
        finally
        {
            ui.Host.Log.EntryAdded -= OnLog;
        }
    }

    [AvaloniaFact]
    public async Task DevicesPageViewModel_DisposesSegmentFinder_OnCloseAndDispose_WithoutObjectDisposedException()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Lights);
        var lightsPage = ui.Main.LightsPage;
        lightsPage.SelectedDevice = ui.Main.Devices[0];

        await lightsPage.FindSegmentCountCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var firstFinder = lightsPage.SegmentFinder;
        Assert.NotNull(firstFinder);

        await lightsPage.CloseSegmentFinderAsync();
        UiHarness.Pump();

        Assert.Null(lightsPage.SegmentFinder);
        // Repeated Abort/Dispose on an already-disposed finder must be safe.
        firstFinder.Abort();
        firstFinder.Dispose();
        firstFinder.Dispose();

        // Open a second finder and tear down via DevicesPageViewModel.Dispose().
        await lightsPage.FindSegmentCountCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var secondFinder = lightsPage.SegmentFinder;
        Assert.NotNull(secondFinder);

        lightsPage.Dispose();
        lightsPage.Dispose();
        secondFinder.Abort();
        secondFinder.Dispose();
    }

    [AvaloniaFact]
    public async Task DevicesPageViewModel_DisposesCalibration_OnCloseAndDispose_WithoutObjectDisposedException()
    {
        var config = UiTests.DemoConfig();
        config.Devices[0].RazerStartDelayMs = 0;
        await using var ui = UiHarness.Create(config);
        ui.ShowPage(AppPage.Lights);
        var lightsPage = ui.Main.LightsPage;
        lightsPage.SelectedDevice = ui.Main.Devices[0];

        await lightsPage.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var firstSession = Assert.IsType<GuidedCalibrationViewModel>(lightsPage.Calibration);
        await lightsPage.CloseCalibrationAsync();
        UiHarness.Pump();

        Assert.Null(lightsPage.Calibration);
        firstSession.Abort();
        firstSession.Dispose();
        firstSession.Dispose();

        await lightsPage.StartCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();

        var secondSession = Assert.IsType<GuidedCalibrationViewModel>(lightsPage.Calibration);
        lightsPage.Dispose();
        lightsPage.Dispose();
        secondSession.Abort();
        secondSession.Dispose();
    }

    [AvaloniaFact]
    public async Task LayoutPageViewModel_DisposesSegmentCalibrationAndSelectionLight_OnCancelCloseAndDispose()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Layout);
        var layoutPage = ui.Main.LayoutPage;
        layoutPage.SelectedDevice = ui.Main.Devices[0];

        // 1. Cancel path via CancelSegmentCalibrationAsync disposes the active session.
        await layoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var cancelledSession = layoutPage.SegmentCalibration;
        Assert.NotNull(cancelledSession);

        await layoutPage.CancelSegmentCalibrationAsync();
        UiHarness.Pump();
        Assert.Null(layoutPage.SegmentCalibration);
        cancelledSession.AbortAndRestoreSnapshot();
        cancelledSession.Dispose();
        cancelledSession.Dispose();

        // 2. Normal close path via SegmentCalibration.CancelCommand -> OnSegmentCalibrationClosedAsync disposes the session.
        await layoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var closedSession = layoutPage.SegmentCalibration;
        Assert.NotNull(closedSession);

        await closedSession.CancelCommand.ExecuteAsync(null);
        UiHarness.Pump();
        Assert.Null(layoutPage.SegmentCalibration);
        closedSession.AbortAndRestoreSnapshot();
        closedSession.Dispose();

        // 3. Shutdown path via MainViewModel.DisposeAsync() disposes LayoutPage, active calibration, and _lightCts cleanly.
        await layoutPage.StartSegmentCalibrationCommand.ExecuteAsync(null);
        UiHarness.Pump();
        var shutdownSession = layoutPage.SegmentCalibration;
        Assert.NotNull(shutdownSession);

        await ui.Main.DisposeAsync();
        UiHarness.Pump();

        // Repeated cancellation and disposal after MainViewModel shutdown must never throw ObjectDisposedException.
        layoutPage.CancelSelectionLight();
        layoutPage.CancelWalk();
        layoutPage.Dispose();
        layoutPage.Dispose();
        shutdownSession.AbortAndRestoreSnapshot();
        shutdownSession.Dispose();
    }

    [AvaloniaFact]
    public async Task MainViewModel_ConcurrentDisposeAsync_WhileSyncAndTestOperationsInFlight_DoesNotThrowObjectDisposedException()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var device = ui.Main.Devices[0];

        // Kick off sync and test operations, then dispose concurrently while they may be in flight or queued.
        var startSync = ui.Main.StartSyncAsync();
        var runTest = ui.Main.RunTestAsync(device, TestPattern.Rainbow);
        var stopTest = ui.Main.StopTestAsync();
        var disposeAsync = ui.Main.DisposeAsync().AsTask();

        await Task.WhenAll(startSync, runTest, stopTest, disposeAsync).WaitAsync(Timeout);

        // Post-disposal calls must exit cleanly without throwing ObjectDisposedException.
        await ui.Main.StartSyncAsync().WaitAsync(Timeout);
        await ui.Main.StopSyncAsync().WaitAsync(Timeout);
        await ui.Main.RunTestAsync(device, TestPattern.White).WaitAsync(Timeout);
        await ui.Main.StopTestAsync().WaitAsync(Timeout);
        Assert.False(await ui.Main.StopTestIfAsync(device, TestPattern.White).WaitAsync(Timeout));
        await ui.Main.StopTestIfDeviceAsync(device).WaitAsync(Timeout);
        await ui.Main.StopCalibrationAsync().WaitAsync(Timeout);
    }

    [AvaloniaFact]
    public async Task MainViewModel_SyncDispose_WhileOperationsInFlight_DoesNotThrowObjectDisposedException()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        var device = ui.Main.Devices[0];

        var runTest = ui.Main.RunTestAsync(device, TestPattern.Rainbow);
        var startSync = ui.Main.StartSyncAsync();

        ui.Main.Dispose();
        ui.Main.Dispose();

        await Task.WhenAll(runTest, startSync).WaitAsync(Timeout);

        await ui.Main.StartSyncAsync().WaitAsync(Timeout);
        await ui.Main.StopSyncAsync().WaitAsync(Timeout);
        await ui.Main.RunTestAsync(device, TestPattern.Rainbow).WaitAsync(Timeout);
        await ui.Main.StopTestAsync().WaitAsync(Timeout);
    }

    private sealed class StubCalibrationOutput(DeviceConfig device, Func<Task> onDisposeAsync) : ILightOutput
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public DeviceConfig Device { get; } = device;

        public OutputState State => OutputState.Running;

        public string Status => "Running";

        public double FramesPerSecond => 0;

        public double PacketsPerSecond => 0;

        public event EventHandler? StatusChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
        }

        public void UpdateSettings(DeviceConfig device)
        {
        }

        public Task StopAsync() => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            await onDisposeAsync().ConfigureAwait(false);
        }
    }
    [AvaloniaFact]
    public async Task DevicesPageViewModel_Dispose_StopsUndoTimerCleanly()
    {
        await using var ui = UiHarness.Create(UiTests.DemoConfig());
        ui.ShowPage(AppPage.Lights);
        var lightsPage = ui.Main.LightsPage;
        lightsPage.SelectedDevice = ui.Main.Devices[0];
        lightsPage.SetUndoTimeoutForTesting(TimeSpan.FromMilliseconds(50));

        await lightsPage.ConfirmRemoveSelectedCommand.ExecuteAsync(null);
        Assert.True(lightsPage.HasRemovedDeviceUndo);

        lightsPage.Dispose();
        Assert.False(lightsPage.HasRemovedDeviceUndo);

        // Wait past the short timer interval to confirm no callback fires or throws after Dispose.
        await Task.Delay(120);
        UiHarness.Pump();
        Assert.False(lightsPage.HasRemovedDeviceUndo);
    }

}

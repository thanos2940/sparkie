using Avalonia.Headless.XUnit;
using Sparkie.Core.Capture;
using Sparkie.Core.Config;
using Sparkie.Core.Engine;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class SystemLifecycleTests
{
    [AvaloniaFact]
    public async Task Connecting_a_display_refreshes_the_display_list_once_it_has_settled()
    {
        var events = new FakeSystemLifecycleEvents();
        var clock = new SimulatedClock();
        var displays = new ChangingDisplays();
        var ui = UiHarness.Create(new AppConfig(), captureProvider: displays, lifecycle: events, lifecycleTimeProvider: clock);
        try
        {
            ui.Main.SettingsPage.RefreshMonitors();
            var before = ui.Main.SettingsPage.Monitors.Count;
            displays.Count++;

            events.Recover();
            clock.Move(CaptureRecoveryCoordinator.SettleDelay);
            clock.FireDue();
            UiHarness.Pump();
            Assert.Equal(before, ui.Main.SettingsPage.Monitors.Count);

            events.ChangeDisplays();
            UiHarness.Pump();
            Assert.Equal(before, ui.Main.SettingsPage.Monitors.Count);
            clock.Move(CaptureRecoveryCoordinator.SettleDelay);
            clock.FireDue();
            UiHarness.Pump();
            Assert.Equal(before + 1, ui.Main.SettingsPage.Monitors.Count);

            events.ChangeDisplays();
            Assert.Equal(1, clock.Armed);
        }
        finally
        {
            await ui.DisposeAsync();
        }

        Assert.Equal(0, clock.Armed);
        Assert.Equal(0, events.SubscriberCount);
        Assert.True(events.Disposed);
    }

#if WINDOWS
    [Fact]
    public async Task Windows_listener_reports_waking_and_unlocking_but_not_sleeping_and_locking()
    {
        var log = new MemoryLog(20, null);
        using var listener = new Sparkie.Platform.Windows.WindowsSystemEventListener(log);
        await listener.Subscription.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Empty(log.Snapshot());

        int recoveries = 0, displays = 0;
        listener.RecoverySuggested += () => recoveries++;
        listener.DisplaysChanged += () => displays++;

        listener.OnPowerModeChanged(null, new(Microsoft.Win32.PowerModes.Suspend));
        listener.OnPowerModeChanged(null, new(Microsoft.Win32.PowerModes.StatusChange));
        listener.OnSessionSwitch(null, new(Microsoft.Win32.SessionSwitchReason.SessionLock));
        Assert.Equal(0, recoveries);
        listener.OnPowerModeChanged(null, new(Microsoft.Win32.PowerModes.Resume));
        listener.OnSessionSwitch(null, new(Microsoft.Win32.SessionSwitchReason.SessionUnlock));
        listener.OnDisplaySettingsChanged(null, EventArgs.Empty);
        Assert.Equal((2, 1), (recoveries, displays));

        listener.Dispose();
        listener.Dispose();
    }
#endif

    private sealed class ChangingDisplays : IScreenCaptureProvider
    {
        private readonly PortableCaptureProvider _inner = new();

        public int Count { get; set; } = 1;

        public IReadOnlyList<CaptureBackendKind> SupportedBackends => _inner.SupportedBackends;

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [.. Enumerable.Range(1, Count).Select(i => new MonitorDescriptor($"DISPLAY{i}", $"Display {i}", 1920, 1080, i == 1))];

        public IScreenCapture Create(CaptureSettings settings) => _inner.Create(settings);
    }
}

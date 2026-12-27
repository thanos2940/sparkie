using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class BleReconnectCoordinatorTests
{
    private const string BulbAddress = "A4:C1:38:00:E1:4F";

    [Fact]
    public void Short_drops_escalate_then_quarantine_on_fourth_drop_within_window()
    {
        var coordinator = new BleReconnectCoordinator();
        var defaultDelay = TimeSpan.FromMilliseconds(500);
        var t = TimeSpan.FromMinutes(1);

        var d1 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q1);
        Assert.Equal(TimeSpan.FromMilliseconds(500), d1);
        Assert.False(q1);
        Assert.False(coordinator.IsQuarantined(BulbAddress));

        t += TimeSpan.FromSeconds(20);
        var d2 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q2);
        Assert.Equal(TimeSpan.FromSeconds(3), d2);
        Assert.False(q2);

        t += TimeSpan.FromSeconds(20);
        var d3 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q3);
        Assert.Equal(TimeSpan.FromSeconds(8), d3);
        Assert.False(q3);

        t += TimeSpan.FromSeconds(20);
        var d4 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q4);
        Assert.Equal(TimeSpan.FromSeconds(30), d4);
        Assert.True(q4);
        Assert.True(coordinator.IsQuarantined(BulbAddress));

        t += TimeSpan.FromSeconds(45);
        var d5 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q5);
        Assert.Equal(TimeSpan.FromSeconds(60), d5);
        Assert.True(q5);

        t += TimeSpan.FromSeconds(75);
        var d6 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q6);
        Assert.Equal(TimeSpan.FromSeconds(120), d6);
        Assert.True(q6);

        // Caps at 120 s on further drops inside the sliding window.
        t += TimeSpan.FromSeconds(125);
        var d7 = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var q7);
        Assert.Equal(TimeSpan.FromSeconds(120), d7);
        Assert.True(q7);
    }

    [Fact]
    public void Drops_outside_flap_window_prune_and_avoid_quarantine()
    {
        var coordinator = new BleReconnectCoordinator();
        var defaultDelay = TimeSpan.FromMilliseconds(500);
        var t = TimeSpan.FromMinutes(1);

        for (var i = 0; i < 6; i++)
        {
            var delay = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(15), defaultDelay, out var quarantined);
            Assert.False(quarantined);
            Assert.Equal(TimeSpan.FromMilliseconds(500), delay);
            t += BleReconnectCoordinator.FlapWindow + TimeSpan.FromSeconds(5);
        }

        Assert.False(coordinator.IsQuarantined(BulbAddress));
    }

    [Fact]
    public void Stable_session_or_reset_clears_quarantine_immediately()
    {
        var coordinator = new BleReconnectCoordinator();
        var defaultDelay = TimeSpan.FromMilliseconds(500);
        var t = TimeSpan.FromMinutes(1);

        for (var i = 0; i < BleReconnectCoordinator.QuarantineDropCount; i++)
        {
            t += TimeSpan.FromSeconds(15);
            coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(10), defaultDelay, out _);
        }

        Assert.True(coordinator.IsQuarantined(BulbAddress));

        // Stable 90 s session clears quarantine and resets escalation.
        t += TimeSpan.FromSeconds(120);
        var afterStable = coordinator.RecordSessionEnded(BulbAddress, t, BleReconnectCoordinator.StableSessionThreshold, defaultDelay, out var qStable);
        Assert.Equal(defaultDelay, afterStable);
        Assert.False(qStable);
        Assert.False(coordinator.IsQuarantined(BulbAddress));

        // Re-enter quarantine, then verify Reset clears immediately.
        for (var i = 0; i < BleReconnectCoordinator.QuarantineDropCount; i++)
        {
            t += TimeSpan.FromSeconds(15);
            coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(10), defaultDelay, out _);
        }

        Assert.True(coordinator.IsQuarantined(BulbAddress));
        coordinator.Reset("a4-c1-38-00-e1-4f");
        Assert.False(coordinator.IsQuarantined(BulbAddress));
    }

    [Fact]
    public async Task BleLightOutput_quarantines_flapping_light_outside_connect_gate_and_cancels_on_stop()
    {
        var clock = new SimulatedClock();
        var coordinator = new BleReconnectCoordinator();
        using var gate = new SemaphoreSlim(1, 1);
        var connectHistory = new BleConnectHistory();
        var links = new List<DroppingLink>();
        var platform = new DelegateBluetoothPlatform((address, _) =>
        {
            var link = new DroppingLink(address);
            links.Add(link);
            return link;
        });

        var device = new DeviceConfig
        {
            Name = "Flapping Bulb",
            Address = BulbAddress,
            Transport = TransportKind.Ble,
            BleMode = BleStreamMode.SingleColorAlt,
            BleEncryption = BleEncryptionMode.Off,
            SegmentCount = 1,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, platform, NullLog.Instance, gate)
        {
            TimeProvider = clock,
            RetryTimeProvider = clock,
            ReconnectCoordinator = coordinator,
            ConnectHistory = connectHistory,
            PrepareTimeout = SimulatedBle.NoTimeout,
            ConnectTimeout = SimulatedBle.NoTimeout,
            NegotiateTimeout = SimulatedBle.NoTimeout,
            WriteTimeout = SimulatedBle.NoTimeout,
        };

        output.Start();
        for (var drop = 1; drop <= BleReconnectCoordinator.QuarantineDropCount; drop++)
        {
            Assert.True(
                SpinWait.SpinUntil(() => links.Count == drop && output.State == OutputState.Running, 5000),
                $"Expected session {drop} to enter Running; links={links.Count}, state={output.State}");

            clock.Move(TimeSpan.FromSeconds(5));
            links[^1].Drop();
            clock.FireDue();

            if (drop < BleReconnectCoordinator.QuarantineDropCount)
            {
                Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Retrying && clock.Armed > 0, 5000));
                clock.Move(TimeSpan.FromSeconds(10));
                clock.FireDue();
            }
        }

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Retrying && coordinator.IsQuarantined(BulbAddress) && clock.Armed > 0, 5000));
        Assert.Contains("cooling down", output.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, gate.CurrentCount);
        Assert.False(connectHistory.LastFailed);

        // Advancing 15 s (less than the 30 s quarantine) must NOT reconnect or acquire the connect gate.
        var connectsBefore = links.Count;
        clock.Move(TimeSpan.FromSeconds(15));
        clock.FireDue();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.Equal(connectsBefore, links.Count);
        Assert.Equal(1, gate.CurrentCount);

        // StopAsync must cancel quarantine wait immediately and reset coordinator state.
        await output.StopAsync().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(coordinator.IsQuarantined(BulbAddress));
    }

    [Fact]
    public void BleRateMemory_normalizes_addresses_and_factory_preserves_rate_across_recreate()
    {
        var memory = new BleRateMemory();
        memory.Remember("a4-c1-38-00-e1-4f", 3.5, 60.0);
        Assert.True(memory.TryGet("A4:C1:38:00:E1:4F", out var rate, out var intervalMs));
        Assert.Equal(3.5, rate, 3);
        Assert.Equal(60.0, intervalMs);

        memory.Clear("A4:C1:38:00:E1:4F");
        Assert.False(memory.TryGet("a4:c1:38:00:e1:4f", out _, out _));

        // Verify LightOutputFactory wires shared RateMemory and ReconnectCoordinator across created outputs.
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false });
        var platform = new DelegateBluetoothPlatform((_, _) => new FakeBleLink());
        var factory = new LightOutputFactory(lan, platform, NullLog.Instance);
        var cfg = new DeviceConfig { Address = BulbAddress, Transport = TransportKind.Ble, BleMode = BleStreamMode.SingleColorAlt };
        var first = Assert.IsType<BleLightOutput>(factory.Create(cfg));
        var second = Assert.IsType<BleLightOutput>(factory.Create(cfg));
        Assert.NotNull(first.RateMemory);
        Assert.Same(first.RateMemory, second.RateMemory);
        Assert.NotNull(first.ReconnectCoordinator);
        Assert.Same(first.ReconnectCoordinator, second.ReconnectCoordinator);
    }

    [Fact]
    public void ModelCatalog_ApplyDefaults_sets_safe_ble_packet_rate_for_H6008_only()
    {
        var h6008 = new DeviceConfig { Sku = "H6008", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h6008);
        Assert.Equal(BleStreamMode.SingleColorAlt, h6008.BleMode);
        Assert.Equal(4, h6008.BlePacketsPerSecond);
        Assert.Equal(30, h6008.MaxFps);

        var h6054 = new DeviceConfig { Sku = "H6054", Transport = TransportKind.Ble };
        ModelCatalog.ApplyDefaults(h6054);
        Assert.Equal(40, h6054.BlePacketsPerSecond);
        Assert.Equal(30, h6054.MaxFps);
    }

    [Fact]
    public void Medium_session_between_short_and_stable_thresholds_does_not_clear_quarantine()
    {
        var coordinator = new BleReconnectCoordinator();
        var defaultDelay = TimeSpan.FromMilliseconds(500);
        var t = TimeSpan.FromMinutes(1);

        for (var i = 0; i < BleReconnectCoordinator.QuarantineDropCount; i++)
        {
            t += TimeSpan.FromSeconds(15);
            coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(10), defaultDelay, out _);
        }

        Assert.True(coordinator.IsQuarantined(BulbAddress));

        // A 60 s session (>= 45 s ShortSessionThreshold, < 90 s StableSessionThreshold) returns defaultDelay
        // without escalating, but does NOT clear quarantine until a >= 90 s stable session occurs.
        t += TimeSpan.FromSeconds(60);
        var medDelay = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(60), defaultDelay, out var medQuarantined);
        Assert.Equal(defaultDelay, medDelay);
        Assert.False(medQuarantined);
        Assert.True(coordinator.IsQuarantined(BulbAddress));

        // Subsequent short drop immediately re-engages quarantine at the next escalated step (60 s).
        t += TimeSpan.FromSeconds(15);
        var nextShort = coordinator.RecordSessionEnded(BulbAddress, t, TimeSpan.FromSeconds(10), defaultDelay, out var nextQuarantined);
        Assert.True(nextQuarantined);
        Assert.Equal(TimeSpan.FromSeconds(60), nextShort);

        // Only a >= 90 s stable session clears quarantine.
        t += TimeSpan.FromSeconds(100);
        coordinator.RecordSessionEnded(BulbAddress, t, BleReconnectCoordinator.StableSessionThreshold, defaultDelay, out var stableQuarantined);
        Assert.False(stableQuarantined);
        Assert.False(coordinator.IsQuarantined(BulbAddress));
    }

    [Fact]
    public async Task Offline_light_failing_in_PrepareAsync_is_never_quarantined_and_preserves_error_status()
    {
        var clock = new SimulatedClock();
        var coordinator = new BleReconnectCoordinator();
        var prepareCalls = 0;
        var platform = new DelegateBluetoothPlatform((address, _) => new FailingPrepareLink(address, () => Interlocked.Increment(ref prepareCalls)));
        var device = new DeviceConfig
        {
            Name = "Offline Bulb",
            Address = BulbAddress,
            Transport = TransportKind.Ble,
            BleMode = BleStreamMode.SingleColorAlt,
            BleEncryption = BleEncryptionMode.Off,
            SegmentCount = 1,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, platform, NullLog.Instance)
        {
            TimeProvider = clock,
            RetryTimeProvider = clock,
            ReconnectCoordinator = coordinator,
            PrepareTimeout = SimulatedBle.NoTimeout,
            ConnectTimeout = SimulatedBle.NoTimeout,
            NegotiateTimeout = SimulatedBle.NoTimeout,
            WriteTimeout = SimulatedBle.NoTimeout,
        };

        output.Start();
        for (var attempt = 1; attempt <= BleReconnectCoordinator.QuarantineDropCount + 1; attempt++)
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref prepareCalls) == attempt && output.State == OutputState.Retrying && clock.Armed > 0, 5000));
            Assert.False(coordinator.IsQuarantined(BulbAddress));
            Assert.Contains("Light not found", output.Status, StringComparison.Ordinal);
            Assert.DoesNotContain("cooling down", output.Status, StringComparison.OrdinalIgnoreCase);

            clock.Move(TimeSpan.FromSeconds(20));
            clock.FireDue();
        }

        Assert.Equal(0, coordinator.QuarantineActivations);
        await output.StopAsync().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    private sealed class FailingPrepareLink(string address, Action onPrepare) : BleLinkStubBase
    {
        public override string Address => address;

        public override Task PrepareAsync(CancellationToken ct)
        {
            onPrepare();
            return Task.FromException(new IOException("Light not found."));
        }
    }

    private sealed class DroppingLink(string address) : BleLinkStubBase
    {
        public override string Address => address;

        public void Drop() => RaiseDisconnected();
    }
}

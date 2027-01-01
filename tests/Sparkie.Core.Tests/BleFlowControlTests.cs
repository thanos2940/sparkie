using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

/// <summary>
/// The real Bluetooth sender in fast scenes, against simulated connections. The limits leave some room above what the
/// sender reaches, and are far below what goes wrong without flow control: seconds of delay, or a third of the rate.
/// </summary>
public sealed class BleFlowControlTests
{
    private static readonly SimulatedLink Strip = new() { Segments = 12 };

    /// <summary>In the balanced mode, Windows' connection interval is 60 ms, and lights need one or two of them to answer.</summary>
    private static readonly SimulatedLink BalancedStrip = Strip with
    {
        Interval = static _ => 60,
        ReportedInterval = static _ => 60,
        MessagesPerEvent = 6,
        ReplyEvents = (1, 2),
    };

    private static readonly SimulatedLink BalancedBulb = BalancedStrip with { Segments = 1 };
    private static readonly SimulatedLink[] FiveLights = [BalancedStrip, BalancedStrip with { Segments = 15 }, BalancedBulb, BalancedBulb, BalancedBulb];

    [Fact]
    public void A_fast_light_gets_new_colours_all_the_time()
    {
        foreach (var light in Run(new() { Links = [Strip] }))
        {
            Assert.InRange(light.MessagesPerSecond, 35, 40);
            Assert.InRange(light.WorstDelay, 0, 20);
            Assert.InRange(light.LongestFreeze, 0, 100);
        }
    }

    [Fact]
    public void Lights_that_answer_slowly_but_keep_up_are_not_slowed_down()
    {
        foreach (var light in Run(new() { Links = FiveLights, AdapterRate = static _ => 300 }))
        {
            Assert.InRange(light.MessagesPerSecond, light.Link.IsBulb ? 25 : 32, 40);
            Assert.InRange(light.WorstDelay, 0, 80);
            Assert.InRange(light.LongestFreeze, 0, 200);
        }
    }

    [Theory]
    [InlineData(20)]
    [InlineData(10)]
    public void A_weak_connection_gets_what_it_carries_and_no_queue(double carries)
    {
        var weak = Strip with { Interval = _ => 1000 / carries, ReportedInterval = static _ => null, MessagesPerEvent = 1 };
        foreach (var light in Run(new() { Links = [weak] }))
        {
            Assert.InRange(light.MessagesPerSecond, 0.75 * carries, carries);
            Assert.InRange(light.Delay95, 0, 600);
            Assert.InRange(light.WorstDelay, 0, 1600);
            Assert.InRange(light.WorstDelaySettled, 0, 500);
        }
    }

    [Fact]
    public void Lights_share_an_adapter_that_is_too_slow_for_all_of_them()
    {
        foreach (var light in Run(new() { Links = FiveLights, AdapterRate = static _ => 45 }))
        {
            Assert.InRange(light.MessagesPerSecond, 5.5, 12);
            Assert.InRange(light.Delay95, 0, 600);
            Assert.InRange(light.WorstDelay, 0, 1600);
            Assert.InRange(light.WorstDelaySettled, 0, 900);
        }
    }

    [Fact]
    public void Lights_follow_an_adapter_whose_speed_keeps_changing()
    {
        foreach (var light in Run(new() { Links = FiveLights, AdapterRate = static ms => ms % 16000 < 8000 ? 300 : 60 }))
        {
            Assert.InRange(light.MessagesPerSecond, 12, 40);
            Assert.InRange(light.Delay95, 0, 420);
            Assert.InRange(light.WorstDelay, 0, 1600);
        }
    }

    [Fact]
    public void Colours_do_not_pile_up_while_the_radio_stands_still()
    {
        foreach (var light in Run(new() { Links = [Strip with { Pauses = true }] }))
        {
            Assert.InRange(light.MessagesPerSecond, 30, 40);
            Assert.InRange(light.Delay95, 0, 50);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_connection_interval_that_changes_needs_no_reconnect(bool reported)
    {
        static double Interval(double ms) => ms % 20000 < 10000 ? 15 : 60;
        var link = Strip with { Interval = Interval, ReportedInterval = ms => reported ? Interval(ms) : null, MessagesPerEvent = 6 };
        foreach (var light in Run(new() { Links = [link] }))
        {
            Assert.InRange(light.MessagesPerSecond, 30, 40);
            Assert.InRange(light.Delay95, 0, 80);
            Assert.InRange(light.LongestFreeze, 0, 250);
        }
    }

    [Fact]
    public void A_light_that_never_answers_does_not_stand_still()
    {
        foreach (var light in Run(new() { Links = [Strip with { LostReplies = 1 }] }))
        {
            Assert.InRange(light.MessagesPerSecond, 36, 40);
            Assert.InRange(light.LongestFreeze, 0, 150);
        }
    }

    [Theory]
    [InlineData(0.03, 28)]
    [InlineData(0.2, 18)]
    public void Missing_answers_do_not_stop_a_light(double lost, double atLeast)
    {
        foreach (var light in Run(new() { Links = [BalancedStrip with { LostReplies = lost }] }))
        {
            // No wait for an answer lasts longer than the time between two keep-alives, 1.5 s.
            Assert.InRange(light.MessagesPerSecond, atLeast, 40);
            Assert.InRange(light.WorstDelay, 0, 100);
            Assert.InRange(light.LongestFreeze, 0, 1700);
        }
    }

    [Fact]
    public void Connected_lights_only_hold_back_briefly_while_another_one_connects()
    {
        static bool Connecting(double ms) => ms % 20000 is > 5000 and < 14000;
        foreach (var light in Run(new() { Links = FiveLights, AdapterRate = static _ => 300, SiblingConnecting = Connecting }))
        {
            Assert.InRange(light.MessagesPerSecond, light.Link.IsBulb ? 17 : 20, 40);
            Assert.InRange(light.LongestFreeze, 0, 400);
        }
    }

    [Fact]
    public void Connected_lights_leave_the_radio_to_one_that_connects_when_it_is_short()
    {
        static bool Connecting(double ms) => ms % 20000 is > 5000 and < 14000;
        foreach (var light in Run(new() { Links = FiveLights, AdapterRate = static ms => Connecting(ms) ? 40 : 300, SiblingConnecting = Connecting }))
        {
            Assert.InRange(light.Delay95, 0, 150);
            Assert.InRange(light.WorstDelay, 0, 500);
        }
    }

    [Fact]
    public void Connected_lights_make_all_the_room_there_is_after_a_failed_attempt()
    {
        // 5 s at full speed, then 4 messages/s.
        foreach (var light in Run(new() { Links = [Strip], SiblingConnecting = static ms => ms > 5000, SiblingFailedBefore = true }))
        {
            Assert.InRange(light.MessagesPerSecond, 7, 8.5);
        }
    }

    [Fact]
    public void A_light_that_keeps_dropping_gets_fewer_messages_for_a_while()
    {
        var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
        BleSimulation.Run(new() { Links = [Strip with { Drops = [15_000, 30_000] }] }, seed: 1, seconds: 105, log: log);

        var lines = log.Snapshot().Select(entry => $"{entry.Level}: {entry.Message}").ToList();
        var drops = lines.FindAll(line => line.StartsWith("Info: Connection lost after 15 s.", StringComparison.Ordinal));
        Assert.Equal(2, drops.Count);
        Assert.All(drops, line => Assert.Contains("connection interval 15 ms", line, StringComparison.Ordinal));

        var slowedDown = lines.IndexOf("Info: The light keeps dropping its connection, so it gets at most 28 messages/s for now.");
        Assert.InRange(slowedDown, lines.IndexOf(drops[1]) + 1, lines.Count);
        Assert.Contains(lines.Take(slowedDown), line => line.Contains("(limit 40, setting 40)", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.Skip(slowedDown), line => line.Contains("(limit 40, setting 40)", StringComparison.Ordinal));

        // A minute later it gets 10% more.
        Assert.Contains("(limit 28, setting 40)", lines[slowedDown..].First(IsSummary), StringComparison.Ordinal);
        Assert.Contains("(limit 31, setting 40)", lines.Last(IsSummary), StringComparison.Ordinal);

        static bool IsSummary(string line) => line.StartsWith("Debug: Last 10 s: ", StringComparison.Ordinal);
    }

    [Fact]
    public void Calm_scenes_look_right()
    {
        foreach (var light in Run(new() { Scene = SimulatedScene.Calm, Links = FiveLights, AdapterRate = static _ => 300 }))
        {
            Assert.InRange(light.ColorError, 0, 5.5);
            Assert.InRange(light.WorstDelay, 0, 70);
        }
    }

    [Fact]
    public void Flashes_do_not_pile_up()
    {
        foreach (var light in Run(new() { Scene = SimulatedScene.Strobe, Links = FiveLights, AdapterRate = static ms => ms % 16000 < 8000 ? 300 : 60 }))
        {
            Assert.InRange(light.Delay95, 0, 250);
        }
    }

    [Fact]
    public void Short_bursts_over_a_weak_connection_stay_current()
    {
        var weak = Strip with { Interval = static _ => 50, ReportedInterval = static _ => null, MessagesPerEvent = 1 };
        foreach (var light in Run(new() { Scene = SimulatedScene.Bursts, Links = [weak] }))
        {
            Assert.InRange(light.Delay95, 0, 250);
            Assert.InRange(light.WorstDelaySettled, 0, 500);
        }
    }

    [Fact]
    public void A_bulb_that_drops_at_its_configured_fps_slows_down_until_it_stays_connected()
    {
        // Measured on real H6008 (E14F, FW 1.00.59): Balanced 60 ms interval, setting 20, MaxFps 10.
        // Drops every ~17-24 s above ~4.5 messages/s, stays solid indefinitely at ~3.5 messages/s.
        var h6008 = BalancedBulb with
        {
            MaxFps = 10,
            OverloadRate = 4.5,
            OverloadDropAfterMs = 15_000,
        };
        var report = BleSimulation.Run(new() { Links = [h6008] }, seed: 1, seconds: 100, messagesPerSecond: 20)[0];

        // After repeated drops slow it down below its 4.5/s ceiling, it must stabilize instead of dropping forever.
        Assert.InRange(report.Drops, 1, 4);
        Assert.InRange(report.MessagesPerSecond, 2.0, 6.5);
    }

    [Fact]
    public void A_silent_dying_link_stops_pumping_colours_while_waiting_for_disconnect()
    {
        // Measured on real H6008 (E14F): stops answering for 4-10 s before supervision timeout disconnects.
        // Continuing to pump colour frames into the silent link clogged Windows' shared HCI ACL buffer and stalled sibling strips.
        var dyingBulb = BalancedBulb with
        {
            MaxFps = 10,
            SilenceWindow = (10_000, 19_600),
            Drops = [19_600],
        };
        var report = BleSimulation.Run(new() { Links = [dyingBulb] }, seed: 1, seconds: 25, messagesPerSecond: 20)[0];

        // Only the brief writes before consecutive timeouts confirm silence (~13) should go out across the 9.6 s
        // blackout (29 before the fix), and 0 during the remaining ~6 s before disconnect.
        Assert.InRange(report.SilentColorWrites, 0, 15);
        Assert.Equal(0, report.LateSilentColorWrites);
    }

    [Fact]
    public void Slow_60ms_bulb_remembers_its_safe_rate_across_reconnects_without_stalling_siblings()
    {
        var slowBulb = BalancedBulb with
        {
            MessagesPerEvent = 1,
            MaxRate = 3.5,
            DropAtQueueDepth = 40,
            Drops = [15_000],
            ReconnectMs = 1500,
        };
        var scenario = new BleScenario
        {
            Links = [BalancedStrip, BalancedStrip with { Segments = 15 }, slowBulb],
            AdapterRate = static _ => 300,
        };

        for (var seed = 1; seed <= 3; seed++)
        {
            var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
            var reports = BleSimulation.Run(scenario, seed, seconds: 45, messagesPerSecond: 20, log: log);
            foreach (var report in reports)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}: {report}");
            }

            var bulbSummaries = log.Snapshot()
                .Where(e => e.Source == "Bulb 3" && e.Message.StartsWith("Last 10 s: ", StringComparison.Ordinal))
                .Select(e => e.Message)
                .ToList();
            Assert.NotEmpty(bulbSummaries);
            Assert.DoesNotContain("(limit 10,", bulbSummaries[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("(limit 17,", bulbSummaries[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("(limit 20,", bulbSummaries[^1], StringComparison.Ordinal);

            var bulb = reports[2];
            Assert.InRange(bulb.Drops, 1, 2);
            Assert.InRange(bulb.MessagesPerSecond, 2.5, 4.0);

            foreach (var strip in reports.Take(2))
            {
                Assert.InRange(strip.MessagesPerSecond, 16, 20);
                Assert.InRange(strip.LongestFreeze, 0, 400);
            }
        }
    }

    [Fact]
    public void Slow_60ms_bulb_restores_remembered_rate_after_transient_15ms_connect_interval()
    {
        // Models real Windows BLE behavior on H6008 (E14F): Windows reports 15 ms for ~1.2 s after each connect
        // before settling to the Balanced 60 ms interval.
        var slowBulb = BalancedBulb with
        {
            ReportedIntervalSinceConnect = static ms => ms < 1200 ? 15 : 60,
            MessagesPerEvent = 1,
            MaxRate = 3.5,
            DropAtQueueDepth = 40,
            Drops = [15_000],
            ReconnectMs = 1500,
        };
        var scenario = new BleScenario
        {
            Links = [BalancedStrip, BalancedStrip with { Segments = 15 }, slowBulb],
            AdapterRate = static _ => 300,
        };

        for (var seed = 1; seed <= 3; seed++)
        {
            var log = new MemoryLog { MinimumLevel = LogLevel.Debug };
            var reports = BleSimulation.Run(scenario, seed, seconds: 45, messagesPerSecond: 20, log: log);
            foreach (var report in reports)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}: {report}");
            }

            var bulbSummaries = log.Snapshot()
                .Where(e => e.Source == "Bulb 3" && e.Message.StartsWith("Last 10 s: ", StringComparison.Ordinal))
                .Select(e => e.Message)
                .ToList();
            Assert.NotEmpty(bulbSummaries);
            Assert.DoesNotContain("(limit 10,", bulbSummaries[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("(limit 17,", bulbSummaries[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("(limit 20,", bulbSummaries[^1], StringComparison.Ordinal);

            var bulb = reports[2];
            Assert.InRange(bulb.Drops, 1, 2);
            Assert.InRange(bulb.MessagesPerSecond, 2.5, 4.0);

            foreach (var strip in reports.Take(2))
            {
                Assert.InRange(strip.MessagesPerSecond, 16, 20);
                Assert.InRange(strip.LongestFreeze, 0, 400);
            }
        }
    }

    [Fact]
    public async Task Stopping_a_ble_output_marks_intentional_close_while_unexpected_drops_do_not()
    {
        var createdLinks = new List<IntentionalCloseTrackingLink>();
        var factory = new DelegateBluetoothPlatform((_, _) =>
        {
            var link = new IntentionalCloseTrackingLink();
            createdLinks.Add(link);
            return link;
        });

        var device = new Sparkie.Core.Devices.DeviceConfig
        {
            Name = "Strip",
            Transport = Sparkie.Core.Devices.TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            SegmentCount = 12,
            BleMode = Sparkie.Core.Devices.BleStreamMode.Segments,
            BleEncryption = Sparkie.Core.Devices.BleEncryptionMode.Off,
            TurnOnWhenSyncStarts = false,
        };

        await SimulatedBle.Run(sim =>
        {
            var output = new Sparkie.Core.Ble.BleLightOutput(device, factory, NullLog.Instance)
            {
                TimeProvider = sim.Clock,
                PrepareTimeout = SimulatedBle.NoTimeout,
                ConnectTimeout = SimulatedBle.NoTimeout,
                NegotiateTimeout = SimulatedBle.NoTimeout,
                WriteTimeout = SimulatedBle.NoTimeout,
            };
            sim.Start(output);
            var firstLink = Assert.Single(createdLinks);

            // Unexpected disconnect must NOT mark intentional close.
            firstLink.TriggerDisconnect();
            sim.StepUntil(() => createdLinks.Count == 2 && output.State == Sparkie.Core.Devices.OutputState.Running, TimeSpan.FromSeconds(5));
            Assert.False(firstLink.IntentionalCloseMarked);

            // Intentional stop MUST mark intentional close on the active link.
            var secondLink = createdLinks[1];
            sim.Stop(output);
            Assert.True(secondLink.IntentionalCloseMarked);
        });
    }

    [Theory]
    [InlineData(120)]
    [InlineData(300)]
    public void Six_light_owner_fleet_runs_without_drops_or_stalling_strips(double adapterRate)
    {
        // Models the owner's 6-BLE-light fleet on one 60 ms Balanced adapter:
        // H6054 (12-seg), H6199 (15-seg), H617C (15-seg), and 3x H6008 bulbs (safe 4 msg/s setting, drops >4.5/s).
        var h6008 = BalancedBulb with
        {
            PacketsPerSecond = 4,
            MaxFps = 30,
            OverloadRate = 4.5,
            OverloadDropAfterMs = 15_000,
        };
        var fleet = new[]
        {
            BalancedStrip,
            BalancedStrip with { Segments = 15 },
            BalancedStrip with { Segments = 15 },
            h6008,
            h6008,
            h6008,
        };

        var reports = BleSimulation.Run(
            new BleScenario { Links = fleet, AdapterRate = _ => adapterRate },
            seed: 1,
            seconds: 45,
            messagesPerSecond: 40);

        Assert.All(reports, r => Assert.Equal(0, r.Drops));
        foreach (var strip in reports.Take(3))
        {
            Assert.InRange(strip.MessagesPerSecond, 16, 40);
            Assert.InRange(strip.Delay95, 0, 250);
            Assert.InRange(strip.LongestFreeze, 0, 350);
        }

        foreach (var bulb in reports.Skip(3))
        {
            Assert.InRange(bulb.MessagesPerSecond, 2.0, 4.2);
            Assert.Equal(0, bulb.Drops);
        }
    }

    [Fact]
    public void Persistently_flapping_bulb_enters_quarantine_and_shields_sibling_strips()
    {
        var coordinator = new Sparkie.Core.Ble.BleReconnectCoordinator();
        var flappingBulb = BalancedBulb with
        {
            PacketsPerSecond = 4,
            Drops = [12_000, 25_000, 40_000, 60_000, 105_000],
            ReconnectMs = 1200,
        };
        var scenario = new BleScenario
        {
            Links = [BalancedStrip, BalancedStrip with { Segments = 15 }, BalancedStrip with { Segments = 15 }, flappingBulb],
            AdapterRate = static _ => 300,
            ReconnectCoordinator = coordinator,
        };

        var reports = BleSimulation.Run(scenario, seed: 1, seconds: 100, messagesPerSecond: 30);
        Assert.True(coordinator.QuarantineActivations >= 1, "Expected flapping bulb to activate quarantine backoff.");
        // Disposing at end of simulation resets active quarantine cleanly.
        Assert.False(coordinator.IsQuarantined("A4:C1:38:00:00:03"));

        // Healthy strips stay responsive across the entire 100 s run even while the flapping bulb drops repeatedly.
        foreach (var strip in reports.Take(3))
        {
            Assert.InRange(strip.MessagesPerSecond, 20, 30);
            Assert.InRange(strip.LongestFreeze, 0, 400);
        }
    }

    private sealed class IntentionalCloseTrackingLink : BleLinkStubBase
    {
        public bool IntentionalCloseMarked { get; private set; }

        public override void MarkIntentionalClose() => IntentionalCloseMarked = true;

        public void TriggerDisconnect() => RaiseDisconnected();
    }

    private static List<LightReport> Run(BleScenario scenario)
    {
        var lights = new List<LightReport>();
        for (var seed = 1; seed <= 3; seed++)
        {
            foreach (var light in BleSimulation.Run(scenario, seed, seconds: 45))
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"seed {seed}: {light}");
                lights.Add(light);
            }
        }

        return lights;
    }
}

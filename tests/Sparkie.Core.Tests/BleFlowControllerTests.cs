using Sparkie.Core.Ble;
using Xunit;

namespace Sparkie.Core.Tests;

/// <summary>The rules of <see cref="BleFlowController"/> one by one. <see cref="BleFlowControlTests"/> covers how they work together.</summary>
public sealed class BleFlowControllerTests
{
    [Theory]
    [InlineData(null, 40)]
    [InlineData(15.0, 40)]
    [InlineData(60.0, 16.7)]
    public void It_starts_with_what_the_connection_interval_allows(double? interval, double rate) =>
        Assert.Equal(rate, new Sender(interval: interval).Rate, 1);

    [Theory]
    [InlineData(3.5, 3.5)]
    [InlineData(10.0, 10.0)]
    [InlineData(30.0, 16.7)]
    [InlineData(1.0, 3.0)]
    public void A_seeded_initial_rate_is_respected_within_bounds(double seeded, double expected)
    {
        var sender = new Sender(setting: 40, interval: 60, initialRate: seeded);
        Assert.Equal(expected, sender.Rate, 1);
        Assert.Equal(expected, sender.Flow.FullRate, 1);
        Assert.False(sender.Flow.HasPendingRememberedRate);
    }

    [Fact]
    public void A_remembered_rate_with_matching_interval_applies_immediately()
    {
        var sender = new Sender(setting: 20, interval: 60.3, initialRate: 3.5, initialRateIntervalMs: 60.0);
        Assert.Equal(3.5, sender.Rate, 1);
        Assert.Equal(3.5, sender.Flow.FullRate, 1);
        Assert.False(sender.Flow.HasPendingRememberedRate);
    }

    [Fact]
    public void A_remembered_rate_waits_for_a_transient_15ms_interval_to_settle_to_60ms()
    {
        var sender = new Sender(setting: 20, interval: 15, initialRate: 3.5, initialRateIntervalMs: 60);
        Assert.Equal(20, sender.Rate, 1);
        Assert.True(sender.Flow.HasPendingRememberedRate);

        sender.Run(1200);
        Assert.True(sender.Flow.HasPendingRememberedRate);

        sender.Interval = 60;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(3.5, sender.Rate, 1);
        Assert.Equal(3.5, sender.Flow.FullRate, 1);
        Assert.False(sender.Flow.HasPendingRememberedRate);
    }

    [Fact]
    public void A_deferred_remembered_rate_is_clamped_to_current_setting_and_interval_cap()
    {
        var sender = new Sender(setting: 20, interval: 15, initialRate: 12.0, initialRateIntervalMs: 60);
        sender.Run(1000);

        // User or BleTopSpeed lowered the setting before the interval settled to 60 ms.
        sender.Setting = 8;
        sender.Interval = 60;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(8.0, sender.Rate, 1);
        Assert.False(sender.Flow.HasPendingRememberedRate);
    }

    [Fact]
    public void A_deferred_remembered_rate_is_consumed_once()
    {
        var sender = new Sender(setting: 20, interval: 15, initialRate: 10.0, initialRateIntervalMs: 60);
        sender.Run(500);

        // First transition to 60 ms consumes the pending hint.
        sender.Interval = 60;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(10.0, sender.Rate, 1);
        Assert.False(sender.Flow.HasPendingRememberedRate);

        // Switching back to 15 ms and raising the rate, then returning to 60 ms still within 5 s
        // must not re-apply the already consumed 10/s hint.
        sender.Interval = 15;
        sender.Run(2500);
        Assert.True(sender.Now < 5000);
        Assert.True(sender.Rate > 11.0);

        var rateBeforeSecond60 = sender.Rate;
        sender.Interval = 60;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(Math.Min(rateBeforeSecond60, 1000.0 / 60.0), sender.Rate, 1);
    }

    [Fact]
    public void A_deferred_remembered_rate_expires_after_five_seconds()
    {
        var sender = new Sender(setting: 20, interval: 15, initialRate: 3.5, initialRateIntervalMs: 60);
        Assert.True(sender.Flow.HasPendingRememberedRate);

        sender.Run(5100);
        Assert.False(sender.Flow.HasPendingRememberedRate);

        sender.Interval = 60;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(1000.0 / 60.0, sender.Rate, 1);
    }

    [Fact]
    public void A_deferred_remembered_rate_does_not_raise_a_rate_already_lowered_before_settling()
    {
        var sender = new Sender(setting: 20, interval: 15, initialRate: 12.0, initialRateIntervalMs: 60);
        Assert.True(sender.Flow.HasPendingRememberedRate);

        // Establish baseline, then back off below the remembered rate during the initial 5 s window.
        sender.Run(1000);
        sender.Carries = 5;
        sender.Run(2500);
        Assert.True(sender.Now < 5000);
        Assert.True(sender.Flow.HasPendingRememberedRate);
        Assert.True(sender.Rate < 12.0);

        var rateBeforeSettle = sender.Rate;
        sender.Interval = 60;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(rateBeforeSettle, sender.Rate, 1);
        Assert.Equal(rateBeforeSettle, sender.Flow.FullRate, 1);
        Assert.False(sender.Flow.HasPendingRememberedRate);
    }

    [Fact]
    public void Quick_answers_raise_the_rate_step_by_step_up_to_the_setting()
    {
        var sender = new Sender(interval: 60);
        for (var previous = sender.Rate; previous < 40; previous = sender.Rate)
        {
            sender.Run(100);
            Assert.InRange(sender.Rate, previous, 1.11 * previous);
            Assert.True(sender.Now < 5000);
        }

        sender.Run(5000);

        Assert.Equal(40, sender.Rate);
        Assert.Equal(0, sender.Flow.TakeSummary().Pauses);
    }

    [Theory]
    [InlineData(200, 250)]
    [InlineData(40, 275)]
    [InlineData(20, 550)]
    public void A_busy_light_is_checked_every_ten_messages_but_at_most_four_times_a_second(double setting, double gap)
    {
        var sender = new Sender(setting);

        sender.Run(5000);

        Assert.All(sender.CheckGaps(), actual => Assert.InRange(actual, gap - 1, gap + 51));
    }

    [Fact]
    public void A_light_with_little_to_send_only_gets_keep_alives()
    {
        var sender = new Sender { ColorGap = 200 };

        sender.Run(10_000);

        Assert.All(sender.CheckGaps(), gap => Assert.InRange(gap, 1500, 1526));
    }

    [Fact]
    public void A_late_answer_shows_what_the_connection_carries()
    {
        var sender = new Sender();
        sender.Run(2000);
        sender.Carries = 10;

        sender.Run(2500);

        Assert.InRange(sender.Rate, 8.5, 9.5);
        Assert.Contains(sender.Log, line => line.Contains("carries about 10 messages/s", StringComparison.Ordinal));

        // Colours paused until everything sent before had arrived. After that, none waits longer than a moment.
        sender.LongestQueue = 0;
        sender.Run(2000);
        Assert.InRange(sender.LongestQueue, 0, 2);
    }

    [Fact]
    public void A_light_that_answers_slowly_but_keeps_up_is_not_slowed_down()
    {
        var sender = new Sender();
        sender.Run(2000);
        sender.AnswerTime = 200;

        sender.Run(10_000);

        Assert.Equal(40, sender.Rate);
        Assert.Equal(1, sender.Flow.TakeSummary().Pauses);
    }

    [Fact]
    public void Running_into_the_same_limit_again_makes_it_more_patient()
    {
        var sender = new Sender { Carries = 20 };

        sender.Run(90_000);

        var limits = sender.LogTimes("carries about").ToArray();
        var gaps = limits.Zip(limits.Skip(1), (a, b) => b - a).ToArray();
        Assert.True(gaps.Length > 4);
        Assert.InRange(gaps[0], 3000, 6000);
        Assert.InRange(gaps[1], 6000, 9000);
        Assert.All(gaps.Skip(2), gap => Assert.InRange(gap, 12_000, 15_000));
    }

    [Fact]
    public void One_missing_answer_costs_a_short_pause_and_a_little_speed()
    {
        var sender = new Sender();
        sender.Run(2000);
        sender.LoseAnswers(1);

        sender.Run(3000);

        Assert.Contains(sender.Log, line => line.Contains("missing; sending 34 messages/s", StringComparison.Ordinal));
        Assert.InRange(sender.LongestColorGap, 100, 700);
        Assert.Equal(40, sender.Rate);
    }

    [Fact]
    public void Without_answers_colours_go_on_after_a_while()
    {
        var sender = new Sender();
        sender.Run(2000);
        sender.LoseAnswers(int.MaxValue);

        sender.Run(2000);

        Assert.Equal(0.7 * 40, sender.Rate, 1);
        Assert.InRange(sender.LongestColorGap, 1200, 1300);
    }

    [Fact]
    public void A_quiet_light_that_answers_late_pauses_and_slows_down_but_keeps_a_third_of_its_rate()
    {
        var sender = new Sender { ColorGap = 200, AnswerTime = 160 };

        sender.Run(1700);

        Assert.Equal(0.85 * 40, sender.Rate, 1);
        Assert.Contains(sender.Log, line => line.Contains("pausing 136 ms", StringComparison.Ordinal));

        // After three answers, 160 ms is known to be normal for this light.
        sender.Run(30_000);
        Assert.Equal(40, sender.Rate);
        Assert.Equal(3, sender.Log.Count(line => line.Contains("pausing", StringComparison.Ordinal)));

        sender.AnswerTime = 600;
        sender.Run(30_000);
        Assert.Equal(0.35 * 40, sender.Rate, 1);
    }

    [Fact]
    public void A_light_that_never_answers_gets_fewer_messages_only_until_that_is_clear()
    {
        var sender = new Sender();
        sender.LoseAnswers(int.MaxValue);

        sender.Run(1000);
        Assert.Equal(10, sender.Rate);
        Assert.False(sender.Flow.NeverAnswers);

        sender.Run(1000);
        Assert.Equal(40, sender.Rate);
        Assert.True(sender.Flow.NeverAnswers);

        sender.Run(20_000);
        Assert.Equal(40, sender.Rate);
        Assert.InRange(sender.LongestColorGap, 0, 125);
        Assert.All(sender.CheckGaps(), gap => Assert.Equal(1500, gap, 50.0));
    }

    [Fact]
    public void A_light_known_never_to_answer_is_not_tried_out_again_until_it_does()
    {
        var sender = new Sender(neverAnswers: true);
        sender.LoseAnswers(1);

        sender.Run(2500);
        Assert.True(sender.Flow.NeverAnswers);
        Assert.InRange(sender.LongestColorGap, 0, 51);

        sender.Run(2500);
        Assert.False(sender.Flow.NeverAnswers);
        Assert.Contains(sender.CheckGaps(), gap => gap < 300);
    }

    [Fact]
    public void A_light_that_leaves_answers_out_is_no_longer_measured()
    {
        var sender = new Sender();
        for (var i = 0; i < 5; i++)
        {
            sender.Run(1000);
            sender.LoseAnswers(1);
        }

        sender.Run(3000);
        Assert.Contains(sender.Log, line => line.Contains("left out 5 of", StringComparison.Ordinal));

        Assert.Equal(40, sender.Rate);

        // It stays connected, but never waits for an answer again.
        var checks = sender.Checks.Count;
        sender.LongestColorGap = 0;
        sender.LoseAnswers(2);
        sender.Run(9000);
        Assert.InRange(sender.Checks.Count - checks, 5, 7);
        Assert.InRange(sender.LongestColorGap, 0, 100);
    }

    [Fact]
    public void Repeated_consecutive_lost_answers_restore_the_proven_rate_and_stop_measuring()
    {
        var sender = new Sender();
        for (var i = 0; i < 3; i++)
        {
            sender.Run(2000);
            sender.LoseAnswers(2);
        }

        sender.Run(3000);
        Assert.Contains(sender.Log, line => line.Contains("left out", StringComparison.Ordinal));
        Assert.Equal(40, sender.Rate);

        // Keep-alives continue every 1.5 s without further 1.2 s colour freezes.
        var checks = sender.Checks.Count;
        sender.LongestColorGap = 0;
        sender.LoseAnswers(int.MaxValue);
        sender.Run(9000);
        Assert.InRange(sender.Checks.Count - checks, 5, 7);
        Assert.All(sender.CheckGaps().Skip(checks), gap => Assert.InRange(gap, 1450, 1600));
        Assert.InRange(sender.LongestColorGap, 0, 100);
        Assert.Equal(40, sender.Rate);
    }

    [Fact]
    public void A_quiet_light_that_drops_answers_intermittently_restores_the_proven_rate_and_stops_pausing()
    {
        var sender = new Sender { ColorGap = 200 };
        for (var i = 0; i < 6; i++)
        {
            sender.Run(2000);
            sender.LoseAnswers(1);
            sender.Run(2000);
        }

        Assert.Contains(sender.Log, line => line.Contains("left out", StringComparison.Ordinal));
        Assert.Equal(40, sender.Rate);

        // Once judged unreliable, keep-alives stay on a 1.5 s cadence and colours do not freeze.
        var checks = sender.Checks.Count;
        sender.LongestColorGap = 0;
        sender.LoseAnswers(int.MaxValue);
        sender.Run(9000);
        Assert.InRange(sender.Checks.Count - checks, 5, 7);
        Assert.All(sender.CheckGaps().Skip(checks), gap => Assert.InRange(gap, 1450, 1600));
        Assert.InRange(sender.LongestColorGap, 0, 250);
        Assert.Equal(40, sender.Rate);
    }

    [Fact]
    public void A_slow_light_with_repeated_lost_answer_pairs_restores_its_measured_rate()
    {
        var sender = new Sender();
        sender.Run(2000);
        sender.Carries = 10;
        sender.Run(4000);

        var measuredRate = sender.Rate;
        Assert.InRange(measuredRate, 8.5, 9.5);

        for (var i = 0; i < 3; i++)
        {
            sender.LoseAnswers(2);
            sender.Run(5000);
        }

        Assert.Contains(sender.Log, line => line.Contains("left out", StringComparison.Ordinal));
        Assert.Equal(measuredRate, sender.Rate, 1);

        // Keep-alives continue at 1.5 s and colours stream at the measured rate without 1.2 s freezes.
        var checks = sender.Checks.Count;
        sender.LongestColorGap = 0;
        sender.LoseAnswers(int.MaxValue);
        sender.Run(9000);
        Assert.InRange(sender.Checks.Count - checks, 5, 7);
        Assert.All(sender.CheckGaps().Skip(checks), gap => Assert.InRange(gap, 1450, 1700));
        Assert.InRange(sender.LongestColorGap, 0, 300);
        Assert.Equal(measuredRate, sender.Rate, 1);
    }

    [Fact]
    public void A_new_connection_interval_starts_over()
    {
        var sender = new Sender(interval: 15);
        sender.Run(3000);
        Assert.Equal(40, sender.Rate);

        sender.Interval = 60;
        sender.AnswerTime = 120;
        sender.Run(50);
        Assert.InRange(sender.Rate, 16.5, 18.5);

        // An answer to a check from before may still be quick. It is forgotten after a while.
        sender.Run(25_000);
        Assert.Equal(40, sender.Rate);
        Assert.Equal(0, sender.Flow.TakeSummary().Pauses);
    }

    [Fact]
    public void A_changed_setting_applies_at_once()
    {
        var sender = new Sender();
        sender.Run(1000);

        sender.Setting = 100;
        sender.Run(50);
        Assert.Equal(100, sender.Rate);

        sender.Setting = 15;
        sender.Run(50);
        Assert.Equal(15, sender.Rate);
    }

    [Fact]
    public void A_changed_setting_does_not_lift_a_limit_of_the_connection()
    {
        var sender = new Sender { Carries = 10 };
        sender.Run(4000);

        sender.Setting = 100;
        sender.Run(200);

        Assert.InRange(sender.Rate, 8, 11);
    }

    [Fact]
    public void While_another_light_connects_quick_answers_allow_up_to_half_the_rate()
    {
        var sender = new Sender();
        sender.Run(2000);

        sender.Sibling = BleSibling.Connecting;
        sender.Run(300);
        Assert.InRange(sender.Rate, 4, 6);

        sender.Run(3000);
        Assert.Equal(20, sender.Rate);

        sender.Sibling = BleSibling.None;
        sender.Run(200);
        Assert.Equal(40, sender.Rate);
    }

    [Theory]
    [InlineData(BleSibling.Connecting, 80)]
    [InlineData(BleSibling.ConnectingAfterFailure, 30)]
    public void While_another_light_connects_slow_answers_or_a_failure_before_keep_the_rate_low(object sibling, double answerTime)
    {
        var sender = new Sender();
        sender.Run(2000);

        sender.Sibling = (BleSibling)sibling;
        sender.AnswerTime = answerTime;
        sender.Run(8000);
        Assert.Equal(4, sender.Rate);

        sender.Sibling = BleSibling.None;
        sender.Run(300);
        Assert.Equal(40, sender.Rate);
    }

    [Fact]
    public void Switching_directly_to_connecting_after_failure_drops_the_rate_at_once()
    {
        var sender = new Sender();
        sender.Run(2000);

        sender.Sibling = BleSibling.Connecting;
        sender.Run(3000);
        Assert.Equal(20, sender.Rate);

        // Immediately on the next slot, before any keep-alive answer arrives, the rate drops to 4.
        sender.Sibling = BleSibling.ConnectingAfterFailure;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(4, sender.Rate);

        sender.Run(1000);
        Assert.Equal(4, sender.Rate);

        // Returning to Connecting starts ramping from 4 again rather than jumping back to 20.
        sender.Sibling = BleSibling.Connecting;
        sender.Flow.Next(TimeSpan.FromMilliseconds(sender.Now), sender.Setting, sender.Interval, sender.Sibling);
        Assert.Equal(4, sender.Rate);
        sender.Run(300);
        Assert.InRange(sender.Rate, 4, 6);
        sender.Run(3000);
        Assert.Equal(20, sender.Rate);

        sender.Sibling = BleSibling.None;
        sender.Run(200);
        Assert.Equal(40, sender.Rate);
    }

    [Fact]
    public void A_setting_below_the_sibling_rate_stays_at_its_lower_rate_after_failure()
    {
        var sender = new Sender(setting: 2);
        sender.Run(2000);
        Assert.Equal(2, sender.Rate);

        sender.Sibling = BleSibling.ConnectingAfterFailure;
        sender.Run(2000);
        Assert.Equal(2, sender.Rate);
    }

    [Fact]
    public void Lost_answers_while_another_light_connects_do_not_count_against_the_light()
    {
        var sender = new Sender();
        sender.Run(2000);

        sender.Sibling = BleSibling.Connecting;
        sender.LoseAnswers(3);
        sender.Run(6000);
        sender.Sibling = BleSibling.None;
        sender.Run(300);

        Assert.Equal(40, sender.Rate);
    }

    [Theory]
    [InlineData(double.PositiveInfinity, 0, 0)]
    [InlineData(3, 0, 0)]
    [InlineData(double.PositiveInfinity, int.MaxValue, 0)]
    [InlineData(double.PositiveInfinity, int.MaxValue, 400)]
    [InlineData(20, 0, 300)]
    public void The_light_hears_from_the_sender_every_one_and_a_half_seconds(double carries, int lost, double colorGap)
    {
        var sender = new Sender();
        sender.Run(2000);
        sender.Carries = carries;
        sender.ColorGap = colorGap;
        sender.LoseAnswers(lost);

        sender.Run(20_000);

        // One slot of the lowest rate may come in between.
        Assert.All(sender.CheckGaps(), gap => Assert.InRange(gap, 0, 1750));
    }

    [Fact]
    public void An_overdue_answer_is_noticed_between_two_slots()
    {
        // One slot every 125 ms. An answer is overdue after 100 ms here.
        var sender = new Sender(setting: 8, interval: 15);
        sender.Run(4000);
        sender.LoseAnswers(int.MaxValue);
        sender.Run(2000);

        Assert.Equal(100, sender.CheckGaps().Min(), 1.0);
    }

    [Fact]
    public void The_summary_covers_the_time_since_the_previous_one()
    {
        var sender = new Sender();
        sender.Run(3000);
        var first = sender.Flow.TakeSummary();
        sender.LoseAnswers(1);
        sender.Run(3000);
        var second = sender.Flow.TakeSummary();

        Assert.All(first.AnswerTimes, time => Assert.Equal(30, time, 1.0));
        Assert.Equal(0, first.Pauses);

        // One answer is lost, and the last one may still be on its way.
        Assert.Equal(sender.Checks.Count, first.Checks + second.Checks);
        Assert.InRange(first.Checks + second.Checks - first.AnswerTimes.Length - second.AnswerTimes.Length, 1, 2);
        Assert.Equal(1, second.Pauses);
        Assert.InRange(second.PausedMs, 50, 700);
    }

    [Fact]
    public void A_quiet_light_whose_link_was_already_measured_slow_still_slows_down_on_timeouts()
    {
        // Measured on real H6008 (E14F): setting 20, MaxFps 10 (ColorGap 100 ms), 60 ms interval,
        // busy measurement drops rate to ~5.4/s, then quiet timeouts occurred. SlowQuietLight used to
        // floor at 0.35 * 20 = 7/s and got stuck at 5.4/s across 6 consecutive timeouts.
        var sender = new Sender(setting: 20, interval: 60) { AnswerTime = 70, ColorGap = 100 };
        sender.Run(2500);
        sender.Carries = 6;
        sender.Run(4000);
        var measuredRate = sender.Rate;
        Assert.InRange(measuredRate, 4.5, 6.5);

        sender.LoseAnswers(int.MaxValue);
        sender.Run(5000);

        Assert.True(sender.Rate < measuredRate - 0.5, $"Expected rate to drop below {measuredRate:0.0}, stayed at {sender.Rate:0.0}.");
    }

    [Fact]
    public void A_single_stall_during_measurement_does_not_replace_the_normal_answer_time()
    {
        // Measured on real DreamView T1 (H6199) and Flow Pro (H6054): 60 ms interval, normal ~66 ms,
        // then a brief radio stall bunched opening & closing replies together (or gave a single 400 ms spike)
        // and FinishMeasuring overwrote NormalAnswer to 150-419 ms.
        var sender = new Sender(setting: 20, interval: 60) { AnswerTime = 70 };
        sender.Run(3000);
        Assert.InRange(sender.Flow.TakeSummary().NormalAnswer, 60, 80);

        // Wait until just before the next busy check, then stall delivery for 500 ms so both opening
        // and closing answers arrive bunched together right as measurement finishes.
        sender.StallAnswers(700);
        sender.Run(710);

        Assert.InRange(sender.Flow.TakeSummary().NormalAnswer, 60, 100);
    }

    [Fact]
    public void A_link_that_stays_silent_holds_colours_until_an_answer_returns()
    {
        var sender = new Sender(setting: 20, interval: 60) { AnswerTime = 70, ColorGap = 100 };
        sender.Run(2500);
        sender.LoseAnswers(int.MaxValue);

        // Two consecutive timeouts (~3 s) confirm silence; colours stop going out while keep-alives continue.
        sender.Run(4000);
        var checksBefore = sender.Checks.Count;
        var longestBefore = sender.LongestColorGap;
        sender.LongestColorGap = 0;
        sender.Run(4500);

        Assert.True(sender.Checks.Count - checksBefore >= 2);
        Assert.Equal(0, sender.LongestColorGap);
        Assert.True(longestBefore > 0);

        // Once an answer comes back, colours resume straight away.
        sender.LoseAnswers(0);
        sender.Run(2000);
        Assert.True(sender.LongestColorGap > 0);
    }

    [Fact]
    public void The_summary_counts_an_ongoing_pause_up_to_now()
    {
        var sender = new Sender(setting: 40, interval: 15) { AnswerTime = 30 };
        sender.Run(2000);
        sender.Flow.TakeSummary(TimeSpan.FromMilliseconds(sender.Now));

        sender.LoseAnswers(1);
        sender.Run(800);

        var midPause = sender.Flow.TakeSummary(TimeSpan.FromMilliseconds(sender.Now));
        Assert.Equal(1, midPause.Pauses);
        Assert.True(midPause.PausedMs >= 300, $"Expected ongoing pause time to be counted, got {midPause.PausedMs:0} ms.");
    }

    /// <summary>
    /// Sends to a simulated light the way <see cref="BleLightOutput"/> does. Messages arrive one after another at the speed
    /// the connection carries, and the light answers every check some time after it arrived. Times are in milliseconds.
    /// </summary>
    private sealed class Sender
    {
        private readonly Queue<double> _answers = new();
        private readonly List<(double At, string Line)> _log = [];
        private double _nextSlot;
        private double _nextColor;
        private double _lastArrival;
        private double? _lastColor;
        private int _answersToLose;
        private double _stallUntil;
        private bool _waiting;

        public Sender(double setting = 40, double? interval = null, bool neverAnswers = false, double? initialRate = null, double? initialRateIntervalMs = null)
        {
            Setting = setting;
            Interval = interval;
            Flow = new BleFlowController(TimeSpan.Zero, setting, interval, neverAnswers: neverAnswers, trace: line => _log.Add((Now, line)), initialRate: initialRate, initialRateIntervalMs: initialRateIntervalMs);
        }

        public BleFlowController Flow { get; }

        public double Now { get; private set; }

        public double Rate => Flow.Rate;

        public double Setting { get; set; }

        public double? Interval { get; set; }

        public BleSibling Sibling { get; set; }

        /// <summary>Messages per second the connection carries.</summary>
        public double Carries { get; set; } = double.PositiveInfinity;

        public double AnswerTime { get; set; } = 30;

        /// <summary>Time between new colours; 0 for as many as possible.</summary>
        public double ColorGap { get; set; }

        public List<(double At, bool IsKeepAlive)> Checks { get; } = [];

        public double LongestColorGap { get; set; }

        /// <summary>Most messages that waited for the connection when a new one was sent.</summary>
        public double LongestQueue { get; set; }

        public IEnumerable<string> Log => _log.Select(entry => entry.Line);

        public IEnumerable<double> LogTimes(string text) =>
            _log.Where(entry => entry.Line.Contains(text, StringComparison.Ordinal)).Select(entry => entry.At);

        public double[] CheckGaps() => [.. Checks.Zip(Checks.Skip(1), (a, b) => b.At - a.At)];

        public void LoseAnswers(int count) => _answersToLose = count;

        public void StallAnswers(double ms) => _stallUntil = Now + ms;

        public void Run(double ms)
        {
            var end = Now + ms;
            for (var steps = 0; ; steps++)
            {
                Assert.True(steps < 100_000, $"Stuck at {Now} ms.");
                var wake = _waiting ? _nextSlot : Flow.WakeAt(At(_nextSlot)).TotalMilliseconds;
                if (_answers.TryPeek(out var answer) && answer <= Math.Min(wake, end))
                {
                    _answers.Dequeue();
                    Now = Math.Max(Now, answer);
                    Flow.Answered(At(Now));
                    if (_waiting)
                    {
                        (_waiting, _nextSlot) = (false, Now);
                    }
                }
                else if (wake > end)
                {
                    Now = end;
                    return;
                }
                else
                {
                    Now = Math.Max(Now, wake);
                    _waiting = false;
                    Act(Flow.Next(At(Now), Setting, Interval, Sibling));
                }
            }
        }

        private static TimeSpan At(double ms) => TimeSpan.FromTicks((long)Math.Ceiling(ms * TimeSpan.TicksPerMillisecond));

        private void Act(BleFlowStep step)
        {
            switch (step.Action)
            {
                case BleFlowAction.Wait:
                    (_waiting, _nextSlot) = (true, step.Until.TotalMilliseconds);
                    break;

                case BleFlowAction.SendCheck:
                    Checks.Add((Now, step.IsKeepAlive));
                    var arrival = Send(step.TakesSlot);
                    if (_answersToLose > 0)
                    {
                        _answersToLose--;
                    }
                    else
                    {
                        var answerAt = Math.Max(arrival + AnswerTime, _stallUntil);
                        _answers.Enqueue(answerAt);
                    }

                    break;

                case BleFlowAction.SendColors when Now + 0.001 < _nextColor:
                    _nextSlot = Math.Min(Math.Min(_nextColor, Flow.KeepAliveDue.TotalMilliseconds), Now + 250);
                    break;

                default:
                    LongestColorGap = Math.Max(LongestColorGap, Now - (_lastColor ?? Now));
                    _lastColor = Now;
                    _nextColor = Now + ColorGap;
                    Send(takesSlot: true);
                    break;
            }
        }

        private double Send(bool takesSlot)
        {
            Flow.MessageSent();
            _nextSlot = Now + (takesSlot ? 1000 / Rate : 2);
            LongestQueue = Math.Max(LongestQueue, (_lastArrival - Now) * Carries / 1000);
            return _lastArrival = Math.Max(Now, _lastArrival) + (1000 / Carries);
        }
    }
}

using Sparkie.Core.Ble;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

/// <summary>The log lines that show how a Bluetooth light is doing.</summary>
public sealed class BleSessionStatsTests
{
    [Fact]
    public void The_summary_tells_what_happened_since_the_last_one()
    {
        var stats = new BleSessionStats(Seconds(1));
        for (var i = 0; i < 350; i++)
        {
            stats.Sent(TimeSpan.FromMilliseconds(i == 7 ? 12.4 : 0.1));
        }

        stats.Woke(TimeSpan.FromMilliseconds(-3));
        stats.Woke(TimeSpan.FromMilliseconds(6));
        stats.Woke(TimeSpan.FromMilliseconds(2));
        stats.OtherReply((0x33, 0x05));
        stats.OtherReply((0x33, 0x05));

        Assert.False(stats.IsSummaryDue(Seconds(10.9)));
        Assert.True(stats.IsSummaryDue(Seconds(11)));
        Assert.Equal(
            "Last 10 s: 35.0 messages/s (limit 38, setting 40); 3 of 4 AA 01 answered in 15 to 140 ms, mostly 21 (normal 15); "
            + "1 pauses, 85 ms in total; at most 6 ms late, slowest write 12 ms; other replies: 33 05 x2.",
            stats.Summarize(Seconds(11), new BleFlowSummary(38, 4, [21, 140, 15], 15, 1, 85), 40));

        // The next one starts from zero, and leaves out what it has nothing to tell about.
        Assert.False(stats.IsSummaryDue(Seconds(20.9)));
        Assert.Equal(
            "Last 10 s: 0.0 messages/s (limit 38, setting 40); 0 of 6 AA 01 answered; 0 pauses, 0 ms in total; at most 0 ms late, slowest write 0 ms.",
            stats.Summarize(Seconds(21), new BleFlowSummary(38, 6, [], 15, 0, 0), 40));
    }

    [Fact]
    public void A_drop_is_described_with_everything_that_may_explain_it()
    {
        var stats = new BleSessionStats(Seconds(0));
        var flow = new BleFlowController(Seconds(0), 40, 60);
        flow.Next(Seconds(1.5), 40, 60);
        flow.Answered(Seconds(1.6));
        flow.Next(Seconds(3), 40, 60);
        for (var i = 0; i < 80; i++)
        {
            stats.Sent(TimeSpan.Zero);
        }

        Assert.Equal(
            "Connection lost after 4 s (connection lost). Last answer 2.4 s before, 1 AA 01 unanswered since; 20 messages/s, "
            + "connection interval 60 ms, link timeout 2 s; another light was connecting.",
            stats.DescribeLoss(Seconds(4), flow, new Link(60, 2000, "connection lost"), siblingConnecting: true));
    }

    [Theory]
    [InlineData(59, "59 s")]
    [InlineData(754, "12 min 34 s")]
    [InlineData(7260, "2 h 1 min")]
    public void A_drop_is_described_without_what_is_unknown(double seconds, string time)
    {
        var stats = new BleSessionStats(Seconds(0));
        var flow = new BleFlowController(Seconds(0), 40, null);

        Assert.Equal(
            $"Connection lost after {time}. It answered none of 0 AA 01; 0 messages/s.",
            stats.DescribeLoss(Seconds(seconds), flow, new Link(null, null, null), siblingConnecting: false));
    }

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    private sealed class Link(double? interval, double? timeout, string? reason) : BleLinkStubBase, IBleLink
    {
        public override double? ConnectionIntervalMs => interval;

        public double? LinkTimeoutMs => timeout;

        public string? DisconnectReason => reason;
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Sparkie.Core.Ble;

/// <summary>Counts what happens on one Bluetooth connection: for the debug log, and for the line that explains a drop.</summary>
internal sealed class BleSessionStats(TimeSpan now)
{
    private static readonly TimeSpan SummaryInterval = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<(byte Head, byte Command), int> _otherReplies = new();
    private readonly TimeSpan _started = now;
    private TimeSpan _previousStart = now;
    private TimeSpan _start = now;
    private int _previousMessages;
    private int _messages;
    private TimeSpan _latest;
    private TimeSpan _slowestWrite;

    /// <summary>A message was handed to Windows, which took this long.</summary>
    public void Sent(TimeSpan took)
    {
        _messages++;
        _slowestWrite = took > _slowestWrite ? took : _slowestWrite;
    }

    /// <summary>The session woke up this long after its slot was due.</summary>
    public void Woke(TimeSpan late) => _latest = late > _latest ? late : _latest;

    /// <summary>The light sent something other than an answer to AA 01. Called by the thread that delivers notifications.</summary>
    public void OtherReply((byte Head, byte Command) kind) => _otherReplies.AddOrUpdate(kind, 1, static (_, count) => count + 1);

    public bool IsSummaryDue(TimeSpan now) => now - _start >= SummaryInterval;

    /// <summary>Describes the time since the last summary in one line and starts over.</summary>
    /// <param name="setting">The light's "messages per second" setting.</param>
    public string Summarize(TimeSpan now, BleFlowSummary flow, double setting)
    {
        var seconds = (now - _start).TotalSeconds;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Last {seconds:0} s: {_messages / seconds:0.0} messages/s (limit {flow.Rate:0}, setting {setting:0}); ");
        text.Append(CultureInfo.InvariantCulture, $"{flow.AnswerTimes.Length} of {flow.Checks} AA 01 answered");
        if (flow.AnswerTimes is { Length: > 0 } times)
        {
            Array.Sort(times);
            text.Append(CultureInfo.InvariantCulture, $" in {times[0]:0} to {times[^1]:0} ms, mostly {times[times.Length / 2]:0} (normal {flow.NormalAnswer:0})");
        }

        text.Append(CultureInfo.InvariantCulture, $"; {flow.Pauses} pauses, {flow.PausedMs:0} ms in total; ");
        text.Append(CultureInfo.InvariantCulture, $"at most {_latest.TotalMilliseconds:0} ms late, slowest write {_slowestWrite.TotalMilliseconds:0} ms");
        var separator = "; other replies: ";
        foreach (var (kind, _) in _otherReplies)
        {
            if (_otherReplies.TryRemove(kind, out var count))
            {
                text.Append(CultureInfo.InvariantCulture, $"{separator}{kind.Head:X2} {kind.Command:X2} x{count}");
                separator = ", ";
            }
        }

        (_previousStart, _start, _previousMessages, _messages) = (_start, now, _messages, 0);
        _latest = _slowestWrite = TimeSpan.Zero;
        return text.Append('.').ToString();
    }

    /// <summary>Describes a lost connection in one line.</summary>
    public string DescribeLoss(TimeSpan now, BleFlowController flow, IBleLink link, bool siblingConnecting)
    {
        var text = new StringBuilder("Connection lost after ").Append(Describe(now - _started));
        if (link.DisconnectReason is { } reason)
        {
            text.Append(CultureInfo.InvariantCulture, $" ({reason})");
        }

        var (lastAnswer, unanswered) = flow.LastAnswer;
        text.Append(lastAnswer is { } answered
            ? string.Create(CultureInfo.InvariantCulture, $". Last answer {(now - answered).TotalSeconds:0.0} s before, {unanswered} AA 01 unanswered since")
            : string.Create(CultureInfo.InvariantCulture, $". It answered none of {unanswered} AA 01"));
        var seconds = (now - _previousStart).TotalSeconds;
        text.Append(CultureInfo.InvariantCulture, $"; {(seconds > 0 ? (_previousMessages + _messages) / seconds : 0):0} messages/s");
        if (link.ConnectionIntervalMs is { } interval)
        {
            text.Append(CultureInfo.InvariantCulture, $", connection interval {interval:0.##} ms");
        }

        if (link.LinkTimeoutMs is { } timeout)
        {
            text.Append(CultureInfo.InvariantCulture, $", link timeout {timeout / 1000:0.##} s");
        }

        return text.Append(siblingConnecting ? "; another light was connecting." : ".").ToString();
    }

    private static string Describe(TimeSpan time) =>
        time.TotalMinutes < 1 ? $"{time.Seconds} s"
        : time.TotalHours < 1 ? $"{time.Minutes} min {time.Seconds} s"
        : $"{(int)time.TotalHours} h {time.Minutes} min";
}

using System.Globalization;

namespace Sparkie.Core.Capture;

/// <summary>
/// Chooses which queued picture a tick takes from the GPU: the newest one that is finished.
/// <para>
/// The picture queued in this tick gets a moment to finish. Otherwise lights would always show the one from the tick
/// before, which is 33 ms old at 30 fps. While something else keeps the GPU so busy that this isn't enough, waiting
/// would only make that older picture later still. So after a few times in vain it stops waiting, and tries again about
/// once a second.
/// </para>
/// It also counts how old the pictures are, for the debug log.
/// </summary>
/// <param name="sleep">Lets about a millisecond pass.</param>
internal sealed class DxgiReadback(TimeProvider? time = null, Action? sleep = null)
{
    private const double LongestWaitMs = 12;
    private const int MostInVain = 3;
    private const int PicturesUntilNextTry = 30;
    private static readonly TimeSpan SummaryInterval = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action _sleep = sleep ?? (static () => Thread.Sleep(1));
    private int _inVainInARow;
    private int _notWaited;

    // For the log only.
    private long _summaryStart = (time ?? TimeProvider.System).GetTimestamp();
    private int _pictures;
    private double _totalAgeMs;
    private double _oldestMs;
    private int _waits;
    private int _inVain;

    /// <summary>Returns the picture for this tick, or null if none is finished.</summary>
    /// <param name="queued">Whether this tick queued a picture.</param>
    /// <param name="frameTimeMs">Time from one tick to the next. At most a third of it is spent waiting.</param>
    /// <param name="tryRead">Reads the newest (true) or the oldest (false) queued picture; null if it isn't finished.</param>
    public ScreenFrame? Read(bool queued, int frameTimeMs, Func<bool, ScreenFrame?> tryRead)
    {
        if (queued && IsWorthWaiting())
        {
            _waits++;
            var longest = Math.Min(LongestWaitMs, frameTimeMs / 3.0);
            var start = _time.GetTimestamp();
            do
            {
                if (tryRead(true) is { } newest)
                {
                    _inVainInARow = 0;
                    return newest;
                }

                _sleep();
            }
            while (_time.GetElapsedTime(start).TotalMilliseconds < longest);

            _inVain++;
            _inVainInARow++;
        }

        return tryRead(true) ?? tryRead(false);
    }

    /// <summary>Counts a picture that goes to the lights.</summary>
    /// <param name="queuedAt">Timestamp of when it was taken from the screen.</param>
    public void Delivered(long queuedAt)
    {
        var age = _time.GetElapsedTime(queuedAt).TotalMilliseconds;
        _pictures++;
        _totalAgeMs += age;
        _oldestMs = Math.Max(_oldestMs, age);
    }

    /// <summary>One line about the last 10 s or, if the screen stood still, more. Null in between.</summary>
    public string? TakeSummary()
    {
        var elapsed = _time.GetElapsedTime(_summaryStart);
        if (elapsed < SummaryInterval || _pictures == 0)
        {
            return null;
        }

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Last {elapsed.TotalSeconds:0} s: {_pictures} pictures, {_totalAgeMs / _pictures:0.0} ms old on average and {_oldestMs:0} ms at most; {_inVain} of {_waits} waits for the GPU were too short.");
        _summaryStart = _time.GetTimestamp();
        _pictures = _waits = _inVain = 0;
        _totalAgeMs = _oldestMs = 0;
        return summary;
    }

    private bool IsWorthWaiting()
    {
        if (_inVainInARow >= MostInVain && ++_notWaited < PicturesUntilNextTry)
        {
            return false;
        }

        _notWaited = 0;
        return true;
    }
}

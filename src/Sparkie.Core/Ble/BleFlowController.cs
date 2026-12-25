namespace Sparkie.Core.Ble;

/// <summary>What a Bluetooth session does with its next slot.</summary>
internal enum BleFlowAction
{
    /// <summary>Send the newest colours.</summary>
    SendColors,

    /// <summary>Send AA 01.</summary>
    SendCheck,

    /// <summary>Send nothing until <see cref="BleFlowStep.Until"/> or the light's next answer.</summary>
    Wait,
}

/// <param name="IsKeepAlive">For a check: it was due anyway to keep the connection alive.</param>
/// <param name="TakesSlot">False for a check that colours may follow at once. Slots are so far apart then that skipping one would show.</param>
internal readonly record struct BleFlowStep(BleFlowAction Action, TimeSpan Until = default, bool IsKeepAlive = false, bool TakesSlot = true);

/// <summary>What happened over a while, for the debug log. Times are in milliseconds.</summary>
/// <param name="Rate">Messages per second allowed at the end.</param>
/// <param name="AnswerTimes">How long each answer to AA 01 took.</param>
/// <param name="Pauses">How often colours had to wait for an answer.</param>
internal readonly record struct BleFlowSummary(double Rate, int Checks, double[] AnswerTimes, double NormalAnswer, int Pauses, double PausedMs);

/// <summary>Whether another light is connecting. That needs room on the radio, so connected lights hold back.</summary>
internal enum BleSibling
{
    None,

    /// <summary>Connected lights may send more again while their answers stay quick.</summary>
    Connecting,

    /// <summary>The previous attempt failed, so this one gets all the room there is.</summary>
    ConnectingAfterFailure,
}

/// <summary>Times that tests shorten.</summary>
internal sealed record BleFlowTimes
{
    /// <summary>Longest time between two AA 01. Lights drop the connection without them.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>A quiet light answering later than this gets a pause and fewer messages.</summary>
    public TimeSpan SlowAnswer { get; init; } = TimeSpan.FromMilliseconds(120);

    /// <summary>A quiet light answering faster than this gets its messages back.</summary>
    public TimeSpan FastAnswer { get; init; } = TimeSpan.FromMilliseconds(70);

    /// <summary>A quiet light gets no colours while an answer is overdue by this much.</summary>
    public TimeSpan Overdue { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>An answer that took this long isn't coming any more.</summary>
    public TimeSpan Lost { get; init; } = TimeSpan.FromMilliseconds(1200);
}

/// <summary>
/// Finds the speed one Bluetooth light can really take. Windows accepts messages faster than the radio delivers them, and
/// a colour that waits in that queue is old by the time it arrives. AA 01 shows the queue: a light handles messages in
/// order, so its answer comes once everything sent before has arrived.
/// <para>
/// A busy light is checked a few times a second. While its answers take their normal time, the rate may rise. When an
/// answer is late, colours pause and a closing check goes out: the messages between both checks, divided by the time
/// between both answers, is the speed the link carries, however slowly the light answers. The queue is empty by then, so
/// the newest colours follow at once.
/// </para>
/// A light with little to send keeps fixed limits, because a handful of messages says nothing about speed.
/// Called by the session and by the thread that delivers notifications. Times are measured from the session's start.
/// </summary>
internal sealed class BleFlowController
{
    private const double MinRate = 3;

    /// <summary>Messages since the last check that make a light busy, and enough of them to check again.</summary>
    private const int BusyMessages = 10;

    private const double BusyCheckMs = 250;

    /// <summary>A rate counts as tested once this share of it was used.</summary>
    private const double TestedShare = 0.7;

    private const double Raise = 1.1;

    /// <summary>Share of the measured speed that is used, so a queue can empty again.</summary>
    private const double SafeShare = 0.9;

    /// <summary>The fastest answer counts as normal for this long, up to twice as long.</summary>
    private const double RememberFastestMs = 10_000;

    private const double FirstRetryMs = 3000;
    private const double LongestRetryMs = 12000;

    /// <summary>The rate never falls below this share of the setting because of a quiet light's late answers.</summary>
    private const double QuietFloor = 0.35;

    /// <summary>Rate at which a connected light starts out when another light begins to connect.</summary>
    private const double SiblingRate = 4;

    private const double SiblingRaise = 1.5;

    /// <summary>Messages between two checks while another light connects.</summary>
    private const int SiblingMessages = 2;

    /// <summary>Rate while the very first answer is overdue: slow enough for a weak link, but no standstill for a light that never answers.</summary>
    private const double FirstAnswerRate = 10;

    /// <summary>Missing answers that make a light unreliable, if they are also a tenth of all.</summary>
    private const int MostMissing = 5;

    /// <summary>How long after session start a remembered rate waits for Windows' transient connect interval to settle.</summary>
    private const double PendingRememberedRateWindowMs = 5_000;

    private readonly Lock _gate = new();
    private readonly BleFlowTimes _times;
    private readonly Action<string>? _trace;
    private readonly Queue<Check> _unanswered = new(4);

    private double _setting;
    private double _reportedInterval;
    private double _rate;
    private double _proven;
    private double? _pendingRememberedRate;
    private double _pendingRememberedInterval;
    private double _pendingRememberedExpiresAt;
    private double _fastest = double.PositiveInfinity;
    private double _fastestBefore = double.PositiveInfinity;
    private double _fastestSince;
    private int _messages;
    private int _checks;
    private int _answers;
    private int _matched;
    private double _lastCheckAt;
    private int _lastCheckMessages;
    private CheckKind _lastCheckKind;
    private Reliability _reliability;
    private bool _firstAnswerOverdue;
    private Mark _lastTested;
    private Mark _lastAnswer;
    private double _pausedUntil;
    private BleSibling _sibling;
    private double _siblingRate;
    private double _raiseAt;
    private double _retryMs = FirstRetryMs;
    private double _lastLimit;
    private bool _measuring;
    private double _measuringSince;
    private (double At, Check Check)? _openingAnswer;
    private double _answerLostAt = double.PositiveInfinity;
    private int _consecutiveTimeouts;
    private string? _message;

    // For the log only.
    private readonly List<double> _answerTimes = [];
    private int _countedChecks;
    private int _checksSinceAnswer;
    private double? _answeredAt;
    private int _pauses;
    private double _pausedMs;
    private double? _pausedSince;

    /// <param name="now">When the session starts streaming.</param>
    /// <param name="setting">The light's "messages per second" setting.</param>
    /// <param name="intervalMs">The connection interval Windows reports, if known.</param>
    /// <param name="neverAnswers"><see cref="NeverAnswers"/> of the light's previous connection.</param>
    /// <param name="trace">Gets a line for the debug log whenever something notable happens.</param>
    /// <param name="initialRate">Optional remembered safe rate from a prior session.</param>
    /// <param name="initialRateIntervalMs">Optional connection interval (ms) at which <paramref name="initialRate"/> was learnt.</param>
    public BleFlowController(
        TimeSpan now,
        double setting,
        double? intervalMs,
        BleFlowTimes? times = null,
        bool neverAnswers = false,
        Action<string>? trace = null,
        double? initialRate = null,
        double? initialRateIntervalMs = null)
    {
        _times = times ?? new BleFlowTimes();
        _reliability = neverAnswers ? Reliability.NoAnswer : Reliability.Unknown;
        _trace = trace;
        _setting = Math.Clamp(setting, 1, 200);
        _reportedInterval = intervalMs is > 0 ? intervalMs.Value : 0;
        var cap = Math.Min(_setting, IntervalCap);
        _lastCheckAt = now.TotalMilliseconds;
        _lastTested = _lastAnswer = new Mark(_lastCheckAt, 0);

        if (initialRate is > 0)
        {
            var expectedInterval = initialRateIntervalMs is > 0 ? initialRateIntervalMs.Value : 0;
            if (initialRateIntervalMs is null || Math.Abs(_reportedInterval - expectedInterval) <= 0.5)
            {
                _rate = _proven = Math.Clamp(initialRate.Value, LowestRate, cap);
            }
            else
            {
                _rate = _proven = cap;
                _pendingRememberedRate = initialRate.Value;
                _pendingRememberedInterval = expectedInterval;
                _pendingRememberedExpiresAt = _lastCheckAt + PendingRememberedRateWindowMs;
            }
        }
        else
        {
            _rate = _proven = cap;
        }
    }

    /// <summary>How the light answers AA 01.</summary>
    private enum Reliability
    {
        Unknown,

        /// <summary>Good enough to measure its speed.</summary>
        Good,

        /// <summary>It leaves some answers out: it only gets the AA 01 that keep the connection alive, and never waits for an answer.</summary>
        Poor,

        /// <summary>No answer yet, although there was time and reason to.</summary>
        NoAnswer,
    }

    private enum CheckKind
    {
        /// <summary>Few messages went before it.</summary>
        Quiet,

        /// <summary>Enough messages went before it to say something about speed.</summary>
        Busy,

        /// <summary>Ends a measurement; no colours follow until it is answered.</summary>
        Closing,

        /// <summary>Sent while another light was connecting, so it says nothing about this light's own speed.</summary>
        Shared,
    }

    /// <summary>Messages per second to send now.</summary>
    public double Rate
    {
        get
        {
            lock (_gate)
            {
                var rate = _firstAnswerOverdue ? Math.Min(_rate, FirstAnswerRate) : _rate;
                return _sibling == BleSibling.None ? rate : Math.Min(rate, _siblingRate);
            }
        }
    }

    /// <summary>The light doesn't answer AA 01. Its next connection needn't find that out again.</summary>
    public bool NeverAnswers
    {
        get
        {
            lock (_gate)
            {
                return _reliability == Reliability.NoAnswer;
            }
        }
    }

    /// <summary><see cref="Rate"/> without the limits that only last a moment.</summary>
    public double FullRate
    {
        get
        {
            lock (_gate)
            {
                return _rate;
            }
        }
    }

    /// <summary>A remembered rate from the prior session is still waiting for the connection interval to settle.</summary>
    public bool HasPendingRememberedRate
    {
        get
        {
            lock (_gate)
            {
                return _pendingRememberedRate.HasValue;
            }
        }
    }

    /// <summary>
    /// When to call <see cref="Next"/>: at the slot, or earlier if an answer is overdue before that. The sooner a queue
    /// is noticed, the shorter it stays.
    /// </summary>
    public TimeSpan WakeAt(TimeSpan slot)
    {
        lock (_gate)
        {
            if (!_measuring && _matched > 0 && _sibling == BleSibling.None && _unanswered.TryPeek(out var oldest) && oldest.Kind == CheckKind.Busy)
            {
                var overdue = RoundUp(oldest.SentAt + Late);
                return overdue < slot ? overdue : slot;
            }

            return slot;
        }
    }

    /// <summary>When the next AA 01 is due to keep the connection alive.</summary>
    public TimeSpan KeepAliveDue
    {
        get
        {
            lock (_gate)
            {
                return RoundUp(_lastCheckAt) + _times.KeepAlive;
            }
        }
    }

    /// <summary>When the light last answered, and how many AA 01 it got since.</summary>
    public (TimeSpan? At, int Unanswered) LastAnswer
    {
        get
        {
            lock (_gate)
            {
                return (_answeredAt is { } at ? TimeSpan.FromMilliseconds(at) : null, _checksSinceAnswer);
            }
        }
    }

    /// <summary>Enough was sent since the last check to say something about speed.</summary>
    private bool IsBusy => _reliability != Reliability.Poor && _messages - _lastCheckMessages >= BusyMessages;

    /// <summary>A careful rate for the connection interval, used until the light's answers show what the link carries.</summary>
    private double IntervalCap => _reportedInterval > 0 ? Math.Max(5, 1000 / Math.Max(_reportedInterval, 10)) : double.PositiveInfinity;

    private double LowestRate => Math.Min(MinRate, _setting);

    /// <summary>Time between two chances to exchange messages: reported, else judged by the fastest answer.</summary>
    private double Interval => _reportedInterval > 0 ? _reportedInterval : double.IsFinite(FastestAnswer) ? Math.Clamp(FastestAnswer, 10, 60) : 40;

    /// <summary>How long an answer takes when nothing waits in the queue.</summary>
    private double NormalAnswer => double.IsFinite(FastestAnswer) ? FastestAnswer : 2 * Interval;

    /// <summary>The fastest answer lately; infinite before the first one.</summary>
    private double FastestAnswer => Math.Min(_fastest, _fastestBefore);

    /// <summary>Answers up to this fast mean that no messages pile up.</summary>
    private double Healthy => Math.Max(70, NormalAnswer + (1.25 * Interval) + 10);

    /// <summary>Answers up to this fast leave enough room for another light to connect.</summary>
    private double Quick => Math.Max(40, NormalAnswer + (0.25 * Interval) + 10);

    /// <summary>A busy light that hasn't answered by now has a queue.</summary>
    private double Late => Math.Clamp(NormalAnswer + (2 * Interval) + 15, 100, 400);

    /// <summary>A quiet light gets no colours while an answer is overdue by this much.</summary>
    private double Overdue => _matched < 3 ? _times.Overdue.TotalMilliseconds : Math.Max(_times.Overdue.TotalMilliseconds, Late);

    /// <summary>Decides what to do with the slot that is due now.</summary>
    public BleFlowStep Next(TimeSpan now, double setting, double? intervalMs, BleSibling sibling = BleSibling.None)
    {
        BleFlowStep step;
        string? message;
        lock (_gate)
        {
            Apply(now.TotalMilliseconds, setting, intervalMs);
            if (_sibling == BleSibling.None || sibling == BleSibling.ConnectingAfterFailure)
            {
                _siblingRate = SiblingRate;
            }

            _sibling = sibling;
            step = Decide(now.TotalMilliseconds);
            CountPause(now.TotalMilliseconds, step.Action);
            (message, _message) = (_message, null);
        }

        if (message is not null)
        {
            _trace?.Invoke(message);
        }

        return step;
    }

    /// <summary>Counts a message handed to Windows (of any kind).</summary>
    public void MessageSent()
    {
        lock (_gate)
        {
            _messages++;
        }
    }

    /// <summary>The light answered an AA 01.</summary>
    public void Answered(TimeSpan now)
    {
        string? message;
        lock (_gate)
        {
            HandleAnswer(now.TotalMilliseconds);
            (message, _message) = (_message, null);
        }

        if (message is not null)
        {
            _trace?.Invoke(message);
        }
    }

    /// <summary>What happened since the previous call.</summary>
    public BleFlowSummary TakeSummary(TimeSpan? now = null)
    {
        lock (_gate)
        {
            if (now is { } at && _pausedSince is { } since)
            {
                var current = at.TotalMilliseconds;
                if (current > since)
                {
                    _pausedMs += current - since;
                    _pausedSince = current;
                }
            }

            var summary = new BleFlowSummary(_rate, _checks - _countedChecks, [.. _answerTimes], NormalAnswer, _pauses, _pausedMs);
            _answerTimes.Clear();
            _countedChecks = _checks;
            _pauses = 0;
            _pausedMs = 0;
            return summary;
        }
    }

    private static BleFlowStep WaitUntil(double until) => new(BleFlowAction.Wait, RoundUp(until));

    /// <summary>Never earlier than <paramref name="milliseconds"/>: whoever waits until then must not be told to wait for the same moment again.</summary>
    private static TimeSpan RoundUp(double milliseconds) => TimeSpan.FromTicks((long)(milliseconds * TimeSpan.TicksPerMillisecond) + 1);

    private void Apply(double now, double setting, double? intervalMs)
    {
        setting = Math.Clamp(setting, 1, 200);
        if (setting != _setting)
        {
            // A light that runs at its setting follows it; one that was slowed down finds its way up by itself.
            var unlimited = _rate >= Math.Min(_setting, IntervalCap);
            _setting = setting;
            _rate = Math.Min(setting, unlimited ? Math.Max(_rate, IntervalCap) : _rate);
            _proven = Math.Min(setting, unlimited ? _rate : _proven);
        }

        if (_pendingRememberedRate.HasValue && now >= _pendingRememberedExpiresAt)
        {
            _pendingRememberedRate = null;
        }

        var interval = intervalMs is > 0 ? intervalMs.Value : 0;
        if (Math.Abs(interval - _reportedInterval) > 0.5)
        {
            // What was learnt belongs to the old connection interval.
            _reportedInterval = interval;
            _fastest = _fastestBefore = double.PositiveInfinity;
            if (_pendingRememberedRate is { } remembered && Math.Abs(interval - _pendingRememberedInterval) <= 0.5)
            {
                _rate = _proven = Math.Clamp(Math.Min(_rate, remembered), LowestRate, Math.Min(_setting, IntervalCap));
                _pendingRememberedRate = null;
            }
            else
            {
                _rate = _proven = Math.Min(_rate, IntervalCap);
            }

            _raiseAt = now;
            _retryMs = FirstRetryMs;
            _lastLimit = 0;
        }
    }

    private void CountPause(double now, BleFlowAction action)
    {
        if (action == BleFlowAction.Wait && _pausedSince is null)
        {
            _pausedSince = now;
            _pauses++;
        }
        else if (action == BleFlowAction.SendColors && _pausedSince is { } since)
        {
            _pausedMs += now - since;
            _pausedSince = null;
        }
    }

    private BleFlowStep Decide(double now)
    {
        if (_measuring)
        {
            if (_lastCheckKind != CheckKind.Closing)
            {
                return SendCheck(now, CheckKind.Closing);
            }

            if (ContinueMeasuring(now) is { } until)
            {
                return WaitUntil(until);
            }
        }

        var pausedUntil = _pausedUntil;
        if (_unanswered.TryPeek(out var oldest))
        {
            var age = now - oldest.SentAt;
            if (_matched == 0)
            {
                WaitForFirstAnswer(oldest.Kind, age);
            }
            else if (oldest.Kind == CheckKind.Busy && _sibling == BleSibling.None)
            {
                if (age >= Late)
                {
                    StartMeasuring(now, openingAnswer: null);
                    return SendCheck(now, CheckKind.Closing);
                }
            }
            else if (age >= _times.Lost.TotalMilliseconds)
            {
                GiveUpAnswer(oldest.Kind, age);
            }
            else if (age >= Overdue && _reliability != Reliability.Poor)
            {
                pausedUntil = Math.Max(pausedUntil, oldest.SentAt + _times.Lost.TotalMilliseconds);
            }
        }

        var keepAliveAt = _lastCheckAt + _times.KeepAlive.TotalMilliseconds;
        if (now >= keepAliveAt)
        {
            return SendCheck(now, _sibling != BleSibling.None ? CheckKind.Shared : IsBusy ? CheckKind.Busy : CheckKind.Quiet, isKeepAlive: true);
        }

        // A light that previously answered but missed consecutive checks is likely dying; hold colours until an
        // answer comes back so unacked writes don't fill the adapter's shared TX buffer and stall healthy lights.
        if (_consecutiveTimeouts >= 2 && _reliability == Reliability.Good)
        {
            return WaitUntil(keepAliveAt);
        }

        if (now < pausedUntil)
        {
            return WaitUntil(Math.Min(pausedUntil, keepAliveAt));
        }

        if (_unanswered.Count == 0 && now - _lastCheckAt >= BusyCheckMs && _reliability is Reliability.Unknown or Reliability.Good)
        {
            if (_sibling == BleSibling.None && IsBusy)
            {
                return SendCheck(now, CheckKind.Busy);
            }

            if (_sibling == BleSibling.Connecting && _messages - _lastCheckMessages >= SiblingMessages)
            {
                return SendCheck(now, CheckKind.Shared);
            }
        }

        return new BleFlowStep(BleFlowAction.SendColors);
    }

    /// <summary>
    /// Until it is clear whether the light answers at all, colours go on slowly: a weak link doesn't collect a long queue
    /// then, and a light that never answers doesn't stand still.
    /// </summary>
    private void WaitForFirstAnswer(CheckKind kind, double age)
    {
        _firstAnswerOverdue = kind == CheckKind.Busy && _sibling == BleSibling.None && _reliability != Reliability.NoAnswer && age >= Late;
        if (_firstAnswerOverdue && age >= _times.Lost.TotalMilliseconds)
        {
            _firstAnswerOverdue = false;
            _reliability = Reliability.NoAnswer;
            _message = "The light doesn't answer AA 01, so its speed can't be measured.";
        }
    }

    private void GiveUpAnswer(CheckKind kind, double age)
    {
        _unanswered.Clear();
        _siblingRate = SiblingRate;
        if (kind != CheckKind.Shared && _sibling == BleSibling.None && _reliability != Reliability.Poor)
        {
            _consecutiveTimeouts++;
            SlowQuietLight(timedOut: true);
            _message = $"No answer to AA 01 for {age:0} ms; sending {_rate:0} messages/s.";
        }
    }

    private BleFlowStep SendCheck(double now, CheckKind kind, bool isKeepAlive = false)
    {
        // The checks of a light that never answers would pile up here.
        while (_unanswered.Count >= 3)
        {
            _unanswered.Dequeue();
        }

        _checks++;
        _checksSinceAnswer++;
        _lastCheckAt = now;
        _lastCheckKind = kind;
        _lastCheckMessages = _messages + 1;
        _unanswered.Enqueue(new Check(now, _messages + 1, kind));
        if (kind == CheckKind.Closing && _openingAnswer is not null)
        {
            ExpectClosingAnswer(now, _lastAnswer, _lastAnswer);
        }

        return new BleFlowStep(BleFlowAction.SendCheck, IsKeepAlive: isKeepAlive, TakesSlot: kind != CheckKind.Shared);
    }

    private void HandleAnswer(double now)
    {
        _answers++;
        _answeredAt = now;
        _checksSinceAnswer = 0;
        _consecutiveTimeouts = 0;
        if (_reliability is Reliability.Unknown or Reliability.NoAnswer)
        {
            _reliability = Reliability.Good;
        }

        if (!_unanswered.TryDequeue(out var check))
        {
            return;
        }

        _matched++;
        _firstAnswerOverdue = false;
        var took = now - check.SentAt;
        _answerTimes.Add(took);
        var previous = _lastAnswer;
        _lastAnswer = new Mark(now, check.Messages);
        if (check.Kind == CheckKind.Closing)
        {
            FinishMeasuring(now, check, took);
        }
        else if (_measuring)
        {
            _openingAnswer = (now, check);
            ExpectClosingAnswer(now, _lastAnswer, previous);
        }
        else if (_sibling != BleSibling.None || check.Kind == CheckKind.Shared)
        {
            LearnNormalAnswer(now, took);
            var hasRoom = _sibling == BleSibling.Connecting && took <= Quick;
            _siblingRate = hasRoom ? Math.Min(Math.Max(SiblingRate, _rate / 2), SiblingRaise * _siblingRate) : SiblingRate;
            _lastTested = new Mark(check.SentAt, check.Messages);
        }
        else if (check.Kind == CheckKind.Busy && _matched == 1 && took >= Late)
        {
            // Colours went on slowly while this first answer was overdue. Now that the light turned out to answer, measure.
            StartMeasuring(now, (now, check));
        }
        else
        {
            LearnNormalAnswer(now, took);
            if (check.Kind == CheckKind.Quiet)
            {
                HandleQuietAnswer(now, took);
            }
            else
            {
                HandleBusyAnswer(now, check, took);
            }

            if (_unanswered.Count == 0)
            {
                JudgeAnswers();
            }

            _lastTested = new Mark(check.SentAt, check.Messages);
        }
    }

    private void HandleBusyAnswer(double now, Check check, double took)
    {
        var used = 1000 * (check.Messages - _lastTested.Messages) / Math.Max(1, check.SentAt - _lastTested.At);
        if (took <= Healthy && used >= TestedShare * _rate)
        {
            _proven = Math.Max(_proven, _rate);
            if (now >= _raiseAt)
            {
                _rate = Math.Min(_setting, Raise * _rate);
            }
        }
    }

    /// <summary>No colours follow until the closing check is answered.</summary>
    private void StartMeasuring(double now, (double At, Check Check)? openingAnswer)
    {
        _measuring = true;
        _measuringSince = now;
        _openingAnswer = openingAnswer;
        _answerLostAt = double.PositiveInfinity;
    }

    /// <summary>The closing answer comes once the messages between both checks have arrived, about as fast as those before.</summary>
    private void ExpectClosingAnswer(double now, Mark opening, Mark previous)
    {
        var speed = opening.At > previous.At
            ? Math.Clamp(1000 * (opening.Messages - previous.Messages) / (opening.At - previous.At), LowestRate, _rate)
            : LowestRate;
        _answerLostAt = Math.Min(
            now + 100 + (1500 * (_lastCheckMessages - opening.Messages) / speed),
            _measuringSince + _times.KeepAlive.TotalMilliseconds);
    }

    /// <summary>Returns until when to wait for an answer, or null once colours may go on.</summary>
    private double? ContinueMeasuring(double now)
    {
        if (_openingAnswer is not null)
        {
            if (now < _answerLostAt)
            {
                return _answerLostAt;
            }

            // The light answers, but one of the two answers is missing.
            _rate = Math.Max(LowestRate, 0.85 * _rate);
            _message = $"An answer to AA 01 is missing; sending {_rate:0} messages/s.";
            Resume();
            JudgeAnswers();
            return null;
        }

        var giveUpAt = _measuringSince + _times.Lost.TotalMilliseconds;
        if (now < giveUpAt)
        {
            return giveUpAt;
        }

        _consecutiveTimeouts++;
        _rate = Math.Max(LowestRate, 0.7 * _rate);
        _raiseAt = now + FirstRetryMs;
        _message = $"No answer to AA 01 for {now - _measuringSince:0} ms; sending {_rate:0} messages/s.";
        Resume();
        return null;
    }

    private void FinishMeasuring(double now, Check closing, double took)
    {
        LearnNormalAnswer(now, took);
        var answersSlowly = false;
        if (_openingAnswer is { } opening)
        {
            var messages = closing.Messages - opening.Check.Messages;
            var apart = now - opening.At;
            var sentGap = closing.SentAt - opening.Check.SentAt;
            var openingTook = opening.At - opening.Check.SentAt;
            var speed = 1000 * messages / Math.Max(1, apart);
            var previousRate = _rate;
            if (messages >= 3 && speed < 1.2 * previousRate)
            {
                SlowDown(now, speed);
                _message = $"The connection carries about {speed:0} messages/s right now; sending {_rate:0}/s.";

                // Steady slow responder: both answers took about the same time, arrived as far apart as their
                // checks were sent (not bunched after a stall), and the link kept up with the previous rate.
                answersSlowly = apart >= sentGap - Interval
                    && apart <= sentGap + Interval
                    && Math.Abs(took - openingTook) <= Interval
                    && speed >= 0.85 * previousRate;
            }
        }

        if (answersSlowly)
        {
            // The light keeps up but takes longer to answer than before.
            _fastest = took;
            _fastestBefore = double.PositiveInfinity;
        }

        Resume();
        JudgeAnswers();
        _lastTested = new Mark(now, closing.Messages);
    }

    /// <summary>Colours may go on: everything sent so far has arrived, or its answers are given up.</summary>
    private void Resume()
    {
        _unanswered.Clear();
        _measuring = false;
    }

    /// <summary>
    /// Nothing is outstanding here, so checks without an answer were left out by the light. Late answers still count when
    /// they come, so a slow link doesn't make a light unreliable.
    /// </summary>
    private void JudgeAnswers()
    {
        var missing = _checks - _answers;
        if (_reliability == Reliability.Good && missing >= MostMissing && missing >= 0.1 * _checks)
        {
            // Slowing down for missing answers was wrong then.
            _reliability = Reliability.Poor;
            _rate = _proven;
            _message = $"The light left out {missing} of {_checks} answers to AA 01; checking it only every {_times.KeepAlive.TotalSeconds:0.#} s.";
        }
    }

    /// <summary>Fixed limits for a light with little to send; learnt ones take over once they are known and higher.</summary>
    private void HandleQuietAnswer(double now, double took)
    {
        var early = _matched <= 3;
        var slow = _times.SlowAnswer.TotalMilliseconds;
        var fast = _times.FastAnswer.TotalMilliseconds;
        if (took > (early ? slow : Math.Max(slow, Late)))
        {
            var pause = Math.Min(0.85 * took, _times.Lost.TotalMilliseconds);
            _pausedUntil = Math.Max(_pausedUntil, now + pause);
            SlowQuietLight();
            _message = $"The light took {took:0} ms to answer AA 01; pausing {pause:0} ms so its queue can empty.";
        }
        else if (took < (early ? fast : Math.Max(fast, Healthy)) && now >= _raiseAt && _rate < _proven)
        {
            _rate = Math.Min(_proven, _rate + (0.05 * _setting));
        }
    }

    private void SlowQuietLight(bool timedOut = false)
    {
        var floor = timedOut ? LowestRate : QuietFloor * _setting;
        _rate = Math.Min(_rate, Math.Max(floor, 0.85 * _rate));
    }

    private void SlowDown(double now, double speed)
    {
        // Running into the same limit again means it is real, so wait longer before trying more.
        var sameLimit = _lastLimit > 0 && speed > 0.75 * _lastLimit && speed < 1.33 * _lastLimit;
        _retryMs = sameLimit ? Math.Min(LongestRetryMs, 2 * _retryMs) : FirstRetryMs;
        _lastLimit = speed;
        _rate = _proven = Math.Clamp(SafeShare * speed, LowestRate, _setting);
        _raiseAt = now + _retryMs;
    }

    private void LearnNormalAnswer(double now, double took)
    {
        // Older answers are forgotten, because a light may take longer to answer from some moment on.
        if (now - _fastestSince >= RememberFastestMs)
        {
            (_fastestBefore, _fastest, _fastestSince) = (_fastest, double.PositiveInfinity, now);
        }

        _fastest = Math.Min(_fastest, took);
    }

    /// <param name="Messages">Messages sent up to and including this one.</param>
    private readonly record struct Check(double SentAt, int Messages, CheckKind Kind);

    private readonly record struct Mark(double At, int Messages);
}

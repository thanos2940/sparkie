using Sparkie.Core.Ble;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>A clock that only moves when told to. Timers fire on the calling thread in the order they are due, so every run is the same.</summary>
public sealed class SimulatedClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<SimulatedTimer> _timers = [];
    private long _ticks = TimeSpan.FromSeconds(10).Ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Timers waiting to fire. A Bluetooth session that waits has exactly one.</summary>
    public int Armed
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count(t => t.DueTicks != long.MaxValue);
            }
        }
    }

    public override long GetTimestamp() => Volatile.Read(ref _ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SimulatedTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves time on without firing anything yet (see <see cref="FireDue"/>).</summary>
    public void Move(TimeSpan delta) => Volatile.Write(ref _ticks, _ticks + delta.Ticks);

    /// <summary>Fires every timer that is due, including those made due meanwhile.</summary>
    public void FireDue()
    {
        while (true)
        {
            SimulatedTimer? next = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (timer.DueTicks <= _ticks && (next is null || timer.DueTicks < next.DueTicks))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    return;
                }

                next.DueTicks = long.MaxValue;
            }

            next.Fire();
        }
    }

    private sealed class SimulatedTimer(SimulatedClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long DueTicks { get; set; } = long.MaxValue;

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan)
            {
                throw new NotSupportedException("Only one-shot timers are simulated.");
            }

            lock (clock._gate)
            {
                DueTicks = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock._ticks + dueTime.Ticks;
                return true;
            }
        }

        public void Dispose()
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>How one simulated Bluetooth connection behaves. The defaults are a fast, healthy link. Times are in milliseconds.</summary>
public sealed record SimulatedLink
{
    /// <summary>Segments of the light; 1 is a bulb.</summary>
    public int Segments { get; init; } = 12;

    /// <summary>Time between two connection events, the moments when messages can be exchanged.</summary>
    public Func<double, double> Interval { get; init; } = static _ => 15;

    /// <summary>The interval Windows reports to Sparkie; null when it doesn't.</summary>
    public Func<double, double?> ReportedInterval { get; init; } = static _ => 15;

    /// <summary>Optional interval reported as a function of milliseconds elapsed since the latest connect completed.</summary>
    public Func<double, double?>? ReportedIntervalSinceConnect { get; init; }

    /// <summary>Most messages the light takes per connection event.</summary>
    public int MessagesPerEvent { get; init; } = 2;

    /// <summary>The light answers a keep-alive this many connection events later, at random between both.</summary>
    public (int Min, int Max) ReplyEvents { get; init; } = (1, 1);

    /// <summary>Share of connection events lost to interference.</summary>
    public double LostEvents { get; init; }

    /// <summary>Share of keep-alive answers that never arrive. 1 is a light that never answers.</summary>
    public double LostReplies { get; init; }

    /// <summary>The radio stands still for 0.3 to 0.6 s every 4 to 6 s.</summary>
    public bool Pauses { get; init; }

    /// <summary>When the light drops its connection. Each reconnect takes no simulated time, but 0.5 s or more of the test's.</summary>
    public double[] Drops { get; init; } = [];

    /// <summary>Device's MaxFps setting (60 by default, 10 on the owner's H6008 bulbs).</summary>
    public int MaxFps { get; init; } = 60;

    /// <summary>Optional per-link BlePacketsPerSecond override (defaults to BleSimulation.Run's messagesPerSecond).</summary>
    public int? PacketsPerSecond { get; init; }

    /// <summary>
    /// When set, models a bulb like H6008 (FW 1.00.59) that stalls and drops after ~15 s whenever it receives more
    /// messages per second than this sustained ceiling.
    /// </summary>
    public double? OverloadRate { get; init; }

    /// <summary>Milliseconds of sustained overload before the link goes silent and drops.</summary>
    public double OverloadDropAfterMs { get; init; } = 15_000;

    /// <summary>When set, the link stops answering every check during [From, To) ms (models silence before supervision timeout).</summary>
    public (double From, double To)? SilenceWindow { get; init; }

    /// <summary>Optional sustained throughput cap in messages/s when the firmware processes fewer than one message per event.</summary>
    public double? MaxRate { get; init; }

    /// <summary>Optional queue depth that triggers an overload disconnect, simulating a firmware buffer overflow.</summary>
    public int? DropAtQueueDepth { get; init; }

    /// <summary>Optional simulated time spent holding the connect gate on reconnects, in milliseconds.</summary>
    public double ReconnectMs { get; init; }

    public bool IsBulb => Segments == 1;
}

/// <summary>What a simulation sends to the lights.</summary>
public enum SimulatedScene
{
    /// <summary>Cuts every 0.15 to 1 s with moving, flickering colours in between.</summary>
    Action,

    /// <summary>1.5 s of action, then 2.5 s of stillness.</summary>
    Bursts,

    /// <summary>White flashes every 60 to 200 ms.</summary>
    Strobe,

    /// <summary>Slow colour drifts.</summary>
    Calm,
}

/// <summary>A scene and the connections it is sent over.</summary>
public sealed record BleScenario
{
    public SimulatedScene Scene { get; init; }

    public required SimulatedLink[] Links { get; init; }

    /// <summary>Messages per second the adapter can send to all lights together; null for more than they need.</summary>
    public Func<double, double>? AdapterRate { get; init; }

    /// <summary>When another light holds the shared connect gate.</summary>
    public Func<double, bool> SiblingConnecting { get; init; } = static _ => false;

    /// <summary>That light's previous attempts to connect failed.</summary>
    public bool SiblingFailedBefore { get; init; }

    /// <summary>Optional shared reconnect coordinator for deterministic flapping-quarantine simulations.</summary>
    internal BleReconnectCoordinator? ReconnectCoordinator { get; init; }
}

/// <summary>How one light did. Delay is the time from Sparkie sending a colour to the light showing it, in milliseconds.</summary>
public sealed record LightReport(
    SimulatedLink Link,
    double MessagesPerSecond,
    double Delay50,
    double Delay95,
    double WorstDelay,
    double WorstDelaySettled,
    double LongestFreeze,
    double ColorError,
    int LongestQueue,
    double ChecksPerSecond,
    int Drops = 0,
    int SilentColorWrites = 0,
    int LateSilentColorWrites = 0)
{
    public override string ToString() =>
        $"{Link.Segments,2} seg {MessagesPerSecond,5:0.0}/s delay {Delay50,3:0}/{Delay95,4:0}/{WorstDelay,5:0} settled {WorstDelaySettled,5:0} " +
        $"freeze {LongestFreeze,4:0} error {ColorError,5:0.0} queue {LongestQueue,2} checks {ChecksPerSecond:0.0}/s" +
        (Drops > 0 ? $" drops {Drops}" : string.Empty);
}

/// <summary>
/// Runs the real <see cref="BleLightOutput"/> against simulated lights on a simulated clock. The model covers what makes
/// Bluetooth lights lag: messages wait in the adapter's queue until a connection event has room for them, and the
/// adapter can only send so much to all lights together.
/// </summary>
public static class BleSimulation
{
    private const double FrameMs = 1000.0 / 30;
    private const double SettledAfterMs = 5000;

    /// <param name="messagesPerSecond">The light's "messages per second" setting.</param>
    public static LightReport[] Run(BleScenario scenario, int seed, double seconds, int messagesPerSecond = 40, ILog? log = null)
    {
        // Continuations only run on this thread when it has no synchronization context, so use one of our own.
        LightReport[]? reports = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                reports = RunCore(scenario, seed, seconds * 1000, messagesPerSecond, log ?? NullLog.Instance);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.Start();
        thread.Join();
        return reports ?? throw new InvalidOperationException("The simulation failed.", error);
    }

    private static LightReport[] RunCore(BleScenario scenario, int seed, double totalMs, int messagesPerSecond, ILog log)
    {
        var random = new Random(seed);
        var scene = CreateScene(scenario.Scene, seed * 31, totalMs);
        var pauses = CreatePauses(random, totalMs);
        var clock = new SimulatedClock();
        var millisecond = TimeSpan.FromMilliseconds(1);
        using var connectGate = new SemaphoreSlim(1, 1);
        var connectHistory = new BleConnectHistory();
        var gateTaken = false;

        var lights = Array.ConvertAll(scenario.Links, link => new Light(link, random, clock));
        var outputs = new BleLightOutput[lights.Length];
        for (var i = 0; i < lights.Length; i++)
        {
            var bulb = lights[i].Link.IsBulb;
            var device = new DeviceConfig
            {
                Name = $"{(bulb ? "Bulb" : "Strip")} {i + 1}",
                Transport = TransportKind.Ble,
                Address = $"A4:C1:38:00:00:{i:X2}",
                SegmentCount = lights[i].Link.Segments,
                BleMode = bulb ? BleStreamMode.SingleColorAlt : BleStreamMode.Segments,
                BleEncryption = BleEncryptionMode.Off,
                BlePacketsPerSecond = lights[i].Link.PacketsPerSecond ?? messagesPerSecond,
                MaxFps = lights[i].Link.MaxFps,
                TurnOnWhenSyncStarts = false,
            };
            outputs[i] = new BleLightOutput(device, lights[i], log, connectGate)
            {
                TimeProvider = clock,
                RetryTimeProvider = scenario.ReconnectCoordinator is not null ? clock : TimeProvider.System,
                ReconnectCoordinator = scenario.ReconnectCoordinator,
                ConnectHistory = connectHistory,
            };
            outputs[i].Start();
            WaitForSessions(i + 1);
        }

        // A session starts on the thread pool, and may still go on there after its first waits. Once all of them wait,
        // time can move without passing anyone by.
        void WaitForSessions(int count)
        {
            if (!SpinWait.SpinUntil(() => clock.Armed == count, TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("A light stopped: " + string.Join(", ", outputs.Take(count).Select(o => o.Status)));
            }
        }

        var colors = Array.ConvertAll(lights, light => new Rgb[light.Link.Segments]);
        var nextFrame = 0.0;
        for (var now = 0; now <= totalMs; now++)
        {
            ShareAdapter(lights, scenario.AdapterRate?.Invoke(now) ?? double.PositiveInfinity);
            var paused = pauses.Any(p => now >= p.From && now < p.To);
            foreach (var light in lights)
            {
                light.Step(now, paused);
            }

            if (scenario.SiblingConnecting(now) != gateTaken)
            {
                gateTaken = !gateTaken;
                if (gateTaken)
                {
                    connectGate.Wait(0);
                    connectHistory.LastFailed = scenario.SiblingFailedBefore;
                }
                else
                {
                    connectGate.Release();
                }
            }

            if (now >= nextFrame)
            {
                nextFrame += FrameMs;
                for (var i = 0; i < lights.Length; i++)
                {
                    Paint(scene, now, colors[i]);
                    outputs[i].Submit(colors[i]);
                }
            }

            clock.FireDue();
            WaitForSessions(lights.Length);
            if (now % 20 == 0)
            {
                for (var i = 0; i < lights.Length; i++)
                {
                    Paint(scene, now, colors[i]);
                    lights[i].Compare(colors[i]);
                }
            }

            clock.Move(millisecond);
        }

        foreach (var output in outputs)
        {
            var stopping = output.DisposeAsync().AsTask();
            while (!stopping.Wait(1))
            {
                clock.FireDue();
            }
        }

        return Array.ConvertAll(lights, light => light.Report(totalMs));
    }

    /// <summary>Gives every light with waiting messages an equal share of what the adapter sends in one millisecond.</summary>
    private static void ShareAdapter(Light[] lights, double rate)
    {
        const double MostSaved = 4;
        var waiting = lights.Count(l => l.HasMessages && l.Allowance < MostSaved);
        foreach (var light in lights)
        {
            if (light.HasMessages && light.Allowance < MostSaved)
            {
                light.Allowance = Math.Min(MostSaved, light.Allowance + (rate / 1000 / waiting));
            }
        }
    }

    private static (double From, double To)[] CreatePauses(Random random, double totalMs)
    {
        var pauses = new List<(double, double)>();
        for (var start = 3000.0; start < totalMs; start += 4000 + (2000 * random.NextDouble()))
        {
            pauses.Add((start, start + 300 + (300 * random.NextDouble())));
        }

        return [.. pauses];
    }

    private static void Paint(Func<double, double, Rgb> scene, double now, Rgb[] colors)
    {
        for (var i = 0; i < colors.Length; i++)
        {
            colors[i] = scene(now, colors.Length == 1 ? 0.5 : i / (colors.Length - 1.0));
        }
    }

    /// <summary>The colour at a time (ms) and a place along the light (0 to 1).</summary>
    private static Func<double, double, Rgb> CreateScene(SimulatedScene kind, int seed, double totalMs)
    {
        var random = new Random(seed);
        var cuts = new List<(double Start, double Hue, double Spread, double Drift, double Flicker)>();
        for (var start = 0.0; start < totalMs + 1000;)
        {
            cuts.Add((start, random.NextDouble(), 0.1 + (0.6 * random.NextDouble()), 1.5 * ((random.NextDouble() * 2) - 1), 1 + (5 * random.NextDouble())));
            start += kind switch
            {
                SimulatedScene.Calm => 4000 + (6000 * random.NextDouble()),
                SimulatedScene.Strobe => 60 + (140 * random.NextDouble()),
                _ => 150 + (900 * random.NextDouble()),
            };
        }

        var starts = cuts.Select(c => c.Start).ToArray();
        return (now, x) =>
        {
            if (kind == SimulatedScene.Bursts)
            {
                now = (Math.Floor(now / 4000) * 1500) + Math.Min(1500, now % 4000);
            }

            var found = Array.BinarySearch(starts, now);
            var index = found >= 0 ? found : ~found - 1;
            var cut = cuts[index];
            var t = (now - cut.Start) / 1000;
            return kind switch
            {
                SimulatedScene.Calm => Rgb.FromHsv(cut.Hue + (0.15 * x) + (0.02 * t), 0.7, 0.5 + (0.1 * Math.Sin((t * 0.7) + x))),
                SimulatedScene.Strobe when index % 2 == 0 => new Rgb(255, 250, 240),
                SimulatedScene.Strobe => Rgb.FromHsv(cut.Hue + (0.1 * x), 0.9, 0.25),
                _ => Rgb.FromHsv(cut.Hue + (cut.Spread * x) + (cut.Drift * t), 0.9, 0.35 + (0.65 * Math.Abs(Math.Sin((Math.PI * cut.Flicker * t) + (x * 1.5))))),
            };
        };
    }

    /// <summary>A light and the adapter's queue of messages for it.</summary>
    private sealed class Light(SimulatedLink link, Random random, SimulatedClock clock) : BleLinkStubBase
    {
        private readonly Queue<(double SentAt, byte[] Message)> _queue = new();
        private readonly Queue<long> _replies = new();
        private readonly List<double> _delays = [];
        private readonly Rgb[] _shown = new Rgb[link.Segments];
        private double _now;
        private double _lastStepAt;
        private double _linkAllowance = 1;
        private double _nextEvent = random.NextDouble() * link.Interval(0);
        private long _event;
        private long _lastReply;
        private double _lastColorAt = -1;
        private double _longestFreeze;
        private double _worstSettled;
        private double _error;
        private int _compared;
        private int _longestQueue;
        private int _checks;
        private int _drops;
        private double _sessionStartedAt;
        private int _sessionWrites;
        private int _silentColorWrites;
        private int _lateSilentColorWrites;
        private int _totalDrops;
        private int _connects;
        private double _connectedAt;
        private volatile bool _connecting;

        public SimulatedLink Link { get; } = link;

        public int Drops => _totalDrops;

        public int SilentColorWrites => _silentColorWrites;

        /// <summary>Messages the adapter may send for this light right now.</summary>
        public double Allowance { get; set; } = 2;

        public bool HasMessages => _queue.Count > 0;

        public override double? ConnectionIntervalMs =>
            Link.ReportedIntervalSinceConnect is { } sinceConnect
                ? sinceConnect(Math.Max(0, _now - _connectedAt))
                : Link.ReportedInterval(_now);

        public override async Task ConnectAsync(CancellationToken ct)
        {
            if (_connects++ > 0 && Link.ReconnectMs > 0)
            {
                _connecting = true;
                try
                {
                    using var timer = new WakeableTimer(clock);
                    using var cancel = ct.UnsafeRegister(static t => ((WakeableTimer)t!).Wake(), timer);
                    await timer.WaitAsync(TimeSpan.FromMilliseconds(Link.ReconnectMs)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                finally
                {
                    _connecting = false;
                }
            }

            _connectedAt = _now;
        }

        public override Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            _queue.Enqueue((_now, data.ToArray()));
            _longestQueue = Math.Max(_longestQueue, _queue.Count);
            _sessionWrites++;
            if (Link.SilenceWindow is { } silence && _now >= silence.From && _now < silence.To
                && !(data.Length >= 2 && data.Span[0] == GoveeBle.HeadQuery && data.Span[1] == GoveeBle.CmdKeepAlive))
            {
                _silentColorWrites++;
                if (_now >= silence.From + 4_000)
                {
                    _lateSilentColorWrites++;
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>Exchanges messages if a connection event is due.</summary>
        public void Step(double now, bool radioPaused)
        {
            var delta = Math.Max(0, now - _lastStepAt);
            _lastStepAt = now;
            _now = now;
            if (_connecting)
            {
                return;
            }

            if (Link.MaxRate is { } maxRate)
            {
                _linkAllowance = Math.Min(1.0, _linkAllowance + (maxRate * delta / 1000.0));
            }

            var overloaded = Link.OverloadRate is { } overloadRate
                && now - _sessionStartedAt >= Link.OverloadDropAfterMs
                && _sessionWrites * 1000.0 / (now - _sessionStartedAt) > overloadRate;
            if (overloaded || (_drops < Link.Drops.Length && now >= Link.Drops[_drops]))
            {
                if (!overloaded)
                {
                    _drops++;
                }

                _sessionStartedAt = now;
                _sessionWrites = 0;
                TriggerDrop();
                return;
            }

            if (Link.DropAtQueueDepth is { } limit && _queue.Count >= limit)
            {
                _sessionStartedAt = now;
                _sessionWrites = 0;
                TriggerDrop();
                return;
            }

            if (now < _nextEvent)
            {
                return;
            }

            _nextEvent += Link.Interval(now);
            _event++;
            var silent = Link.SilenceWindow is { } silence && now >= silence.From && now < silence.To;
            if (silent || (radioPaused && Link.Pauses) || (Link.LostEvents > 0 && random.NextDouble() < Link.LostEvents))
            {
                return;
            }

            var answers = 0;
            while (_replies.TryPeek(out var due) && due <= _event)
            {
                _replies.Dequeue();
                answers++;
            }

            for (var n = 0; n < Link.MessagesPerEvent && _queue.Count > 0 && Allowance >= 1 && (Link.MaxRate is null || _linkAllowance >= 1); n++)
            {
                Allowance--;
                if (Link.MaxRate is not null)
                {
                    _linkAllowance--;
                }

                var (sentAt, message) = _queue.Dequeue();
                if (message[0] == GoveeBle.HeadQuery && message[1] == GoveeBle.CmdKeepAlive)
                {
                    _checks++;
                    if (Link.LostReplies <= 0 || random.NextDouble() >= Link.LostReplies)
                    {
                        _lastReply = Math.Max(_lastReply, _event + random.Next(Link.ReplyEvents.Min, Link.ReplyEvents.Max + 1));
                        _replies.Enqueue(_lastReply);
                    }
                }
                else
                {
                    Show(message, now, now - sentAt);
                }
            }

            for (; answers > 0; answers--)
            {
                RaiseNotification([GoveeBle.HeadQuery, GoveeBle.CmdKeepAlive, 1]);
            }
        }

        private void TriggerDrop()
        {
            _totalDrops++;
            _queue.Clear();
            _replies.Clear();
            RaiseDisconnected();
        }

        public void Compare(Rgb[] target)
        {
            _compared++;
            _error += _shown.Zip(target, (shown, wanted) => shown.DistanceTo(wanted)).Average();
        }

        public LightReport Report(double totalMs)
        {
            _delays.Sort();
            double At(double share) => _delays.Count == 0 ? double.NaN : _delays[Math.Min(_delays.Count - 1, (int)(share * _delays.Count))];
            var seconds = totalMs / 1000;
            return new LightReport(
                Link,
                _delays.Count / seconds,
                At(0.5),
                At(0.95),
                At(1),
                _worstSettled,
                _longestFreeze,
                _error / _compared,
                _longestQueue,
                _checks / seconds,
                _totalDrops,
                _silentColorWrites,
                _lateSilentColorWrites);
        }

        private void Show(byte[] message, double now, double delay)
        {
            if (Link.IsBulb)
            {
                _shown[0] = new Rgb(message[3], message[4], message[5]);
            }
            else
            {
                var color = new Rgb(message[4], message[5], message[6]);
                var mask = BitConverter.ToUInt32(message, 12);
                for (var i = 0; i < _shown.Length; i++)
                {
                    if ((mask & (1u << i)) != 0)
                    {
                        _shown[i] = color;
                    }
                }
            }

            _delays.Add(delay);
            if (now > SettledAfterMs)
            {
                _worstSettled = Math.Max(_worstSettled, delay);
            }

            if (_lastColorAt >= 0)
            {
                _longestFreeze = Math.Max(_longestFreeze, now - _lastColorAt);
            }

            _lastColorAt = now;
        }
    }
}

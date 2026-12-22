using System.Diagnostics;
using Sparkie.Core.Color;
using Sparkie.Core.Logging;

namespace Sparkie.Core.Devices;

public enum OutputState
{
    Stopped,
    Connecting,
    Running,
    Retrying,
    Unavailable,
}

/// <summary>One light that receives colours. Implementations own their connection and send loop.</summary>
public interface ILightOutput : IAsyncDisposable
{
    DeviceConfig Device { get; }

    OutputState State { get; }

    string Status { get; }

    double FramesPerSecond { get; }

    double PacketsPerSecond { get; }

    /// <summary>Raised when the light turned up at a new address (its IP changed); the argument is that address.</summary>
    event EventHandler<string>? AddressChanged;

    void Start();

    /// <summary>
    /// Queues colours for the light (one per segment). Never blocks; newer frames replace older ones. Colours that
    /// stay the same are not submitted again and again: outputs refresh the light themselves (keep-alives) and must
    /// start a new connection with the last colours submitted.
    /// </summary>
    void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0);

    /// <summary>
    /// Applies settings that take effect without reconnecting (rates, gradient, start options). Settings that
    /// are part of <see cref="Engine.LightOutputFactory.ConnectionKey"/> need a new output instead.
    /// </summary>
    void UpdateSettings(DeviceConfig device);

    Task StopAsync();
}

/// <summary>Counts events and reports a per-second rate.</summary>
public sealed class RateCounter
{
    private readonly Lock _gate = new();
    private long _windowStart = Stopwatch.GetTimestamp();
    private int _count;
    private double _rate;

    public double Rate
    {
        get
        {
            lock (_gate)
            {
                Roll(Stopwatch.GetTimestamp());
                return _rate;
            }
        }
    }

    public void Add(int n = 1)
    {
        lock (_gate)
        {
            Roll(Stopwatch.GetTimestamp());
            _count += n;
        }
    }

    private void Roll(long now)
    {
        var elapsed = Stopwatch.GetElapsedTime(_windowStart, now).TotalSeconds;
        if (elapsed >= 1.0)
        {
            _rate = elapsed > 3 ? 0 : _count / elapsed;
            _count = 0;
            _windowStart = now;
        }
    }
}

/// <summary>
/// Shared plumbing: latest-frame mailbox, a background session with automatic reconnects, status and rates.
/// Subclasses implement <see cref="RunSessionAsync"/>: connect, stream until cancelled, clean up in finally.
/// </summary>
public abstract class LightOutputBase : ILightOutput
{
    /// <summary>First reconnect delay. Most drops are transient, so retry quickly before backing off (as bleak-retry-connector does).</summary>
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(15);

    private readonly Lock _lifecycleGate = new();
    private readonly Lock _frameGate = new();
    private readonly SemaphoreSlim _frameSignal = new(0, 1);
    private readonly RateCounter _frames = new();
    private readonly RateCounter _packets = new();
    private readonly LogThrottle _throttle = new(TimeSpan.FromSeconds(30));
    private Rgb[] _pending = [];
    private int _pendingKelvin;
    private int _pendingBrightnessPercent;
    private bool _hasPending;
    private CancellationTokenSource? _cts;
    private Task? _run;
    private bool _disposed;
    private volatile OutputState _state = OutputState.Stopped;
    private volatile string _status = "Stopped";
    private volatile DeviceConfig _device;

    protected LightOutputBase(DeviceConfig device, ILog log)
    {
        _device = device;
        Log = log;
    }

    /// <summary>The light's current settings. Sessions read it as they go, so live changes apply without reconnecting.</summary>
    public DeviceConfig Device => _device;

    public OutputState State => _state;

    public string Status => _status;

    public double FramesPerSecond => _frames.Rate;

    public double PacketsPerSecond => _packets.Rate;

    internal event EventHandler? StatusChanged;

    public event EventHandler<string>? AddressChanged;

    protected ILog Log { get; }

    protected string Source => Device.Name;

    protected Stopwatch Clock { get; } = Stopwatch.StartNew();

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _run is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _run = Task.Run(() => RunWithRetriesAsync(token));
        }
    }

    public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
    {
        lock (_frameGate)
        {
            if (_disposed)
            {
                return;
            }

            if (_pending.Length != colors.Length)
            {
                _pending = new Rgb[colors.Length];
            }

            colors.CopyTo(_pending);
            _pendingKelvin = kelvin;
            _pendingBrightnessPercent = brightnessPercent;
            _hasPending = true;

            if (_frameSignal.CurrentCount == 0)
            {
                try
                {
                    _frameSignal.Release();
                }
                catch (SemaphoreFullException)
                {
                    // Already signalled.
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently.
                }
            }
        }
    }

    public void UpdateSettings(DeviceConfig device) => _device = device;

    public async Task StopAsync()
    {
        Task? run;
        CancellationTokenSource? cts;
        lock (_lifecycleGate)
        {
            run = _run;
            cts = _cts;
            _run = null;
            _cts = null;
        }

        if (run is null)
        {
            return;
        }

        await cts!.CancelAsync().ConfigureAwait(false);
        try
        {
            await run.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.Warn(Source, "Timed out while stopping.");
        }
        catch (OperationCanceledException)
        {
        }

        cts.Dispose();
        SetState(OutputState.Stopped, "Stopped");
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await StopAsync().ConfigureAwait(false);
        lock (_frameGate)
        {
            _frameSignal.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    protected abstract Task RunSessionAsync(CancellationToken ct);

    /// <summary>Waits until a new frame is submitted or the timeout passes. True when a frame is waiting.</summary>
    protected async Task<bool> WaitForFrameAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (HasPendingFrame)
        {
            return true;
        }

        await _frameSignal.WaitAsync(timeout, ct).ConfigureAwait(false);
        return HasPendingFrame;
    }

    protected bool HasPendingFrame
    {
        get
        {
            lock (_frameGate)
            {
                return _hasPending;
            }
        }
    }

    internal int FrameSignalCount
    {
        get
        {
            lock (_frameGate)
            {
                return _frameSignal.CurrentCount;
            }
        }
    }

    /// <summary>Copies the newest frame into <paramref name="buffer"/> (resized as needed). False if nothing new.</summary>
    protected bool TryTakeFrame(ref Rgb[] buffer) => TryTakeFrame(ref buffer, out _, out _);

    /// <summary>Copies the newest frame and optional white-temperature metadata into <paramref name="buffer"/> (resized as needed). False if nothing new.</summary>
    protected bool TryTakeFrame(ref Rgb[] buffer, out int kelvin, out int brightnessPercent)
    {
        lock (_frameGate)
        {
            if (!_hasPending)
            {
                kelvin = 0;
                brightnessPercent = 0;
                return false;
            }

            if (buffer.Length != _pending.Length)
            {
                buffer = new Rgb[_pending.Length];
            }

            _pending.CopyTo(buffer, 0);
            kelvin = _pendingKelvin;
            brightnessPercent = _pendingBrightnessPercent;
            _hasPending = false;
            if (!_disposed)
            {
                try
                {
                    _frameSignal.Wait(0);
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently.
                }
            }

            return true;
        }
    }

    protected void CountFrame() => _frames.Add();

    /// <summary>Tells listeners (the engine, then the app's settings) that the light now answers at another address.</summary>
    protected void ReportAddress(string address) => AddressChanged?.Invoke(this, address);

    protected void CountPackets(int n = 1) => _packets.Add(n);

    protected void SetState(OutputState state, string status)
    {
        if (_state == state && _status == status)
        {
            return;
        }

        _state = state;
        _status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Logs a recurring problem at most once per 30 s per key.</summary>
    protected void WarnThrottled(string key, string message, Exception? ex = null)
    {
        if (_throttle.ShouldLog(key))
        {
            Log.Warn(Source, message, ex);
        }
    }

    /// <summary>Mixes several segment colours into one (for single-colour modes), in linear light like the screen sampling.</summary>
    protected static Rgb Average(ReadOnlySpan<Rgb> colors)
    {
        switch (colors.Length)
        {
            case 0:
                return Rgb.Black;
            case 1:
                return colors[0];
        }

        double r = 0, g = 0, b = 0;
        foreach (var c in colors)
        {
            r += Srgb.ToLinear(c.R);
            g += Srgb.ToLinear(c.G);
            b += Srgb.ToLinear(c.B);
        }

        var n = colors.Length;
        return new Rgb(Srgb.FromLinear(r / n), Srgb.FromLinear(g / n), Srgb.FromLinear(b / n));
    }

    /// <summary>
    /// Mixes neighbouring colours (in linear light) down to <paramref name="target"/>'s length, so a message with room for
    /// only a few colours still covers the whole light.
    /// </summary>
    protected static void Downsample(ReadOnlySpan<Rgb> colors, Span<Rgb> target)
    {
        for (var i = 0; i < target.Length; i++)
        {
            var start = i * colors.Length / target.Length;
            var end = Math.Max(start + 1, (i + 1) * colors.Length / target.Length);
            target[i] = Average(colors[start..end]);
        }
    }

    /// <summary>
    /// Hands the newest colours to a session that is just starting. The engine stops re-submitting colours that
    /// don't change, so without this a light that reconnects during a still scene would wait for the next change.
    /// </summary>
    private void OfferLatestFrame()
    {
        lock (_frameGate)
        {
            if (_pending.Length > 0)
            {
                _hasPending = true;
            }
        }
    }

    private async Task RunWithRetriesAsync(CancellationToken ct)
    {
        var delay = FirstRetryDelay;
        while (!ct.IsCancellationRequested)
        {
            var started = Clock.Elapsed;
            try
            {
                SetState(OutputState.Connecting, "Connecting...");
                OfferLatestFrame();
                await RunSessionAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A session that ran for a while earns a fast reconnect.
                if (Clock.Elapsed - started > TimeSpan.FromSeconds(30))
                {
                    delay = FirstRetryDelay;
                }

                WarnThrottled("session:" + ex.GetType().Name + ex.Message, "Connection problem", ex);
                SetState(OutputState.Retrying, delay < TimeSpan.FromSeconds(1)
                    ? $"{ex.Message} (retrying)"
                    : $"{ex.Message} (retrying in {delay.TotalSeconds:0} s)");
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, MaxRetryDelay.TotalSeconds));
            }
        }
    }
}

/// <summary>Placeholder for a light that can't be driven on this machine (e.g. Bluetooth on a non-Windows dev box).</summary>
public sealed class UnavailableOutput(DeviceConfig device, string reason) : ILightOutput
{
    public DeviceConfig Device { get; } = device;

    public OutputState State => OutputState.Unavailable;

    public string Status { get; } = reason;

    public double FramesPerSecond => 0;

    public double PacketsPerSecond => 0;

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

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

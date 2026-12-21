using System.Diagnostics;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.Core.Engine;

/// <summary>Drives a single light with a test pattern while sync is not running.</summary>
public sealed class DeviceTestRunner : IAsyncDisposable
{
    private readonly LightOutputFactory _factory;
    private readonly Lock _gate = new();
    private readonly Stopwatch _clock = new();
    private ILightOutput? _output;
    private string? _key;
    private Timer? _timer;
    private Rgb[] _buffer = [];
    private volatile int _pattern;
    private bool _isStaticFrame;

    public DeviceTestRunner(LightOutputFactory factory) => _factory = factory;

    public ILightOutput? Output => _output;

    public string? DeviceId => _output?.Device.Id;

    public TestPattern Pattern => (TestPattern)_pattern;

    public async Task RunAsync(DeviceConfig device, TestPattern pattern)
    {
        ArgumentNullException.ThrowIfNull(device);
        var key = device.Id + "|" + LightOutputFactory.ConnectionKey(device);
        lock (_gate)
        {
            if (_output is not null && _key == key)
            {
                _isStaticFrame = false;
                _pattern = (int)pattern;
                var segments = device.EffectiveSegmentCount;
                if (_buffer.Length != segments)
                {
                    _buffer = new Rgb[segments];
                }

                _output.UpdateSettings(device.Clone());
                TestPatterns.Fill(pattern, _buffer, _clock.Elapsed.TotalSeconds);
                _output.Submit(_buffer);
                return;
            }
        }

        await StopAsync().ConfigureAwait(false);
        var output = _factory.Create(device.Clone());
        ILightOutput? replaced = null;
        Timer? replacedTimer = null;
        lock (_gate)
        {
            if (_output is not null)
            {
                replacedTimer = _timer;
                _timer = null;
                replaced = _output;
            }

            _output = output;
            _key = key;
            _isStaticFrame = false;
            _pattern = (int)pattern;
            _buffer = new Rgb[device.EffectiveSegmentCount];
            _clock.Restart();
            output.Start();
            _timer = new Timer(_ => Tick(), null, 0, 50);
        }

        if (replacedTimer is not null)
        {
            await replacedTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (replaced is not null)
        {
            await replaced.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drives raw hardware segment colours at 20 Hz without applying <see cref="DeviceConfig.Calibration"/>
    /// remapping, so interactive segment calibration lights raw hardware segment <c>k</c>.
    /// </summary>
    public async Task RunStaticFrameAsync(DeviceConfig device, ReadOnlyMemory<Rgb> hardwareColors)
    {
        ArgumentNullException.ThrowIfNull(device);
        var key = device.Id + "|" + LightOutputFactory.ConnectionKey(device);
        lock (_gate)
        {
            if (_output is not null && _key == key)
            {
                _isStaticFrame = true;
                var segments = device.EffectiveSegmentCount;
                if (_buffer.Length != segments)
                {
                    _buffer = new Rgb[segments];
                }

                CopyStaticFrame(hardwareColors.Span, _buffer);
                _output.UpdateSettings(device.Clone());
                _output.Submit(_buffer);
                return;
            }
        }

        await StopAsync().ConfigureAwait(false);
        var output = _factory.Create(device.Clone());
        ILightOutput? replaced = null;
        Timer? replacedTimer = null;
        lock (_gate)
        {
            if (_output is not null)
            {
                replacedTimer = _timer;
                _timer = null;
                replaced = _output;
            }

            _output = output;
            _key = key;
            _isStaticFrame = true;
            _buffer = new Rgb[device.EffectiveSegmentCount];
            CopyStaticFrame(hardwareColors.Span, _buffer);
            _clock.Restart();
            output.Submit(_buffer);
            output.Start();
            _timer = new Timer(_ => Tick(), null, 0, 50);
        }

        if (replacedTimer is not null)
        {
            await replacedTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (replaced is not null)
        {
            await replaced.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        Timer? timer;
        ILightOutput? output;
        lock (_gate)
        {
            timer = _timer;
            _timer = null;
            output = _output;
            _output = null;
            _key = null;
            _isStaticFrame = false;
        }

        if (timer is not null)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }

        if (output is not null)
        {
            await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private static void CopyStaticFrame(ReadOnlySpan<Rgb> source, Span<Rgb> destination)
    {
        destination.Clear();
        var count = Math.Min(source.Length, destination.Length);
        if (count > 0)
        {
            source[..count].CopyTo(destination);
        }
    }

    private void Tick()
    {
        lock (_gate)
        {
            if (_output is null)
            {
                return;
            }

            if (!_isStaticFrame)
            {
                TestPatterns.Fill((TestPattern)_pattern, _buffer, _clock.Elapsed.TotalSeconds);
            }

            _output.Submit(_buffer);
        }
    }
}

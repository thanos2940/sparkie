using System.Diagnostics;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.Core.Engine;

/// <summary>Drives a single light with a test pattern while sync is not running.</summary>
public sealed class DeviceTestRunner : IAsyncDisposable
{
    private readonly LightOutputFactory _factory;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private ILightOutput? _output;
    private string? _key;
    private Timer? _timer;
    private Rgb[] _buffer = [];
    private volatile int _pattern;

    public DeviceTestRunner(LightOutputFactory factory) => _factory = factory;

    public ILightOutput? Output => _output;

    public string? DeviceId => _output?.Device.Id;

    public TestPattern Pattern => (TestPattern)_pattern;

    public async Task RunAsync(DeviceConfig device, TestPattern pattern)
    {
        var key = device.Id + "|" + LightOutputFactory.ConnectionKey(device);
        lock (_gate)
        {
            if (_output is not null && _key == key)
            {
                _pattern = (int)pattern;
                var segments = device.EffectiveSegmentCount;
                if (_buffer.Length != segments)
                {
                    _buffer = new Rgb[segments];
                }

                _output.UpdateSettings(device.Clone());
                return;
            }
        }

        await StopAsync().ConfigureAwait(false);
        var output = _factory.Create(device.Clone());
        ILightOutput? replaced = null;
        lock (_gate)
        {
            if (_output is not null)
            {
                _timer?.Dispose();
                _timer = null;
                replaced = _output;
            }

            _output = output;
            _key = key;
            _pattern = (int)pattern;
            _buffer = new Rgb[device.EffectiveSegmentCount];
            _clock.Restart();
            output.Start();
            _timer = new Timer(_ => Tick(), null, 0, 50);
        }

        if (replaced is not null)
        {
            await replaced.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        ILightOutput? output;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            output = _output;
            _output = null;
            _key = null;
        }

        if (output is not null)
        {
            await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void Tick()
    {
        lock (_gate)
        {
            if (_output is null)
            {
                return;
            }

            TestPatterns.Fill((TestPattern)_pattern, _buffer, _clock.Elapsed.TotalSeconds);
            _output.Submit(_buffer);
        }
    }
}

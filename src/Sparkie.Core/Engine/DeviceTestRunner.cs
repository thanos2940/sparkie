using System.Diagnostics;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.Core.Engine;

/// <summary>Drives a single light with a test pattern while sync is not running.</summary>
public sealed class DeviceTestRunner : IAsyncDisposable
{
    private readonly Func<DeviceConfig, ILightOutput> _createOutput;
    private readonly Lock _gate = new();
    private readonly Stopwatch _clock = new();
    private ILightOutput? _output;
    private string? _key;
    private Timer? _timer;
    private Rgb[] _buffer = [];
    private volatile int _pattern;
    private bool _isStaticFrame;

    public DeviceTestRunner(LightOutputFactory factory)
        : this((factory ?? throw new ArgumentNullException(nameof(factory))).Create)
    {
    }

    internal DeviceTestRunner(Func<DeviceConfig, ILightOutput> createOutput) =>
        _createOutput = createOutput ?? throw new ArgumentNullException(nameof(createOutput));

    public ILightOutput? Output => _output;

    public string? DeviceId => _output?.Device.Id;

    public TestPattern Pattern => (TestPattern)_pattern;

    public Task RunAsync(DeviceConfig device, TestPattern pattern) =>
        RunCoreAsync(device, isStaticFrame: false, pattern: pattern, staticFrame: default);

    /// <summary>
    /// Drives raw hardware segment colours at 20 Hz without applying <see cref="DeviceConfig.Calibration"/>
    /// remapping, so interactive segment calibration lights raw hardware segment <c>k</c>.
    /// </summary>
    public Task RunStaticFrameAsync(DeviceConfig device, ReadOnlyMemory<Rgb> hardwareColors) =>
        RunCoreAsync(device, isStaticFrame: true, pattern: null, staticFrame: hardwareColors);

    private async Task RunCoreAsync(
        DeviceConfig device,
        bool isStaticFrame,
        TestPattern? pattern,
        ReadOnlyMemory<Rgb> staticFrame)
    {
        ArgumentNullException.ThrowIfNull(device);
        var key = device.Id + "|" + LightOutputFactory.ConnectionKey(device);
        lock (_gate)
        {
            if (_output is not null && _key == key)
            {
                _isStaticFrame = isStaticFrame;
                if (pattern is { } nextPattern)
                {
                    _pattern = (int)nextPattern;
                }

                var segments = device.EffectiveSegmentCount;
                if (_buffer.Length != segments)
                {
                    _buffer = new Rgb[segments];
                }

                _output.UpdateSettings(device.Clone());
                PopulateBuffer(isStaticFrame, pattern, staticFrame.Span);
                _output.Submit(_buffer);
                return;
            }
        }

        await StopAsync().ConfigureAwait(false);
        var output = _createOutput(device.Clone());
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
            _isStaticFrame = isStaticFrame;
            if (pattern is { } nextPattern)
            {
                _pattern = (int)nextPattern;
            }

            _buffer = new Rgb[device.EffectiveSegmentCount];
            _clock.Restart();
            PopulateBuffer(isStaticFrame, pattern, staticFrame.Span);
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

    private void PopulateBuffer(bool isStaticFrame, TestPattern? pattern, ReadOnlySpan<Rgb> staticFrame)
    {
        if (isStaticFrame)
        {
            CopyStaticFrame(staticFrame, _buffer);
        }
        else
        {
            TestPatterns.Fill(pattern!.Value, _buffer, _clock.Elapsed.TotalSeconds);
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

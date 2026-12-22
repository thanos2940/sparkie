using Sparkie.Core.Capture;
using Sparkie.Core.Color;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>Configurable in-memory <see cref="IScreenCapture"/> for solid, split, and alternating test frames.</summary>
public sealed class FakeScreenCapture : IScreenCapture
{
    private readonly int _width;
    private readonly int _height;
    private readonly byte[] _primaryBgra;
    private readonly byte[]? _alternateBgra;
    private readonly ScreenFrame _primaryFrame;
    private readonly ScreenFrame? _alternateFrame;
    private readonly bool _incrementSequence;
    private readonly Action? _onDispose;
    private long _sequence;
    private int _frameCount;
    private int _disposes;

    private FakeScreenCapture(
        int width,
        int height,
        byte[] primaryBgra,
        byte[]? alternateBgra,
        string description,
        bool incrementSequence,
        long initialSequence,
        Action? onDispose)
    {
        _width = width;
        _height = height;
        _primaryBgra = primaryBgra;
        _alternateBgra = alternateBgra;
        _primaryFrame = new ScreenFrame(width, height, primaryBgra, initialSequence);
        _alternateFrame = alternateBgra is null ? null : new ScreenFrame(width, height, alternateBgra, initialSequence);
        Description = description;
        _incrementSequence = incrementSequence;
        _sequence = initialSequence - 1;
        _onDispose = onDispose;
    }

    public string Description { get; }

    public int Disposes => Volatile.Read(ref _disposes);

    /// <summary>The newest captured frame shows the two halves swapped.</summary>
    public bool ShowsAlternate => _alternateBgra is not null && Volatile.Read(ref _frameCount) is > 0 and var count && (count & 1) == 0;

    public static FakeScreenCapture Solid(
        Rgb color,
        int width = 32,
        int height = 18,
        string description = "solid",
        bool incrementSequence = false,
        long initialSequence = 1,
        Action? onDispose = null) =>
        new(width, height, BuildSolidBgra(width, height, color), null, description, incrementSequence, initialSequence, onDispose);

    public static FakeScreenCapture Split(
        Rgb? left = null,
        Rgb? right = null,
        int width = 32,
        int height = 18,
        string description = "split",
        bool alternate = false,
        bool incrementSequence = false,
        long initialSequence = 1,
        Action? onDispose = null)
    {
        var leftColor = left ?? new Rgb(255, 0, 0);
        var rightColor = right ?? new Rgb(0, 0, 255);
        var primary = BuildSplitBgra(width, height, leftColor, rightColor);
        var secondary = alternate ? BuildSplitBgra(width, height, rightColor, leftColor) : null;
        return new FakeScreenCapture(width, height, primary, secondary, description, incrementSequence, initialSequence, onDispose);
    }

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        var useAlternate = _alternateBgra is not null && (Interlocked.Increment(ref _frameCount) & 1) == 0;
        if (!_incrementSequence)
        {
            return useAlternate ? _alternateFrame : _primaryFrame;
        }

        var bgra = useAlternate ? _alternateBgra! : _primaryBgra;
        return new ScreenFrame(_width, _height, bgra, Interlocked.Increment(ref _sequence));
    }

    public void Dispose()
    {
        if (Interlocked.Increment(ref _disposes) == 1)
        {
            _onDispose?.Invoke();
        }
    }

    private static byte[] BuildSolidBgra(int width, int height, Rgb color)
    {
        var data = new byte[width * height * 4];
        for (var i = 0; i < data.Length; i += 4)
        {
            data[i] = color.B;
            data[i + 1] = color.G;
            data[i + 2] = color.R;
            data[i + 3] = 255;
        }

        return data;
    }

    private static byte[] BuildSplitBgra(int width, int height, Rgb left, Rgb right)
    {
        var data = new byte[width * height * 4];
        var half = width / 2;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = x < half ? left : right;
                var i = ((y * width) + x) * 4;
                data[i] = c.B;
                data[i + 1] = c.G;
                data[i + 2] = c.R;
                data[i + 3] = 255;
            }
        }

        return data;
    }
}

/// <summary>Configurable in-memory <see cref="IScreenCaptureProvider"/> tracking creation and disposal counts.</summary>
public sealed class FakeScreenCaptureProvider : IScreenCaptureProvider
{
    public static readonly IReadOnlyList<MonitorDescriptor> DefaultMonitors =
        [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 1920, 1080, true)];

    private readonly Func<int, CaptureSettings, Action, IScreenCapture> _factory;
    private int _createCount;
    private int _disposeCount;

    public FakeScreenCaptureProvider(Func<int, IScreenCapture> factory)
        : this((attempt, _) => factory(attempt))
    {
    }

    public FakeScreenCaptureProvider(Func<int, CaptureSettings, IScreenCapture> factory)
    {
        _factory = (attempt, settings, _) => factory(attempt, settings);
        SupportedBackends = [CaptureBackendKind.Auto];
        Monitors = DefaultMonitors;
    }

    private FakeScreenCaptureProvider(
        Func<int, Action, IScreenCapture> factory,
        IReadOnlyList<CaptureBackendKind> supportedBackends,
        IReadOnlyList<MonitorDescriptor> monitors)
    {
        _factory = (attempt, _, onDispose) => factory(attempt, onDispose);
        SupportedBackends = supportedBackends;
        Monitors = monitors;
    }

    public int CreateCount => Volatile.Read(ref _createCount);

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; init; }

    public IReadOnlyList<MonitorDescriptor> Monitors { get; init; }

    public static FakeScreenCaptureProvider Solid(
        Rgb color,
        int width = 32,
        int height = 18,
        string description = "solid",
        bool incrementSequence = false,
        long initialSequence = 1,
        IReadOnlyList<MonitorDescriptor>? monitors = null,
        IReadOnlyList<CaptureBackendKind>? supportedBackends = null) =>
        new(
            (_, onDispose) => FakeScreenCapture.Solid(color, width, height, description, incrementSequence, initialSequence, onDispose),
            supportedBackends ?? [CaptureBackendKind.TestRainbow],
            monitors ?? []);

    public static FakeScreenCaptureProvider Split(
        Rgb? left = null,
        Rgb? right = null,
        int width = 32,
        int height = 18,
        string description = "split",
        bool alternate = false,
        bool incrementSequence = false,
        long initialSequence = 1,
        IReadOnlyList<MonitorDescriptor>? monitors = null,
        IReadOnlyList<CaptureBackendKind>? supportedBackends = null) =>
        new(
            (_, onDispose) => FakeScreenCapture.Split(left, right, width, height, description, alternate, incrementSequence, initialSequence, onDispose),
            supportedBackends ?? [CaptureBackendKind.TestRainbow],
            monitors ?? []);

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => Monitors;

    public IScreenCapture Create(CaptureSettings settings) =>
        _factory(Interlocked.Increment(ref _createCount), settings, () => Interlocked.Increment(ref _disposeCount));
}

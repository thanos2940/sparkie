using System.Diagnostics;
using Sparkie.Core.Capture;
using Sparkie.Core.Logging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// DXGI Desktop Duplication. The desktop texture is copied into a mip-mapped texture on the GPU, GenerateMips
/// box-filters it down in linear light, and only the small mip level (~160 px wide) is read back, so the CPU never
/// touches a full-resolution frame. HDR desktops are captured in their native 16-bit float format and converted
/// using the monitor's SDR content brightness, so colours look as they do on screen instead of washed out.
/// </summary>
internal sealed class DxgiScreenCapture : IScreenCapture
{
    private const string ProtectedContentNotice =
        "Protected (DRM) video is blacked out in screen captures, so the lights stay dark for it. Turning off hardware acceleration in the browser usually helps.";

    private static readonly FeatureLevel[] FeatureLevels =
        [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];

    private readonly WindowsMonitor _monitor;
    private readonly string _monitorLabel;
    private readonly TargetMonitorWatcher _targetMonitorWatcher;
    private readonly IDXGIAdapter1 _adapter;
    private readonly IDXGIOutput _output;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly D3D11MipDownscaler _downscaler;
    private readonly uint _fullWidth;
    private readonly uint _fullHeight;
    private readonly int _width;
    private readonly int _height;
    private readonly bool _hdrOutput;
    private readonly ILog _log;
    private readonly DxgiReadback _readback = new();
    private readonly Func<bool, ScreenFrame?> _tryReadback;
    private string _description;
    private bool _hasFrame;
    private bool _disposed;

    public DxgiScreenCapture(WindowsMonitor monitor, int maxWidth, ILog log, string? monitorId = null)
    {
        _log = log;
        _tryReadback = TryReadback;
        _monitor = monitor;
        _monitorLabel = Monitors.LabelOf(monitor);
        _targetMonitorWatcher = new TargetMonitorWatcher(
            monitorId,
            monitor.DeviceName,
            static id => Monitors.Resolve(id).DeviceName);
        (_adapter, _output) = FindOutput(monitor.DeviceName);
        try
        {
            var outputDescription = _output.Description;
            if (outputDescription.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
            {
                throw new NotSupportedException("Rotated displays are not supported by Desktop Duplication.");
            }

            using (var output6 = _output.QueryInterfaceOrNull<IDXGIOutput6>())
            {
                _hdrOutput = output6?.Description1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
            }

            D3D11.D3D11CreateDevice(_adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, FeatureLevels, out ID3D11Device device, out ID3D11DeviceContext context)
                .CheckError();
            _device = device;
            _context = context;

            _duplication = Duplicate(_output, _device, D3D11MipDownscaler.SupportsMipAutogen(_device, Format.R16G16B16A16_Float), _hdrOutput);
            var mode = _duplication.Description.ModeDescription;
            if (mode.Format != Format.Unknown && !D3D11MipDownscaler.IsSupportedFormat(mode.Format))
            {
                throw new NotSupportedException($"Unexpected desktop format {mode.Format}.");
            }

            _fullWidth = mode.Width;
            _fullHeight = mode.Height;
            (_, _width, _height) = D3D11MipDownscaler.ComputeMipDimensions(_fullWidth, _fullHeight, maxWidth);
            _downscaler = new D3D11MipDownscaler(
                _device,
                _context,
                maxWidth,
                () => DisplayConfig.TryGetSdrWhiteLevel(_monitor.DeviceName),
                _hdrOutput);
            _description = Describe();
        }
        catch
        {
            DisposeResources();
            throw;
        }
    }

    public string Description => _description;

    public string? Notice { get; private set; }

    public ScreenFrame? CaptureFrame(int timeoutMs) => CaptureFrame(timeoutMs, settled: false);

    public ScreenFrame? CaptureFrame(int timeoutMs, bool settled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _targetMonitorWatcher.ThrowIfTargetChanged();

        if (_readback.TakeSummary() is { } summary)
        {
            _log.Debug("Capture", summary);
        }

        var queued = _downscaler.HasFreeSlot && TryAcquireAndQueueFrame(timeoutMs, settled);
        return _readback.Read(queued, timeoutMs, _tryReadback);
    }

    private bool TryAcquireAndQueueFrame(int timeoutMs, bool settled)
    {
        var budgetMs = Math.Max(0, timeoutMs);
        var startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            var elapsedMs = (int)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            var remainingMs = Math.Max(0, budgetMs - elapsedMs);
            var acquireTimeoutMs = _downscaler.GetAcquireTimeoutMs(remainingMs);
            var result = _duplication.AcquireNextFrame((uint)acquireTimeoutMs, out var info, out var resource);
            var acquired = false;
            try
            {
                if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                {
                    return false;
                }

                if (result.Code == Vortice.DXGI.ResultCode.AccessLost.Code)
                {
                    throw new IOException("Desktop capture was interrupted (display mode change, UAC prompt or fullscreen switch).");
                }

                result.CheckError();
                acquired = true;

                // LastPresentTime == 0 means only the mouse moved; the desktop image is unchanged.
                if (info.LastPresentTime == 0 && (_hasFrame || _downscaler.HasInFlight))
                {
                    if (DxgiCapturePolicy.ShouldRetryCursorOnlyFrame(
                        _downscaler.HasInFlight,
                        settled,
                        Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                        budgetMs))
                    {
                        continue;
                    }

                    return false;
                }

                using var texture = resource!.QueryInterface<ID3D11Texture2D>();
                if (!_downscaler.QueueFrame(texture, info.ProtectedContentMaskedOut, out var metadataChanged))
                {
                    throw new InvalidOperationException("Staging ring had no free slot after acquiring a frame.");
                }

                if (metadataChanged)
                {
                    _description = Describe();
                }

                return true;
            }
            finally
            {
                resource?.Dispose();
                if (acquired)
                {
                    _duplication.ReleaseFrame();
                }
            }
        }
    }

    private ScreenFrame? TryReadback(bool newest)
    {
        var frame = _downscaler.TryReadback(newest, out var slot, out var sdrWhiteChanged);
        if (frame is null)
        {
            return null;
        }

        _readback.Delivered(slot.QueuedAt);

        if (sdrWhiteChanged)
        {
            _description = Describe();
        }

        Notice = slot.ProtectedContent ? ProtectedContentNotice : null;
        _hasFrame = true;
        return frame;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeResources();
    }

    private string Describe()
    {
        var text = $"Desktop Duplication · {_monitorLabel} · {_fullWidth}×{_fullHeight} → {_width}×{_height}";
        if (_downscaler is not null && _downscaler.SourceFormat == Format.R16G16B16A16_Float)
        {
            return text + $" · HDR, SDR white {_downscaler.SdrWhite * 80:0} nits";
        }

        return _downscaler is not null && _downscaler.SourceFormat != Format.Unknown && !_downscaler.LinearMips
            ? text + " · gamma-space downscale"
            : text;
    }

    private void DisposeResources()
    {
        _targetMonitorWatcher?.Dispose();
        _downscaler?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _output?.Dispose();
        _adapter?.Dispose();
    }

    private static IDXGIOutputDuplication Duplicate(IDXGIOutput output, ID3D11Device device, bool acceptHdr, bool isHdrOutput)
    {
        // DuplicateOutput1 needs per-monitor DPI awareness. Listing FP16 gets HDR desktops in their own format;
        // with only 8-bit listed, Windows clips them and everything brighter than 80 nits turns white.
        using (var output5 = output.QueryInterfaceOrNull<IDXGIOutput5>())
        {
            if (output5 is not null)
            {
                try
                {
                    Format[] formats = acceptHdr
                        ? [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm]
                        : [Format.B8G8R8A8_UNorm];
                    return output5.DuplicateOutput1(device, formats);
                }
                catch (SharpGen.Runtime.SharpGenException ex)
                {
                    if (!DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput, ex.ResultCode.Code))
                    {
                        throw;
                    }
                }
            }
            else if (!DxgiCapturePolicy.ShouldFallbackToSdrDuplicateOutput(isHdrOutput, duplicateOutput1HResult: null))
            {
                throw new InvalidOperationException("HDR Desktop Duplication requires IDXGIOutput5.");
            }
        }

        using var output1 = output.QueryInterface<IDXGIOutput1>();
        return output1.DuplicateOutput(device);
    }

    private static (IDXGIAdapter1 Adapter, IDXGIOutput Output) FindOutput(string deviceName)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; ; a++)
        {
            IDXGIAdapter1? adapter = null;
            try
            {
                if (factory.EnumAdapters1(a, out adapter).Failure)
                {
                    break;
                }

                for (uint o = 0; ; o++)
                {
                    IDXGIOutput? output = null;
                    try
                    {
                        if (adapter.EnumOutputs(o, out output).Failure)
                        {
                            break;
                        }

                        if (string.Equals(output.Description.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                        {
                            var foundAdapter = adapter;
                            var foundOutput = output;
                            adapter = null;
                            output = null;
                            return (foundAdapter, foundOutput);
                        }
                    }
                    finally
                    {
                        output?.Dispose();
                    }
                }
            }
            finally
            {
                adapter?.Dispose();
            }
        }

        throw new InvalidOperationException($"No DXGI output found for {deviceName}.");
    }
}

using System.Diagnostics;
using Sparkie.Core.Capture;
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

    /// <summary>How often the SDR content brightness is re-read, so moving Windows' slider takes effect while syncing.</summary>
    private static readonly TimeSpan WhiteLevelRefresh = TimeSpan.FromSeconds(2);

    private readonly WindowsMonitor _monitor;
    private readonly string _monitorLabel;
    private readonly TargetMonitorWatcher _targetMonitorWatcher;
    private readonly IDXGIAdapter1 _adapter;
    private readonly IDXGIOutput _output;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly uint _fullWidth;
    private readonly uint _fullHeight;
    private readonly uint _mipLevel;
    private readonly int _width;
    private readonly int _height;
    private readonly bool _hdrOutput;
    private readonly byte[][] _buffers;
    private AsyncDisplayRefresher<float?>? _sdrWhiteRefresher;
    private Format _sourceFormat = Format.Unknown;
    private ID3D11Texture2D? _mipTexture;
    private ID3D11ShaderResourceView? _mipView;
    private readonly ID3D11Texture2D?[] _staging = new ID3D11Texture2D?[DxgiStagingRing.SlotCount];
    private readonly DxgiStagingRing _stagingRing = new();
    private bool _linearMips;
    private float _sdrWhite = ScRgb.DefaultSdrWhite;
    private bool _sdrWhiteRefreshStarted;
    private string _description;
    private long _sequence;
    private bool _hasFrame;
    private bool _disposed;

    public DxgiScreenCapture(WindowsMonitor monitor, int maxWidth, string? monitorId = null)
    {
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
                throw new NotSupportedException("Rotated displays are captured with GDI.");
            }

            using (var output6 = _output.QueryInterfaceOrNull<IDXGIOutput6>())
            {
                _hdrOutput = output6?.Description1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
            }

            D3D11.D3D11CreateDevice(_adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, FeatureLevels, out ID3D11Device device, out ID3D11DeviceContext context)
                .CheckError();
            _device = device;
            _context = context;

            _duplication = Duplicate(_output, _device, Supports(_device, Format.R16G16B16A16_Float), _hdrOutput);
            var mode = _duplication.Description.ModeDescription;
            if (mode.Format != Format.Unknown && !IsSupportedFormat(mode.Format))
            {
                throw new NotSupportedException($"Unexpected desktop format {mode.Format}.");
            }

            _fullWidth = mode.Width;
            _fullHeight = mode.Height;

            var target = (uint)Math.Clamp(maxWidth, 16, 1024);
            while ((_fullWidth >> (int)_mipLevel) > target && (_fullWidth >> (int)(_mipLevel + 1)) >= 16)
            {
                _mipLevel++;
            }

            _width = (int)Math.Max(1, _fullWidth >> (int)_mipLevel);
            _height = (int)Math.Max(1, _fullHeight >> (int)_mipLevel);
            _buffers = [new byte[_width * _height * 4], new byte[_width * _height * 4]];
            InitializeSdrWhiteTracking(_hdrOutput, () => DisplayConfig.TryGetSdrWhiteLevel(_monitor.DeviceName));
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

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _targetMonitorWatcher.ThrowIfTargetChanged();

        if (_stagingRing.HasFreeSlot)
        {
            TryAcquireAndQueueFrame(timeoutMs);
        }

        return TryReadbackOldestFrame();
    }

    private bool TryAcquireAndQueueFrame(int timeoutMs)
    {
        var budgetMs = Math.Max(0, timeoutMs);
        var startTimestamp = Stopwatch.GetTimestamp();
        var protectedContent = false;
        while (true)
        {
            var elapsedMs = (int)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            var remainingMs = Math.Max(0, budgetMs - elapsedMs);
            var acquireTimeoutMs = _stagingRing.GetAcquireTimeoutMs(remainingMs);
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
                if (info.LastPresentTime == 0 && (_hasFrame || _stagingRing.HasInFlight))
                {
                    if (_stagingRing.HasInFlight)
                    {
                        return false;
                    }

                    if (Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds < budgetMs)
                    {
                        continue;
                    }

                    return false;
                }

                protectedContent = info.ProtectedContentMaskedOut;
                using var texture = resource!.QueryInterface<ID3D11Texture2D>();
                var format = texture.Description.Format;
                if (format != _sourceFormat || _mipTexture is null)
                {
                    Prepare(format);
                }

                _context.CopySubresourceRegion(_mipTexture, 0, 0, 0, 0, texture, 0);
                break;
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

        _context.GenerateMips(_mipView);
        if (!_stagingRing.TryReserveWriteSlot(protectedContent, out var writeSlot))
        {
            throw new InvalidOperationException("Staging ring had no free slot after acquiring a frame.");
        }

        _context.CopySubresourceRegion(_staging[writeSlot]!, 0, 0, 0, 0, _mipTexture, _mipLevel);
        _context.Flush();
        return true;
    }

    private ScreenFrame? TryReadbackOldestFrame()
    {
        if (!_stagingRing.TryPeekInFlight(out var readSlot))
        {
            return null;
        }

        var staging = _staging[readSlot.Index]!;
        var mapResult = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var mapped);
        if (mapResult.Code == Vortice.DXGI.ResultCode.WasStillDrawing.Code)
        {
            return null;
        }

        if (mapResult.Failure)
        {
            mapResult.CheckError();
        }

        // Two buffers in turn: the engine is still reading the previous frame while this one is written.
        var pixels = _buffers[_sequence & 1];
        var hdr = _sourceFormat == Format.R16G16B16A16_Float;
        try
        {
            if (hdr)
            {
                RefreshSdrWhite();
                ReadHdr(mapped, pixels);
            }
            else
            {
                ReadSdr(mapped, pixels);
            }
        }
        finally
        {
            _context.Unmap(staging, 0);
        }

        Notice = readSlot.ProtectedContent ? ProtectedContentNotice : null;
        _stagingRing.CompleteReadback();
        _hasFrame = true;
        return new ScreenFrame(_width, _height, pixels, ++_sequence);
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

    /// <summary>(Re)creates the GPU textures for the desktop's pixel format, which is only known once a frame arrives.</summary>
    private void Prepare(Format source)
    {
        DisposeStagingTextures();
        _stagingRing.Reset();
        _mipView?.Dispose();
        _mipTexture?.Dispose();
        _mipView = null;
        _mipTexture = null;

        if (!IsSupportedFormat(source))
        {
            throw new NotSupportedException($"Unexpected desktop format {source}.");
        }

        Format mipFormat;
        if (source == Format.R16G16B16A16_Float)
        {
            // scRGB is linear light already, so the mip chain averages light correctly as it is.
            mipFormat = source;
            _linearMips = true;
        }
        else
        {
            // An sRGB view makes the GPU decode, average in linear light, and re-encode each mip level.
            _linearMips = Supports(_device, Format.B8G8R8A8_UNorm_SRgb);
            mipFormat = _linearMips ? Format.B8G8R8A8_UNorm_SRgb : Format.B8G8R8A8_UNorm;
        }

        _mipTexture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = _fullWidth,
            Height = _fullHeight,
            MipLevels = _mipLevel + 1,
            ArraySize = 1,
            Format = mipFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            MiscFlags = ResourceOptionFlags.GenerateMips,
        });
        _mipView = _device.CreateShaderResourceView(_mipTexture);
        var stagingDescription = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = mipFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        };
        for (var i = 0; i < _staging.Length; i++)
        {
            _staging[i] = _device.CreateTexture2D(stagingDescription);
        }
        _sourceFormat = source;
        _description = Describe();
    }

    private unsafe void ReadSdr(MappedSubresource mapped, byte[] pixels)
    {
        var rowBytes = _width * 4;
        var source = (byte*)mapped.DataPointer;
        for (var y = 0; y < _height; y++)
        {
            new ReadOnlySpan<byte>(source + ((nint)y * mapped.RowPitch), rowBytes).CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
        }
    }

    private unsafe void ReadHdr(MappedSubresource mapped, byte[] pixels)
    {
        var rowBytes = _width * 4;
        var source = (byte*)mapped.DataPointer;
        for (var y = 0; y < _height; y++)
        {
            var row = new ReadOnlySpan<Half>(source + ((nint)y * mapped.RowPitch), _width * 4);
            ScRgb.ToBgra(row, pixels.AsSpan(y * rowBytes, rowBytes), _sdrWhite);
        }
    }

    internal float SdrWhite => _sdrWhite;

    internal AsyncDisplayRefresher<float?>? SdrWhiteRefresher => _sdrWhiteRefresher;

    internal void InitializeSdrWhiteTracking(
        bool hdrOutput,
        Func<float?> querySdrWhiteLevel,
        TimeProvider? timeProvider = null)
    {
        _sdrWhite = ScRgb.DefaultSdrWhite;
        _sdrWhiteRefreshStarted = hdrOutput;
        _sdrWhiteRefresher = new AsyncDisplayRefresher<float?>(
            initialValue: null,
            WhiteLevelRefresh,
            querySdrWhiteLevel,
            triggerInitialRefresh: hdrOutput,
            timeProvider: timeProvider);
    }

    internal void RefreshSdrWhite()
    {
        if (!_sdrWhiteRefreshStarted)
        {
            _sdrWhiteRefreshStarted = true;
            _sdrWhiteRefresher?.TriggerRefresh();
        }

        if (_sdrWhiteRefresher?.GetValue() is float white && Math.Abs(_sdrWhite - white) > 0.001f)
        {
            _sdrWhite = white;
            _description = Describe();
        }
    }

    private string Describe()
    {
        var text = $"Desktop Duplication · {_monitorLabel} · {_fullWidth}×{_fullHeight} → {_width}×{_height}";
        if (_sourceFormat == Format.R16G16B16A16_Float)
        {
            return text + $" · HDR, SDR white {_sdrWhite * 80:0} nits";
        }

        return _sourceFormat != Format.Unknown && !_linearMips ? text + " · gamma-space downscale" : text;
    }

    private void DisposeStagingTextures()
    {
        for (var i = 0; i < _staging.Length; i++)
        {
            _staging[i]?.Dispose();
            _staging[i] = null;
        }
    }

    private void DisposeResources()
    {
        _targetMonitorWatcher?.Dispose();
        _sdrWhiteRefresher?.Dispose();
        DisposeStagingTextures();
        _stagingRing.Reset();
        _mipView?.Dispose();
        _mipTexture?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _output?.Dispose();
        _adapter?.Dispose();
    }

    /// <summary>Whether <see cref="DxgiScreenCapture"/> can process frames in <paramref name="format"/>.</summary>
    private static bool IsSupportedFormat(Format format) => format is
        Format.R16G16B16A16_Float or
        Format.B8G8R8A8_UNorm or
        Format.B8G8R8A8_UNorm_SRgb;

    /// <summary>Whether the GPU can render into <paramref name="format"/> and build its mip chain.</summary>
    private static bool Supports(ID3D11Device device, Format format)
    {
        const FormatSupport needed = FormatSupport.Texture2D | FormatSupport.RenderTarget | FormatSupport.MipAutogen;
        try
        {
            return (device.CheckFormatSupport(format) & needed) == needed;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return false;
        }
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

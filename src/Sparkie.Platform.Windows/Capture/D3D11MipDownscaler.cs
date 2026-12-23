using System.Diagnostics;
using Sparkie.Core.Capture;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// Shared D3D11 GPU mip-chain downscaler and staging-ring readback pipeline used by both
/// <see cref="DxgiScreenCapture"/> and <see cref="WgcScreenCapture"/>. Copies a full-size GPU texture into a
/// mip-mapped texture, runs <c>GenerateMips</c> in linear light (sRGB or scRGB FP16), copies only the small
/// target mip level into a staging ring, and reads back BGRA8 bytes (converting scRGB HDR via
/// <see cref="ScRgb.ToBgra"/> using the monitor's SDR white level).
/// </summary>
internal sealed class D3D11MipDownscaler : IDisposable
{
    private static readonly TimeSpan WhiteLevelRefresh = TimeSpan.FromSeconds(2);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly int _maxWidth;
    private AsyncDisplayRefresher<float?>? _sdrWhiteRefresher;
    private readonly ID3D11Texture2D?[] _staging = new ID3D11Texture2D?[DxgiStagingRing.SlotCount];
    private readonly DxgiStagingRing _stagingRing = new();

    private Format _sourceFormat = Format.Unknown;
    private ID3D11Texture2D? _mipTexture;
    private ID3D11ShaderResourceView? _mipView;
    private byte[][] _buffers = [];
    private uint _fullWidth;
    private uint _fullHeight;
    private uint _mipLevel;
    private int _width;
    private int _height;
    private bool _linearMips;
    private float _sdrWhite = ScRgb.DefaultSdrWhite;
    private bool _sdrWhiteRefreshStarted;
    private long _sequence;
    private bool _disposed;

    public D3D11MipDownscaler(
        ID3D11Device device,
        ID3D11DeviceContext context,
        int maxWidth,
        Func<float?> sdrWhiteQuery,
        bool initialHdrOutput)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _maxWidth = Math.Clamp(maxWidth, 16, 1024);
        InitializeSdrWhiteTracking(initialHdrOutput, sdrWhiteQuery);
    }

    public uint FullWidth => _fullWidth;

    public uint FullHeight => _fullHeight;

    public int Width => _width;

    public int Height => _height;

    public Format SourceFormat => _sourceFormat;

    public bool LinearMips => _linearMips;

    public float SdrWhite => _sdrWhite;

    public bool HasFreeSlot => _stagingRing.HasFreeSlot;

    public bool HasInFlight => _stagingRing.HasInFlight;

    public int GetAcquireTimeoutMs(int remainingMs) => _stagingRing.GetAcquireTimeoutMs(remainingMs);

    public static (uint MipLevel, int Width, int Height) ComputeMipDimensions(uint fullWidth, uint fullHeight, int maxWidth)
    {
        var target = (uint)Math.Clamp(maxWidth, 16, 1024);
        uint mipLevel = 0;
        while ((fullWidth >> (int)mipLevel) > target && (fullWidth >> (int)(mipLevel + 1)) >= 16)
        {
            mipLevel++;
        }

        var width = (int)Math.Max(1, fullWidth >> (int)mipLevel);
        var height = (int)Math.Max(1, fullHeight >> (int)mipLevel);
        return (mipLevel, width, height);
    }

    public static bool IsSupportedFormat(Format format) => format is
        Format.R16G16B16A16_Float or
        Format.B8G8R8A8_UNorm or
        Format.B8G8R8A8_UNorm_SRgb;

    /// <summary>Whether the GPU can render into <paramref name="format"/> and build its mip chain.</summary>
    public static bool SupportsMipAutogen(ID3D11Device device, Format format)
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

    /// <summary>
    /// Ensures GPU mip textures, staging ring textures, and CPU pixel buffers match
    /// (<paramref name="fullWidth"/>, <paramref name="fullHeight"/>, <paramref name="sourceFormat"/>).
    /// Returns true if resources were (re)created.
    /// </summary>
    public bool EnsurePrepared(uint fullWidth, uint fullHeight, Format sourceFormat)
    {
        if (_mipTexture is not null &&
            _fullWidth == fullWidth &&
            _fullHeight == fullHeight &&
            _sourceFormat == sourceFormat)
        {
            return false;
        }

        if (!IsSupportedFormat(sourceFormat))
        {
            throw new NotSupportedException($"Unexpected capture format {sourceFormat}.");
        }

        var leavingHdr = _sourceFormat == Format.R16G16B16A16_Float && sourceFormat != Format.R16G16B16A16_Float;
        DisposeGpuTextures();
        _stagingRing.Reset();
        if (leavingHdr)
        {
            ResetSdrWhite(triggerRefresh: false);
        }

        (_mipLevel, _width, _height) = ComputeMipDimensions(fullWidth, fullHeight, _maxWidth);
        _fullWidth = fullWidth;
        _fullHeight = fullHeight;

        Format mipFormat;
        if (sourceFormat == Format.R16G16B16A16_Float)
        {
            // scRGB is linear light already, so the mip chain averages light correctly as it is.
            mipFormat = sourceFormat;
            _linearMips = true;
        }
        else
        {
            // An sRGB view makes the GPU decode, average in linear light, and re-encode each mip level.
            _linearMips = SupportsMipAutogen(_device, Format.B8G8R8A8_UNorm_SRgb);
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

        var requiredBytes = _width * _height * 4;
        if (_buffers.Length != 2 || _buffers[0].Length != requiredBytes)
        {
            _buffers = [new byte[requiredBytes], new byte[requiredBytes]];
        }

        _sourceFormat = sourceFormat;
        return true;
    }

    /// <summary>
    /// Copies <paramref name="sourceTexture"/> into mip 0, builds the GPU mip chain, and queues the
    /// downscaled mip into the next free staging slot.
    /// </summary>
    public bool QueueFrame(ID3D11Texture2D sourceTexture, bool protectedContent, out bool metadataChanged)
    {
        var desc = sourceTexture.Description;
        metadataChanged = EnsurePrepared(desc.Width, desc.Height, desc.Format);

        if (!_stagingRing.TryReserveWriteSlot(protectedContent, out var writeSlot, Stopwatch.GetTimestamp()))
        {
            return false;
        }

        _context.CopySubresourceRegion(_mipTexture!, 0, 0, 0, 0, sourceTexture, 0);
        _context.GenerateMips(_mipView!);
        _context.CopySubresourceRegion(_staging[writeSlot]!, 0, 0, 0, 0, _mipTexture!, _mipLevel);
        _context.Flush();
        return true;
    }

    /// <summary>
    /// Attempts a non-blocking readback of the oldest or the newest in-flight staging texture. Reading the newest one
    /// drops the older ones. Returns null if no frame is in flight or the GPU is still drawing.
    /// </summary>
    public ScreenFrame? TryReadback(bool newest, out DxgiStagingSlot slot, out bool sdrWhiteChanged)
    {
        sdrWhiteChanged = false;
        if (!(newest ? _stagingRing.TryPeekNewest(out slot) : _stagingRing.TryPeekInFlight(out slot)))
        {
            return null;
        }

        var staging = _staging[slot.Index]!;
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
                sdrWhiteChanged = RefreshSdrWhite();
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

        slot = newest ? _stagingRing.CompleteNewest() : _stagingRing.CompleteReadback();
        return new ScreenFrame(_width, _height, pixels, ++_sequence);
    }

    /// <summary>
    /// Synchronous readback of a single frame (useful when a single fresh WGC frame has arrived and should be
    /// delivered immediately without waiting for another call).
    /// </summary>
    public ScreenFrame? QueueAndReadback(ID3D11Texture2D sourceTexture, bool protectedContent, out bool metadataChanged)
    {
        var desc = sourceTexture.Description;
        metadataChanged = EnsurePrepared(desc.Width, desc.Height, desc.Format);

        _context.CopySubresourceRegion(_mipTexture!, 0, 0, 0, 0, sourceTexture, 0);
        _context.GenerateMips(_mipView!);
        var staging = _staging[0]!;
        _context.CopySubresourceRegion(staging, 0, 0, 0, 0, _mipTexture!, _mipLevel);

        var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        var pixels = _buffers[_sequence & 1];
        var hdr = _sourceFormat == Format.R16G16B16A16_Float;
        try
        {
            if (hdr)
            {
                if (RefreshSdrWhite())
                {
                    metadataChanged = true;
                }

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

        return new ScreenFrame(_width, _height, pixels, ++_sequence);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sdrWhiteRefresher?.Dispose();
        DisposeGpuTextures();
        _stagingRing.Reset();
    }

    private void DisposeGpuTextures()
    {
        for (var i = 0; i < _staging.Length; i++)
        {
            _staging[i]?.Dispose();
            _staging[i] = null;
        }

        _mipView?.Dispose();
        _mipTexture?.Dispose();
        _mipView = null;
        _mipTexture = null;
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
            timeProvider: timeProvider,
            publishNullResults: true);
    }

    /// <summary>
    /// Resets cached SDR white-level state (for example when leaving HDR or moving a captured window to a different
    /// monitor). Returns true when the active <see cref="SdrWhite"/> value changed.
    /// </summary>
    internal bool ResetSdrWhite(bool triggerRefresh)
    {
        var changed = Math.Abs(_sdrWhite - ScRgb.DefaultSdrWhite) > 0.001f;
        _sdrWhite = ScRgb.DefaultSdrWhite;
        _sdrWhiteRefreshStarted = triggerRefresh;
        _sdrWhiteRefresher?.Reset(value: null, triggerRefresh: triggerRefresh);
        return changed;
    }

    /// <summary>Picks up the monitor's latest SDR white level. Returns true when it changed.</summary>
    internal bool RefreshSdrWhite()
    {
        if (!_sdrWhiteRefreshStarted)
        {
            _sdrWhiteRefreshStarted = true;
            _sdrWhiteRefresher?.TriggerRefresh();
        }

        var resolved = _sdrWhiteRefresher?.GetValue() ?? ScRgb.DefaultSdrWhite;
        if (Math.Abs(_sdrWhite - resolved) > 0.001f)
        {
            _sdrWhite = resolved;
            return true;
        }

        return false;
    }
}

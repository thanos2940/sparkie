using System.Runtime.InteropServices;
using Sparkie.Core.Capture;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// DXGI Desktop Duplication. The desktop texture is copied into a mip-mapped texture on the GPU,
/// GenerateMips box-filters it down, and only the small mip level (~160 px wide) is read back,
/// so the CPU never touches a full-resolution frame.
/// </summary>
internal sealed class DxgiScreenCapture : IScreenCapture
{
    private static readonly FeatureLevel[] FeatureLevels =
        [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];

    private readonly IDXGIAdapter1 _adapter;
    private readonly IDXGIOutput _output;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _mipTexture;
    private readonly ID3D11ShaderResourceView _mipView;
    private readonly ID3D11Texture2D _staging;
    private readonly uint _mipLevel;
    private readonly int _width;
    private readonly int _height;
    private readonly string _description;
    private long _sequence;
    private bool _hasFrame;
    private bool _disposed;

    public DxgiScreenCapture(WindowsMonitor monitor, int maxWidth)
    {
        (_adapter, _output) = FindOutput(monitor.DeviceName);
        try
        {
            var outputDescription = _output.Description;
            if (outputDescription.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
            {
                throw new NotSupportedException("Rotated displays are captured with GDI.");
            }

            D3D11.D3D11CreateDevice(_adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, FeatureLevels, out ID3D11Device device, out ID3D11DeviceContext context)
                .CheckError();
            _device = device;
            _context = context;

            _duplication = Duplicate(_output, _device);
            var mode = _duplication.Description.ModeDescription;
            var fullWidth = mode.Width;
            var fullHeight = mode.Height;

            var target = (uint)Math.Clamp(maxWidth, 16, 1024);
            while ((fullWidth >> (int)_mipLevel) > target && (fullWidth >> (int)(_mipLevel + 1)) >= 16)
            {
                _mipLevel++;
            }

            _width = (int)Math.Max(1, fullWidth >> (int)_mipLevel);
            _height = (int)Math.Max(1, fullHeight >> (int)_mipLevel);

            var mipDescription = new Texture2DDescription
            {
                Width = fullWidth,
                Height = fullHeight,
                MipLevels = _mipLevel + 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                MiscFlags = ResourceOptionFlags.GenerateMips,
            };
            _mipTexture = _device.CreateTexture2D(mipDescription);
            _mipView = _device.CreateShaderResourceView(_mipTexture);

            var stagingDescription = new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
            };
            _staging = _device.CreateTexture2D(stagingDescription);
            _description = $"Desktop Duplication, {monitor.DeviceName} ({fullWidth}x{fullHeight}) to {_width}x{_height}";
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
        var result = _duplication.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out var info, out var resource);
        if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
        {
            return null;
        }

        if (result.Code == Vortice.DXGI.ResultCode.AccessLost.Code)
        {
            resource?.Dispose();
            throw new IOException("Desktop capture was interrupted (display mode change, UAC prompt or fullscreen switch).");
        }

        result.CheckError();
        try
        {
            Notice = info.ProtectedContentMaskedOut
                ? "Protected (DRM) video is blacked out in screen captures. Turning off hardware acceleration in the browser usually helps."
                : null;

            // LastPresentTime == 0 means only the mouse moved; the desktop image is unchanged.
            if (info.LastPresentTime == 0 && _hasFrame)
            {
                return null;
            }

            using var texture = resource!.QueryInterface<ID3D11Texture2D>();
            _context.CopySubresourceRegion(_mipTexture, 0, 0, 0, 0, texture, 0);
        }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }

        _context.GenerateMips(_mipView);
        _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, _mipTexture, _mipLevel);

        var pixels = new byte[_width * _height * 4];
        var mapped = _context.Map(_staging, 0, MapMode.Read);
        try
        {
            var rowBytes = _width * 4;
            for (var y = 0; y < _height; y++)
            {
                Marshal.Copy(mapped.DataPointer + (nint)(y * mapped.RowPitch), pixels, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }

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

    private void DisposeResources()
    {
        _staging?.Dispose();
        _mipView?.Dispose();
        _mipTexture?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _output?.Dispose();
        _adapter?.Dispose();
    }

    private static IDXGIOutputDuplication Duplicate(IDXGIOutput output, ID3D11Device device)
    {
        // DuplicateOutput1 lets DXGI convert HDR (FP16) desktops to 8-bit for us; it needs per-monitor DPI awareness.
        using (var output5 = output.QueryInterfaceOrNull<IDXGIOutput5>())
        {
            if (output5 is not null)
            {
                try
                {
                    return output5.DuplicateOutput1(device, [Format.B8G8R8A8_UNorm]);
                }
                catch (SharpGen.Runtime.SharpGenException)
                {
                    // Fall back to the original API below.
                }
            }
        }

        using var output1 = output.QueryInterface<IDXGIOutput1>();
        return output1.DuplicateOutput(device);
    }

    private static (IDXGIAdapter1 Adapter, IDXGIOutput Output) FindOutput(string deviceName)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                if (string.Equals(output.Description.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    return (adapter, output);
                }

                output.Dispose();
            }

            adapter.Dispose();
        }

        throw new InvalidOperationException($"No DXGI output found for {deviceName}.");
    }
}

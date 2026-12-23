using System.Diagnostics;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;
using Sparkie.Core.Logging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// Windows Graphics Capture (WGC) backend for both monitors (<c>HMONITOR</c>) and individual application windows
/// (<c>HWND</c>). Reuses <see cref="D3D11MipDownscaler"/> so frames are box-filtered on the GPU and HDR desktops
/// are converted with <see cref="ScRgb.ToBgra"/> and <see cref="DisplayConfig.TryGetSdrWhiteLevel"/>.
/// Handles window resize, minimize, and close cleanly without crashing the sync loop or spamming error logs.
/// </summary>
internal sealed partial class WgcScreenCapture : IScreenCapture
{
    private const string MinimizedNotice =
        "The selected window is minimised — lights are paused until it is restored.";

    private const string ClosedNotice =
        "The selected window was closed — waiting for it to reopen, or choose another target in Settings.";

    private const string WaitingForWindowNotice =
        "The selected window is not currently open — waiting for it to appear, or choose another target in Settings.";

    private static readonly TimeSpan ReattachCheckInterval = TimeSpan.FromSeconds(1);

    private static readonly FeatureLevel[] FeatureLevels =
        [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];

    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidD3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private readonly bool _isWindowTarget;
    private readonly int _maxWidth;
    private readonly string? _monitorId;
    private readonly string? _windowProcessName;
    private readonly string? _windowTitle;
    private readonly TargetMonitorWatcher? _targetMonitorWatcher;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly D3D11MipDownscaler _downscaler;
    private readonly WgcFrameCoordinator<Direct3D11CaptureFrame> _coordinator;
    private readonly ManualResetEventSlim _frameSignal = new(initialState: false);
    private readonly object _sessionLock = new();

    private IntPtr _targetHwnd;
    private string _targetLabel;
    private string? _monitorDeviceName;
    private bool _hdrOutput;
    private DirectXPixelFormat _poolPixelFormat;
    private SizeInt32 _contentSize;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private volatile bool _itemClosed;
    private long _lastReattachCheck;
    private string _description;
    private bool _disposed;

    private WgcScreenCapture(
        bool isWindowTarget,
        int maxWidth,
        string targetLabel,
        string? monitorId,
        string? monitorDeviceName,
        IntPtr targetHwnd,
        string? windowProcessName,
        string? windowTitle,
        bool hdrOutput,
        ILog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new NotSupportedException("Windows Graphics Capture is not supported on this system.");
        }

        _isWindowTarget = isWindowTarget;
        _maxWidth = Math.Clamp(maxWidth, 16, 1024);
        _targetLabel = targetLabel;
        _monitorId = monitorId;
        Volatile.Write(ref _monitorDeviceName, monitorDeviceName);
        Volatile.Write(ref _targetHwnd, targetHwnd);
        _windowProcessName = windowProcessName;
        _windowTitle = windowTitle;
        _hdrOutput = hdrOutput;

        try
        {
            D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    FeatureLevels,
                    out ID3D11Device device,
                    out ID3D11DeviceContext context)
                .CheckError();
            _device = device;
            _context = context;
            _winrtDevice = CreateWinRtDevice(_device);

            _downscaler = new D3D11MipDownscaler(
                _device,
                _context,
                _maxWidth,
                ResolveSdrWhiteLevel,
                _hdrOutput);
            _coordinator = new WgcFrameCoordinator<Direct3D11CaptureFrame>(
                hasFreeSlot: () => _downscaler.HasFreeSlot,
                getAcquireTimeoutMs: _downscaler.GetAcquireTimeoutMs,
                tryAcquireFrame: TryAcquireFrame,
                tryQueueFrame: TryQueueFrame,
                tryReadback: TryReadbackFrame,
                resetPending: _downscaler.ResetPending,
                log: log);

            if (!_isWindowTarget && !string.IsNullOrEmpty(monitorDeviceName))
            {
                _targetMonitorWatcher = new TargetMonitorWatcher(
                    monitorId,
                    monitorDeviceName,
                    static id => Monitors.Resolve(id).DeviceName);
            }

            _description = Describe();
        }
        catch
        {
            DisposeResources();
            throw;
        }
    }

    public static WgcScreenCapture CreateForMonitor(WindowsMonitor monitor, int maxWidth, ILog log, string? monitorId = null)
    {
        if (monitor.Handle == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Monitor {monitor.DeviceName} has no HMONITOR handle.");
        }

        var label = Monitors.LabelOf(monitor);
        var hdr = IsMonitorHdr(monitor.DeviceName);
        var capture = new WgcScreenCapture(
            isWindowTarget: false,
            maxWidth: maxWidth,
            targetLabel: label,
            monitorId: monitorId,
            monitorDeviceName: monitor.DeviceName,
            targetHwnd: IntPtr.Zero,
            windowProcessName: null,
            windowTitle: null,
            hdrOutput: hdr,
            log: log);
        try
        {
            var item = CreateCaptureItemForMonitor(monitor.Handle);
            capture.StartSession(item);
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    public static WgcScreenCapture CreateForWindow(CaptureSettings settings, ILog log)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var matched = WindowsEnumerator.FindMatchingWindow(
            settings.WindowHandle,
            settings.WindowProcessName,
            settings.WindowTitle);

        var hwnd = matched is not null ? new IntPtr(matched.Handle) : new IntPtr(settings.WindowHandle);
        var label = matched?.Label
            ?? (!string.IsNullOrWhiteSpace(settings.WindowTitle)
                ? string.IsNullOrWhiteSpace(settings.WindowProcessName)
                    ? settings.WindowTitle
                    : $"{settings.WindowTitle} — {settings.WindowProcessName}"
                : "Selected window");
        var monitorDeviceName = hwnd != IntPtr.Zero ? WindowsEnumerator.TryGetMonitorDeviceNameForWindow(hwnd) : null;
        var hdr = !string.IsNullOrEmpty(monitorDeviceName) && IsMonitorHdr(monitorDeviceName);

        var capture = new WgcScreenCapture(
            isWindowTarget: true,
            maxWidth: settings.SampleWidth,
            targetLabel: label,
            monitorId: null,
            monitorDeviceName: monitorDeviceName,
            targetHwnd: matched is not null ? hwnd : IntPtr.Zero,
            windowProcessName: matched?.ProcessName ?? settings.WindowProcessName,
            windowTitle: matched?.Title ?? settings.WindowTitle,
            hdrOutput: hdr,
            log: log);

        if (matched is null)
        {
            capture.Notice = WaitingForWindowNotice;
            capture._lastReattachCheck = Stopwatch.GetTimestamp();
            return capture;
        }

        try
        {
            var item = CreateCaptureItemForWindow(new IntPtr(matched.Handle));
            capture.StartSession(item);
            return capture;
        }
        catch
        {
            // Window may have closed or minimized between enumeration and session creation.
            Volatile.Write(ref capture._targetHwnd, IntPtr.Zero);
            capture.Notice = WaitingForWindowNotice;
            capture._lastReattachCheck = Stopwatch.GetTimestamp();
            return capture;
        }
    }

    public string Description => _description;

    public string? Notice { get; private set; }

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_isWindowTarget)
        {
            var targetHwnd = Volatile.Read(ref _targetHwnd);
            if (_itemClosed || _session is null || !WindowsEnumerator.IsWindowAlive(targetHwnd))
            {
                if (_session is not null)
                {
                    StopSession();
                    Notice = ClosedNotice;
                    _lastReattachCheck = Stopwatch.GetTimestamp();
                }

                TryReattachWindow();
                if (_session is null)
                {
                    WaitBriefly(timeoutMs);
                    return null;
                }

                targetHwnd = Volatile.Read(ref _targetHwnd);
            }

            if (WindowsEnumerator.IsWindowMinimized(targetHwnd))
            {
                Notice = MinimizedNotice;
                WaitBriefly(timeoutMs);
                return null;
            }
        }
        else
        {
            _targetMonitorWatcher?.ThrowIfTargetChanged();
            if (_itemClosed)
            {
                throw new IOException("Windows Graphics Capture session closed (display configuration changed).");
            }
        }

        return _coordinator.CaptureFrame(timeoutMs);
    }

    private Direct3D11CaptureFrame? TryAcquireFrame(int acquireTimeoutMs)
    {
        var latest = DrainToLatestFrame();
        if (latest is null && acquireTimeoutMs > 0)
        {
            _frameSignal.Wait(Math.Clamp(acquireTimeoutMs, 1, 250));
            _frameSignal.Reset();
            latest = DrainToLatestFrame();
        }

        if (latest is null && _isWindowTarget && _itemClosed)
        {
            StopSession();
            Notice = ClosedNotice;
            _lastReattachCheck = Stopwatch.GetTimestamp();
        }

        return latest;
    }

    private bool TryQueueFrame(Direct3D11CaptureFrame latest)
    {
        var contentSize = latest.ContentSize;
        if (contentSize.Width <= 0 || contentSize.Height <= 0)
        {
            if (_isWindowTarget)
            {
                _downscaler.ResetPending();
                Notice = MinimizedNotice;
            }

            return false;
        }

        if (contentSize.Width != _contentSize.Width || contentSize.Height != _contentSize.Height)
        {
            RecreateFramePool(contentSize);
        }

        using var texture = ExtractTexture2D(latest.Surface);
        if (!_downscaler.QueueFrame(texture, protectedContent: false, out var metadataChanged))
        {
            throw new InvalidOperationException("Staging ring had no free slot after acquiring a frame.");
        }

        if (metadataChanged)
        {
            _description = Describe();
        }

        return true;
    }

    private (ScreenFrame? Frame, long QueuedAt) TryReadbackFrame(bool newest)
    {
        var frame = _downscaler.TryReadback(newest, out var slot, out var sdrWhiteChanged);
        if (frame is null)
        {
            return (null, 0);
        }

        if (sdrWhiteChanged)
        {
            _description = Describe();
        }

        Notice = null;
        return (frame, slot.QueuedAt);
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

    private void StartSession(GraphicsCaptureItem item)
    {
        var size = item.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new InvalidOperationException("Capture target has zero size.");
        }

        var useHdr = _hdrOutput && D3D11MipDownscaler.SupportsMipAutogen(_device, Format.R16G16B16A16_Float);
        _poolPixelFormat = useHdr
            ? DirectXPixelFormat.R16G16B16A16Float
            : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        _contentSize = size;
        _itemClosed = false;

        lock (_sessionLock)
        {
            _item = item;
            _item.Closed += OnItemClosed;
            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice,
                _poolPixelFormat,
                numberOfBuffers: 2,
                size);
            _framePool.FrameArrived += OnFrameArrived;
            _session = _framePool.CreateCaptureSession(_item);
            ConfigureSession(_session);
            _session.StartCapture();
        }

        Notice = null;
        _description = Describe();
    }

    private void StopSession()
    {
        lock (_sessionLock)
        {
            if (_framePool is not null)
            {
                _framePool.FrameArrived -= OnFrameArrived;
            }

            if (_item is not null)
            {
                _item.Closed -= OnItemClosed;
            }

            _session?.Dispose();
            _framePool?.Dispose();
            _session = null;
            _framePool = null;
            _item = null;
            _itemClosed = false;
        }

        _coordinator?.ResetPending();
    }

    private void RecreateFramePool(SizeInt32 newSize)
    {
        lock (_sessionLock)
        {
            if (_framePool is null)
            {
                return;
            }

            _framePool.Recreate(_winrtDevice, _poolPixelFormat, numberOfBuffers: 2, newSize);
            _contentSize = newSize;
        }

        if (_isWindowTarget)
        {
            var hwnd = Volatile.Read(ref _targetHwnd);
            if (hwnd != IntPtr.Zero && WindowsEnumerator.TryGetMonitorDeviceNameForWindow(hwnd) is { } deviceName)
            {
                Volatile.Write(ref _monitorDeviceName, deviceName);
            }
        }

        _description = Describe();
    }

    private Direct3D11CaptureFrame? DrainToLatestFrame()
    {
        Direct3D11CaptureFrame? latest = null;
        lock (_sessionLock)
        {
            if (_framePool is null)
            {
                return null;
            }

            while (true)
            {
                var next = _framePool.TryGetNextFrame();
                if (next is null)
                {
                    break;
                }

                latest?.Dispose();
                latest = next;
            }
        }

        return latest;
    }

    private void TryReattachWindow()
    {
        if (Stopwatch.GetElapsedTime(_lastReattachCheck) < ReattachCheckInterval)
        {
            return;
        }

        _lastReattachCheck = Stopwatch.GetTimestamp();
        var matched = WindowsEnumerator.FindMatchingWindow(0, _windowProcessName, _windowTitle);
        if (matched is null)
        {
            return;
        }

        try
        {
            var hwnd = new IntPtr(matched.Handle);
            Volatile.Write(ref _targetHwnd, hwnd);
            _targetLabel = matched.Label;
            var monitorDeviceName = WindowsEnumerator.TryGetMonitorDeviceNameForWindow(hwnd);
            Volatile.Write(ref _monitorDeviceName, monitorDeviceName);
            _hdrOutput = !string.IsNullOrEmpty(monitorDeviceName) && IsMonitorHdr(monitorDeviceName);
            var item = CreateCaptureItemForWindow(hwnd);
            StartSession(item);
        }
        catch
        {
            StopSession();
            Volatile.Write(ref _targetHwnd, IntPtr.Zero);
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (!_disposed)
        {
            _frameSignal.Set();
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        _itemClosed = true;
        if (!_disposed)
        {
            _frameSignal.Set();
        }
    }

    private void WaitBriefly(int timeoutMs)
    {
        var delay = Math.Clamp(timeoutMs, 1, 50);
        _frameSignal.Wait(delay);
        _frameSignal.Reset();
    }

    private float? ResolveSdrWhiteLevel()
    {
        string? deviceName;
        if (_isWindowTarget)
        {
            var hwnd = Volatile.Read(ref _targetHwnd);
            deviceName = hwnd != IntPtr.Zero ? WindowsEnumerator.TryGetMonitorDeviceNameForWindow(hwnd) : null;
            if (!string.IsNullOrEmpty(deviceName))
            {
                Volatile.Write(ref _monitorDeviceName, deviceName);
            }
            else
            {
                deviceName = Volatile.Read(ref _monitorDeviceName);
            }
        }
        else
        {
            deviceName = Volatile.Read(ref _monitorDeviceName);
        }

        return string.IsNullOrEmpty(deviceName) ? null : DisplayConfig.TryGetSdrWhiteLevel(deviceName);
    }

    private string Describe()
    {
        var fullW = _downscaler is not null && _downscaler.FullWidth > 0 ? (int)_downscaler.FullWidth : _contentSize.Width;
        var fullH = _downscaler is not null && _downscaler.FullHeight > 0 ? (int)_downscaler.FullHeight : _contentSize.Height;
        var text = fullW > 0 && fullH > 0 && _downscaler is not null && _downscaler.Width > 0
            ? $"Windows Graphics Capture · {_targetLabel} · {fullW}×{fullH} → {_downscaler.Width}×{_downscaler.Height}"
            : $"Windows Graphics Capture · {_targetLabel}";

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
        StopSession();
        _frameSignal.Dispose();
        _downscaler?.Dispose();
        _winrtDevice?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }

    private static void ConfigureSession(GraphicsCaptureSession session)
    {
        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
            {
                session.IsCursorCaptureEnabled = false;
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
        }

        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
                ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                session.IsBorderRequired = false;
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsMonitorHdr(string deviceName)
    {
        try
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
                                using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                                return output6?.Description1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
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
        }
        catch
        {
        }

        return false;
    }

    private static IDirect3DDevice CreateWinRtDevice(ID3D11Device device)
    {
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectablePtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(inspectablePtr);
        }
        finally
        {
            if (inspectablePtr != IntPtr.Zero)
            {
                Marshal.Release(inspectablePtr);
            }
        }
    }

    private static unsafe GraphicsCaptureItem CreateCaptureItemForWindow(IntPtr hwnd)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", IidGraphicsCaptureItemInterop);
        var thisPtr = factory.ThisPtr;
        var vtable = *(IntPtr**)thisPtr;
        var createForWindow = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, out IntPtr, int>)vtable[3];
        var itemIid = IidGraphicsCaptureItem;
        var hr = createForWindow(thisPtr, hwnd, &itemIid, out var itemPtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != IntPtr.Zero)
            {
                Marshal.Release(itemPtr);
            }
        }
    }

    private static unsafe GraphicsCaptureItem CreateCaptureItemForMonitor(IntPtr hmonitor)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", IidGraphicsCaptureItemInterop);
        var thisPtr = factory.ThisPtr;
        var vtable = *(IntPtr**)thisPtr;
        var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, out IntPtr, int>)vtable[4];
        var itemIid = IidGraphicsCaptureItem;
        var hr = createForMonitor(thisPtr, hmonitor, &itemIid, out var itemPtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != IntPtr.Zero)
            {
                Marshal.Release(itemPtr);
            }
        }
    }

    private static unsafe ID3D11Texture2D ExtractTexture2D(IDirect3DSurface surface)
    {
        var winrtSurface = (IWinRTObject)surface;
        var accessIid = IidDirect3DDxgiInterfaceAccess;
        var hr = Marshal.QueryInterface(winrtSurface.NativeObject.ThisPtr, in accessIid, out var accessPtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var vtable = *(IntPtr**)accessPtr;
            var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)vtable[3];
            var textureIid = IidD3D11Texture2D;
            hr = getInterface(accessPtr, &textureIid, out var texturePtr);
            Marshal.ThrowExceptionForHR(hr);
            return new ID3D11Texture2D(texturePtr);
        }
        finally
        {
            if (accessPtr != IntPtr.Zero)
            {
                Marshal.Release(accessPtr);
            }
        }
    }

    [LibraryImport("d3d11.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}

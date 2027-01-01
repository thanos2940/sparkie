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
    private static readonly TimeSpan HdrRefreshInterval = TimeSpan.FromSeconds(1);
    private static readonly Func<IntPtr, IntPtr> GetMonitorHandleForWindow = WindowsEnumerator.TryGetMonitorHandleForWindow;
    private static readonly Func<IntPtr, string?> GetMonitorDeviceName = WindowsEnumerator.TryGetMonitorDeviceName;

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
    private readonly AsyncWindowReattachPoller? _windowReattachPoller;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly D3D11MipDownscaler _downscaler;
    private readonly ILog _log;
    private readonly DxgiReadback _readback = new();
    private readonly WgcFrameWaiter _frameWaiter = new();
    private readonly Func<bool, ScreenFrame?> _tryReadback;
    private readonly Func<int, int> _getAcquireTimeoutMs;
    private readonly Func<Direct3D11CaptureFrame?> _drainToLatestFrame;
    private readonly Func<bool> _isItemClosed;
    private readonly WgcHdrFormatPolicy _hdrPolicy;
    private readonly AsyncDisplayRefresher<bool?> _hdrRefresher;
    private readonly WindowMonitorCache _windowMonitorCache;
    private readonly object _sessionLock = new();

    private IntPtr _targetHwnd;
    private string _targetLabel;
    private string? _monitorDeviceName;
    private DirectXPixelFormat _poolPixelFormat;
    private SizeInt32 _contentSize;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private volatile bool _itemClosed;
    private string _description;
    private volatile bool _disposed;
    private int _disposeStarted;

    private WgcScreenCapture(
        bool isWindowTarget,
        int maxWidth,
        string targetLabel,
        string? monitorId,
        IntPtr initialMonitorHandle,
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

        _log = log;
        _tryReadback = TryReadback;
        _drainToLatestFrame = DrainToLatestFrame;
        _isItemClosed = () => _itemClosed;
        _isWindowTarget = isWindowTarget;
        _maxWidth = Math.Clamp(maxWidth, 16, 1024);
        _targetLabel = targetLabel;
        _monitorId = monitorId;
        _monitorDeviceName = monitorDeviceName;
        _windowMonitorCache = new WindowMonitorCache(initialMonitorHandle, monitorDeviceName);
        _targetHwnd = targetHwnd;
        _windowProcessName = windowProcessName;
        _windowTitle = windowTitle;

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

            var supportsFp16MipAutogen = D3D11MipDownscaler.SupportsMipAutogen(_device, Format.R16G16B16A16_Float);
            _hdrPolicy = new WgcHdrFormatPolicy(hdrOutput, supportsFp16MipAutogen, monitorDeviceName);
            _poolPixelFormat = ToDirectXPixelFormat(_hdrPolicy.PixelFormat);

            _downscaler = new D3D11MipDownscaler(
                _device,
                _context,
                _maxWidth,
                ResolveSdrWhiteLevel,
                _hdrPolicy.PixelFormat == WgcCapturePixelFormat.Rgba16Float);
            _getAcquireTimeoutMs = _downscaler.GetAcquireTimeoutMs;

            _hdrRefresher = new AsyncDisplayRefresher<bool?>(
                initialValue: hdrOutput,
                interval: HdrRefreshInterval,
                query: ResolveMonitorHdr,
                triggerInitialRefresh: false,
                publishNullResults: false);

            if (_isWindowTarget)
            {
                _windowReattachPoller = new AsyncWindowReattachPoller(
                    ReattachCheckInterval,
                    () => WindowsEnumerator.FindMatchingWindow(0, _windowProcessName, _windowTitle));
            }
            else if (!string.IsNullOrEmpty(monitorDeviceName))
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
            _disposed = true;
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
        var hdr = DisplayConfig.TryIsMonitorHdr(monitor.DeviceName) ?? false;
        var capture = new WgcScreenCapture(
            isWindowTarget: false,
            maxWidth: maxWidth,
            targetLabel: label,
            monitorId: monitorId,
            initialMonitorHandle: monitor.Handle,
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
        var monitorHandle = hwnd != IntPtr.Zero ? WindowsEnumerator.TryGetMonitorHandleForWindow(hwnd) : IntPtr.Zero;
        var monitorDeviceName = WindowsEnumerator.TryGetMonitorDeviceName(monitorHandle);
        var hdr = DisplayConfig.TryIsMonitorHdr(monitorDeviceName) ?? false;

        var capture = new WgcScreenCapture(
            isWindowTarget: true,
            maxWidth: settings.SampleWidth,
            targetLabel: label,
            monitorId: null,
            initialMonitorHandle: matched is not null ? monitorHandle : IntPtr.Zero,
            monitorDeviceName: monitorDeviceName,
            targetHwnd: matched is not null ? hwnd : IntPtr.Zero,
            windowProcessName: matched?.ProcessName ?? settings.WindowProcessName,
            windowTitle: matched?.Title ?? settings.WindowTitle,
            hdrOutput: hdr,
            log: log);

        if (matched is null)
        {
            capture.Notice = WaitingForWindowNotice;
            capture.HealthState = CaptureHealthState.Paused;
            capture._windowReattachPoller?.Reset();
            return capture;
        }

        try
        {
            var item = CreateCaptureItemForWindow(new IntPtr(matched.Handle));
            capture.StartSession(item);
            return capture;
        }
        catch (Exception ex)
        {
            if (TryCreateRejection(ex, hwnd, label) is { } rejection)
            {
                capture.Dispose();
                throw rejection;
            }

            // The window closed or was minimised between enumeration and session creation.
            log.Debug("Capture", $"Couldn't start capturing {label}; waiting for it: {ex.Message}");
            capture._windowMonitorCache.Clear();
            capture._targetHwnd = IntPtr.Zero;
            capture.Notice = WaitingForWindowNotice;
            capture.HealthState = CaptureHealthState.Paused;
            capture._windowReattachPoller?.Reset();
            return capture;
        }
    }

    public string Description => _description;

    public string? Notice { get; private set; }

    public CaptureHealthState HealthState { get; private set; } = CaptureHealthState.Active;

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_isWindowTarget)
        {
            if (_itemClosed || _session is null || !WindowsEnumerator.IsWindowAlive(_targetHwnd))
            {
                if (_session is not null)
                {
                    StopSession();
                    Notice = ClosedNotice;
                    HealthState = CaptureHealthState.Paused;
                    _windowReattachPoller?.Reset();
                }

                TryReattachWindow();
                if (_session is null)
                {
                    HealthState = CaptureHealthState.Paused;
                    WaitBriefly(timeoutMs);
                    return null;
                }
            }

            if (WindowsEnumerator.IsWindowMinimized(_targetHwnd))
            {
                Notice = MinimizedNotice;
                HealthState = CaptureHealthState.Paused;
                WaitBriefly(timeoutMs);
                return null;
            }

            RefreshWindowMonitor();
        }
        else
        {
            _targetMonitorWatcher?.ThrowIfTargetChanged();
            if (_itemClosed)
            {
                throw new IOException("Windows Graphics Capture session closed (display configuration changed).");
            }
        }

        ApplyPendingHdrTransition();

        if (_readback.TakeSummary() is { } summary)
        {
            _log.Debug("Capture", summary);
        }

        var zeroSize = false;
        var queued = _downscaler.HasFreeSlot && TryAcquireAndQueueFrame(timeoutMs, out zeroSize);
        if (zeroSize)
        {
            return null;
        }

        return _readback.Read(queued, timeoutMs, _tryReadback);
    }

    private bool TryAcquireAndQueueFrame(int timeoutMs, out bool zeroSize)
    {
        zeroSize = false;
        var latest = _frameWaiter.WaitForLatestFrame(
            timeoutMs,
            _getAcquireTimeoutMs,
            _drainToLatestFrame,
            _isItemClosed);

        if (latest is null)
        {
            if (_itemClosed)
            {
                if (_isWindowTarget)
                {
                    StopSession();
                    Notice = ClosedNotice;
                    HealthState = CaptureHealthState.Paused;
                    _windowReattachPoller?.Reset();
                }
                else
                {
                    throw new IOException("Windows Graphics Capture session closed (display configuration changed).");
                }
            }

            return false;
        }

        using (latest)
        {
            var contentSize = latest.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
            {
                if (_isWindowTarget)
                {
                    _downscaler.ResetStaging();
                    Notice = MinimizedNotice;
                    HealthState = CaptureHealthState.Paused;
                }

                zeroSize = true;
                return false;
            }

            if (contentSize.Width != _contentSize.Width || contentSize.Height != _contentSize.Height)
            {
                RecreateFramePool(contentSize);
            }

            using var texture = ExtractTexture2D(latest.Surface);
            if (!IsExpectedTextureFormat(_hdrPolicy.PixelFormat, texture.Description.Format))
            {
                // Discard any stale frame queued with the previous pixel format while the recreated pool fills.
                return false;
            }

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

        Notice = null;
        HealthState = CaptureHealthState.Active;
        return frame;
    }

    public void Dispose()
    {
        _disposed = true;
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        DisposeResources();
    }

    private void StartSession(GraphicsCaptureItem item)
    {
        var size = item.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new InvalidOperationException("Capture target has zero size.");
        }

        _poolPixelFormat = ToDirectXPixelFormat(_hdrPolicy.PixelFormat);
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
        HealthState = CaptureHealthState.Active;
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
            _windowMonitorCache?.Clear();
            _frameWaiter.Reset();
            _downscaler?.ResetStaging();
        }
    }

    private void RecreateFramePool(SizeInt32 newSize, bool drainStaleFrames = false)
    {
        lock (_sessionLock)
        {
            if (_framePool is null)
            {
                return;
            }

            if (drainStaleFrames)
            {
                DrainAndDiscardLocked();
            }

            _framePool.Recreate(_winrtDevice, _poolPixelFormat, numberOfBuffers: 2, newSize);
            _contentSize = newSize;

            if (drainStaleFrames)
            {
                DrainAndDiscardLocked();
                _frameWaiter.Reset();
            }
        }

        _description = Describe();
    }

    private void DrainAndDiscardLocked()
    {
        if (_framePool is null)
        {
            return;
        }

        while (true)
        {
            var stale = _framePool.TryGetNextFrame();
            if (stale is null)
            {
                break;
            }

            stale.Dispose();
        }
    }

    private void RefreshWindowMonitor()
    {
        if (!_windowMonitorCache.TryGetChangedDeviceName(
                _targetHwnd,
                GetMonitorHandleForWindow,
                GetMonitorDeviceName,
                out var deviceName))
        {
            return;
        }

        if (!_hdrPolicy.TryUpdateMonitor(deviceName))
        {
            return;
        }

        Volatile.Write(ref _monitorDeviceName, _hdrPolicy.MonitorDeviceName);
        _hdrRefresher.Reset(value: null, triggerRefresh: true);
        if (_downscaler.ResetSdrWhite(triggerRefresh: _hdrPolicy.PixelFormat == WgcCapturePixelFormat.Rgba16Float))
        {
            _description = Describe();
        }
    }

    private void ApplyPendingHdrTransition()
    {
        var transition = _hdrPolicy.ApplyObservedHdr(_hdrRefresher.GetValue());
        if (!transition.HdrStateChanged)
        {
            return;
        }

        var descriptionChanged = false;
        if (transition.PixelFormatChanged)
        {
            _poolPixelFormat = ToDirectXPixelFormat(transition.PixelFormat);
            if (_contentSize.Width > 0 && _contentSize.Height > 0)
            {
                RecreateFramePool(_contentSize, drainStaleFrames: true);
            }

            descriptionChanged = true;
        }

        if (transition.ShouldResetSdrWhite &&
            _downscaler.ResetSdrWhite(triggerRefresh: transition.ShouldRefreshSdrWhite))
        {
            descriptionChanged = true;
        }

        if (descriptionChanged)
        {
            _description = Describe();
        }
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

    internal static void ApplyReattachedWindowMonitorState(
        IntPtr monitorHandle,
        string? deviceName,
        WindowMonitorCache monitorCache,
        WgcHdrFormatPolicy hdrPolicy,
        AsyncDisplayRefresher<bool?> hdrRefresher,
        ref string? monitorDeviceNameField,
        Action<bool> resetSdrWhite)
    {
        monitorCache.Update(monitorHandle, deviceName);
        Volatile.Write(ref monitorDeviceNameField, deviceName);
        hdrPolicy.Reset(hdrPolicy.IsHdrOutput, deviceName);
        hdrRefresher.Reset(value: null, triggerRefresh: true);
        resetSdrWhite(hdrPolicy.PixelFormat == WgcCapturePixelFormat.Rgba16Float);
    }

    private void TryReattachWindow()
    {
        var matched = _windowReattachPoller?.Poll();
        if (matched is null)
        {
            return;
        }

        try
        {
            var hwnd = new IntPtr(matched.Handle);
            _targetHwnd = hwnd;
            _targetLabel = matched.Label;
            var monitorHandle = WindowsEnumerator.TryGetMonitorHandleForWindow(hwnd);
            var deviceName = WindowsEnumerator.TryGetMonitorDeviceName(monitorHandle);
            ApplyReattachedWindowMonitorState(
                monitorHandle,
                deviceName,
                _windowMonitorCache,
                _hdrPolicy,
                _hdrRefresher,
                ref _monitorDeviceName,
                triggerRefresh => _downscaler.ResetSdrWhite(triggerRefresh));
            var item = CreateCaptureItemForWindow(hwnd);
            StartSession(item);
        }
        catch (Exception ex)
        {
            var rejection = TryCreateRejection(ex, _targetHwnd, matched.Label);
            StopSession();
            _targetHwnd = IntPtr.Zero;
            if (rejection is not null)
            {
                // The sync engine reports it, and retries less and less often.
                throw rejection;
            }

            _log.Debug("Capture", $"Couldn't start capturing {matched.Label}; waiting for it: {ex.Message}");
        }
    }

    private static WindowCaptureRejectedException? TryCreateRejection(Exception ex, IntPtr hwnd, string label) =>
        WindowCaptureRejectedException.TryCreate(
            ex,
            label,
            WindowsEnumerator.IsWindowAlive(hwnd),
            WindowsEnumerator.IsWindowMinimized(hwnd));

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (!_disposed)
        {
            _frameWaiter.Signal();
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        _itemClosed = true;
        if (!_disposed)
        {
            _frameWaiter.Signal();
        }
    }

    private void WaitBriefly(int timeoutMs) => _frameWaiter.WaitBriefly(timeoutMs);

    private float? ResolveSdrWhiteLevel()
    {
        var deviceName = Volatile.Read(ref _monitorDeviceName);
        return string.IsNullOrEmpty(deviceName) ? null : DisplayConfig.TryGetSdrWhiteLevel(deviceName);
    }

    private bool? ResolveMonitorHdr()
    {
        var deviceName = Volatile.Read(ref _monitorDeviceName);
        return DisplayConfig.TryIsMonitorHdr(deviceName);
    }

    private string Describe()
    {
        var fullW = _downscaler is not null && _downscaler.FullWidth > 0 ? (int)_downscaler.FullWidth : _contentSize.Width;
        var fullH = _downscaler is not null && _downscaler.FullHeight > 0 ? (int)_downscaler.FullHeight : _contentSize.Height;
        var text = fullW > 0 && fullH > 0 && _downscaler is not null && _downscaler.Width > 0
            ? $"Windows Graphics Capture · {_targetLabel} · {fullW}×{fullH} → {_downscaler.Width}×{_downscaler.Height}"
            : $"Windows Graphics Capture · {_targetLabel}";

        if (_downscaler is not null && _poolPixelFormat == DirectXPixelFormat.R16G16B16A16Float)
        {
            return text + $" · HDR, SDR white {_downscaler.SdrWhite * 80:0} nits";
        }

        return _downscaler is not null && _downscaler.SourceFormat != Format.Unknown && !_downscaler.LinearMips
            ? text + " · gamma-space downscale"
            : text;
    }

    private void DisposeResources()
    {
        _hdrRefresher?.Dispose();
        _targetMonitorWatcher?.Dispose();
        _windowReattachPoller?.Dispose();
        StopSession();
        _frameWaiter.Dispose();
        _downscaler?.Dispose();
        _winrtDevice?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }

    private static DirectXPixelFormat ToDirectXPixelFormat(WgcCapturePixelFormat format) => format switch
    {
        WgcCapturePixelFormat.Rgba16Float => DirectXPixelFormat.R16G16B16A16Float,
        _ => DirectXPixelFormat.B8G8R8A8UIntNormalized,
    };

    private static bool IsExpectedTextureFormat(WgcCapturePixelFormat expected, Format actual) => expected switch
    {
        WgcCapturePixelFormat.Rgba16Float => actual == Format.R16G16B16A16_Float,
        WgcCapturePixelFormat.Bgra8 => actual is Format.B8G8R8A8_UNorm or Format.B8G8R8A8_UNorm_SRgb,
        _ => false,
    };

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

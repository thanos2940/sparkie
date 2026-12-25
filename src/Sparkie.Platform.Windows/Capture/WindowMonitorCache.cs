namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// Caches the last resolved <c>HMONITOR</c> handle and GDI device name for a captured window so steady-state frames
/// short-circuit after a single <c>MonitorFromWindow</c> handle comparison without calling <c>GetMonitorInfo</c> or
/// allocating device-name strings.
/// </summary>
internal sealed class WindowMonitorCache
{
    private IntPtr _monitorHandle;
    private string? _deviceName;

    public WindowMonitorCache(IntPtr initialHandle = default, string? initialDeviceName = null)
    {
        Update(initialHandle, initialDeviceName);
    }

    public IntPtr MonitorHandle => _monitorHandle;

    public string? DeviceName => _deviceName;

    /// <summary>
    /// Checks the window's current <c>HMONITOR</c> handle and resolves its GDI device name only when the handle
    /// changes. Returns <see langword="true"/> when the resolved device name changed (case-insensitive).
    /// </summary>
    public bool TryGetChangedDeviceName(
        IntPtr hwnd,
        Func<IntPtr, IntPtr> getMonitorHandle,
        Func<IntPtr, string?> getMonitorDeviceName,
        out string? deviceName)
    {
        var handle = getMonitorHandle(hwnd);
        if (handle == IntPtr.Zero)
        {
            deviceName = null;
            return false;
        }

        if (handle == _monitorHandle && _deviceName is not null)
        {
            deviceName = _deviceName;
            return false;
        }

        var resolved = getMonitorDeviceName(handle);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            deviceName = null;
            return false;
        }

        var changed = !string.Equals(_deviceName, resolved, StringComparison.OrdinalIgnoreCase);
        _monitorHandle = handle;
        _deviceName = resolved;
        deviceName = resolved;
        return changed;
    }

    public void Update(IntPtr handle, string? deviceName)
    {
        if (handle != IntPtr.Zero && !string.IsNullOrWhiteSpace(deviceName))
        {
            _monitorHandle = handle;
            _deviceName = deviceName;
        }
        else
        {
            Clear();
        }
    }

    public void Clear()
    {
        _monitorHandle = IntPtr.Zero;
        _deviceName = null;
    }
}

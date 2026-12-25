using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// Enumerates capturable top-level Windows application windows for Windows Graphics Capture,
/// filtering out invisible, minimized, zero-size, cloaked, tool, untitled, and Sparkie's own windows.
/// </summary>
internal static partial class WindowsEnumerator
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const uint DwmwaCloaked = 14;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MonitorDefaultToNearest = 2;

    public static List<WindowDescriptor> Enumerate()
    {
        var results = new List<WindowDescriptor>();
        var selfPid = (uint)Environment.ProcessId;
        var state = new EnumState(results, selfPid);
        var handle = GCHandle.Alloc(state);
        try
        {
            unsafe
            {
                _ = EnumWindows(&OnWindowEnumerated, GCHandle.ToIntPtr(handle));
            }
        }
        finally
        {
            handle.Free();
        }

        return results
            .OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(w => w.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static WindowDescriptor? FindMatchingWindow(long handle, string? processName, string? title)
    {
        var all = Enumerate();
        if (handle != 0)
        {
            var byHandle = all.FirstOrDefault(w => w.Handle == handle);
            if (byHandle is not null)
            {
                return byHandle;
            }
        }

        if (!string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(title))
        {
            var exact = all.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        if (!string.IsNullOrWhiteSpace(processName))
        {
            var byProcess = all.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
            if (byProcess is not null)
            {
                return byProcess;
            }
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            return all.FirstOrDefault(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    public static bool IsWindowAlive(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);

    public static bool IsWindowMinimized(IntPtr hwnd) => hwnd != IntPtr.Zero && IsIconic(hwnd);

    public static IntPtr TryGetMonitorHandleForWindow(IntPtr hwnd) =>
        hwnd == IntPtr.Zero ? IntPtr.Zero : MonitorFromWindow(hwnd, MonitorDefaultToNearest);

    public static unsafe string? TryGetMonitorDeviceName(IntPtr hmonitor)
    {
        if (hmonitor == IntPtr.Zero)
        {
            return null;
        }

        var info = new NativeMethods.MonitorInfoEx { Size = sizeof(NativeMethods.MonitorInfoEx) };
        return NativeMethods.GetMonitorInfo(hmonitor, ref info) ? info.GetDeviceName() : null;
    }

    public static string? TryGetMonitorDeviceNameForWindow(IntPtr hwnd) =>
        TryGetMonitorDeviceName(TryGetMonitorHandleForWindow(hwnd));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnWindowEnumerated(IntPtr hwnd, IntPtr lParam)
    {
        if (GCHandle.FromIntPtr(lParam).Target is not EnumState state)
        {
            return 0;
        }

        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return 1;
        }

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == state.SelfPid)
        {
            return 1;
        }

        var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((exStyle & WsExToolWindow) != 0)
        {
            return 1;
        }

        if (IsCloaked(hwnd))
        {
            return 1;
        }

        if (!GetWindowRect(hwnd, out var rect))
        {
            return 1;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return 1;
        }

        var title = ReadWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title))
        {
            return 1;
        }

        var processName = ReadProcessName(pid);
        state.Results.Add(new WindowDescriptor(hwnd.ToInt64(), title, processName, width, height));
        return 1;
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            var hr = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int));
            return hr == 0 && cloaked != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static unsafe string ReadWindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = new char[length + 1];
        fixed (char* ptr = buffer)
        {
            var copied = GetWindowText(hwnd, ptr, buffer.Length);
            return copied > 0 ? new string(buffer, 0, copied).Trim() : string.Empty;
        }
    }

    private static unsafe string ReadProcessName(uint pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, pid);
        if (process == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            var buffer = new char[512];
            var size = (uint)buffer.Length;
            fixed (char* ptr = buffer)
            {
                if (QueryFullProcessImageName(process, 0, ptr, ref size) && size > 0)
                {
                    var fullPath = new string(buffer, 0, (int)size);
                    return Path.GetFileName(fullPath);
                }
            }
        }
        finally
        {
            _ = CloseHandle(process);
        }

        return string.Empty;
    }

    private sealed record EnumState(List<WindowDescriptor> Results, uint SelfPid);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> callback, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hwnd, out NativeMethods.Rect rect);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetWindowTextLength(IntPtr hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetWindowText(IntPtr hwnd, char* text, int maxCount);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out int value, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(IntPtr process, uint flags, char* exeName, ref uint size);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}

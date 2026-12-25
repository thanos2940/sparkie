using System.Buffers;
using System.Diagnostics.CodeAnalysis;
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
    private const uint GaRoot = 2;
    private const int StackTitleCharThreshold = 256;
    private const int ProcessPathBufferLength = 512;

    public static List<WindowDescriptor> Enumerate() =>
        Enumerate(NativeWindowInterop.Instance, (uint)Environment.ProcessId);

    internal static List<WindowDescriptor> Enumerate(IWindowInterop interop, uint selfPid) =>
        EnumerateUnsorted(interop, selfPid)
            .OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(w => w.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    internal static List<WindowDescriptor> EnumerateUnsorted() =>
        EnumerateUnsorted(NativeWindowInterop.Instance, (uint)Environment.ProcessId);

    internal static List<WindowDescriptor> EnumerateUnsorted(IWindowInterop interop, uint selfPid)
    {
        var results = new List<WindowDescriptor>();
        var state = new EnumState(results, selfPid, interop, new Dictionary<uint, string>());
        interop.EnumWindows(state);
        return results;
    }

    public static WindowDescriptor? FindMatchingWindow(long handle, string? processName, string? title) =>
        FindMatchingWindow(handle, processName, title, NativeWindowInterop.Instance, (uint)Environment.ProcessId);

    internal static WindowDescriptor? FindMatchingWindow(
        long handle,
        string? processName,
        string? title,
        IWindowInterop interop,
        uint selfPid)
    {
        if (handle != 0)
        {
            var hwnd = new IntPtr(handle);
            if (interop.IsWindow(hwnd) &&
                interop.GetRootAncestor(hwnd) == hwnd &&
                TryDescribeWindow(hwnd, selfPid, processNameCache: null, interop, out var direct))
            {
                return direct;
            }
        }

        var hasProcess = !string.IsNullOrWhiteSpace(processName);
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        if (!hasProcess && !hasTitle)
        {
            return null;
        }

        var all = EnumerateUnsorted(interop, selfPid);
        WindowDescriptor? exact = null;
        WindowDescriptor? byProcess = null;
        WindowDescriptor? byTitle = null;

        foreach (var window in all)
        {
            if (handle != 0 && window.Handle == handle)
            {
                return window;
            }

            var matchesProcess = hasProcess &&
                string.Equals(window.ProcessName, processName, StringComparison.OrdinalIgnoreCase);
            var matchesTitle = hasTitle &&
                string.Equals(window.Title, title, StringComparison.OrdinalIgnoreCase);

            if (matchesProcess && matchesTitle)
            {
                if (handle == 0)
                {
                    return window;
                }

                exact ??= window;
            }

            if (matchesProcess)
            {
                if (handle == 0 && !hasTitle)
                {
                    return window;
                }

                byProcess ??= window;
            }

            if (matchesTitle)
            {
                if (handle == 0 && !hasProcess)
                {
                    return window;
                }

                byTitle ??= window;
            }
        }

        return exact ?? byProcess ?? byTitle;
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

        state.Visit(hwnd);
        return 1;
    }

    private static bool TryDescribeWindow(
        IntPtr hwnd,
        uint selfPid,
        Dictionary<uint, string>? processNameCache,
        IWindowInterop interop,
        [NotNullWhen(true)] out WindowDescriptor? descriptor)
    {
        descriptor = null;

        if (!interop.IsWindowVisible(hwnd) || interop.IsIconic(hwnd))
        {
            return false;
        }

        var pid = interop.GetWindowProcessId(hwnd);
        if (pid == 0 || pid == selfPid)
        {
            return false;
        }

        var exStyle = interop.GetWindowExStyle(hwnd);
        if ((exStyle & WsExToolWindow) != 0)
        {
            return false;
        }

        if (interop.IsCloaked(hwnd))
        {
            return false;
        }

        if (!interop.TryGetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        var title = ReadWindowTitle(hwnd, interop);
        if (title.Length == 0)
        {
            return false;
        }

        var processName = ReadProcessName(pid, processNameCache, interop);
        descriptor = new WindowDescriptor(hwnd.ToInt64(), title, processName, width, height);
        return true;
    }

    private static bool IsCloakedNative(IntPtr hwnd)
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

    private static string ReadWindowTitle(IntPtr hwnd, IWindowInterop interop)
    {
        var length = interop.GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var required = length + 1;
        if (required <= StackTitleCharThreshold)
        {
            Span<char> buffer = stackalloc char[required];
            var copied = interop.GetWindowText(hwnd, buffer);
            return TrimTitle(buffer, copied);
        }

        var rented = ArrayPool<char>.Shared.Rent(required);
        try
        {
            var span = rented.AsSpan(0, required);
            var copied = interop.GetWindowText(hwnd, span);
            return TrimTitle(span, copied);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static string TrimTitle(ReadOnlySpan<char> buffer, int copied)
    {
        if (copied <= 0)
        {
            return string.Empty;
        }

        var trimmed = buffer[..Math.Min(copied, buffer.Length)].Trim();
        return trimmed.IsEmpty ? string.Empty : new string(trimmed);
    }

    private static string ReadProcessName(uint pid, Dictionary<uint, string>? processNameCache, IWindowInterop interop)
    {
        if (processNameCache is not null && processNameCache.TryGetValue(pid, out var cached))
        {
            return cached;
        }

        var process = interop.OpenProcessForQuery(pid);
        if (process == IntPtr.Zero)
        {
            if (processNameCache is not null)
            {
                processNameCache[pid] = string.Empty;
            }

            return string.Empty;
        }

        var name = string.Empty;
        try
        {
            Span<char> buffer = stackalloc char[ProcessPathBufferLength];
            if (interop.QueryFullProcessImageName(process, buffer, out var charsWritten) && charsWritten > 0)
            {
                name = ExtractProcessFileName(buffer[..Math.Min(charsWritten, buffer.Length)]);
            }
        }
        finally
        {
            interop.CloseHandle(process);
        }

        if (processNameCache is not null)
        {
            processNameCache[pid] = name;
        }

        return name;
    }

    private static string ExtractProcessFileName(ReadOnlySpan<char> fullPath)
    {
        var fileName = Path.GetFileName(fullPath);
        if (!OperatingSystem.IsWindows())
        {
            var lastBackslash = fileName.LastIndexOf('\\');
            if (lastBackslash >= 0)
            {
                fileName = fileName[(lastBackslash + 1)..];
            }
        }

        return fileName.IsEmpty ? string.Empty : new string(fileName);
    }

    internal sealed class EnumState(
        List<WindowDescriptor> results,
        uint selfPid,
        IWindowInterop interop,
        Dictionary<uint, string> processNames)
    {
        internal void Visit(IntPtr hwnd)
        {
            if (TryDescribeWindow(hwnd, selfPid, processNames, interop, out var descriptor))
            {
                results.Add(descriptor);
            }
        }
    }

    internal interface IWindowInterop
    {
        void EnumWindows(EnumState state);
        bool IsWindow(IntPtr hwnd);
        IntPtr GetRootAncestor(IntPtr hwnd);
        bool IsWindowVisible(IntPtr hwnd);
        bool IsIconic(IntPtr hwnd);
        uint GetWindowProcessId(IntPtr hwnd);
        long GetWindowExStyle(IntPtr hwnd);
        bool IsCloaked(IntPtr hwnd);
        bool TryGetWindowRect(IntPtr hwnd, out NativeMethods.Rect rect);
        int GetWindowTextLength(IntPtr hwnd);
        int GetWindowText(IntPtr hwnd, Span<char> buffer);
        IntPtr OpenProcessForQuery(uint pid);
        bool QueryFullProcessImageName(IntPtr process, Span<char> buffer, out int charsWritten);
        void CloseHandle(IntPtr handle);
    }

    private sealed class NativeWindowInterop : IWindowInterop
    {
        public static readonly NativeWindowInterop Instance = new();

        public void EnumWindows(EnumState state)
        {
            var handle = GCHandle.Alloc(state);
            try
            {
                unsafe
                {
                    _ = WindowsEnumerator.EnumWindows(&OnWindowEnumerated, GCHandle.ToIntPtr(handle));
                }
            }
            finally
            {
                handle.Free();
            }
        }

        public bool IsWindow(IntPtr hwnd) => WindowsEnumerator.IsWindow(hwnd);

        public IntPtr GetRootAncestor(IntPtr hwnd) => GetAncestor(hwnd, GaRoot);

        public bool IsWindowVisible(IntPtr hwnd) => WindowsEnumerator.IsWindowVisible(hwnd);

        public bool IsIconic(IntPtr hwnd) => WindowsEnumerator.IsIconic(hwnd);

        public uint GetWindowProcessId(IntPtr hwnd)
        {
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            return pid;
        }

        public long GetWindowExStyle(IntPtr hwnd) => GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();

        public bool IsCloaked(IntPtr hwnd) => IsCloakedNative(hwnd);

        public bool TryGetWindowRect(IntPtr hwnd, out NativeMethods.Rect rect) => GetWindowRect(hwnd, out rect);

        public int GetWindowTextLength(IntPtr hwnd) => WindowsEnumerator.GetWindowTextLength(hwnd);

        public unsafe int GetWindowText(IntPtr hwnd, Span<char> buffer)
        {
            fixed (char* ptr = buffer)
            {
                return WindowsEnumerator.GetWindowText(hwnd, ptr, buffer.Length);
            }
        }

        public IntPtr OpenProcessForQuery(uint pid) =>
            OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, pid);

        public unsafe bool QueryFullProcessImageName(IntPtr process, Span<char> buffer, out int charsWritten)
        {
            var size = (uint)buffer.Length;
            fixed (char* ptr = buffer)
            {
                if (WindowsEnumerator.QueryFullProcessImageName(process, 0, ptr, ref size))
                {
                    charsWritten = (int)size;
                    return true;
                }
            }

            charsWritten = 0;
            return false;
        }

        public void CloseHandle(IntPtr handle) => _ = WindowsEnumerator.CloseHandle(handle);
    }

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
    private static partial IntPtr GetAncestor(IntPtr hwnd, uint flags);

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

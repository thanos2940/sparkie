using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>A connected display, in physical pixels (the app is per-monitor DPI aware).</summary>
internal sealed record WindowsMonitor(string DeviceName, int Left, int Top, int Width, int Height, bool IsPrimary, IntPtr Handle = default)
{
    public MonitorDescriptor ToDescriptor(int index) =>
        new(DeviceName, $"Display {index + 1}", Width, Height, IsPrimary);
}

internal static class Monitors
{
    private const uint MonitorInfoPrimary = 1;

    public static List<WindowsMonitor> Enumerate()
    {
        var result = new List<WindowsMonitor>();
        var handle = GCHandle.Alloc(result);
        try
        {
            unsafe
            {
                _ = NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, &OnMonitorEnumerated, GCHandle.ToIntPtr(handle));
            }
        }
        finally
        {
            handle.Free();
        }

        return result.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Left).ThenBy(m => m.Top).ToList();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int OnMonitorEnumerated(IntPtr monitor, IntPtr hdc, NativeMethods.Rect* rect, IntPtr data)
    {
        if (GCHandle.FromIntPtr(data).Target is List<WindowsMonitor> result)
        {
            var info = new NativeMethods.MonitorInfoEx { Size = sizeof(NativeMethods.MonitorInfoEx) };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                var r = info.Monitor;
                result.Add(new WindowsMonitor(info.GetDeviceName(), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, (info.Flags & MonitorInfoPrimary) != 0, monitor));
            }
        }

        return 1;
    }

    /// <summary>The monitor's name as the Settings page lists it ("Display 2").</summary>
    public static string LabelOf(WindowsMonitor monitor)
    {
        var index = Enumerate().FindIndex(m => string.Equals(m.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? monitor.DeviceName : $"Display {index + 1}";
    }

    public static WindowsMonitor Resolve(string? id) => ResolveWithLabel(id).Monitor;

    public static (WindowsMonitor Monitor, string Label) ResolveWithLabel(string? id)
    {
        var all = Enumerate();
        if (all.Count == 0)
        {
            throw new InvalidOperationException("No displays found.");
        }

        var index = all.FindIndex(m => string.Equals(m.DeviceName, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            index = all.FindIndex(m => m.IsPrimary);
        }

        if (index < 0)
        {
            index = 0;
        }

        return (all[index], $"Display {index + 1}");
    }
}

internal static partial class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct MonitorInfoEx
    {
        public const int DeviceNameLength = 32;

        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        public fixed ushort DeviceName[DeviceNameLength];

        public readonly string GetDeviceName()
        {
            fixed (ushort* ptr = DeviceName)
            {
                var span = new ReadOnlySpan<char>(ptr, DeviceNameLength);
                var nullIndex = span.IndexOf('\0');
                return new string(nullIndex >= 0 ? span[..nullIndex] : span);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    public const int Srccopy = 0x00CC0020;
    public const int Halftone = 4;

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Rect*, IntPtr, int> callback, IntPtr data);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial IntPtr GetDC(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(IntPtr hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(IntPtr obj);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int SetStretchBltMode(IntPtr hdc, int mode);

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr previous);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GdiFlush();
}

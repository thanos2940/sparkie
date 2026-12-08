using System.Runtime.InteropServices;
using Sparkie.Core.Capture;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>A connected display, in physical pixels (the app is per-monitor DPI aware).</summary>
internal sealed record WindowsMonitor(string DeviceName, int Left, int Top, int Width, int Height, bool IsPrimary)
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
        NativeMethods.MonitorEnumProc callback = (IntPtr monitor, IntPtr hdc, ref NativeMethods.Rect rect, IntPtr data) =>
        {
            var info = new NativeMethods.MonitorInfoEx { Size = Marshal.SizeOf<NativeMethods.MonitorInfoEx>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                var r = info.Monitor;
                result.Add(new WindowsMonitor(info.DeviceName, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, (info.Flags & MonitorInfoPrimary) != 0));
            }

            return true;
        };

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return result.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Left).ThenBy(m => m.Top).ToList();
    }

    /// <summary>The monitor's name as the Settings page lists it ("Display 2").</summary>
    public static string LabelOf(WindowsMonitor monitor)
    {
        var index = Enumerate().FindIndex(m => string.Equals(m.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? monitor.DeviceName : $"Display {index + 1}";
    }

    public static WindowsMonitor Resolve(string? id)
    {
        var all = Enumerate();
        if (all.Count == 0)
        {
            throw new InvalidOperationException("No displays found.");
        }

        return all.FirstOrDefault(m => string.Equals(m.DeviceName, id, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(m => m.IsPrimary)
            ?? all[0];
    }
}

internal static class NativeMethods
{
    public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr previous);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GdiFlush();
}

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace Sparkie.App.Services;

/// <summary>The two small Windows calls the tray flyout uses: where the pointer is (the tray icon that was just
/// clicked) and asking Windows 11 for rounded corners. Both do nothing on other systems.</summary>
internal static partial class TrayFlyoutNative
{
    private const int DwmWindowCornerPreference = 33;
    private const int DwmCornerRound = 2;

    /// <summary>The pointer position in physical screen pixels, or null when it can't be read.</summary>
    public static PixelPoint? CursorPosition()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return GetCursorPos(out var point) ? new PixelPoint(point.X, point.Y) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Windows 11 rounds the system border of most windows already; this makes sure a borderless popup is too.
    /// Older Windows ignores the request and keeps square corners.</summary>
    public static void UseRoundedCorners(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle)
        {
            return;
        }

        try
        {
            var preference = DwmCornerRound;
            _ = DwmSetWindowAttribute(handle.Handle, DwmWindowCornerPreference, ref preference, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Square corners are fine.
        }
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativePoint point);

    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}

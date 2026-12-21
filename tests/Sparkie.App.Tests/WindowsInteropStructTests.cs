#if WINDOWS
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sparkie.Platform.Windows.Capture;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WindowsInteropStructTests
{
    [Fact]
    public void MonitorInfoEx_matches_Win32_MONITORINFOEXW_layout_and_decodes_utf16()
    {
        // MONITORINFOEXW: DWORD cbSize (4) + RECT rcMonitor (16) + RECT rcWork (16) + DWORD dwFlags (4) + WCHAR szDevice[32] (64) = 104
        Assert.Equal(104, Unsafe.SizeOf<NativeMethods.MonitorInfoEx>());
        Assert.Equal(104, Marshal.SizeOf<NativeMethods.MonitorInfoEx>());

        var info = new NativeMethods.MonitorInfoEx();
        WriteUtf16AtOffset(ref info, 40, @"\\.\DISPLAY1", trailingGarbage: "GARBAGE");
        Assert.Equal(@"\\.\DISPLAY1", info.GetDeviceName());

        // Empty string (leading null)
        var empty = new NativeMethods.MonitorInfoEx();
        WriteUtf16AtOffset(ref empty, 40, string.Empty, trailingGarbage: "XYZ");
        Assert.Equal(string.Empty, empty.GetDeviceName());

        // Full 32-char buffer without null terminator
        var full = new NativeMethods.MonitorInfoEx();
        var thirtyTwoChars = new string('A', NativeMethods.MonitorInfoEx.DeviceNameLength);
        WriteUtf16AtOffset(ref full, 40, thirtyTwoChars, trailingGarbage: null);
        Assert.Equal(thirtyTwoChars, full.GetDeviceName());
    }

    [Fact]
    public void SourceDeviceName_matches_Win32_DISPLAYCONFIG_SOURCE_DEVICE_NAME_layout_and_decodes_utf16()
    {
        // DISPLAYCONFIG_SOURCE_DEVICE_NAME: DISPLAYCONFIG_DEVICE_INFO_HEADER (20) + WCHAR viewGdiDeviceName[32] (64) = 84
        Assert.Equal(84, Unsafe.SizeOf<DisplayConfig.SourceDeviceName>());
        Assert.Equal(84, Marshal.SizeOf<DisplayConfig.SourceDeviceName>());

        var source = new DisplayConfig.SourceDeviceName();
        WriteUtf16AtOffset(ref source, 20, @"\\.\DISPLAY2", trailingGarbage: "EXTRA");
        Assert.Equal(@"\\.\DISPLAY2", source.GetViewGdiDeviceName());

        // Empty string (leading null)
        var empty = new DisplayConfig.SourceDeviceName();
        WriteUtf16AtOffset(ref empty, 20, string.Empty, trailingGarbage: "ABC");
        Assert.Equal(string.Empty, empty.GetViewGdiDeviceName());

        // Full 32-char buffer without null terminator
        var full = new DisplayConfig.SourceDeviceName();
        var thirtyTwoChars = new string('B', DisplayConfig.SourceDeviceName.DeviceNameLength);
        WriteUtf16AtOffset(ref full, 20, thirtyTwoChars, trailingGarbage: null);
        Assert.Equal(thirtyTwoChars, full.GetViewGdiDeviceName());
    }

    [Fact]
    public void GdiScreenCapture_declares_finalizer_and_disposes_idempotently()
    {
        var finalizeMethod = typeof(GdiScreenCapture).GetMethod(
            "Finalize",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(finalizeMethod);
        Assert.Equal(typeof(GdiScreenCapture), finalizeMethod.DeclaringType);

        var capture = (GdiScreenCapture)RuntimeHelpers.GetUninitializedObject(typeof(GdiScreenCapture));
        capture.Dispose();
        capture.Dispose();

        Assert.Throws<ObjectDisposedException>(() => capture.CaptureFrame(0));
    }

    private static void WriteUtf16AtOffset<T>(ref T value, int byteOffset, string text, string? trailingGarbage)
        where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));
        var chars = MemoryMarshal.Cast<byte, char>(bytes[byteOffset..]);
        text.AsSpan().CopyTo(chars);
        if (trailingGarbage is not null && text.Length < chars.Length)
        {
            chars[text.Length] = '\0';
            var remaining = chars[(text.Length + 1)..];
            trailingGarbage.AsSpan()[..Math.Min(trailingGarbage.Length, remaining.Length)].CopyTo(remaining);
        }
    }
}
#endif

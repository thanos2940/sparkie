using System.ComponentModel;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// Screen capture through GDI: StretchBlt with HALFTONE averages the screen straight into a small bitmap.
/// Slower than Desktop Duplication (a few ms per frame at 4K) but works almost everywhere, including
/// rotated displays and remote sessions.
/// </summary>
internal sealed class GdiScreenCapture : IScreenCapture
{
    private readonly WindowsMonitor _monitor;
    private readonly string _description;
    private readonly int _width;
    private readonly int _height;
    private readonly IntPtr _memoryDc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _previous;
    private readonly IntPtr _bits;
    private readonly byte[][] _buffers;
    private long _sequence;
    private bool _disposed;

    public GdiScreenCapture(WindowsMonitor monitor, int maxWidth)
    {
        _monitor = monitor;
        _width = Math.Clamp(maxWidth, 16, Math.Max(16, monitor.Width));
        _height = Math.Max(1, (int)Math.Round(_width * monitor.Height / (double)monitor.Width));
        _buffers = [new byte[_width * _height * 4], new byte[_width * _height * 4]];
        _description = $"GDI · {Monitors.LabelOf(monitor)} · {monitor.Width}×{monitor.Height} → {_width}×{_height}";

        var screen = NativeMethods.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetDC failed");
        }

        try
        {
            _memoryDc = NativeMethods.CreateCompatibleDC(screen);
            if (_memoryDc == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateCompatibleDC failed");
            }

            var header = new NativeMethods.BitmapInfoHeader
            {
                Size = Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                Width = _width,
                Height = -_height, // top-down rows
                Planes = 1,
                BitCount = 32,
            };
            _bitmap = NativeMethods.CreateDIBSection(screen, ref header, 0, out _bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateDIBSection failed");
            }

            _previous = NativeMethods.SelectObject(_memoryDc, _bitmap);
            if (NativeMethods.SetStretchBltMode(_memoryDc, NativeMethods.Halftone) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetStretchBltMode failed");
            }

            NativeMethods.SetBrushOrgEx(_memoryDc, 0, 0, IntPtr.Zero);
        }
        catch
        {
            if (_previous != IntPtr.Zero && _memoryDc != IntPtr.Zero)
            {
                NativeMethods.SelectObject(_memoryDc, _previous);
            }

            if (_bitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(_bitmap);
            }

            if (_memoryDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(_memoryDc);
            }

            throw;
        }
        finally
        {
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public string Description => _description;

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var screen = NativeMethods.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetDC failed");
        }

        try
        {
            if (!NativeMethods.StretchBlt(_memoryDc, 0, 0, _width, _height, screen, _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height, NativeMethods.Srccopy))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "StretchBlt failed");
            }
        }
        finally
        {
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        }

        NativeMethods.GdiFlush();

        // Two buffers in turn: the engine is still reading the previous frame while this one is written.
        var pixels = _buffers[_sequence & 1];
        Marshal.Copy(_bits, pixels, 0, pixels.Length);
        return new ScreenFrame(_width, _height, pixels, ++_sequence);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        NativeMethods.SelectObject(_memoryDc, _previous);
        NativeMethods.DeleteObject(_bitmap);
        NativeMethods.DeleteDC(_memoryDc);
    }
}

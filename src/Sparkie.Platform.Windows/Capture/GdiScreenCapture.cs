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
    private static readonly TimeSpan MonitorRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly string? _monitorId;
    private readonly int _maxWidth;
    private IntPtr _memoryDc;
    private IntPtr _previous;
    private readonly AsyncDisplayRefresher<(WindowsMonitor Monitor, string Label)> _monitorRefresher;
    private WindowsMonitor _monitor;
    private string _monitorLabel;
    private string _description;
    private int _width;
    private int _height;
    private IntPtr _bitmap;
    private IntPtr _bits;
    private byte[][] _buffers;
    private long _sequence;
    private bool _disposed;

    public GdiScreenCapture(WindowsMonitor monitor, int maxWidth, string? monitorId = null)
    {
        _monitorId = monitorId;
        _maxWidth = maxWidth;
        _monitor = monitor;
        _monitorLabel = Monitors.LabelOf(monitor);
        (_width, _height) = ComputeDimensions(monitor, maxWidth);
        _buffers = [new byte[_width * _height * 4], new byte[_width * _height * 4]];
        _description = Describe(monitor, _monitorLabel, _width, _height);

        var screen = NativeMethods.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
        {
            GC.SuppressFinalize(this);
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
            Dispose(disposing: false);
            GC.SuppressFinalize(this);
            throw;
        }
        finally
        {
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        }

        _monitorRefresher = new AsyncDisplayRefresher<(WindowsMonitor Monitor, string Label)>(
            (monitor, _monitorLabel),
            MonitorRefreshInterval,
            () => Monitors.ResolveWithLabel(_monitorId));
    }

    public string Description => _description;

    public ScreenFrame? CaptureFrame(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var (latestMonitor, latestLabel) = _monitorRefresher.GetValue();
        var monitorChanged = latestMonitor != _monitor && latestMonitor.Width > 0 && latestMonitor.Height > 0;
        var labelChanged = !string.Equals(latestLabel, _monitorLabel, StringComparison.Ordinal);
        var newWidth = _width;
        var newHeight = _height;
        if (monitorChanged)
        {
            (newWidth, newHeight) = ComputeDimensions(latestMonitor, _maxWidth);
        }

        var screen = NativeMethods.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetDC failed");
        }

        try
        {
            if (monitorChanged)
            {
                if (newWidth != _width || newHeight != _height)
                {
                    ResizeDib(screen, newWidth, newHeight);
                }

                _monitor = latestMonitor;
                _monitorLabel = latestLabel;
                _description = Describe(latestMonitor, latestLabel, _width, _height);
            }
            else if (labelChanged)
            {
                _monitorLabel = latestLabel;
                _description = Describe(_monitor, latestLabel, _width, _height);
            }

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

    ~GdiScreenCapture() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            _monitorRefresher?.Dispose();
        }

        if (_previous != IntPtr.Zero && _memoryDc != IntPtr.Zero)
        {
            NativeMethods.SelectObject(_memoryDc, _previous);
            _previous = IntPtr.Zero;
        }

        if (_bitmap != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(_bitmap);
            _bitmap = IntPtr.Zero;
        }

        if (_memoryDc != IntPtr.Zero)
        {
            NativeMethods.DeleteDC(_memoryDc);
            _memoryDc = IntPtr.Zero;
        }

        _bits = IntPtr.Zero;
    }

    private void ResizeDib(IntPtr screen, int newWidth, int newHeight)
    {
        var header = new NativeMethods.BitmapInfoHeader
        {
            Size = Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
            Width = newWidth,
            Height = -newHeight, // top-down rows
            Planes = 1,
            BitCount = 32,
        };
        var newBitmap = NativeMethods.CreateDIBSection(screen, ref header, 0, out var newBits, IntPtr.Zero, 0);
        if (newBitmap == IntPtr.Zero || newBits == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            if (newBitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(newBitmap);
            }

            throw new Win32Exception(error, "CreateDIBSection failed");
        }

        var oldBitmap = _bitmap;
        var selected = NativeMethods.SelectObject(_memoryDc, newBitmap);
        if (selected == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            NativeMethods.DeleteObject(newBitmap);
            throw new Win32Exception(error, "SelectObject failed");
        }

        NativeMethods.DeleteObject(oldBitmap);
        _bitmap = newBitmap;
        _bits = newBits;
        _width = newWidth;
        _height = newHeight;
        _buffers = [new byte[newWidth * newHeight * 4], new byte[newWidth * newHeight * 4]];
    }

    private static (int Width, int Height) ComputeDimensions(WindowsMonitor monitor, int maxWidth)
    {
        var width = Math.Clamp(maxWidth, 16, Math.Max(16, monitor.Width));
        var height = Math.Max(1, (int)Math.Round(width * monitor.Height / (double)Math.Max(1, monitor.Width)));
        return (width, height);
    }

    private static string Describe(WindowsMonitor monitor, string label, int width, int height) =>
        $"GDI · {label} · {monitor.Width}×{monitor.Height} → {width}×{height}";
}

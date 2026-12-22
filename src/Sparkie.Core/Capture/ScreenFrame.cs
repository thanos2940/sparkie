namespace Sparkie.Core.Capture;

/// <summary>
/// A small, downscaled copy of the screen in BGRA8 order (what DXGI and GDI produce), tightly packed.
/// Capture backends do the heavy downscaling, so frames are typically ~160x90.
/// </summary>
public sealed class ScreenFrame
{
    public ScreenFrame(int width, int height, byte[] bgra, long sequence = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (bgra.Length < width * height * 4)
        {
            throw new ArgumentException("Pixel buffer is smaller than width*height*4.", nameof(bgra));
        }

        Width = width;
        Height = height;
        Bgra = bgra;
        Sequence = sequence;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Bgra { get; }

    public long Sequence { get; }

    public int Stride => Width * 4;
}

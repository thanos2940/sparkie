using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.Core.Engine;

/// <summary>
/// Holds one light's colours back for a fixed time (<see cref="DeviceConfig.SyncDelayMs"/>). A ring of reused buffers:
/// once they have the light's size, nothing is allocated. Used by the engine thread only.
/// </summary>
internal sealed class FrameDelayLine
{
    /// <summary>Enough for the longest delay at the highest frame rate (500 ms at 120 fps) with a little to spare.</summary>
    internal const int Capacity = 64;

    private readonly Entry[] _ring = new Entry[Capacity];
    private int _head;
    private int _count;
    private TimeSpan _now;
    private TimeSpan _delay;

    public int Count => _count;

    /// <summary>When the oldest waiting colours are due; null when nothing waits.</summary>
    public TimeSpan? NextDue => _count == 0 ? null : _ring[_head].QueuedAt + _delay;

    /// <summary>
    /// Moves the line on to <paramref name="now"/> and sends the newest colours that are due; older ones are out of date
    /// by then. Waiting colours follow a changed <paramref name="delay"/> too, so they always leave in order.
    /// </summary>
    public void Advance(TimeSpan now, TimeSpan delay, ILightOutput output)
    {
        _now = now;
        _delay = delay;
        var due = -1;
        while (_count > 0 && _ring[_head].QueuedAt + delay <= now)
        {
            due = _head;
            RemoveOldest();
        }

        if (due >= 0)
        {
            Send(due, output);
        }
    }

    /// <summary>Adds colours as of the last <see cref="Advance"/>.</summary>
    public void Enqueue(ReadOnlySpan<Rgb> colors, int kelvin, int brightnessPercent, ILightOutput output)
    {
        if (_count == Capacity)
        {
            var oldest = _head;
            RemoveOldest();
            Send(oldest, output);
        }

        ref var entry = ref _ring[(_head + _count) % Capacity];
        if (entry.Colors is null || entry.Colors.Length != colors.Length)
        {
            entry.Colors = new Rgb[colors.Length];
        }

        colors.CopyTo(entry.Colors);
        entry.Kelvin = kelvin;
        entry.BrightnessPercent = brightnessPercent;
        entry.QueuedAt = _now;
        _count++;
    }

    public void Clear() => _count = 0;

    private void RemoveOldest()
    {
        _head = (_head + 1) % Capacity;
        _count--;
    }

    private void Send(int index, ILightOutput output)
    {
        ref readonly var entry = ref _ring[index];
        output.Submit(entry.Colors, entry.Kelvin, entry.BrightnessPercent);
    }

    private struct Entry
    {
        public Rgb[] Colors;
        public int Kelvin;
        public int BrightnessPercent;
        public TimeSpan QueuedAt;
    }
}

using Sparkie.Core.Color;

namespace Sparkie.Core.Protocol;

/// <summary>
/// The undocumented per-segment streaming protocol used by Govee Desktop's DreamView, Razer Chroma
/// and SignalRGB. Over Wi-Fi it travels base64-encoded inside {"msg":{"cmd":"razer","data":{"pt":...}}}.
/// Packet: BB [len hi] [len lo] [cmd] [payload...] [xor of all previous bytes].
/// </summary>
/// <remarks>Layout cross-checked against OpenRGB's GoveeController (master, 2026).</remarks>
public static class GoveeRazer
{
    public const byte Header = 0xBB;
    public const byte CmdFrame = 0xB0;
    public const byte CmdMode = 0xB1;
    public const byte CmdStatus = 0xB2;

    /// <summary>Most colours one frame can carry (the count field is a single byte).</summary>
    public const int MaxColors = 255;

    /// <summary>BB 00 01 B1 01 0A, base64 "uwABsQEK".</summary>
    public static ReadOnlySpan<byte> Enable => [0xBB, 0x00, 0x01, 0xB1, 0x01, 0x0A];

    /// <summary>BB 00 01 B1 00 0B, base64 "uwABsQAL".</summary>
    public static ReadOnlySpan<byte> Disable => [0xBB, 0x00, 0x01, 0xB1, 0x00, 0x0B];

    public static int FrameSize(int colorCount) => 7 + (3 * Math.Min(colorCount, MaxColors));

    /// <summary>
    /// Writes BB [len hi] [len lo] B0 [gradient] [count] (R G B)*count [xor] into <paramref name="destination"/>
    /// and returns the number of bytes written.
    /// </summary>
    public static int WriteFrame(Span<byte> destination, ReadOnlySpan<Rgb> colors, bool gradient)
    {
        if (colors.IsEmpty)
        {
            throw new ArgumentException("A razer frame needs at least one colour.", nameof(colors));
        }

        var count = Math.Min(colors.Length, MaxColors);
        var size = FrameSize(count);
        if (destination.Length < size)
        {
            throw new ArgumentException($"Destination must be at least {size} bytes.", nameof(destination));
        }

        var payloadLength = 2 + (3 * count);
        var packet = destination[..size];
        packet[0] = Header;
        packet[1] = (byte)(payloadLength >> 8);
        packet[2] = (byte)payloadLength;
        packet[3] = CmdFrame;
        packet[4] = (byte)(gradient ? 1 : 0);
        packet[5] = (byte)count;
        var o = 6;
        for (var i = 0; i < count; i++)
        {
            var c = colors[i];
            packet[o++] = c.R;
            packet[o++] = c.G;
            packet[o++] = c.B;
        }

        packet[o] = GoveeBle.Checksum(packet[..o]);
        return size;
    }

    /// <summary>
    /// BB [len hi] [len lo] B0 [gradient] [count] (R G B)*count [xor], where len = 2 + 3*count.
    /// With gradient on, the light blends between the given colours instead of showing hard segments.
    /// </summary>
    public static byte[] Frame(ReadOnlySpan<Rgb> colors, bool gradient)
    {
        if (colors.IsEmpty)
        {
            throw new ArgumentException("A razer frame needs at least one colour.", nameof(colors));
        }

        var packet = new byte[FrameSize(colors.Length)];
        WriteFrame(packet, colors, gradient);
        return packet;
    }

    /// <summary>Parses the reply to the LAN "status" query: BB 00 01 B2 [armed 0/1] [xor].</summary>
    public static bool TryParseStatus(ReadOnlySpan<byte> pt, out bool armed)
    {
        armed = false;
        if (pt.Length != 6 || pt[0] != Header || pt[1] != 0 || pt[2] != 1 || pt[3] != CmdStatus || pt[4] > 1)
        {
            return false;
        }

        if (GoveeBle.Checksum(pt[..5]) != pt[5])
        {
            return false;
        }

        armed = pt[4] == 1;
        return true;
    }
}

using Sparkie.Core.Color;

namespace Sparkie.Core.Protocol;

/// <summary>
/// Govee's Bluetooth LE command frames. Every frame is 20 bytes: payload padded with zeros to 19 bytes,
/// then an XOR checksum of those 19 bytes. The same frames are tunnelled over Wi-Fi by the LAN
/// "ptReal" command.
/// </summary>
/// <remarks>
/// Sources: community reverse engineering (egold555/Govee-Reverse-Engineering, Beshelmek/govee_ble_lights,
/// wez/govee2mqtt, homebridge-govee, lasswellt/govee-homeassistant). Colour sub-modes differ by model.
/// </remarks>
public static class GoveeBle
{
    public const int FrameLength = 20;

    public static readonly Guid ServiceUuid = new("00010203-0405-0607-0809-0a0b0c0d1910");

    /// <summary>Commands are written here (write-without-response).</summary>
    public static readonly Guid WriteCharacteristicUuid = new("00010203-0405-0607-0809-0a0b0c0d2b11");

    /// <summary>Replies, state pushes and the encrypted-session handshake arrive here.</summary>
    public static readonly Guid NotifyCharacteristicUuid = new("00010203-0405-0607-0809-0a0b0c0d2b10");

    /// <summary>Protocol version; byte 1 == 2 means frames must be AES-GCM wrapped (see <see cref="GoveeBleCrypto"/>).</summary>
    public static readonly Guid VersionCharacteristicUuid = new("00010203-0405-0607-0809-0a0b0c0d2b12");

    public const byte Command = 0x33;
    public const byte HeadQuery = 0xAA;
    public const byte CmdKeepAlive = 0x01;
    public const byte CmdPower = 0x01;
    public const byte CmdBrightness = 0x04;
    public const byte CmdColor = 0x05;

    /// <summary>Older single-colour sub-mode (e.g. H6127).</summary>
    public const byte ModeManual = 0x02;

    /// <summary>Single-colour sub-mode of most current bulbs and strips (e.g. H6008, H615B).</summary>
    public const byte ModeManualAlt = 0x0D;

    /// <summary>Segment colour sub-mode for RGBIC models (e.g. H6053, H6072, H6102, H6199, H1270).</summary>
    public const byte ModeSegments = 0x15;

    /// <summary>Most segments a single <see cref="SegmentColor"/> mask can address.</summary>
    public const int MaxMaskSegments = 32;

    /// <summary>Maximum brightness byte for Govee BLE models using the 0..254 range (e.g. H6008, H6199, H6054); 0xFF is rejected as out-of-range.</summary>
    public const byte MaxBrightness254 = 0xFE;

    public static byte Checksum(ReadOnlySpan<byte> data)
    {
        byte x = 0;
        foreach (var b in data)
        {
            x ^= b;
        }

        return x;
    }

    /// <summary>Pads <paramref name="payload"/> (max 19 bytes) into <paramref name="destination"/> as a 20-byte frame with checksum.</summary>
    public static void WriteFrame(Span<byte> destination, params ReadOnlySpan<byte> payload)
    {
        if (destination.Length < FrameLength)
        {
            throw new ArgumentException($"Destination must be at least {FrameLength} bytes.", nameof(destination));
        }

        if (payload.Length > FrameLength - 1)
        {
            throw new ArgumentException("A Govee BLE frame carries at most 19 bytes of payload.", nameof(payload));
        }

        var frame = destination[..FrameLength];
        payload.CopyTo(frame);
        frame[payload.Length..(FrameLength - 1)].Clear();
        frame[FrameLength - 1] = Checksum(frame[..(FrameLength - 1)]);
    }

    /// <summary>Pads <paramref name="payload"/> (max 19 bytes) to a full 20-byte frame with checksum.</summary>
    public static byte[] Frame(params ReadOnlySpan<byte> payload)
    {
        var frame = new byte[FrameLength];
        WriteFrame(frame, payload);
        return frame;
    }

    public static byte[] Power(bool on) => Frame(Command, CmdPower, (byte)(on ? 1 : 0));

    /// <summary>Brightness command; Govee BLE models use either 0..100 (0x64) or 0..254 (0xFE).</summary>
    public static byte[] Brightness(byte value) => Frame(Command, CmdBrightness, value);

    /// <summary>Community-reported keep-alive (AA 01 ... AB), sent every ~1.5-2 s by the official app.</summary>
    public static byte[] KeepAlive() => Frame(HeadQuery, CmdKeepAlive);

    /// <summary>Writes whole-light colour (33 05 [mode] R G B) into <paramref name="destination"/>.</summary>
    public static void WriteManualColor(Span<byte> destination, Rgb color, byte mode = ModeManual)
    {
        if (destination.Length < FrameLength)
        {
            throw new ArgumentException($"Destination must be at least {FrameLength} bytes.", nameof(destination));
        }

        var frame = destination[..FrameLength];
        frame.Clear();
        frame[0] = Command;
        frame[1] = CmdColor;
        frame[2] = mode;
        frame[3] = color.R;
        frame[4] = color.G;
        frame[5] = color.B;
        frame[FrameLength - 1] = Checksum(frame[..(FrameLength - 1)]);
    }

    /// <summary>Whole-light colour: 33 05 [mode] R G B.</summary>
    public static byte[] ManualColor(Rgb color, byte mode = ModeManual)
    {
        var frame = new byte[FrameLength];
        WriteManualColor(frame, color, mode);
        return frame;
    }

    /// <summary>
    /// Writes segment colour (33 05 15 01 R G B 00 00 00 00 00 [mask, 4 bytes little-endian]) into <paramref name="destination"/>.
    /// </summary>
    public static void WriteSegmentColor(Span<byte> destination, Rgb color, uint mask)
    {
        if (destination.Length < FrameLength)
        {
            throw new ArgumentException($"Destination must be at least {FrameLength} bytes.", nameof(destination));
        }

        var frame = destination[..FrameLength];
        frame.Clear();
        frame[0] = Command;
        frame[1] = CmdColor;
        frame[2] = ModeSegments;
        frame[3] = 0x01;
        frame[4] = color.R;
        frame[5] = color.G;
        frame[6] = color.B;
        frame[12] = (byte)mask;
        frame[13] = (byte)(mask >> 8);
        frame[14] = (byte)(mask >> 16);
        frame[15] = (byte)(mask >> 24);
        frame[FrameLength - 1] = Checksum(frame[..(FrameLength - 1)]);
    }

    /// <summary>
    /// Colour for the segments selected by <paramref name="mask"/> (bit n = segment n):
    /// 33 05 15 01 R G B 00 00 00 00 00 [mask, 4 bytes little-endian].
    /// </summary>
    public static byte[] SegmentColor(Rgb color, uint mask)
    {
        var frame = new byte[FrameLength];
        WriteSegmentColor(frame, color, mask);
        return frame;
    }

    public static uint AllSegmentsMask(int count) =>
        count >= MaxMaskSegments ? uint.MaxValue : count <= 0 ? 0u : (1u << count) - 1;

    /// <summary>Query for page <paramref name="page"/> (1-based) of the light's segment readback: AA A5 [page].</summary>
    public static byte[] SegmentReadbackQuery(int page) => Frame(HeadQuery, CmdSegmentReadback, (byte)page);

    public const byte CmdSegmentReadback = 0xA5;

    /// <summary>Segments described by one readback page: 4 slots of (brightness, R, G, B).</summary>
    public const int SegmentsPerReadbackPage = 4;

    /// <summary>True for a readback reply AA A5 [page] ... (plain, after decryption when encrypted).</summary>
    public static bool IsSegmentReadback(ReadOnlySpan<byte> frame) =>
        frame.Length >= 3 + (4 * SegmentsPerReadbackPage) && frame[0] == HeadQuery && frame[1] == CmdSegmentReadback;

    /// <summary>
    /// Counts a light's segments from its readback pages (page 1 first): each slot is (brightness 0..100, R, G, B)
    /// and the first slot whose brightness byte is above 100 marks the end. Verified on H6199 (15 segments: the
    /// 16th slot reads 92 64 64 64) and H6054 (12 segments, same marker); slots past the marker are leftover memory.
    /// False while no marker has been seen yet (ask for the next page).
    /// </summary>
    public static bool TryCountSegments(IReadOnlyList<byte[]> pages, out int count)
    {
        count = 0;
        for (var p = 0; p < pages.Count; p++)
        {
            var page = pages[p];
            if (!IsSegmentReadback(page) || page[2] != p + 1)
            {
                return false;
            }

            for (var slot = 0; slot < SegmentsPerReadbackPage; slot++)
            {
                if (page[3 + (4 * slot)] > 100)
                {
                    count = (p * SegmentsPerReadbackPage) + slot;
                    return count > 0;
                }
            }
        }

        return false;
    }

    public static bool IsValidFrame(ReadOnlySpan<byte> frame) =>
        frame.Length == FrameLength && Checksum(frame[..^1]) == frame[^1];
}

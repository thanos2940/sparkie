using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using Sparkie.Core.Color;

namespace Sparkie.Core.Protocol;

/// <summary>
/// Govee's local (LAN) API: JSON over UDP. Discovery goes to 239.255.255.250:4001, replies arrive on
/// UDP 4002, commands go to the device on UDP 4003. "LAN Control" must be switched on per device in
/// the Govee Home app.
/// </summary>
public static class GoveeLan
{
    public const int ScanPort = 4001;
    public const int ListenPort = 4002;
    public const int CommandPort = 4003;

    public static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.255.250");

    private static ReadOnlySpan<byte> TurnOnJson => "{\"msg\":{\"cmd\":\"turn\",\"data\":{\"value\":1}}}"u8;
    private static ReadOnlySpan<byte> TurnOffJson => "{\"msg\":{\"cmd\":\"turn\",\"data\":{\"value\":0}}}"u8;
    private static ReadOnlySpan<byte> BrightnessPrefix => "{\"msg\":{\"cmd\":\"brightness\",\"data\":{\"value\":"u8;
    private static ReadOnlySpan<byte> BrightnessSuffix => "}}}"u8;
    private static ReadOnlySpan<byte> ColorWcPrefix => "{\"msg\":{\"cmd\":\"colorwc\",\"data\":{\"color\":{\"r\":"u8;
    private static ReadOnlySpan<byte> ColorWcG => ",\"g\":"u8;
    private static ReadOnlySpan<byte> ColorWcB => ",\"b\":"u8;
    private static ReadOnlySpan<byte> ColorWcKelvin => "},\"colorTemInKelvin\":"u8;
    private static ReadOnlySpan<byte> ColorWcSuffix => "}}}"u8;
    private static ReadOnlySpan<byte> RazerPrefix => "{\"msg\":{\"cmd\":\"razer\",\"data\":{\"pt\":\""u8;
    private static ReadOnlySpan<byte> RazerSuffix => "\"}}}"u8;
    private static ReadOnlySpan<byte> PtRealPrefix => "{\"msg\":{\"cmd\":\"ptReal\",\"data\":{\"command\":["u8;
    private static ReadOnlySpan<byte> PtRealSuffix => "]}}}"u8;

    private static readonly byte[] ScanBytes = """{"msg":{"cmd":"scan","data":{"account_topic":"reserve"}}}"""u8.ToArray();
    private static readonly byte[] TurnOnBytes = TurnOnJson.ToArray();
    private static readonly byte[] TurnOffBytes = TurnOffJson.ToArray();
    private static readonly byte[] DevStatusBytes = """{"msg":{"cmd":"devStatus","data":{}}}"""u8.ToArray();
    private static readonly byte[] RazerStatusBytes = """{"msg":{"cmd":"status","data":{}}}"""u8.ToArray();
    private static readonly byte[] RazerEnableBytes = Razer(GoveeRazer.Enable);
    private static readonly byte[] RazerDisableBytes = Razer(GoveeRazer.Disable);

    internal static ReadOnlyMemory<byte> ScanPayload => ScanBytes;

    internal static ReadOnlyMemory<byte> TurnOnPayload => TurnOnBytes;

    internal static ReadOnlyMemory<byte> TurnOffPayload => TurnOffBytes;

    internal static ReadOnlyMemory<byte> DevStatusPayload => DevStatusBytes;

    internal static ReadOnlyMemory<byte> RazerStatusPayload => RazerStatusBytes;

    internal static ReadOnlyMemory<byte> RazerEnablePayload => RazerEnableBytes;

    internal static ReadOnlyMemory<byte> RazerDisablePayload => RazerDisableBytes;

    public static byte[] Scan() => ScanBytes.ToArray();

    public static byte[] Turn(bool on) => (on ? TurnOnJson : TurnOffJson).ToArray();

    /// <summary>Brightness in percent, 1..100.</summary>
    public static byte[] Brightness(int percent)
    {
        Span<byte> buf = stackalloc byte[64];
        var written = WriteBrightness(buf, percent);
        return buf[..written].ToArray();
    }

    /// <summary>Writes the LAN brightness JSON payload into <paramref name="destination"/> and returns the number of UTF-8 bytes written.</summary>
    public static int WriteBrightness(Span<byte> destination, int percent)
    {
        var pos = 0;
        BrightnessPrefix.CopyTo(destination);
        pos += BrightnessPrefix.Length;
        Utf8Formatter.TryFormat(Math.Clamp(percent, 1, 100), destination[pos..], out var written);
        pos += written;
        BrightnessSuffix.CopyTo(destination[pos..]);
        pos += BrightnessSuffix.Length;
        return pos;
    }

    public static byte[] ColorWc(Rgb color, int kelvin = 0)
    {
        Span<byte> buf = stackalloc byte[128];
        var written = WriteColorWc(buf, color, kelvin);
        return buf[..written].ToArray();
    }

    /// <summary>Writes the LAN colorwc JSON payload into <paramref name="destination"/> and returns the number of UTF-8 bytes written.</summary>
    public static int WriteColorWc(Span<byte> destination, Rgb color, int kelvin = 0)
    {
        var pos = 0;
        ColorWcPrefix.CopyTo(destination);
        pos += ColorWcPrefix.Length;
        Utf8Formatter.TryFormat(color.R, destination[pos..], out var written);
        pos += written;
        ColorWcG.CopyTo(destination[pos..]);
        pos += ColorWcG.Length;
        Utf8Formatter.TryFormat(color.G, destination[pos..], out written);
        pos += written;
        ColorWcB.CopyTo(destination[pos..]);
        pos += ColorWcB.Length;
        Utf8Formatter.TryFormat(color.B, destination[pos..], out written);
        pos += written;
        ColorWcKelvin.CopyTo(destination[pos..]);
        pos += ColorWcKelvin.Length;
        Utf8Formatter.TryFormat(kelvin, destination[pos..], out written);
        pos += written;
        ColorWcSuffix.CopyTo(destination[pos..]);
        pos += ColorWcSuffix.Length;
        return pos;
    }

    public static byte[] DevStatus() => DevStatusBytes.ToArray();

    /// <summary>Asks whether razer streaming is armed; reply pt decodes to BB 00 01 B2 [0/1] [xor].</summary>
    public static byte[] RazerStatus() => RazerStatusBytes.ToArray();

    /// <summary>Upper bound on the UTF-8 byte length of a LAN razer JSON payload wrapping <paramref name="packetLength"/> raw bytes.</summary>
    public static int MaxRazerJsonLengthForPacket(int packetLength) =>
        RazerPrefix.Length + (((packetLength + 2) / 3) * 4) + RazerSuffix.Length;

    /// <summary>Upper bound on the UTF-8 byte length of a LAN razer colour frame JSON payload for <paramref name="colorCount"/> segments.</summary>
    public static int MaxRazerJsonLength(int colorCount) =>
        MaxRazerJsonLengthForPacket(GoveeRazer.FrameSize(Math.Max(1, colorCount)));

    /// <summary>Writes a LAN razer JSON payload wrapping <paramref name="packet"/> into <paramref name="destination"/> without heap allocation.</summary>
    public static int WriteRazer(Span<byte> destination, ReadOnlySpan<byte> packet)
    {
        var base64Len = ((packet.Length + 2) / 3) * 4;
        var required = RazerPrefix.Length + base64Len + RazerSuffix.Length;
        if (destination.Length < required)
        {
            throw new ArgumentException($"Destination must be at least {required} bytes.", nameof(destination));
        }

        RazerPrefix.CopyTo(destination);
        Base64.EncodeToUtf8(packet, destination.Slice(RazerPrefix.Length, base64Len), out _, out var written);
        RazerSuffix.CopyTo(destination[(RazerPrefix.Length + written)..]);
        return RazerPrefix.Length + written + RazerSuffix.Length;
    }

    /// <summary>Encodes a razer colour frame directly into <paramref name="destination"/> as LAN JSON UTF-8 without heap allocation.</summary>
    public static int WriteRazer(Span<byte> destination, ReadOnlySpan<Rgb> colors, bool gradient)
    {
        if (colors.IsEmpty)
        {
            throw new ArgumentException("A razer frame needs at least one colour.", nameof(colors));
        }

        var size = GoveeRazer.FrameSize(colors.Length);
        byte[]? rented = null;
        Span<byte> buffer = size <= 1024
            ? stackalloc byte[1024]
            : (rented = ArrayPool<byte>.Shared.Rent(size));
        try
        {
            var written = GoveeRazer.WriteFrame(buffer, colors, gradient);
            return WriteRazer(destination, buffer[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static byte[] Razer(ReadOnlySpan<byte> packet)
    {
        var result = new byte[MaxRazerJsonLengthForPacket(packet.Length)];
        var total = WriteRazer(result, packet);
        if (total != result.Length)
        {
            Array.Resize(ref result, total);
        }

        return result;
    }

    /// <summary>Encodes a razer colour frame directly to the LAN JSON UTF-8 payload without an intermediate packet array.</summary>
    public static byte[] Razer(ReadOnlySpan<Rgb> colors, bool gradient)
    {
        if (colors.IsEmpty)
        {
            throw new ArgumentException("A razer frame needs at least one colour.", nameof(colors));
        }

        var result = new byte[MaxRazerJsonLength(colors.Length)];
        var total = WriteRazer(result, colors, gradient);
        if (total != result.Length)
        {
            Array.Resize(ref result, total);
        }

        return result;
    }

    /// <summary>Exact UTF-8 byte length of a <c>ptReal</c> JSON payload for <paramref name="frameCount"/> frames of <paramref name="frameLength"/> bytes each.</summary>
    public static int MaxPtRealPackedJsonLength(int frameCount, int frameLength = GoveeBle.FrameLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameLength, 1);
        if (frameCount == 0)
        {
            return PtRealPrefix.Length + PtRealSuffix.Length;
        }

        var encodedFrameLen = ((frameLength + 2) / 3) * 4;
        return PtRealPrefix.Length + PtRealSuffix.Length + (frameCount * (encodedFrameLen + 2)) + (frameCount - 1);
    }

    /// <summary>Writes a packed <c>ptReal</c> JSON payload directly into <paramref name="destination"/> without heap allocation.</summary>
    public static int WritePtRealPacked(Span<byte> destination, ReadOnlySpan<byte> packedFrames, int frameLength = GoveeBle.FrameLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameLength, 1);
        if (packedFrames.Length % frameLength != 0)
        {
            throw new ArgumentException($"Packed buffer length must be a multiple of {frameLength}.", nameof(packedFrames));
        }

        var count = packedFrames.Length / frameLength;
        var required = MaxPtRealPackedJsonLength(count, frameLength);
        if (destination.Length < required)
        {
            throw new ArgumentException($"Destination must be at least {required} bytes.", nameof(destination));
        }

        PtRealPrefix.CopyTo(destination);
        var pos = PtRealPrefix.Length;
        if (count > 0)
        {
            var encodedFrameLen = ((frameLength + 2) / 3) * 4;
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    destination[pos++] = (byte)',';
                }

                destination[pos++] = (byte)'"';
                var slice = packedFrames.Slice(i * frameLength, frameLength);
                Base64.EncodeToUtf8(slice, destination.Slice(pos, encodedFrameLen), out _, out var written);
                pos += written;
                destination[pos++] = (byte)'"';
            }
        }

        PtRealSuffix.CopyTo(destination[pos..]);
        return pos + PtRealSuffix.Length;
    }

    /// <summary>
    /// Tunnels packed fixed-size BLE frames (each <paramref name="frameLength"/> bytes, e.g. 20 bytes)
    /// over Wi-Fi without per-frame array or string allocations.
    /// </summary>
    public static byte[] PtRealPacked(ReadOnlySpan<byte> packedFrames, int frameLength = GoveeBle.FrameLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameLength, 1);
        if (packedFrames.Length % frameLength != 0)
        {
            throw new ArgumentException($"Packed buffer length must be a multiple of {frameLength}.", nameof(packedFrames));
        }

        var count = packedFrames.Length / frameLength;
        var result = new byte[MaxPtRealPackedJsonLength(count, frameLength)];
        var written = WritePtRealPacked(result, packedFrames, frameLength);
        if (written != result.Length)
        {
            Array.Resize(ref result, written);
        }

        return result;
    }

    /// <summary>Parses {"msg":{"cmd":...,"data":{...}}}. The returned data element is detached from the buffer.</summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8, out string command, out JsonElement data)
    {
        command = string.Empty;
        data = default;

        // Some firmware pads datagrams with NULs.
        var end = utf8.Length;
        while (end > 0 && (utf8[end - 1] == 0 || utf8[end - 1] == (byte)'\n' || utf8[end - 1] == (byte)'\r'))
        {
            end--;
        }

        if (end == 0)
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8[..end]);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!doc.RootElement.TryGetProperty("msg", out var msg) || msg.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!msg.TryGetProperty("cmd", out var cmd) || cmd.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            command = cmd.GetString() ?? string.Empty;
            data = msg.TryGetProperty("data", out var d) ? d.Clone() : default;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static LanDeviceInfo? ParseScanReply(JsonElement data, IPAddress source)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var ip = Str(data, "ip");
        var address = IPAddress.TryParse(ip, out var parsed) ? parsed : source;
        return new LanDeviceInfo(
            address,
            Str(data, "device"),
            Str(data, "sku"));
    }

    public static LanDeviceStatus? ParseDevStatus(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var color = Rgb.Black;
        if (data.TryGetProperty("color", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            color = new Rgb(Byte(c, "r"), Byte(c, "g"), Byte(c, "b"));
        }

        return new LanDeviceStatus(Int(data, "onOff") == 1, Int(data, "brightness"), color, Int(data, "colorTemInKelvin"));
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static byte Byte(JsonElement e, string name) => (byte)Math.Clamp(Int(e, name), 0, 255);
}

public sealed record LanDeviceInfo(
    IPAddress Address,
    string DeviceId,
    string Sku);

public sealed record LanDeviceStatus(bool On, int Brightness, Rgb Color, int ColorTemperatureK);

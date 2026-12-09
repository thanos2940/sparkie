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

    public static byte[] Scan() => """{"msg":{"cmd":"scan","data":{"account_topic":"reserve"}}}"""u8.ToArray();

    public static byte[] Turn(bool on) => (on ? TurnOnJson : TurnOffJson).ToArray();

    /// <summary>Brightness in percent, 1..100.</summary>
    public static byte[] Brightness(int percent)
    {
        Span<byte> buf = stackalloc byte[64];
        var pos = 0;
        BrightnessPrefix.CopyTo(buf);
        pos += BrightnessPrefix.Length;
        Utf8Formatter.TryFormat(Math.Clamp(percent, 1, 100), buf[pos..], out var written);
        pos += written;
        BrightnessSuffix.CopyTo(buf[pos..]);
        pos += BrightnessSuffix.Length;
        return buf[..pos].ToArray();
    }

    public static byte[] ColorWc(Rgb color, int kelvin = 0)
    {
        Span<byte> buf = stackalloc byte[128];
        var pos = 0;
        ColorWcPrefix.CopyTo(buf);
        pos += ColorWcPrefix.Length;
        Utf8Formatter.TryFormat(color.R, buf[pos..], out var written);
        pos += written;
        ColorWcG.CopyTo(buf[pos..]);
        pos += ColorWcG.Length;
        Utf8Formatter.TryFormat(color.G, buf[pos..], out written);
        pos += written;
        ColorWcB.CopyTo(buf[pos..]);
        pos += ColorWcB.Length;
        Utf8Formatter.TryFormat(color.B, buf[pos..], out written);
        pos += written;
        ColorWcKelvin.CopyTo(buf[pos..]);
        pos += ColorWcKelvin.Length;
        Utf8Formatter.TryFormat(kelvin, buf[pos..], out written);
        pos += written;
        ColorWcSuffix.CopyTo(buf[pos..]);
        pos += ColorWcSuffix.Length;
        return buf[..pos].ToArray();
    }

    public static byte[] DevStatus() => """{"msg":{"cmd":"devStatus","data":{}}}"""u8.ToArray();

    /// <summary>Asks whether razer streaming is armed; reply pt decodes to BB 00 01 B2 [0/1] [xor].</summary>
    public static byte[] RazerStatus() => """{"msg":{"cmd":"status","data":{}}}"""u8.ToArray();

    public static byte[] Razer(ReadOnlySpan<byte> packet)
    {
        var base64Len = ((packet.Length + 2) / 3) * 4;
        var result = new byte[RazerPrefix.Length + base64Len + RazerSuffix.Length];
        RazerPrefix.CopyTo(result);
        Base64.EncodeToUtf8(packet, result.AsSpan(RazerPrefix.Length, base64Len), out _, out var written);
        RazerSuffix.CopyTo(result.AsSpan(RazerPrefix.Length + written));
        var total = RazerPrefix.Length + written + RazerSuffix.Length;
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

        var size = GoveeRazer.FrameSize(colors.Length);
        byte[]? rented = null;
        Span<byte> buffer = size <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(size));
        try
        {
            var written = GoveeRazer.WriteFrame(buffer, colors, gradient);
            return Razer(buffer[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Tunnels 20-byte BLE frames over Wi-Fi.</summary>
    public static byte[] PtReal(IEnumerable<byte[]> frames)
    {
        var list = frames as IReadOnlyCollection<byte[]> ?? frames.ToArray();
        if (list.Count == 0)
        {
            var empty = new byte[PtRealPrefix.Length + PtRealSuffix.Length];
            PtRealPrefix.CopyTo(empty);
            PtRealSuffix.CopyTo(empty.AsSpan(PtRealPrefix.Length));
            return empty;
        }

        var totalBytes = PtRealPrefix.Length + PtRealSuffix.Length + Math.Max(0, list.Count - 1);
        foreach (var frame in list)
        {
            totalBytes += 2 + (((frame.Length + 2) / 3) * 4);
        }

        var result = new byte[totalBytes];
        PtRealPrefix.CopyTo(result);
        var pos = PtRealPrefix.Length;
        var first = true;
        foreach (var frame in list)
        {
            if (!first)
            {
                result[pos++] = (byte)',';
            }

            result[pos++] = (byte)'"';
            var maxLen = ((frame.Length + 2) / 3) * 4;
            Base64.EncodeToUtf8(frame, result.AsSpan(pos, maxLen), out _, out var written);
            pos += written;
            result[pos++] = (byte)'"';
            first = false;
        }

        PtRealSuffix.CopyTo(result.AsSpan(pos));
        return result;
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
        if (count == 0)
        {
            var empty = new byte[PtRealPrefix.Length + PtRealSuffix.Length];
            PtRealPrefix.CopyTo(empty);
            PtRealSuffix.CopyTo(empty.AsSpan(PtRealPrefix.Length));
            return empty;
        }

        var encodedFrameLen = ((frameLength + 2) / 3) * 4;
        var totalBytes = PtRealPrefix.Length + PtRealSuffix.Length + (count * (encodedFrameLen + 2)) + (count - 1);
        var result = new byte[totalBytes];
        PtRealPrefix.CopyTo(result);
        var pos = PtRealPrefix.Length;

        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                result[pos++] = (byte)',';
            }

            result[pos++] = (byte)'"';
            var slice = packedFrames.Slice(i * frameLength, frameLength);
            Base64.EncodeToUtf8(slice, result.AsSpan(pos, encodedFrameLen), out _, out var written);
            pos += written;
            result[pos++] = (byte)'"';
        }

        PtRealSuffix.CopyTo(result.AsSpan(pos));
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
            Str(data, "sku"),
            Str(data, "bleVersionHard"),
            Str(data, "bleVersionSoft"),
            Str(data, "wifiVersionHard"),
            Str(data, "wifiVersionSoft"));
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
    string Sku,
    string BleVersionHard,
    string BleVersionSoft,
    string WifiVersionHard,
    string WifiVersionSoft);

public sealed record LanDeviceStatus(bool On, int Brightness, Rgb Color, int ColorTemperatureK);

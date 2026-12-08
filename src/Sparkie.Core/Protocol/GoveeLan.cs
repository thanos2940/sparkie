using System.Globalization;
using System.Net;
using System.Text;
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

    public static byte[] Scan() => Utf8("""{"msg":{"cmd":"scan","data":{"account_topic":"reserve"}}}""");

    public static byte[] Turn(bool on) => Utf8("{\"msg\":{\"cmd\":\"turn\",\"data\":{\"value\":" + (on ? "1" : "0") + "}}}");

    /// <summary>Brightness in percent, 1..100.</summary>
    public static byte[] Brightness(int percent) =>
        Utf8("{\"msg\":{\"cmd\":\"brightness\",\"data\":{\"value\":" + Math.Clamp(percent, 1, 100).ToString(CultureInfo.InvariantCulture) + "}}}");

    public static byte[] ColorWc(Rgb color, int kelvin = 0) =>
        Utf8(string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"msg\":{{\"cmd\":\"colorwc\",\"data\":{{\"color\":{{\"r\":{color.R},\"g\":{color.G},\"b\":{color.B}}},\"colorTemInKelvin\":{kelvin}}}}}}}"));

    public static byte[] DevStatus() => Utf8("""{"msg":{"cmd":"devStatus","data":{}}}""");

    /// <summary>Asks whether razer streaming is armed; reply pt decodes to BB 00 01 B2 [0/1] [xor].</summary>
    public static byte[] RazerStatus() => Utf8("""{"msg":{"cmd":"status","data":{}}}""");

    public static byte[] Razer(ReadOnlySpan<byte> packet) =>
        Utf8("{\"msg\":{\"cmd\":\"razer\",\"data\":{\"pt\":\"" + Convert.ToBase64String(packet) + "\"}}}");

    /// <summary>Tunnels 20-byte BLE frames over Wi-Fi.</summary>
    public static byte[] PtReal(IEnumerable<byte[]> frames)
    {
        var sb = new StringBuilder("""{"msg":{"cmd":"ptReal","data":{"command":[""");
        var first = true;
        foreach (var frame in frames)
        {
            if (!first)
            {
                sb.Append(',');
            }

            sb.Append('"').Append(Convert.ToBase64String(frame)).Append('"');
            first = false;
        }

        sb.Append("]}}}");
        return Utf8(sb.ToString());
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

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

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

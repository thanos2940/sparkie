using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Sparkie.Core.Color;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>
/// A Govee LAN light on 127.0.0.1 that records what it receives and answers like firmware does. Each socket
/// is read on its own thread, so arrival times are measured as datagrams land.
/// </summary>
public sealed class FakeGoveeLanDevice : IDisposable
{
    public const string DefaultDeviceId = "AA:BB:CC:DD:EE:FF:00:11";

    private readonly Socket _command;
    private readonly Socket _scan;
    private readonly int _replyPort;
    private readonly ConcurrentQueue<long> _arrivals = new();
    private volatile bool _disposed;
    private int _razerEnables;
    private int _razerDisables;

    public FakeGoveeLanDevice(int replyPort, string sku = "H6056", string deviceId = DefaultDeviceId)
    {
        _replyPort = replyPort;
        Sku = sku;
        DeviceId = deviceId;
        _command = Bind();
        _scan = Bind();
        StartReader(_command, "fake light commands");
        StartReader(_scan, "fake light scans");
    }

    public string Sku { get; }

    public string DeviceId { get; }

    public int CommandPort => ((IPEndPoint)_command.LocalEndPoint!).Port;

    public int ScanPort => ((IPEndPoint)_scan.LocalEndPoint!).Port;

    public bool RazerArmed { get; set; }

    /// <summary>Answer the razer streaming status query.</summary>
    public bool AnswerStatus { get; set; } = true;

    /// <summary>Answer devStatus queries.</summary>
    public bool AnswerDevStatus { get; set; } = true;

    /// <summary>Mutable on/off state reported by devStatus (updated by incoming turn commands).</summary>
    public bool DevStatusOn { get; set; } = true;

    /// <summary>Mutable hardware brightness reported by devStatus (updated by incoming brightness commands).</summary>
    public int DevStatusBrightness { get; set; } = 80;

    public ConcurrentQueue<string> Commands { get; } = new();

    public ConcurrentQueue<Rgb[]> RazerFrames { get; } = new();

    public ConcurrentQueue<long> RazerEnableTimestamps { get; } = new();

    public ConcurrentQueue<long> RazerFrameTimestamps { get; } = new();

    public ConcurrentQueue<byte[]> PtRealFrames { get; } = new();

    public ConcurrentQueue<(Rgb Color, int Kelvin)> ColorWcFrames { get; } = new();

    public ConcurrentQueue<long> ColorWcTimestamps { get; } = new();

    public ConcurrentQueue<int> BrightnessValues { get; } = new();

    public ConcurrentQueue<bool> TurnValues { get; } = new();

    /// <summary>Ordered command events (e.g. "turn:1", "turn:0", "razer:enable", "razer:disable", "razer:frame").</summary>
    public ConcurrentQueue<string> CommandEvents { get; } = new();

    /// <summary>Gradient flag of the latest razer frame.</summary>
    public bool LastGradient { get; private set; }

    public int RazerEnables => Volatile.Read(ref _razerEnables);

    public int RazerDisables => Volatile.Read(ref _razerDisables);

    /// <summary>Gaps between consecutive datagrams on the command port, in arrival order.</summary>
    public IReadOnlyList<TimeSpan> CommandGaps()
    {
        var times = _arrivals.ToArray();
        return [.. times.Zip(times.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b))];
    }

    public async Task<Rgb[]> WaitForRazerFrameAsync(Func<Rgb[], bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            foreach (var frame in RazerFrames)
            {
                if (predicate(frame))
                {
                    return frame;
                }
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"No matching razer frame; got {RazerFrames.Count} frame(s): " +
            string.Join(" | ", RazerFrames.TakeLast(3).Select(f => string.Join(",", f))));
    }

    public void Dispose()
    {
        _disposed = true;
        _command.Dispose();
        _scan.Dispose();
    }

    private static Socket Bind()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private void StartReader(Socket socket, string name)
    {
        var thread = new Thread(() => Read(socket)) { IsBackground = true, Name = name, Priority = ThreadPriority.Highest };
        thread.Start();
    }

    private void Read(Socket socket)
    {
        var buffer = new byte[4096];
        while (!_disposed)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int length;
            try
            {
                length = socket.ReceiveFrom(buffer, ref from);
            }
            catch (SocketException) when (!_disposed)
            {
                continue;
            }
            catch (Exception)
            {
                return;
            }

            if (socket == _command)
            {
                _arrivals.Enqueue(Stopwatch.GetTimestamp());
            }

            try
            {
                Handle(socket, buffer.AsSpan(0, length).ToArray(), (IPEndPoint)from);
            }
            catch (Exception) when (_disposed)
            {
                return;
            }
        }
    }

    private void Handle(Socket socket, byte[] datagram, IPEndPoint from)
    {
        if (!GoveeLan.TryParse(datagram, out var cmd, out var data))
        {
            return;
        }

        Commands.Enqueue(cmd);
        switch (cmd)
        {
            case "scan":
                if (_replyPort <= 0)
                {
                    break;
                }

                var scan = """{"msg":{"cmd":"scan","data":{"ip":"127.0.0.1","device":"DEVICE","sku":"SKU","bleVersionHard":"1","bleVersionSoft":"1","wifiVersionHard":"1","wifiVersionSoft":"1"}}}"""
                    .Replace("DEVICE", DeviceId)
                    .Replace("SKU", Sku);
                var replyTarget = _replyPort > 0 ? new IPEndPoint(IPAddress.Loopback, _replyPort) : from;
                socket.SendTo(Encoding.UTF8.GetBytes(scan), replyTarget);
                break;
            case "devStatus" when AnswerDevStatus:
                var onOff = DevStatusOn ? 1 : 0;
                var status = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{{\"msg\":{{\"cmd\":\"devStatus\",\"data\":{{\"onOff\":{onOff},\"brightness\":{DevStatusBrightness},\"color\":{{\"r\":1,\"g\":2,\"b\":3}},\"colorTemInKelvin\":0}}}}}}");
                socket.SendTo(Encoding.UTF8.GetBytes(status), from);
                break;
            case "status" when AnswerStatus:
                byte[] pt = [0xBB, 0x00, 0x01, 0xB2, (byte)(RazerArmed ? 1 : 0), 0];
                pt[5] = GoveeBle.Checksum(pt.AsSpan(0, 5));
                var reply = """{"msg":{"cmd":"status","data":{"pt":"PT"}}}""".Replace("PT", Convert.ToBase64String(pt));
                socket.SendTo(Encoding.UTF8.GetBytes(reply), from);
                break;
            case "razer":
                HandleRazer(Convert.FromBase64String(data.GetProperty("pt").GetString()!));
                break;
            case "ptReal":
                foreach (var item in data.GetProperty("command").EnumerateArray())
                {
                    PtRealFrames.Enqueue(Convert.FromBase64String(item.GetString()!));
                }

                break;
            case "colorwc":
                var colorObj = data.GetProperty("color");
                var rgb = new Rgb(
                    (byte)Math.Clamp(colorObj.GetProperty("r").GetInt32(), 0, 255),
                    (byte)Math.Clamp(colorObj.GetProperty("g").GetInt32(), 0, 255),
                    (byte)Math.Clamp(colorObj.GetProperty("b").GetInt32(), 0, 255));
                var kelvin = data.TryGetProperty("colorTemInKelvin", out var k) && k.TryGetInt32(out var kv) ? kv : 0;
                ColorWcTimestamps.Enqueue(Stopwatch.GetTimestamp());
                ColorWcFrames.Enqueue((rgb, kelvin));
                break;
            case "turn":
                if (data.TryGetProperty("value", out var turnVal) && turnVal.TryGetInt32(out var turnInt))
                {
                    var on = turnInt != 0;
                    DevStatusOn = on;
                    TurnValues.Enqueue(on);
                    CommandEvents.Enqueue(on ? "turn:1" : "turn:0");
                }

                break;
            case "brightness":
                if (data.TryGetProperty("value", out var bVal) && bVal.TryGetInt32(out var bInt))
                {
                    DevStatusBrightness = bInt;
                    BrightnessValues.Enqueue(bInt);
                }

                break;
        }
    }

    private void HandleRazer(byte[] pt)
    {
        if (pt.Length < 6 || pt[0] != 0xBB || GoveeBle.Checksum(pt.AsSpan(0, pt.Length - 1)) != pt[^1])
        {
            return;
        }

        if (pt[3] == 0xB1)
        {
            RazerArmed = pt[4] == 1;
            if (RazerArmed)
            {
                RazerEnableTimestamps.Enqueue(Stopwatch.GetTimestamp());
                Interlocked.Increment(ref _razerEnables);
                CommandEvents.Enqueue("razer:enable");
            }
            else
            {
                Interlocked.Increment(ref _razerDisables);
                CommandEvents.Enqueue("razer:disable");
            }

            return;
        }

        if (pt[3] == 0xB0)
        {
            var length = (pt[1] << 8) | pt[2];
            var count = pt[5];
            if (length != 2 + (3 * count) || pt.Length != 7 + (3 * count))
            {
                throw new InvalidDataException("Bad razer frame length");
            }

            var colors = new Rgb[count];
            for (var i = 0; i < count; i++)
            {
                colors[i] = new Rgb(pt[6 + (3 * i)], pt[7 + (3 * i)], pt[8 + (3 * i)]);
            }

            LastGradient = pt[4] != 0;
            RazerFrameTimestamps.Enqueue(Stopwatch.GetTimestamp());
            RazerFrames.Enqueue(colors);
            CommandEvents.Enqueue("razer:frame");
        }
    }
}

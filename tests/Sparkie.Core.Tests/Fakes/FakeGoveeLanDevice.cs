using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Sparkie.Core.Color;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>A Govee LAN light on 127.0.0.1 that records what it receives and answers like firmware does.</summary>
public sealed class FakeGoveeLanDevice : IDisposable
{
    private readonly UdpClient _command;
    private readonly UdpClient _scan;
    private readonly int _replyPort;
    private readonly CancellationTokenSource _cts = new();

    public FakeGoveeLanDevice(int replyPort, string sku = "H6056")
    {
        _replyPort = replyPort;
        Sku = sku;
        _command = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _scan = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Loop(_command, _cts.Token);
        _ = Loop(_scan, _cts.Token);
    }

    public string Sku { get; }

    public int CommandPort => ((IPEndPoint)_command.Client.LocalEndPoint!).Port;

    public int ScanPort => ((IPEndPoint)_scan.Client.LocalEndPoint!).Port;

    public bool RazerArmed { get; set; }

    public bool AnswerStatus { get; set; } = true;

    public ConcurrentQueue<string> Commands { get; } = new();

    public ConcurrentQueue<Rgb[]> RazerFrames { get; } = new();

    public ConcurrentQueue<byte[]> PtRealFrames { get; } = new();

    public int RazerEnables;
    public int RazerDisables;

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
        _cts.Cancel();
        _command.Dispose();
        _scan.Dispose();
    }

    private async Task Loop(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await socket.ReceiveAsync(ct);
            }
            catch (Exception)
            {
                return;
            }

            if (!GoveeLan.TryParse(received.Buffer, out var cmd, out var data))
            {
                continue;
            }

            Commands.Enqueue(cmd);
            switch (cmd)
            {
                case "scan":
                    var scan = """{"msg":{"cmd":"scan","data":{"ip":"127.0.0.1","device":"AA:BB:CC:DD:EE:FF:00:11","sku":"SKU","bleVersionHard":"1","bleVersionSoft":"1","wifiVersionHard":"1","wifiVersionSoft":"1"}}}""".Replace("SKU", Sku);
                    await socket.SendAsync(Encoding.UTF8.GetBytes(scan), new IPEndPoint(IPAddress.Loopback, _replyPort));
                    break;
                case "devStatus":
                    var status = """{"msg":{"cmd":"devStatus","data":{"onOff":1,"brightness":80,"color":{"r":1,"g":2,"b":3},"colorTemInKelvin":0}}}""";
                    await socket.SendAsync(Encoding.UTF8.GetBytes(status), received.RemoteEndPoint);
                    break;
                case "status" when AnswerStatus:
                    byte[] pt = [0xBB, 0x00, 0x01, 0xB2, (byte)(RazerArmed ? 1 : 0), 0];
                    pt[5] = GoveeBle.Checksum(pt.AsSpan(0, 5));
                    var reply = """{"msg":{"cmd":"status","data":{"pt":"PT"}}}""".Replace("PT", Convert.ToBase64String(pt));
                    await socket.SendAsync(Encoding.UTF8.GetBytes(reply), received.RemoteEndPoint);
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
            }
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
            Interlocked.Increment(ref RazerArmed ? ref RazerEnables : ref RazerDisables);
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

            RazerFrames.Enqueue(colors);
        }
    }
}

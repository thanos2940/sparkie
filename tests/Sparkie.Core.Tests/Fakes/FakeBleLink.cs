using System.Collections.Concurrent;
using Sparkie.Core.Ble;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>An in-memory Govee Bluetooth light. With <see cref="Encrypted"/> it plays the light's side of the v2 handshake.</summary>
public sealed class FakeBleLink : IBleLink, IBleLinkFactory
{
    private readonly ConcurrentQueue<long> _writeTimes = new();
    private GoveeBleSession? _deviceSession;
    private int _connects;
    private int _invalidateCachedServicesCalls;

    public string Address { get; private set; } = "A4:C1:38:11:22:33";

    public int MaxWriteLength { get; set; } = 244;

    public bool Encrypted { get; set; }

    public int AcceptTagLength { get; set; } = 16;

    /// <summary>
    /// Optional handshake reply sent when a request uses a tag length other than <see cref="AcceptTagLength"/>.
    /// Null simulates firmware that silently ignores unsupported tag lengths.
    /// </summary>
    public byte[]? UnsupportedTagReply { get; set; }

    /// <summary>Tag lengths requested during encryption handshakes, in order.</summary>
    public ConcurrentQueue<int> HandshakeTagLengths { get; } = new();

    public string Sku { get; set; } = "H6199";

    /// <summary>
    /// Answers AA A5 [page] with this many segments, as real lights do: (64 R G B) per segment, then the 92 64 64 64
    /// end marker, then leftover bytes that look valid. Null: readback queries go unanswered.
    /// </summary>
    public int? SegmentReadbackCount { get; set; }

    /// <summary>Echoes AA 01 keep-alives (plain lights only); off by default, like a light that never replies.</summary>
    public bool EchoKeepAlives { get; set; }

    /// <summary>How long connecting takes.</summary>
    public TimeSpan ConnectDelay { get; set; }

    /// <summary>Shared between links to see how many connect at the same time.</summary>
    public ConnectTracker? Tracker { get; set; }

    public int Connects => Volatile.Read(ref _connects);

    public int InvalidateCachedServicesCalls => Volatile.Read(ref _invalidateCachedServicesCalls);

    /// <summary>The clock that <see cref="WriteGaps"/> is measured on.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public Action? OnConnectStarted { get; set; }

    public Action? OnInvalidateCachedServices { get; set; }

    /// <summary>Plain 20-byte frames the light accepted (decrypted when encrypted).</summary>
    public ConcurrentQueue<byte[]> Frames { get; } = new();

    public event Action<byte[]>? Notification;

    public event Action? Disconnected;

    /// <summary>Gaps between consecutive writes, in order.</summary>
    public IReadOnlyList<TimeSpan> WriteGaps()
    {
        var times = _writeTimes.ToArray();
        return [.. times.Zip(times.Skip(1), (a, b) => TimeProvider.GetElapsedTime(a, b))];
    }

    public IBleLink Create(string address, bool highThroughput)
    {
        Address = address;
        return this;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        Tracker?.Enter();
        try
        {
            OnConnectStarted?.Invoke();
            if (ConnectDelay > TimeSpan.Zero)
            {
                await Task.Delay(ConnectDelay, TimeProvider, ct);
            }
        }
        finally
        {
            Tracker?.Exit();
        }

        Interlocked.Increment(ref _connects);
        _deviceSession = null;
    }

    public void InvalidateCachedServices()
    {
        Interlocked.Increment(ref _invalidateCachedServicesCalls);
        OnInvalidateCachedServices?.Invoke();
    }

    public Task<byte[]?> ReadVersionAsync(CancellationToken ct) =>
        Task.FromResult<byte[]?>(Encrypted ? [0x01, 0x02] : null);

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        _writeTimes.Enqueue(TimeProvider.GetTimestamp());
        var span = data.Span;
        if (span.Length > MaxWriteLength)
        {
            throw new InvalidOperationException("Write exceeds MTU");
        }

        if (!Encrypted)
        {
            Frames.Enqueue(data.ToArray());
            if (span.Length >= 3 && span[0] == GoveeBle.HeadQuery && span[1] == GoveeBle.CmdSegmentReadback && SegmentReadbackCount is int count)
            {
                var page = FakeReadback.Page(span[2], count);
                _ = Task.Run(() => Notification?.Invoke(page), CancellationToken.None);
            }
            else if (EchoKeepAlives && span.Length >= 2 && span[0] == GoveeBle.HeadQuery && span[1] == GoveeBle.CmdKeepAlive)
            {
                var echo = GoveeBle.Frame(GoveeBle.HeadQuery, GoveeBle.CmdKeepAlive, 0x01);
                _ = Task.Run(() => Notification?.Invoke(echo), CancellationToken.None);
            }

            return Task.CompletedTask;
        }

        if (GoveeBleCrypto.IsHandshakeFrame(span))
        {
            var (txIvKey, tagLength) = GoveeBleCrypto.ParseHandshakeRequest(span);
            HandshakeTagLengths.Enqueue(tagLength);
            if (tagLength != AcceptTagLength)
            {
                if (UnsupportedTagReply is { } unsupportedReply)
                {
                    _ = Task.Run(() => Notification?.Invoke(unsupportedReply), CancellationToken.None);
                }

                return Task.CompletedTask;
            }

            var rxIvKey = new byte[8];
            Random.Shared.NextBytes(rxIvKey);
            var mac = Convert.FromHexString(Address.Replace(":", string.Empty));
            Array.Reverse(mac);
            byte[] deviceInfo = [.. System.Text.Encoding.ASCII.GetBytes(Sku), .. mac];
            var iv = new byte[12];
            Random.Shared.NextBytes(iv);
            var response = GoveeBleCrypto.BuildHandshakeResponse(iv, rxIvKey, deviceInfo, tagLength);

            // The light decrypts with (txIvKey, device key); model that with a session whose rx side is the client's tx.
            _deviceSession = new GoveeBleSession(GoveeBleCrypto.DeriveDeviceKey(deviceInfo), rxIvKey, txIvKey, tagLength);
            _ = Task.Run(() => Notification?.Invoke(response), CancellationToken.None);
            return Task.CompletedTask;
        }

        if (_deviceSession is null)
        {
            return Task.CompletedTask; // Plain frames are silently dropped by encrypted lights.
        }

        Frames.Enqueue(_deviceSession.Open(span));
        return Task.CompletedTask;
    }

    public void SimulateDisconnect() => Disconnected?.Invoke();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Counts overlapping connection attempts.</summary>
public sealed class ConnectTracker
{
    private int _current;
    private int _max;

    public int MaxConcurrent => Volatile.Read(ref _max);

    public void Enter()
    {
        var now = Interlocked.Increment(ref _current);
        int max;
        while (now > (max = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, max) != max)
        {
        }
    }

    public void Exit() => Interlocked.Decrement(ref _current);
}

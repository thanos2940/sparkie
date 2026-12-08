using System.Collections.Concurrent;
using Sparkie.Core.Ble;
using Sparkie.Core.Protocol;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>An in-memory Govee Bluetooth light. With <see cref="Encrypted"/> it plays the light's side of the v2 handshake.</summary>
public sealed class FakeBleLink : IBleLink, IBleLinkFactory
{
    private GoveeBleSession? _deviceSession;

    public string Address { get; private set; } = "A4:C1:38:11:22:33";

    public int MaxWriteLength { get; set; } = 244;

    public bool Encrypted { get; set; }

    public int AcceptTagLength { get; set; } = 16;

    public string Sku { get; set; } = "H6199";

    public int Connects;

    /// <summary>Plain 20-byte frames the light accepted (decrypted when encrypted).</summary>
    public ConcurrentQueue<byte[]> Frames { get; } = new();

    public event Action<byte[]>? Notification;

    public event Action? Disconnected;

    public IBleLink Create(string address)
    {
        Address = address;
        return this;
    }

    public Task ConnectAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Connects);
        _deviceSession = null;
        return Task.CompletedTask;
    }

    public Task<byte[]?> ReadVersionAsync(CancellationToken ct) =>
        Task.FromResult<byte[]?>(Encrypted ? [0x01, 0x02] : null);

    public Task WriteAsync(byte[] data, CancellationToken ct)
    {
        if (data.Length > MaxWriteLength)
        {
            throw new InvalidOperationException("Write exceeds MTU");
        }

        if (!Encrypted)
        {
            Frames.Enqueue(data);
            return Task.CompletedTask;
        }

        if (GoveeBleCrypto.IsHandshakeFrame(data))
        {
            var (txIvKey, tagLength) = GoveeBleCrypto.ParseHandshakeRequest(data);
            if (tagLength != AcceptTagLength)
            {
                return Task.CompletedTask; // Firmware ignores what it doesn't understand.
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
            _ = Task.Run(() => Notification?.Invoke(response));
            return Task.CompletedTask;
        }

        if (_deviceSession is null)
        {
            return Task.CompletedTask; // Plain frames are silently dropped by encrypted lights.
        }

        Frames.Enqueue(_deviceSession.Open(data));
        return Task.CompletedTask;
    }

    public void SimulateDisconnect() => Disconnected?.Invoke();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

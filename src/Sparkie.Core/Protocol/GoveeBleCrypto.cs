using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Sparkie.Core.Protocol;

/// <summary>
/// The encrypted transport newer Govee Bluetooth models require (version characteristic 2b12 reports 2).
/// They silently ignore plain frames; the same 20-byte frames must be wrapped in AES-128-GCM after a handshake.
/// </summary>
/// <remarks>
/// Wire format (from homebridge-govee ble-crypto.js and lasswellt/govee-homeassistant ble_crypto.py, the latter
/// verified on an H1270):
/// <code>
/// request   E7 11 01 | iv(12) | tagLen(1) | GCM(K_hs){ txIvKey(8) }            AAD = first 16 bytes
/// response  E7 11 00 | iv(12) | GCM(K_hs){ rxIvKey(8) + deviceInfo(11) }       AAD = first 15 bytes
/// key       AES-128-ECB(K_dev, deviceInfo padded to 16 bytes)
/// data      counter(4, BE) | GCM(key){ frame }  nonce = txIvKey + counter, AAD = counter
/// </code>
/// deviceInfo is the ASCII SKU followed by the MAC address in reverse byte order. The two keys are fixed
/// constants shipped in the vendor app (identical for every device), not account secrets.
/// The two references disagree on the tag length (12 vs 16 bytes); 16 is the hardware-verified one and
/// the default here, 12 is kept as a fallback.
/// </remarks>
public static class GoveeBleCrypto
{
    public const int IvLength = 12;
    public const int IvKeyLength = 8;
    public const int CounterLength = 4;
    public const int DeviceInfoLength = 11;
    public const int DefaultTagLength = 16;
    public const int ProtocolVersionEncrypted = 2;

    private static readonly byte[] HandshakeKey = Convert.FromHexString("fc03783c7c42cb83e202a1643648aff6");
    private static readonly byte[] DeviceKeySeed = Convert.FromHexString("ae028b630bae6ecc4bff1b249e22f955");

    /// <summary>True when the version characteristic value announces the encrypted protocol (byte 1 == 2).</summary>
    public static bool RequiresEncryption(ReadOnlySpan<byte> versionCharacteristicValue) =>
        versionCharacteristicValue.Length > 1 && versionCharacteristicValue[1] == ProtocolVersionEncrypted;

    public static bool IsHandshakeFrame(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == 0xE7 && data[1] == 0x11;

    public static byte[] BuildHandshakeRequest(ReadOnlySpan<byte> iv, ReadOnlySpan<byte> txIvKey, int tagLength = DefaultTagLength)
    {
        if (iv.Length != IvLength || txIvKey.Length != IvKeyLength)
        {
            throw new ArgumentException("iv must be 12 bytes and txIvKey 8 bytes.");
        }

        var frame = new byte[16 + IvKeyLength + tagLength];
        frame[0] = 0xE7;
        frame[1] = 0x11;
        frame[2] = 0x01;
        iv.CopyTo(frame.AsSpan(3, IvLength));
        frame[15] = (byte)tagLength;
        using var gcm = new AesGcm(HandshakeKey, tagLength);
        gcm.Encrypt(iv, txIvKey, frame.AsSpan(16, IvKeyLength), frame.AsSpan(16 + IvKeyLength, tagLength), frame.AsSpan(0, 16));
        return frame;
    }

    /// <summary>Decrypts the light's handshake reply. Throws if it is malformed, rejected or fails authentication.</summary>
    public static HandshakeReply ParseHandshakeResponse(ReadOnlySpan<byte> frame)
    {
        if (!IsHandshakeFrame(frame))
        {
            throw new FormatException("Not a Govee handshake frame.");
        }

        if (frame[2] != 0x00)
        {
            throw new InvalidOperationException($"The light rejected the handshake (status 0x{frame[2]:X2}).");
        }

        const int plainLength = IvKeyLength + DeviceInfoLength;
        var tagLength = frame.Length - 15 - plainLength;
        if (tagLength is < 12 or > 16)
        {
            throw new FormatException($"Unexpected handshake reply length {frame.Length}.");
        }

        var plain = new byte[plainLength];
        using var gcm = new AesGcm(HandshakeKey, tagLength);
        gcm.Decrypt(frame.Slice(3, IvLength), frame.Slice(15, plainLength), frame.Slice(15 + plainLength, tagLength), plain, frame[..15]);
        return new HandshakeReply(plain[..IvKeyLength], plain[IvKeyLength..], tagLength);
    }

    /// <summary>Light side of the handshake (used by tests and simulators): recovers the client's txIvKey.</summary>
    internal static (byte[] TxIvKey, int TagLength) ParseHandshakeRequest(ReadOnlySpan<byte> frame)
    {
        if (!IsHandshakeFrame(frame) || frame[2] != 0x01 || frame.Length < 16 + IvKeyLength)
        {
            throw new FormatException("Not a handshake request.");
        }

        int tagLength = frame[15];
        var txIvKey = new byte[IvKeyLength];
        using var gcm = new AesGcm(HandshakeKey, tagLength);
        gcm.Decrypt(frame.Slice(3, IvLength), frame.Slice(16, IvKeyLength), frame.Slice(16 + IvKeyLength, tagLength), txIvKey, frame[..16]);
        return (txIvKey, tagLength);
    }

    /// <summary>Light side of the handshake (used by tests and simulators).</summary>
    internal static byte[] BuildHandshakeResponse(ReadOnlySpan<byte> iv, ReadOnlySpan<byte> rxIvKey, ReadOnlySpan<byte> deviceInfo, int tagLength)
    {
        const int plainLength = IvKeyLength + DeviceInfoLength;
        var frame = new byte[15 + plainLength + tagLength];
        frame[0] = 0xE7;
        frame[1] = 0x11;
        frame[2] = 0x00;
        iv.CopyTo(frame.AsSpan(3, IvLength));
        var plain = new byte[plainLength];
        rxIvKey.CopyTo(plain);
        deviceInfo.CopyTo(plain.AsSpan(IvKeyLength));
        using var gcm = new AesGcm(HandshakeKey, tagLength);
        gcm.Encrypt(frame.AsSpan(3, IvLength), plain, frame.AsSpan(15, plainLength), frame.AsSpan(15 + plainLength, tagLength), frame.AsSpan(0, 15));
        return frame;
    }

    public static byte[] DeriveDeviceKey(ReadOnlySpan<byte> deviceInfo)
    {
        var block = new byte[16];
        deviceInfo[..Math.Min(deviceInfo.Length, 16)].CopyTo(block);
        using var aes = Aes.Create();
        aes.Key = DeviceKeySeed;
        return aes.EncryptEcb(block, PaddingMode.None);
    }
}

public sealed record HandshakeReply(byte[] RxIvKey, byte[] DeviceInfo, int TagLength)
{
    public string Sku => Encoding.ASCII.GetString(DeviceInfo, 0, Math.Min(5, DeviceInfo.Length));

    /// <summary>The MAC address the light reports for itself (stored reversed in deviceInfo).</summary>
    public string Mac
    {
        get
        {
            if (DeviceInfo.Length < 11)
            {
                return string.Empty;
            }

            var bytes = DeviceInfo[5..11];
            Array.Reverse(bytes);
            return string.Join(':', bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }
    }
}

/// <summary>One encrypted connection. Counters restart on every connection, so never reuse a session.</summary>
public sealed class GoveeBleSession : IDisposable
{
    private readonly Lock _gate = new();
    private readonly AesGcm _gcm;
    private readonly byte[] _txIvKey;
    private readonly byte[] _rxIvKey;
    private readonly int _tagLength;
    private uint _txCounter;
    private bool _disposed;

    public GoveeBleSession(byte[] deviceKey, byte[] txIvKey, byte[] rxIvKey, int tagLength = GoveeBleCrypto.DefaultTagLength)
    {
        _gcm = new AesGcm(deviceKey, tagLength);
        _txIvKey = txIvKey;
        _rxIvKey = rxIvKey;
        _tagLength = tagLength;
    }

    public static GoveeBleSession FromHandshake(byte[] txIvKey, HandshakeReply reply) =>
        new(GoveeBleCrypto.DeriveDeviceKey(reply.DeviceInfo), txIvKey, reply.RxIvKey, reply.TagLength);

    /// <summary>Total wire length of a sealed frame for a plaintext of <paramref name="plainLength"/> bytes.</summary>
    public int SealedLength(int plainLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plainLength);
        return GoveeBleCrypto.CounterLength + plainLength + _tagLength;
    }

    /// <summary>Wraps a plain frame into <paramref name="destination"/>: counter(4, big-endian) | ciphertext | tag. Counters start at 1.</summary>
    public int Seal(ReadOnlySpan<byte> frame, Span<byte> destination)
    {
        var requiredLength = SealedLength(frame.Length);
        if (destination.Length < requiredLength)
        {
            throw new ArgumentException($"Destination must be at least {requiredLength} bytes.", nameof(destination));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _txCounter++;
            BinaryPrimitives.WriteUInt32BigEndian(destination, _txCounter);
            Span<byte> nonce = stackalloc byte[GoveeBleCrypto.IvLength];
            _txIvKey.CopyTo(nonce);
            destination[..GoveeBleCrypto.CounterLength].CopyTo(nonce[GoveeBleCrypto.IvKeyLength..]);
            _gcm.Encrypt(
                nonce,
                frame,
                destination.Slice(GoveeBleCrypto.CounterLength, frame.Length),
                destination.Slice(GoveeBleCrypto.CounterLength + frame.Length, _tagLength),
                destination[..GoveeBleCrypto.CounterLength]);
            return requiredLength;
        }
    }

    /// <summary>Wraps a plain frame: counter(4, big-endian) | ciphertext | tag. Counters start at 1.</summary>
    public byte[] Seal(ReadOnlySpan<byte> frame)
    {
        var output = new byte[SealedLength(frame.Length)];
        Seal(frame, output);
        return output;
    }

    /// <summary>
    /// Decrypts a notification from the light into <paramref name="destination"/>.
    /// Returns <see langword="false"/> if the packet is too short, <paramref name="destination"/> is too small, the session is disposed, or authentication fails.
    /// </summary>
    public bool TryOpen(ReadOnlySpan<byte> packet, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        var overhead = GoveeBleCrypto.CounterLength + _tagLength;
        if (packet.Length < overhead)
        {
            return false;
        }

        var cipherLength = packet.Length - overhead;
        if (destination.Length < cipherLength)
        {
            return false;
        }

        var counter = packet[..GoveeBleCrypto.CounterLength];
        Span<byte> nonce = stackalloc byte[GoveeBleCrypto.IvLength];
        _rxIvKey.CopyTo(nonce);
        counter.CopyTo(nonce[GoveeBleCrypto.IvKeyLength..]);
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _gcm.Decrypt(
                    nonce,
                    packet.Slice(GoveeBleCrypto.CounterLength, cipherLength),
                    packet[^_tagLength..],
                    destination[..cipherLength],
                    counter);
            }

            bytesWritten = cipherLength;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Decrypts a notification from the light. Throws on authentication failure.</summary>
    public byte[] Open(ReadOnlySpan<byte> packet)
    {
        var overhead = GoveeBleCrypto.CounterLength + _tagLength;
        if (packet.Length < overhead)
        {
            throw new FormatException("Encrypted packet is too short.");
        }

        var plain = new byte[packet.Length - overhead];
        if (!TryOpen(packet, plain, out _))
        {
            throw new AuthenticationTagMismatchException();
        }

        return plain;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _gcm.Dispose();
        }
    }
}

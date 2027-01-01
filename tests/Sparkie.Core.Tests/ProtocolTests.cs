using System.Net;
using System.Text;
using Sparkie.Core.Color;
using Sparkie.Core.Protocol;
using Xunit;

namespace Sparkie.Core.Tests;

public class GoveeBleFrameTests
{
    [Fact]
    public void PowerFrames_MatchPublishedExamples()
    {
        Assert.Equal("3301010000000000000000000000000000000033", Hex(GoveeBle.Power(true)));
        Assert.Equal("3301000000000000000000000000000000000032", Hex(GoveeBle.Power(false)));
    }

    [Fact]
    public void Brightness_MatchesPublishedExample()
    {
        Assert.Equal("33048000000000000000000000000000000000B7", Hex(GoveeBle.Brightness(0x80)));
    }

    [Fact]
    public void KeepAlive_IsAA01WithChecksumAB()
    {
        Assert.Equal("AA010000000000000000000000000000000000AB", Hex(GoveeBle.KeepAlive()));
    }

    [Fact]
    public void ManualColor_UsesSubMode02ByDefault()
    {
        var frame = GoveeBle.ManualColor(new Rgb(0x12, 0x34, 0x56));
        Assert.Equal("33050212345600000000000000000000000000", Hex(frame)[..38]);
        Assert.True(CoreTestHelpers.IsValidFrame(frame));
    }

    [Fact]
    public void SegmentColor_AllFifteenSegments_MatchesBeshelmekLayout()
    {
        // Beshelmek/govee_ble_lights: [0x33, 0x05, 0x15, 0x01, r, g, b, 0, 0, 0, 0, 0, 0xFF, 0x7F]
        var frame = GoveeBle.SegmentColor(new Rgb(255, 0, 0), CoreTestHelpers.AllSegmentsMask(15));
        Assert.Equal("33051501FF00000000000000FF7F0000000000", Hex(frame)[..38]);
        Assert.True(CoreTestHelpers.IsValidFrame(frame));
    }

    [Fact]
    public void SegmentColor_MaskIsLittleEndianAcrossFourBytes()
    {
        var frame = GoveeBle.SegmentColor(Rgb.White, 0x8000_0001);
        Assert.Equal([0x01, 0x00, 0x00, 0x80], frame[12..16]);
    }

    [Theory]
    [InlineData(0, 0u)]
    [InlineData(1, 1u)]
    [InlineData(15, 0x7FFFu)]
    [InlineData(32, 0xFFFF_FFFFu)]
    [InlineData(40, 0xFFFF_FFFFu)]
    public void AllSegmentsMask(int count, uint expected) => Assert.Equal(expected, CoreTestHelpers.AllSegmentsMask(count));

    internal static string Hex(byte[] data) => Convert.ToHexString(data);
}

public class GoveeRazerTests
{
    [Fact]
    public void EnableAndDisable_MatchKnownBase64()
    {
        Assert.Equal("uwABsQEK", Convert.ToBase64String(GoveeRazer.Enable));
        Assert.Equal("uwABsQAL", Convert.ToBase64String(GoveeRazer.Disable));
    }

    [Fact]
    public void Frame_SingleColour_HasExpectedLayout()
    {
        var packet = GoveeRazer.Frame([new Rgb(0x11, 0x22, 0x33)], gradient: false);
        var body = new byte[] { 0xBB, 0x00, 0x05, 0xB0, 0x00, 0x01, 0x11, 0x22, 0x33 };
        Assert.Equal([.. body, GoveeBle.Checksum(body)], packet);
    }

    [Fact]
    public void Frame_ManyColours_UsesSixteenBitLengthAndGradientFlag()
    {
        var colors = Enumerable.Range(0, 100).Select(i => new Rgb((byte)i, 0, 0)).ToArray();
        var packet = GoveeRazer.Frame(colors, gradient: true);
        Assert.Equal(7 + 300, packet.Length);
        Assert.Equal(0x01, packet[1]); // 2 + 300 = 302 = 0x012E
        Assert.Equal(0x2E, packet[2]);
        Assert.Equal(0x01, packet[4]);
        Assert.Equal(100, packet[5]);
        Assert.Equal(GoveeBle.Checksum(packet.AsSpan(0, packet.Length - 1)), packet[^1]);
    }

    [Fact]
    public void Frame_CapsAt255Colours()
    {
        var packet = GoveeRazer.Frame(new Rgb[300], gradient: false);
        Assert.Equal(255, packet[5]);
        Assert.Equal(GoveeRazer.FrameSize(255), packet.Length);
    }

    [Fact]
    public void Status_ParsesArmedAndRejectsBadChecksum()
    {
        Assert.True(GoveeRazer.TryParseStatus([0xBB, 0x00, 0x01, 0xB2, 0x01, 0xBB ^ 0x01 ^ 0xB2 ^ 0x01], out var armed));
        Assert.True(armed);
        Assert.False(GoveeRazer.TryParseStatus([0xBB, 0x00, 0x01, 0xB2, 0x01, 0x00], out _));
    }
}

public class GoveeLanTests
{
    [Fact]
    public void Messages_AreExactJson()
    {
        Assert.Equal("""{"msg":{"cmd":"scan","data":{"account_topic":"reserve"}}}""", S(GoveeLan.Scan()));
        Assert.Equal("""{"msg":{"cmd":"turn","data":{"value":1}}}""", S(GoveeLan.Turn(true)));
        Assert.Equal("""{"msg":{"cmd":"brightness","data":{"value":100}}}""", S(GoveeLan.Brightness(250)));
        Assert.Equal("""{"msg":{"cmd":"brightness","data":{"value":1}}}""", S(GoveeLan.Brightness(0)));
        Assert.Equal(
            """{"msg":{"cmd":"colorwc","data":{"color":{"r":255,"g":0,"b":128},"colorTemInKelvin":0}}}""",
            S(GoveeLan.ColorWc(new Rgb(255, 0, 128))));
        Assert.Equal("""{"msg":{"cmd":"devStatus","data":{}}}""", S(GoveeLan.DevStatus()));
        Assert.Equal("""{"msg":{"cmd":"razer","data":{"pt":"uwABsQEK"}}}""", S(GoveeLan.Razer(GoveeRazer.Enable)));
    }

    [Fact]
    public void PtReal_WrapsEachFrameAsBase64()
    {
        Span<byte> packed = stackalloc byte[2 * GoveeBle.FrameLength];
        GoveeBle.Power(true).CopyTo(packed);
        GoveeBle.KeepAlive().CopyTo(packed[GoveeBle.FrameLength..]);
        var json = S(GoveeLan.PtRealPacked(packed));
        Assert.Equal("""{"msg":{"cmd":"ptReal","data":{"command":["MwEBAAAAAAAAAAAAAAAAAAAAADM=","qgEAAAAAAAAAAAAAAAAAAAAAAKs="]}}}""", json);
    }

    [Fact]
    public void ScanReply_IsParsed()
    {
        var reply = """{"msg":{"cmd":"scan","data":{"ip":"192.168.1.23","device":"1F:80:C5:32:32:36:72:4E","sku":"H618E","bleVersionHard":"3.01.01","bleVersionSoft":"1.03.01","wifiVersionHard":"1.00.10","wifiVersionSoft":"1.02.03"}}}"""u8;
        Assert.True(GoveeLan.TryParse([.. reply, 0, 0], out var cmd, out var data));
        Assert.Equal("scan", cmd);
        var info = GoveeLan.ParseScanReply(data, IPAddress.Loopback)!;
        Assert.Equal(IPAddress.Parse("192.168.1.23"), info.Address);
        Assert.Equal("H618E", info.Sku);
        Assert.Equal("1F:80:C5:32:32:36:72:4E", info.DeviceId);
    }

    [Fact]
    public void DevStatus_IsParsed()
    {
        var reply = """{"msg":{"cmd":"devStatus","data":{"onOff":1,"brightness":42,"color":{"r":255,"g":7,"b":0},"colorTemInKelvin":7200}}}"""u8;
        Assert.True(GoveeLan.TryParse(reply, out var cmd, out var data));
        Assert.Equal("devStatus", cmd);
        var status = GoveeLan.ParseDevStatus(data)!;
        Assert.True(status.On);
        Assert.Equal(42, status.Brightness);
        Assert.Equal(new Rgb(255, 7, 0), status.Color);
        Assert.Equal(7200, status.ColorTemperatureK);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"foo":1}""")]
    [InlineData("""{"msg":{"data":{}}}""")]
    public void Garbage_IsRejected(string text) => Assert.False(GoveeLan.TryParse(Encoding.UTF8.GetBytes(text), out _, out _));

    [Theory]
    [InlineData(1, false)]
    [InlineData(15, true)]
    [InlineData(128, true)]
    [InlineData(132, false)]
    [InlineData(255, true)]
    public void WriteRazer_SpanWriter_MatchesArrayOverload_AndAllocatesZeroBytes(int count, bool gradient)
    {
        var colors = Enumerable.Range(0, count)
            .Select(i => new Rgb((byte)(i * 7), (byte)(255 - i), (byte)((i * 13) & 0xFF)))
            .ToArray();
        var expected = GoveeLan.Razer(colors, gradient);
        var destination = new byte[GoveeLan.MaxRazerJsonLength(count)];

        // Warm up JIT / static tables before measuring thread allocations.
        var warmupWritten = GoveeLan.WriteRazer(destination, colors, gradient);
        Assert.Equal(expected, destination[..warmupWritten]);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var written = GoveeLan.WriteRazer(destination, colors, gradient);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(expected.Length, written);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void WriteColorWc_And_WritePtRealPacked_MatchArrayOverloads_AndAllocateZeroBytes()
    {
        var colorDest = new byte[128];
        var color = new Rgb(12, 134, 245);
        Assert.Equal(GoveeLan.ColorWc(color, 4000), colorDest[..GoveeLan.WriteColorWc(colorDest, color, 4000)]);

        var beforeColor = GC.GetAllocatedBytesForCurrentThread();
        var colorLen = GoveeLan.WriteColorWc(colorDest, color, 4000);
        var colorAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeColor;
        Assert.True(colorLen > 0);
        Assert.Equal(0, colorAlloc);

        var packed = new byte[3 * GoveeBle.FrameLength];
        GoveeBle.WriteSegmentColor(packed.AsSpan(0, 20), new Rgb(255, 0, 0), 0b001);
        GoveeBle.WriteSegmentColor(packed.AsSpan(20, 20), new Rgb(0, 255, 0), 0b010);
        GoveeBle.WriteSegmentColor(packed.AsSpan(40, 20), new Rgb(0, 0, 255), 0b100);
        var ptDest = new byte[GoveeLan.MaxPtRealPackedJsonLength(3)];
        var expectedPt = GoveeLan.PtRealPacked(packed);
        Assert.Equal(expectedPt, ptDest[..GoveeLan.WritePtRealPacked(ptDest, packed)]);

        var beforePt = GC.GetAllocatedBytesForCurrentThread();
        var ptLen = GoveeLan.WritePtRealPacked(ptDest, packed);
        var ptAlloc = GC.GetAllocatedBytesForCurrentThread() - beforePt;
        Assert.Equal(expectedPt.Length, ptLen);
        Assert.Equal(0, ptAlloc);
    }

    private static string S(byte[] b) => Encoding.UTF8.GetString(b);
}

/// <summary>Vectors produced by an independent Python implementation (cryptography.AESGCM), mirroring
/// lasswellt/govee-homeassistant's ble_crypto.py.</summary>
public class GoveeBleCryptoTests
{
    private static readonly byte[] Iv = [.. Enumerable.Range(0, 12).Select(i => (byte)i)];
    private static readonly byte[] TxIvKey = [.. Enumerable.Range(0xA0, 8).Select(i => (byte)i)];

    private const string Request = "e71101000102030405060708090a0b10f6f8f0228ad4abfa2e797cd369a497c1e206ac02278558f0";
    private const string Response = "e71100101112131415161718191a1bd283f0f09068705a59428dc682a0fa6396d2f2c248946bacfe6503702d0fe90a08c626";
    private const string DeviceKey = "ec6078b8e3c2c93151f864038e1e6ee6";
    private const string Seal1 = "00000001af187ef9972dfbe7b82bbe9a30dba9b406eb75e82c1830810d5b5600eef9d55419021531";
    private const string Seal2 = "0000000245fbcbd6954f0cbfe8469e3c6aa07e5847ca7372b4baa852ec062b35a5422aecc1e5da97";
    private const string Notification = "000000079b8469fb1639932b041a00da87d3d785d45e23951f9323d14edcb417623b0aa564ba6e89";

    [Fact]
    public void HandshakeRequest_MatchesReference()
    {
        Assert.Equal(Request, Convert.ToHexStringLower(GoveeBleCrypto.BuildHandshakeRequest(Iv, TxIvKey)));
    }

    [Fact]
    public void HandshakeResponse_DecryptsIdentity()
    {
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        Assert.Equal(16, reply.TagLength);
        Assert.Equal("H6199", reply.Sku);
        Assert.Equal("A4:C1:38:11:22:33", reply.Mac);
        Assert.Equal(Enumerable.Range(0xB0, 8).Select(i => (byte)i), reply.RxIvKey);
    }

    [Fact]
    public void TamperedHandshake_IsRejected()
    {
        var bytes = Convert.FromHexString(Response);
        bytes[^1] ^= 0x01;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => GoveeBleCrypto.ParseHandshakeResponse(bytes));
    }

    [Fact]
    public void DeviceKey_MatchesReference()
    {
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        Assert.Equal(DeviceKey, Convert.ToHexStringLower(GoveeBleCrypto.DeriveDeviceKey(reply.DeviceInfo)));
    }

    [Fact]
    public void Session_SealsWithIncrementingCounter_AndOpensNotifications()
    {
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        using var session = GoveeBleSession.FromHandshake(TxIvKey, reply);
        Assert.Equal(Seal1, Convert.ToHexStringLower(session.Seal(GoveeBle.Power(true))));
        Assert.Equal(Seal2, Convert.ToHexStringLower(session.Seal(GoveeBle.Power(true))));
        Assert.Equal("aa010100000000000000000000000000000000aa", Convert.ToHexStringLower(session.Open(Convert.FromHexString(Notification))));
    }

    [Fact]
    public void VersionCharacteristic_ByteOneSelectsEncryption()
    {
        Assert.True(GoveeBleCrypto.RequiresEncryption([0x01, 0x02]));
        Assert.False(GoveeBleCrypto.RequiresEncryption([0x02, 0x01]));
        Assert.False(GoveeBleCrypto.RequiresEncryption([]));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(12)]
    public void Session_SpanSealAndTryOpen_MatchArrayOverloads(int tagLength)
    {
        var deviceKey = Convert.FromHexString(DeviceKey);
        var rxIvKey = Enumerable.Range(0xB0, 8).Select(i => (byte)i).ToArray();
        using var arrayClient = new GoveeBleSession(deviceKey, TxIvKey, rxIvKey, tagLength);
        using var spanClient = new GoveeBleSession(deviceKey, TxIvKey, rxIvKey, tagLength);
        using var device = new GoveeBleSession(deviceKey, rxIvKey, TxIvKey, tagLength);

        byte[][] frames =
        [
            GoveeBle.Power(true),
            GoveeBle.SegmentColor(new Rgb(255, 128, 64), 0x7FFFu),
            GoveeBle.ManualColor(new Rgb(10, 20, 30), GoveeBle.ModeManualAlt),
            GoveeRazer.Frame([new Rgb(1, 2, 3), new Rgb(4, 5, 6), new Rgb(7, 8, 9)], gradient: true),
        ];

        Span<byte> sealedBuffer = stackalloc byte[128];
        Span<byte> openedBuffer = stackalloc byte[128];

        foreach (var frame in frames)
        {
            var expectedSealed = arrayClient.Seal(frame);
            Assert.Equal(expectedSealed.Length, spanClient.SealedLength(frame.Length));

            var sealedWritten = spanClient.Seal(frame, sealedBuffer);
            Assert.Equal(expectedSealed.Length, sealedWritten);
            Assert.Equal(expectedSealed, sealedBuffer[..sealedWritten].ToArray());

            var expectedOpened = device.Open(expectedSealed);
            Assert.True(device.TryOpen(sealedBuffer[..sealedWritten], openedBuffer, out var openedWritten));
            Assert.Equal(expectedOpened.Length, openedWritten);
            Assert.Equal(expectedOpened, openedBuffer[..openedWritten].ToArray());
        }
    }

    [Fact]
    public void Session_SpanSeal_RejectsShortDestinationWithoutAdvancingCounter()
    {
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        using var session = GoveeBleSession.FromHandshake(TxIvKey, reply);
        var plain = GoveeBle.Power(true);
        var shortDest = new byte[session.SealedLength(plain.Length) - 1];

        Assert.Throws<ArgumentException>(() => session.Seal(plain, shortDest));

        // Counter must still be 1 on the next valid seal (matches Seal1 reference vector).
        Span<byte> validDest = stackalloc byte[session.SealedLength(plain.Length)];
        var written = session.Seal(plain, validDest);
        Assert.Equal(Seal1, Convert.ToHexStringLower(validDest[..written]));
    }

    [Fact]
    public void Session_TryOpen_ReturnsFalseForShortPacketShortDestinationAndBadTag()
    {
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        using var session = GoveeBleSession.FromHandshake(TxIvKey, reply);
        var validPacket = Convert.FromHexString(Notification);
        Span<byte> dest = stackalloc byte[64];

        // Packet shorter than counter + tag.
        Assert.False(session.TryOpen(validPacket.AsSpan(0, GoveeBleCrypto.CounterLength + reply.TagLength - 1), dest, out var written));
        Assert.Equal(0, written);

        // Destination shorter than plaintext.
        Assert.False(session.TryOpen(validPacket, dest[..(GoveeBle.FrameLength - 1)], out written));
        Assert.Equal(0, written);

        // Tampered authentication tag.
        var badTag = validPacket.ToArray();
        badTag[^1] ^= 0xFF;
        Assert.False(session.TryOpen(badTag, dest, out written));
        Assert.Equal(0, written);

        // Tampered counter (AAD).
        var badCounter = validPacket.ToArray();
        badCounter[3] ^= 0x01;
        Assert.False(session.TryOpen(badCounter, dest, out written));
        Assert.Equal(0, written);

        // Valid packet succeeds and matches reference vector.
        Assert.True(session.TryOpen(validPacket, dest, out written));
        Assert.Equal(GoveeBle.FrameLength, written);
        Assert.Equal("aa010100000000000000000000000000000000aa", Convert.ToHexStringLower(dest[..written]));
    }

    [Fact]
    public void Session_AfterDispose_TryOpenReturnsFalse_SealThrows_AndDisposeIsIdempotent()
    {
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        var session = GoveeBleSession.FromHandshake(TxIvKey, reply);
        var validPacket = Convert.FromHexString(Notification);
        var plain = GoveeBle.Power(true);
        var sealedDest = new byte[session.SealedLength(plain.Length)];
        var openedDest = new byte[64];

        session.Dispose();
        session.Dispose();

        Assert.False(session.TryOpen(validPacket, openedDest, out var written));
        Assert.Equal(0, written);
        Assert.Throws<ObjectDisposedException>(() => session.Seal(plain, sealedDest));
        Assert.Throws<ObjectDisposedException>(() => session.Seal(plain));
    }

    [Fact]
    public async Task Session_ConcurrentTryOpenAndDispose_NeverThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = GoveeBleCrypto.ParseHandshakeResponse(Convert.FromHexString(Response));
        var validPacket = Convert.FromHexString(Notification);
        var expectedPlain = Convert.FromHexString("aa010100000000000000000000000000000000aa");

        for (var iteration = 0; iteration < 32; iteration++)
        {
            using var session = GoveeBleSession.FromHandshake(TxIvKey, reply);
            using var start = new ManualResetEventSlim(false);

            var readers = new Task[4];
            for (var i = 0; i < readers.Length; i++)
            {
                readers[i] = Task.Run(() =>
                {
                    var dest = new byte[64];
                    start.Wait(ct);
                    for (var attempt = 0; attempt < 250; attempt++)
                    {
                        var opened = session.TryOpen(validPacket, dest, out var written);
                        if (opened)
                        {
                            Assert.Equal(expectedPlain.Length, written);
                            Assert.Equal(expectedPlain, dest[..written]);
                        }
                        else
                        {
                            Assert.Equal(0, written);
                        }
                    }
                }, ct);
            }

            var disposer = Task.Run(() =>
            {
                start.Wait(ct);
                Thread.SpinWait(iteration * 10);
                session.Dispose();
                session.Dispose();
            }, ct);

            start.Set();
            await Task.WhenAll([.. readers, disposer]).WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.False(session.TryOpen(validPacket, new byte[64], out var postWritten));
            Assert.Equal(0, postWritten);
        }
    }
}

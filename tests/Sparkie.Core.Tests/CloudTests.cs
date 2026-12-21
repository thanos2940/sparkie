using System.Diagnostics;
using System.Net;
using Sparkie.Core.Cloud;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class GoveeCloudClientTests
{
    [Fact]
    public void Parse_ReadsTheCurrentApi()
    {
        var names = GoveeCloudClient.Parse(FakeGoveeCloud.DevicesJson(
            ("11:22:A4:C1:38:12:E1:4F", "h6008", "Kitchen"),
            ("AA:BB:CC:DD:EE:FF:00:11", "H6056", "Desk bars")));
        Assert.Equal(2, names.Count);
        Assert.Equal(("11:22:A4:C1:38:12:E1:4F", "H6008", "Kitchen"), (names[0].DeviceId, names[0].Sku, names[0].Name));
        Assert.Equal("Desk bars", names[1].Name);
    }

    [Fact]
    public void Parse_ReadsTheOriginalApi_AndSkipsUnnamedLights()
    {
        const string json = """
            {"data":{"devices":[
              {"device":"99:E5:A4:C1:38:00:46:13","model":"H6008","deviceName":"Bedroom","controllable":true},
              {"device":"99:E5:A4:C1:38:00:47:85","model":"H6008","deviceName":"  "},
              "nonsense"
            ]},"message":"Success","code":200}
            """;
        var name = Assert.Single(GoveeCloudClient.Parse(json));
        Assert.Equal(("99:E5:A4:C1:38:00:46:13", "H6008", "Bedroom"), (name.DeviceId, name.Sku, name.Name));
    }

    [Theory]
    [InlineData("""{"code":401,"message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":"429","message":"Too many requests"}""", "limiting requests")]
    [InlineData("""{"code":500,"message":"Server busy"}""", "Govee said: Server busy.")]
    [InlineData("""{"code":200,"message":"success"}""", "no list of lights")]
    [InlineData("<html>Bad gateway</html>", "couldn't be read")]
    public void Parse_ExplainsErrors(string json, string expected)
    {
        var problem = Assert.Throws<GoveeCloudException>(() => GoveeCloudClient.Parse(json));
        Assert.Contains(expected, problem.Message);
    }

    [Fact]
    public async Task GetNames_SendsTheKeyToTheCurrentApi()
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (HttpStatusCode.OK, FakeGoveeCloud.DevicesJson(("AA:BB:CC:DD:EE:FF:00:11", "H6056", "Desk bars"))) };
        using var http = new HttpClient(cloud);
        var names = await new GoveeCloudClient(http).GetNamesAsync("  my-key  ", TestContext.Current.CancellationToken);
        Assert.Equal("Desk bars", Assert.Single(names).Name);
        Assert.Equal((GoveeCloudClient.DevicesUri, "my-key"), Assert.Single(cloud.Requests));
    }

    [Fact]
    public async Task GetNames_FallsBackToTheOriginalApi()
    {
        var cloud = new FakeGoveeCloud
        {
            Respond = uri => uri == GoveeCloudClient.DevicesUri
                ? (HttpStatusCode.BadGateway, "")
                : (HttpStatusCode.OK, """{"code":200,"data":{"devices":[{"device":"AA:BB","model":"H6056","deviceName":"Desk bars"}]}}"""),
        };
        using var http = new HttpClient(cloud);
        var names = await new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken);
        Assert.Equal("Desk bars", Assert.Single(names).Name);
        Assert.Equal([GoveeCloudClient.DevicesUri, GoveeCloudClient.LegacyDevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task GetNames_FallsBackOnEndpointErrors(HttpStatusCode status)
    {
        var cloud = new FakeGoveeCloud
        {
            Respond = uri => uri == GoveeCloudClient.DevicesUri
                ? (status, "")
                : (HttpStatusCode.OK, """{"code":200,"data":{"devices":[{"device":"AA:BB","model":"H6056","deviceName":"Desk bars"}]}}"""),
        };
        using var http = new HttpClient(cloud);
        var names = await new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken);
        Assert.Equal("Desk bars", Assert.Single(names).Name);
        Assert.Equal([GoveeCloudClient.DevicesUri, GoveeCloudClient.LegacyDevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Fact]
    public async Task GetNames_ReportsFirstErrorWhenFallbackAlsoFails()
    {
        var cloud = new FakeGoveeCloud
        {
            Respond = uri => uri == GoveeCloudClient.DevicesUri
                ? (HttpStatusCode.BadGateway, "")
                : (HttpStatusCode.Unauthorized, ""),
        };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains("Govee answered 502", problem.Message);
        Assert.Equal([GoveeCloudClient.DevicesUri, GoveeCloudClient.LegacyDevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "didn't accept that API key", 1)]
    [InlineData(HttpStatusCode.Forbidden, "didn't accept that API key", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, "limiting requests", 1)]
    [InlineData(HttpStatusCode.BadRequest, "Govee answered 400", 1)]
    [InlineData(HttpStatusCode.InternalServerError, "Govee answered 500", 2)]
    public async Task GetNames_ExplainsRefusals(HttpStatusCode status, string expected, int expectedRequests)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (status, "") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal(expectedRequests, cloud.Requests.Count);
        Assert.Equal(GoveeCloudClient.DevicesUri, cloud.Requests[0].Uri);
    }

    [Theory]
    [InlineData("""{"code":401,"message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":403,"message":"Forbidden"}""", "didn't accept that API key")]
    [InlineData("""{"code":429,"message":"Too many requests"}""", "limiting requests")]
    public async Task GetNames_DoesNotRetryJsonErrorCodes(string json, string expected)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (HttpStatusCode.OK, json) };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal(GoveeCloudClient.DevicesUri, Assert.Single(cloud.Requests).Uri);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "didn't accept that API key")]
    [InlineData(HttpStatusCode.Forbidden, "didn't accept that API key")]
    [InlineData(HttpStatusCode.TooManyRequests, "limiting requests")]
    public async Task GetNames_DoesNotRetryLegacyEndpointOnHttpAuthOrRateLimit(HttpStatusCode status, string expected)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (status, "") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal([GoveeCloudClient.DevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData("""{"code":401,"message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":403,"message":"Forbidden"}""", "didn't accept that API key")]
    [InlineData("""{"code":429,"message":"Too many requests"}""", "limiting requests")]
    [InlineData("""{"code":"401","message":"Invalid API Key"}""", "didn't accept that API key")]
    [InlineData("""{"code":"403","message":"Forbidden"}""", "didn't accept that API key")]
    [InlineData("""{"code":"429","message":"Too many requests"}""", "limiting requests")]
    public async Task GetNames_DoesNotRetryLegacyEndpointOnJsonAuthOrRateLimit(string body, string expected)
    {
        var cloud = new FakeGoveeCloud { Respond = _ => (HttpStatusCode.OK, body) };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains(expected, problem.Message);
        Assert.Equal([GoveeCloudClient.DevicesUri], cloud.Requests.Select(r => r.Uri));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetNames_NeedsAKey(string key)
    {
        var cloud = new FakeGoveeCloud();
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync(key, TestContext.Current.CancellationToken));
        Assert.Contains("Paste your Govee API key", problem.Message);
        Assert.Empty(cloud.Requests);
    }

    [Fact]
    public async Task GetNames_ExplainsNetworkFailures()
    {
        var cloud = new FakeGoveeCloud { Respond = _ => throw new HttpRequestException("No such host is known.") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains("Couldn't reach Govee (No such host is known.)", problem.Message);
        Assert.Equal(GoveeCloudClient.DevicesUri, Assert.Single(cloud.Requests).Uri);
    }

    [Fact]
    public async Task GetNames_StopsAfterOneRequestOnTimeout()
    {
        var cloud = new FakeGoveeCloud { Respond = _ => throw new TaskCanceledException("Request timed out.") };
        using var http = new HttpClient(cloud);
        var problem = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetNamesAsync("key", TestContext.Current.CancellationToken));
        Assert.Contains("didn't answer in time", problem.Message);
        Assert.Equal(GoveeCloudClient.DevicesUri, Assert.Single(cloud.Requests).Uri);
    }
}

public class GoveeNameMatcherTests
{
    private static readonly GoveeName[] Names =
    [
        new() { DeviceId = "11:22:A4:C1:38:12:E1:4F", Sku = "H6008", Name = "Kitchen" },
        new() { DeviceId = "33:44:A4:C1:38:12:47:85", Sku = "H6008", Name = "Hallway" },
        new() { DeviceId = "55:66:77:88:99:AA:46:13", Sku = "H6008", Name = "Bedroom" },
        new() { DeviceId = "AA:BB:CC:DD:EE:FF:00:11", Sku = "H6056", Name = "Desk bars" },
        new() { DeviceId = "77:88:99:AA:BB:CC:DD:EE", Sku = "H6022", Name = "Reading lamp" },
    ];

    [Fact]
    public void WifiLights_MatchByDeviceId()
    {
        var names = GoveeNameMatcher.Match(Names, [new("aa:bb:cc:dd:ee:ff:00:11", null, "H6056")]);
        AssertNames(names, "Desk bars");
    }

    [Fact]
    public void BluetoothLights_MatchByTheAddressInTheDeviceId()
    {
        // The same light over Bluetooth and over Wi-Fi gets its name both times.
        var names = GoveeNameMatcher.Match(Names,
        [
            new(null, "A4:C1:38:12:E1:4F", "H6008", "ihoment_H6008_E14F"),
            new("11:22:A4:C1:38:12:E1:4F", null, "H6008"),
        ]);
        AssertNames(names, "Kitchen", "Kitchen");
    }

    [Fact]
    public void BluetoothLights_MatchByModelAndTheEndOfTheAddress()
    {
        var names = GoveeNameMatcher.Match(Names,
        [
            new(null, "D0:C9:07:00:46:13", "H6008"),
            new(null, null, "H6008", "ihoment_H6008_4785"),
        ]);
        AssertNames(names, "Bedroom", "Hallway");
    }

    [Fact]
    public void TheOnlyLightOfAModel_GetsTheOnlyNameForIt()
    {
        var names = GoveeNameMatcher.Match(Names, [new(null, "11:22:33:44:55:66", "H6022"), new(null, "11:22:33:44:55:67", "H6008")]);
        AssertNames(names, "Reading lamp", null);
    }

    [Fact]
    public void Doubtful_MatchesAreLeftUnnamed()
    {
        // Two lights of one model and one name: no way to tell which it belongs to.
        var names = GoveeNameMatcher.Match(Names, [new(null, "11:22:33:44:55:66", "H6022"), new(null, "11:22:33:44:55:68", "H6022")]);
        AssertNames(names, null, null);

        // The end of the address only counts for the same model, on a byte boundary, and when only one name has it.
        names = GoveeNameMatcher.Match(Names,
        [
            new(null, "D0:C9:07:00:46:13", "H6199"),
            new(null, null, "H6008", "ihoment_H6008_122A"),
            new(null, null, "H6008", "ihoment_H6008_A4C1"),
        ]);
        AssertNames(names, null, null, null);
    }

    [Theory]
    [InlineData("ihoment_H6008_E14F", "H6008", true)]
    [InlineData("Govee_H617C_6B18", "H617C", true)]
    [InlineData("GBK_H6127_1A2B", null, true)]
    [InlineData("GVH5075_1234", null, true)]
    [InlineData("Govee H6008", "H6008", true)]
    [InlineData("Smart LED Bulb", "H6008", true)]
    [InlineData("Smart LED Bulb (E14F)", "H6008", true)]
    [InlineData("Govee H617C (6B18)", "H617C", true)]
    [InlineData("Light 3", "", true)]
    [InlineData("", "H6008", true)]
    [InlineData("Kitchen", "H6008", false)]
    [InlineData("Govee lamp 2024", "H6008", false)]
    [InlineData("Smart LED Bulb", "H6056", false)]
    public void LooksAutomatic_SpotsNamesNobodyChose(string name, string? sku, bool expected) =>
        Assert.Equal(expected, GoveeNameMatcher.LooksAutomatic(name, sku));

    [Theory]
    [InlineData("A4:C1:38:12:E1:4F", "E14F")]
    [InlineData("11:22:A4:C1:38:12:47:85", "4785")]
    [InlineData("a4c13812e14f", "E14F")]
    [InlineData("192.168.10.23", "")]
    [InlineData("", "")]
    [InlineData("12:34", "")]
    public void ShortId_IsTheEndOfTheAddress(string text, string expected) =>
        Assert.Equal(expected, GoveeNameMatcher.ShortId(text));

    [Fact]
    public void Ambiguous_Ids_And_ByteAlignment_PreserveExactSingleRules()
    {
        var names = new GoveeName[]
        {
            // Duplicate exact DeviceId: must be ambiguous in Pass 1.
            new() { DeviceId = "11:22:AA:BB:CC:DD:EE:FF", Sku = "H6008", Name = "Dup A" },
            new() { DeviceId = "11:22:AA:BB:CC:DD:EE:FF", Sku = "H6008", Name = "Dup B" },
            // Two distinct DeviceIds sharing the same 12-hex byte-aligned BLE address: ambiguous for BLE-only lookup.
            new() { DeviceId = "10:20:A4:C1:38:01:02:03", Sku = "H6056", Name = "Shared BLE A" },
            new() { DeviceId = "30:40:A4:C1:38:01:02:03", Sku = "H6056", Name = "Shared BLE B" },
            // Unaligned 12-hex substring "2A:4C:13:80:99:88" inside "12:A4:C1:38:09:98:80:00" (starts at nibble 1): must NOT match.
            new() { DeviceId = "12:A4:C1:38:09:98:80:00", Sku = "H6199", Name = "Unaligned Only" },
            // Repeated 12-hex window inside a single DeviceId: still one name, NOT ambiguous.
            new() { DeviceId = "AA:BB:CC:DD:EE:FF:AA:BB:CC:DD:EE:FF", Sku = "H6159", Name = "Repeated Window" },
            // Distinct name for combined DeviceId + BleAddress conflict test.
            new() { DeviceId = "99:88:77:66:55:44:33:22", Sku = "H6022", Name = "Combined Exact" },
            new() { DeviceId = "00:00:12:34:56:78:9A:BC", Sku = "H6022", Name = "Combined Ble" },
        };

        var matched = GoveeNameMatcher.Match(names,
        [
            // Ambiguous exact ID -> null
            new("11:22:AA:BB:CC:DD:EE:FF", null, "H6008"),
            // Ambiguous 12-hex BLE address -> null
            new(null, "A4:C1:38:01:02:03", "H6056"),
            // Unaligned 12-hex BLE address -> null (Pass 3 also skipped? No, wait: only 1 light & 1 name of H6199 would match Pass 3 if SKU matches, so use different SKU here)
            new(null, "2A:4C:13:80:99:88", "H6076"),
            // Repeated window within one DeviceId -> matches uniquely
            new(null, "AA:BB:CC:DD:EE:FF", "H6159"),
            // Same light matching one name by DeviceId AND the same name by BleAddress -> matches uniquely
            new("00:00:12:34:56:78:9A:BC", "12:34:56:78:9A:BC", "H6022"),
            // Same light matching one name by DeviceId AND a DIFFERENT name by BleAddress -> ambiguous -> null
            new("99:88:77:66:55:44:33:22", "12:34:56:78:9A:BC", "H6022"),
        ]);

        AssertNames(matched, null, null, null, "Repeated Window", "Combined Ble", null);
    }

    [Fact]
    public void TailRegexFallback_DynamicUnusedPass2_AndSingleSkuPass3_MatchExactSemantics()
    {
        var names = new GoveeName[]
        {
            // Two H6008 names sharing tail 1234, where the first is also matched in Pass 1 by another light.
            new() { DeviceId = "AA:BB:A4:C1:38:00:12:34", Sku = "H6008", Name = "Used In Pass 1" },
            new() { DeviceId = "CC:DD:11:22:33:44:12:34", Sku = "H6008", Name = "Remaining Tail" },
            // Two H6056 names: one used in Pass 1, one left over -> listed == 2 so Pass 3 MUST NOT assign the remaining name.
            new() { DeviceId = "11:11:22:22:33:33:44:44", Sku = "H6056", Name = "Bars 1" },
            new() { DeviceId = "55:55:66:66:77:77:88:88", Sku = "H6056", Name = "Bars 2" },
            // Single H6022 name with trimmed lowercase SKU and no DeviceId -> Pass 3 still matches unique H6022 light.
            new() { DeviceId = "", Sku = " h6022 ", Name = "Solo Lamp" },
            // Repeated 4-hex tail inside one DeviceId -> still unique in Pass 2.
            new() { DeviceId = "AB:CD:AB:CD:00:00:00:00", Sku = "H617C", Name = "Repeated Tail" },
        };

        var matched = GoveeNameMatcher.Match(names,
        [
            // Consumes "Used In Pass 1" in Pass 1
            new(null, "A4:C1:38:00:12:34", "H6008"),
            // Falls back to BleName regex tail "1234" in Pass 2; only "Remaining Tail" is unused -> matches!
            new(null, "not-a-ble-address", " h6008 ", "Govee_H6008_1234"),
            // Consumes "Bars 1" in Pass 1
            new("11:11:22:22:33:33:44:44", null, "H6056"),
            // Only unnamed H6056 light, but 2 H6056 lights & 2 H6056 names exist -> Pass 3 must leave null
            new(null, "99:99:99:99:99:99", "H6056"),
            // Solo H6022 light matches solo H6022 name via Pass 3 despite whitespace/case differences
            new(null, "FE:DC:BA:98:76:54", "H6022"),
            // Regex tail "ABCD" matches "Repeated Tail" uniquely despite repeated 4-hex window in DeviceId
            new(null, null, "H617C", "Govee_H617C_abcd"),
        ]);

        AssertNames(matched, "Used In Pass 1", "Remaining Tail", "Bars 1", null, "Solo Lamp", "Repeated Tail");
    }

    [Fact]
    public void Match_ScalesLinearlyForDenseDiscoveryAndManyCloudNames()
    {
        const int cloudCount = 60;
        const int lightCount = 260;

        var names = new List<GoveeName>(cloudCount);
        for (var n = 0; n < cloudCount; n++)
        {
            var hi = (n >> 8) & 0xFF;
            var lo = n & 0xFF;
            names.Add(new GoveeName
            {
                DeviceId = $"11:22:A4:C1:38:{hi:X2}:{lo:X2}:{(n * 7) & 0xFF:X2}",
                Sku = n % 3 == 0 ? "H6008" : n % 3 == 1 ? "H6056" : "H6199",
                Name = $"Cloud Light {n}",
            });
        }

        var lights = new List<LightIdentity>(lightCount);
        for (var i = 0; i < lightCount; i++)
        {
            if (i < 40)
            {
                // Exact BLE address embedded in DeviceId (Pass 1)
                var hi = (i >> 8) & 0xFF;
                var lo = i & 0xFF;
                lights.Add(new LightIdentity(null, $"A4:C1:38:{hi:X2}:{lo:X2}:{(i * 7) & 0xFF:X2}", names[i].Sku, $"ihoment_{names[i].Sku}_{lo:X2}{(i * 7) & 0xFF:X2}"));
            }
            else if (i < 55)
            {
                // Tail-only match (Pass 2)
                var lo = i & 0xFF;
                lights.Add(new LightIdentity(null, $"D0:C9:07:FF:{lo:X2}:{(i * 7) & 0xFF:X2}", names[i].Sku, $"ihoment_{names[i].Sku}_{lo:X2}{(i * 7) & 0xFF:X2}"));
            }
            else
            {
                // Non-matching nearby BLE devices (dense apartment/office noise)
                var hi = (i >> 8) & 0xFF;
                var lo = i & 0xFF;
                lights.Add(new LightIdentity(null, $"DE:AD:BE:EF:{hi:X2}:{lo:X2}", null, $"Nearby Device {i}"));
            }
        }

        // Warmup JIT
        var matched = GoveeNameMatcher.Match(names, lights);
        for (var i = 0; i < 55; i++)
        {
            Assert.Equal($"Cloud Light {i}", matched[i]);
        }

        for (var i = 55; i < lightCount; i++)
        {
            Assert.Null(matched[i]);
        }

        // Benchmark 50 consecutive rebuilds (simulating 10 seconds of 200 ms BLE flushes)
        var sw = Stopwatch.StartNew();
        for (var iter = 0; iter < 50; iter++)
        {
            _ = GoveeNameMatcher.Match(names, lights);
        }

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected 50 indexed Match runs on {lightCount} lights x {cloudCount} names to finish well under 2000 ms, took {sw.ElapsedMilliseconds} ms.");
    }

    private static void AssertNames(string?[] actual, params string?[] expected) =>
        Assert.Equal(string.Join(" | ", expected.Select(n => n ?? "(none)")), string.Join(" | ", actual.Select(n => n ?? "(none)")));
}

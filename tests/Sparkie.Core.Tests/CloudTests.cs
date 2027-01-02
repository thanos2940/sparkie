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

public class GoveeDeviceSceneCloudTests
{
    private const string DeviceId = "AA:BB:CC:DD:EE:FF:00:11";
    private const string Sku = "H6056";

    [Fact]
    public void ParseDeviceScenes_ReadsBuiltInObjectAndIntegerValues()
    {
        var json = FakeGoveeCloud.DeviceScenesJson(
            Sku,
            DeviceId,
            ("Sunrise", 3853, 4280),
            ("Fireworks", 9901, null));

        var scenes = GoveeCloudClient.ParseDeviceScenes(json, GoveeDeviceSceneKind.BuiltIn);
        Assert.Equal(2, scenes.Count);

        Assert.Equal("Sunrise", scenes[0].Name);
        Assert.Equal(3853, scenes[0].Id);
        Assert.Equal(4280, scenes[0].ParamId);
        Assert.Equal(GoveeDeviceSceneKind.BuiltIn, scenes[0].Kind);
        Assert.Equal("Nature", scenes[0].Category);

        Assert.Equal("Fireworks", scenes[1].Name);
        Assert.Equal(9901, scenes[1].Id);
        Assert.Null(scenes[1].ParamId);
        Assert.Equal("Festival", scenes[1].Category);
    }

    [Fact]
    public void ParseDeviceScenes_ReadsDiyScenes()
    {
        var json = FakeGoveeCloud.DeviceDiyScenesJson(
            Sku,
            DeviceId,
            ("Cyberpunk Desk", 123456),
            ("Reading Warmth", 789012));

        var scenes = GoveeCloudClient.ParseDeviceScenes(json, GoveeDeviceSceneKind.Diy);
        Assert.Equal(2, scenes.Count);
        Assert.All(scenes, s =>
        {
            Assert.Equal(GoveeDeviceSceneKind.Diy, s.Kind);
            Assert.Equal("diyScene", s.Instance);
        });
        Assert.Equal(("Cyberpunk Desk", 123456), (scenes[0].Name, scenes[0].Id));
        Assert.Equal(("Reading Warmth", 789012), (scenes[1].Name, scenes[1].Id));
    }

    [Fact]
    public void BuildControlPayload_FormatsBuiltInAndDiyCorrectly()
    {
        var builtInWithParam = new GoveeDeviceScene
        {
            Id = 3853,
            ParamId = 4280,
            Name = "Sunrise",
            Kind = GoveeDeviceSceneKind.BuiltIn,
        };
        var builtInPayload = GoveeCloudClient.BuildControlPayload(Sku, DeviceId, builtInWithParam);
        Assert.Contains("\"instance\":\"lightScene\"", builtInPayload);
        Assert.Contains("\"paramId\":4280", builtInPayload);
        Assert.Contains("\"id\":3853", builtInPayload);

        var diy = new GoveeDeviceScene
        {
            Id = 123456,
            Name = "Cyberpunk Desk",
            Kind = GoveeDeviceSceneKind.Diy,
        };
        var diyPayload = GoveeCloudClient.BuildControlPayload(Sku, DeviceId, diy);
        Assert.Contains("\"instance\":\"diyScene\"", diyPayload);
        Assert.Contains("\"value\":123456", diyPayload);
        Assert.DoesNotContain("paramId", diyPayload);
    }

    [Fact]
    public async Task GetAllDeviceScenes_PostsToBothEndpointsAndCombinesResults()
    {
        var cloud = new FakeGoveeCloud
        {
            RespondRequest = (method, uri, body) =>
            {
                Assert.Equal(HttpMethod.Post, method);
                Assert.NotNull(body);
                Assert.Contains(DeviceId, body);
                Assert.Contains(Sku, body);
                if (uri == GoveeCloudClient.DeviceScenesUri)
                {
                    return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson(Sku, DeviceId, ("Sunrise", 3853, 4280)));
                }

                if (uri == GoveeCloudClient.DeviceDiyScenesUri)
                {
                    return (HttpStatusCode.OK, FakeGoveeCloud.DeviceDiyScenesJson(Sku, DeviceId, ("My DIY", 555)));
                }

                return (HttpStatusCode.NotFound, "");
            },
        };

        using var http = new HttpClient(cloud);
        var client = new GoveeCloudClient(http);
        var scenes = await client.GetAllDeviceScenesAsync("test-key", Sku, DeviceId, TestContext.Current.CancellationToken);

        Assert.Equal(2, scenes.Count);
        Assert.Contains(scenes, s => s.Kind == GoveeDeviceSceneKind.BuiltIn && s.Name == "Sunrise" && s.ParamId == 4280);
        Assert.Contains(scenes, s => s.Kind == GoveeDeviceSceneKind.Diy && s.Name == "My DIY" && s.Id == 555);
        Assert.Equal(2, cloud.DetailedRequests.Count);
        Assert.All(cloud.DetailedRequests, r => Assert.Equal("test-key", r.Key));
    }

    [Fact]
    public async Task SetDeviceScene_PostsControlPayload()
    {
        var cloud = new FakeGoveeCloud
        {
            RespondRequest = (method, uri, _) =>
            {
                Assert.Equal(HttpMethod.Post, method);
                Assert.Equal(GoveeCloudClient.DeviceControlUri, uri);
                return (HttpStatusCode.OK, FakeGoveeCloud.ControlSuccessJson());
            },
        };

        using var http = new HttpClient(cloud);
        var client = new GoveeCloudClient(http);
        var scene = new GoveeDeviceScene
        {
            Id = 3853,
            ParamId = 4280,
            Name = "Sunrise",
            Kind = GoveeDeviceSceneKind.BuiltIn,
        };

        await client.SetDeviceSceneAsync("test-key", Sku, DeviceId, scene, TestContext.Current.CancellationToken);

        var req = Assert.Single(cloud.DetailedRequests);
        Assert.Equal(GoveeCloudClient.DeviceControlUri, req.Uri);
        Assert.Equal("test-key", req.Key);
        Assert.NotNull(req.Body);
        Assert.Contains("\"instance\":\"lightScene\"", req.Body);
        Assert.Contains("\"id\":3853", req.Body);
        Assert.Contains("\"paramId\":4280", req.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, GoveeCloudErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, GoveeCloudErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, GoveeCloudErrorKind.RateLimited)]
    public async Task GetDeviceScenes_MapsAuthAndRateLimitErrors(HttpStatusCode status, GoveeCloudErrorKind expectedKind)
    {
        var cloud = new FakeGoveeCloud { RespondRequest = (_, _, _) => (status, "") };
        using var http = new HttpClient(cloud);
        var ex = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(http).GetDeviceScenesAsync("bad-key", Sku, DeviceId, TestContext.Current.CancellationToken));
        Assert.Equal(expectedKind, ex.ErrorKind);
    }

    [Fact]
    public async Task GetDeviceScenes_MapsNetworkAndTimeoutErrors()
    {
        var networkCloud = new FakeGoveeCloud { RespondRequest = (_, _, _) => throw new HttpRequestException("offline") };
        using var netHttp = new HttpClient(networkCloud);
        var netEx = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(netHttp).GetDeviceScenesAsync("key", Sku, DeviceId, TestContext.Current.CancellationToken));
        Assert.Equal(GoveeCloudErrorKind.Network, netEx.ErrorKind);

        var timeoutCloud = new FakeGoveeCloud { RespondRequest = (_, _, _) => throw new TaskCanceledException("timeout") };
        using var timeoutHttp = new HttpClient(timeoutCloud);
        var timeoutEx = await Assert.ThrowsAsync<GoveeCloudException>(() =>
            new GoveeCloudClient(timeoutHttp).GetDeviceScenesAsync("key", Sku, DeviceId, TestContext.Current.CancellationToken));
        Assert.Equal(GoveeCloudErrorKind.Timeout, timeoutEx.ErrorKind);
    }

    [Fact]
    public void GoveeSceneCache_PersistsAndReloadsFromDisk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sparkie-cache-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "govee-scene-cache.json");
            var cache = new GoveeSceneCache(path);
            var scenes = new[]
            {
                new GoveeDeviceScene { Id = 10, ParamId = 20, Name = "Aurora", Kind = GoveeDeviceSceneKind.BuiltIn, Category = "Nature" },
                new GoveeDeviceScene { Id = 99, Name = "My Glow", Kind = GoveeDeviceSceneKind.Diy, Category = "DIY" },
            };

            cache.Set(DeviceId, Sku, scenes);
            Assert.True(File.Exists(path));

            // Reload into a fresh cache instance.
            var reloaded = new GoveeSceneCache(path);
            Assert.True(reloaded.TryGet(DeviceId, Sku, out var catalog));
            Assert.NotNull(catalog);
            Assert.Equal(2, catalog.Scenes.Count);
            Assert.Equal("Aurora", catalog.Scenes[0].Name);
            Assert.Equal(20, catalog.Scenes[0].ParamId);
            Assert.Equal("My Glow", catalog.Scenes[1].Name);

            reloaded.Clear();
            Assert.False(reloaded.TryGet(DeviceId, Sku, out _));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void UserFileSecretStore_ProtectsKeyOutsideConfigJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sparkie-secret-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new UserFileSecretStore(dir);
            Assert.Null(store.Load(ISecretStore.GoveeApiKeyName));

            store.Save(ISecretStore.GoveeApiKeyName, "super-secret-govee-key-1234");
            Assert.Equal("super-secret-govee-key-1234", store.Load(ISecretStore.GoveeApiKeyName));

            // Raw file on disk must not contain the plaintext key.
            var secretFile = Path.Combine(dir, "govee-api-key.secret");
            Assert.True(File.Exists(secretFile));
            var rawText = File.ReadAllText(secretFile);
            Assert.DoesNotContain("super-secret-govee-key-1234", rawText);

            // Serialized config.json never contains any API key field.
            var configJson = Sparkie.Core.Config.ConfigStore.Serialize(new Sparkie.Core.Config.AppConfig());
            Assert.DoesNotContain("super-secret-govee-key-1234", configJson);
            Assert.DoesNotContain("goveeApiKey", configJson, StringComparison.OrdinalIgnoreCase);

            store.Delete(ISecretStore.GoveeApiKeyName);
            Assert.Null(store.Load(ISecretStore.GoveeApiKeyName));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetAllDeviceScenes_RunsBuiltInAndDiyInParallel_HandlesNonFatalDiyError_AndCancelsSiblingOnFatalError()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Both requests must overlap in flight to release each other, and built-in precedes DIY.
        var builtInStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parallelCloud = new FakeGoveeCloud
        {
            RespondRequestAsync = async (_, uri, _, token) =>
            {
                if (uri == GoveeCloudClient.DeviceScenesUri)
                {
                    builtInStarted.TrySetResult();
                    await diyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson(Sku, DeviceId, ("Sunrise", 3853, 4280)));
                }

                if (uri == GoveeCloudClient.DeviceDiyScenesUri)
                {
                    diyStarted.TrySetResult();
                    await builtInStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    return (HttpStatusCode.OK, FakeGoveeCloud.DeviceDiyScenesJson(Sku, DeviceId, ("My DIY", 555)));
                }

                return (HttpStatusCode.NotFound, "");
            },
        };

        using (var http = new HttpClient(parallelCloud))
        {
            var scenes = await new GoveeCloudClient(http).GetAllDeviceScenesAsync("test-key", Sku, DeviceId, ct);
            Assert.Equal(2, scenes.Count);
            Assert.Equal(GoveeDeviceSceneKind.BuiltIn, scenes[0].Kind);
            Assert.Equal("Sunrise", scenes[0].Name);
            Assert.Equal(GoveeDeviceSceneKind.Diy, scenes[1].Kind);
            Assert.Equal("My DIY", scenes[1].Name);
        }

        // 2. Non-fatal DIY error preserves built-in scenes.
        var nonFatalDiyCloud = new FakeGoveeCloud
        {
            RespondRequest = (_, uri, _) => uri == GoveeCloudClient.DeviceScenesUri
                ? (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson(Sku, DeviceId, ("Sunrise", 3853, 4280)))
                : (HttpStatusCode.InternalServerError, ""),
        };

        using (var http = new HttpClient(nonFatalDiyCloud))
        {
            var scenes = await new GoveeCloudClient(http).GetAllDeviceScenesAsync("test-key", Sku, DeviceId, ct);
            var only = Assert.Single(scenes);
            Assert.Equal(GoveeDeviceSceneKind.BuiltIn, only.Kind);
            Assert.Equal("Sunrise", only.Name);
        }

        // 3. Fatal DIY errors (Unauthorized, RateLimited) propagate and cancel the sibling built-in request.
        foreach (var (status, expectedKind) in new[]
        {
            (HttpStatusCode.Unauthorized, GoveeCloudErrorKind.Unauthorized),
            (HttpStatusCode.TooManyRequests, GoveeCloudErrorKind.RateLimited),
        })
        {
            var builtInCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fatalCloud = new FakeGoveeCloud
            {
                RespondRequestAsync = async (_, uri, _, token) =>
                {
                    if (uri == GoveeCloudClient.DeviceScenesUri)
                    {
                        using var reg = token.Register(() => builtInCancelled.TrySetResult());
                        await Task.Delay(TimeSpan.FromSeconds(10), token);
                        return (HttpStatusCode.OK, FakeGoveeCloud.DeviceScenesJson(Sku, DeviceId, ("Sunrise", 3853, 4280)));
                    }

                    return (status, "");
                },
            };

            using var http = new HttpClient(fatalCloud);
            var ex = await Assert.ThrowsAsync<GoveeCloudException>(() =>
                new GoveeCloudClient(http).GetAllDeviceScenesAsync("test-key", Sku, DeviceId, ct));
            Assert.Equal(expectedKind, ex.ErrorKind);
            await builtInCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact]
    public async Task GoveeSceneCache_ConcurrentWrites_DoNotThrowOrCorruptDiskCache()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sparkie-cache-concurrent-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, GoveeSceneCache.CacheFileName);
            var cache = new GoveeSceneCache(path);
            const int deviceCount = 16;

            var tasks = new Task[deviceCount];
            for (var i = 0; i < deviceCount; i++)
            {
                var index = i;
                tasks[i] = Task.Run(() =>
                {
                    var devId = $"AA:BB:CC:DD:EE:FF:00:{index:X2}";
                    var scenes = new[]
                    {
                        new GoveeDeviceScene { Id = 100 + index, ParamId = 200 + index, Name = $"Scene {index}", Kind = GoveeDeviceSceneKind.BuiltIn },
                    };

                    if (index % 2 == 0)
                    {
                        cache.Set(Sku, devId, scenes);
                    }
                    else
                    {
                        cache.SetRange([(Sku, devId, scenes)]);
                    }
                }, TestContext.Current.CancellationToken);
            }

            await Task.WhenAll(tasks);

            Assert.True(File.Exists(path));
            var reloaded = new GoveeSceneCache(path);
            for (var i = 0; i < deviceCount; i++)
            {
                var devId = $"AA:BB:CC:DD:EE:FF:00:{i:X2}";
                Assert.True(reloaded.TryGet(Sku, devId, out var catalog));
                Assert.NotNull(catalog);
                var scene = Assert.Single(catalog.Scenes);
                Assert.Equal($"Scene {i}", scene.Name);
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}

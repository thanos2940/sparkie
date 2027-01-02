using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Sparkie.Core.Cloud;

/// <summary>A light's name in the Govee Home app, as Govee's cloud lists it.</summary>
public sealed class GoveeName
{
    /// <summary>Govee device id, eight bytes such as "1F:80:C5:32:32:36:72:4E" (the id Wi-Fi lights also report on the LAN).</summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Model number, such as "H6008".</summary>
    public string Sku { get; set; } = string.Empty;

    /// <summary>The name given to the light in the Govee Home app.</summary>
    public string Name { get; set; } = string.Empty;

    public GoveeName Clone() => (GoveeName)MemberwiseClone();
}

/// <summary>Why a Govee cloud request couldn't be completed, worded for people.</summary>
public sealed class GoveeCloudException(
    string message,
    Exception? inner = null,
    GoveeCloudErrorKind errorKind = GoveeCloudErrorKind.None) : Exception(message, inner)
{
    internal GoveeCloudException(string message, bool canFallback, GoveeCloudErrorKind errorKind = GoveeCloudErrorKind.None)
        : this(message, null, errorKind)
    {
        CanFallback = canFallback;
    }

    public GoveeCloudErrorKind ErrorKind { get; } = errorKind;

    internal bool CanFallback { get; init; }
}

/// <summary>
/// Talks to Govee's OpenAPI v2 developer API using an optional user API key (Govee Home app: Profile, Settings, Apply
/// for API Key). Used to read light names, browse built-in firmware scenes and saved DIY modes, and trigger native
/// device scenes on compatible Wi-Fi lights. Live screen sync colours never go through the cloud.
/// </summary>
public sealed class GoveeCloudClient(HttpClient http)
{
    /// <summary>The current API, which lists the most models.</summary>
    public static readonly Uri DevicesUri = new("https://openapi.api.govee.com/router/api/v1/user/devices");

    /// <summary>The original API, tried when the current one fails.</summary>
    public static readonly Uri LegacyDevicesUri = new("https://developer-api.govee.com/v1/devices");

    /// <summary>OpenAPI v2 endpoint listing built-in firmware scenes for one Wi-Fi device.</summary>
    public static readonly Uri DeviceScenesUri = new("https://openapi.api.govee.com/router/api/v1/device/scenes");

    /// <summary>OpenAPI v2 endpoint listing user-saved DIY modes for one Wi-Fi device.</summary>
    public static readonly Uri DeviceDiyScenesUri = new("https://openapi.api.govee.com/router/api/v1/device/diy-scenes");

    /// <summary>OpenAPI v2 endpoint sending a capability control command (such as activating a scene or DIY mode).</summary>
    public static readonly Uri DeviceControlUri = new("https://openapi.api.govee.com/router/api/v1/device/control");

    private const string BadKey = "Govee didn't accept that API key. Copy it again from Govee's email, all of it.";

    private const string RateLimited = "Govee is limiting requests from this key right now. Try again in a minute.";

    public async Task<IReadOnlyList<GoveeName>> GetNamesAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        apiKey = ValidateApiKeyFormat(apiKey);

        GoveeCloudException? problem = null;
        foreach (var uri in new[] { DevicesUri, LegacyDevicesUri })
        {
            try
            {
                return await FetchAsync(uri, apiKey, cancellationToken).ConfigureAwait(false);
            }
            catch (GoveeCloudException ex)
            {
                if (problem is null && !ex.CanFallback)
                {
                    throw;
                }

                // Report the first answer: it comes from the API that lists the most lights.
                problem ??= ex;
            }
        }

        throw problem!;
    }

    /// <summary>Lists built-in Govee firmware scenes supported by one Wi-Fi light.</summary>
    public async Task<IReadOnlyList<GoveeDeviceScene>> GetDeviceScenesAsync(
        string apiKey,
        string sku,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        apiKey = ValidateApiKeyFormat(apiKey);
        var payload = BuildDeviceQueryPayload(sku, deviceId);
        var body = await PostJsonAsync(DeviceScenesUri, apiKey, payload, cancellationToken).ConfigureAwait(false);
        return ParseDeviceScenes(body, GoveeDeviceSceneKind.BuiltIn);
    }

    /// <summary>Lists user-saved Govee Home DIY modes for one Wi-Fi light.</summary>
    public async Task<IReadOnlyList<GoveeDeviceScene>> GetDeviceDiyScenesAsync(
        string apiKey,
        string sku,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        apiKey = ValidateApiKeyFormat(apiKey);
        var payload = BuildDeviceQueryPayload(sku, deviceId);
        var body = await PostJsonAsync(DeviceDiyScenesUri, apiKey, payload, cancellationToken).ConfigureAwait(false);
        return ParseDeviceScenes(body, GoveeDeviceSceneKind.Diy);
    }

    /// <summary>Fetches both built-in firmware scenes and saved DIY modes for one Wi-Fi light.</summary>
    public async Task<IReadOnlyList<GoveeDeviceScene>> GetAllDeviceScenesAsync(
        string apiKey,
        string sku,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        apiKey = ValidateApiKeyFormat(apiKey);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linkedCts.Token;

        async Task<IReadOnlyList<GoveeDeviceScene>> FetchBuiltInAsync()
        {
            try
            {
                return await GetDeviceScenesAsync(apiKey, sku, deviceId, token).ConfigureAwait(false);
            }
            catch (GoveeCloudException)
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        async Task<IReadOnlyList<GoveeDeviceScene>> FetchDiyAsync()
        {
            try
            {
                return await GetDeviceDiyScenesAsync(apiKey, sku, deviceId, token).ConfigureAwait(false);
            }
            catch (GoveeCloudException ex) when (IsFatalDeviceSceneError(ex.ErrorKind))
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
                throw;
            }
            catch (GoveeCloudException)
            {
                // Some models do not expose DIY scenes via OpenAPI; keep built-in scenes usable.
                return [];
            }
        }

        var builtInTask = FetchBuiltInAsync();
        var diyTask = FetchDiyAsync();

        Exception? builtInError = null;
        IReadOnlyList<GoveeDeviceScene>? builtIn = null;
        try
        {
            builtIn = await builtInTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            builtInError = ex;
        }

        Exception? diyError = null;
        IReadOnlyList<GoveeDeviceScene>? diy = null;
        try
        {
            diy = await diyTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            diyError = ex;
        }

        if (builtInError is GoveeCloudException builtInCloud && IsFatalDeviceSceneError(builtInCloud.ErrorKind))
        {
            ExceptionDispatchInfo.Throw(builtInCloud);
        }

        if (diyError is GoveeCloudException diyCloud)
        {
            ExceptionDispatchInfo.Throw(diyCloud);
        }

        if (builtInError is GoveeCloudException)
        {
            ExceptionDispatchInfo.Throw(builtInError);
        }

        if (builtInError is not null)
        {
            ExceptionDispatchInfo.Throw(builtInError);
        }

        if (diyError is not null)
        {
            ExceptionDispatchInfo.Throw(diyError);
        }

        if (diy!.Count == 0)
        {
            return builtIn!;
        }

        var combined = new List<GoveeDeviceScene>(builtIn!.Count + diy.Count);
        combined.AddRange(builtIn);
        combined.AddRange(diy);
        return combined;
    }

    private static bool IsFatalDeviceSceneError(GoveeCloudErrorKind errorKind) =>
        errorKind is GoveeCloudErrorKind.Unauthorized
            or GoveeCloudErrorKind.InvalidKey
            or GoveeCloudErrorKind.RateLimited
            or GoveeCloudErrorKind.Network
            or GoveeCloudErrorKind.Timeout;

    /// <summary>Activates a built-in firmware scene or saved DIY mode on a Wi-Fi light via OpenAPI v2.</summary>
    public async Task SetDeviceSceneAsync(
        string apiKey,
        string sku,
        string deviceId,
        GoveeDeviceScene scene,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        apiKey = ValidateApiKeyFormat(apiKey);
        var payload = BuildControlPayload(sku, deviceId, scene);
        var body = await PostJsonAsync(DeviceControlUri, apiKey, payload, cancellationToken).ConfigureAwait(false);
        ParseControlResponse(body);
    }

    /// <summary>Builds the JSON request body for <c>/router/api/v1/device/scenes</c> and <c>/device/diy-scenes</c>.</summary>
    public static string BuildDeviceQueryPayload(string sku, string deviceId, string? requestId = null)
    {
        var normalizedSku = (sku ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedDevice = (deviceId ?? string.Empty).Trim();
        if (normalizedSku.Length == 0 || normalizedDevice.Length == 0)
        {
            throw new GoveeCloudException("This light is missing its Govee model or device ID.", errorKind: GoveeCloudErrorKind.InvalidResponse);
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("requestId", string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("D") : requestId);
            writer.WritePropertyName("payload");
            writer.WriteStartObject();
            writer.WriteString("sku", normalizedSku);
            writer.WriteString("device", normalizedDevice);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Builds the JSON request body for <c>/router/api/v1/device/control</c> for a built-in scene or DIY mode.</summary>
    public static string BuildControlPayload(string sku, string deviceId, GoveeDeviceScene scene, string? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var normalizedSku = (sku ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedDevice = (deviceId ?? string.Empty).Trim();
        if (normalizedSku.Length == 0 || normalizedDevice.Length == 0)
        {
            throw new GoveeCloudException("This light is missing its Govee model or device ID.", errorKind: GoveeCloudErrorKind.InvalidResponse);
        }

        var capabilityType = string.IsNullOrWhiteSpace(scene.CapabilityType)
            ? GoveeDeviceScene.DynamicSceneCapabilityType
            : scene.CapabilityType;
        var instance = scene.Kind == GoveeDeviceSceneKind.Diy
            ? (string.IsNullOrWhiteSpace(scene.Instance)
               || string.Equals(scene.Instance, GoveeDeviceScene.BuiltInInstance, StringComparison.OrdinalIgnoreCase)
                ? GoveeDeviceScene.DiyInstance
                : scene.Instance)
            : (string.IsNullOrWhiteSpace(scene.Instance)
                ? GoveeDeviceScene.BuiltInInstance
                : scene.Instance);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("requestId", string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("D") : requestId);
            writer.WritePropertyName("payload");
            writer.WriteStartObject();
            writer.WriteString("sku", normalizedSku);
            writer.WriteString("device", normalizedDevice);
            writer.WritePropertyName("capability");
            writer.WriteStartObject();
            writer.WriteString("type", capabilityType);
            writer.WriteString("instance", instance);
            if (scene.Kind == GoveeDeviceSceneKind.BuiltIn && scene.ParamId is int paramId)
            {
                writer.WritePropertyName("value");
                writer.WriteStartObject();
                writer.WriteNumber("id", scene.Id);
                writer.WriteNumber("paramId", paramId);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNumber("value", scene.Id);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Parses built-in scenes or DIY modes from an OpenAPI v2 <c>/device/scenes</c> or <c>/device/diy-scenes</c> reply.</summary>
    public static IReadOnlyList<GoveeDeviceScene> ParseDeviceScenes(string json, GoveeDeviceSceneKind kind)
    {
        using var document = ParseJsonDocument(json);
        var root = document.RootElement;
        ThrowIfJsonError(root);

        var payload = Property(root, "payload") ?? Property(root, "data");
        if (payload is not { ValueKind: JsonValueKind.Object } payloadObj)
        {
            return [];
        }

        var capabilities = Property(payloadObj, "capabilities");
        if (capabilities is not { ValueKind: JsonValueKind.Array } capArray)
        {
            return [];
        }

        var defaultInstance = kind == GoveeDeviceSceneKind.Diy
            ? GoveeDeviceScene.DiyInstance
            : GoveeDeviceScene.BuiltInInstance;
        var scenes = new List<GoveeDeviceScene>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cap in capArray.EnumerateArray())
        {
            if (cap.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var capType = (Text(cap, "type") ?? GoveeDeviceScene.DynamicSceneCapabilityType).Trim();
            var instance = (Text(cap, "instance") ?? defaultInstance).Trim();
            if (kind == GoveeDeviceSceneKind.Diy
                && !instance.Contains("diy", StringComparison.OrdinalIgnoreCase)
                && !capType.Contains("diy", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(capType, GoveeDeviceScene.DynamicSceneCapabilityType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Property(cap, "parameters") is not { ValueKind: JsonValueKind.Object } parameters
                || Property(parameters, "options") is not { ValueKind: JsonValueKind.Array } options)
            {
                continue;
            }

            foreach (var option in options.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = (Text(option, "name") ?? string.Empty).Trim();
                if (name.Length == 0 || Property(option, "value") is not { } valueElem)
                {
                    continue;
                }

                int id;
                int? paramId = null;
                if (valueElem.ValueKind == JsonValueKind.Object)
                {
                    if (Number(valueElem, "id") is not int parsedId)
                    {
                        continue;
                    }

                    id = parsedId;
                    paramId = Number(valueElem, "paramId");
                }
                else if (valueElem.ValueKind == JsonValueKind.Number && valueElem.TryGetInt32(out var numId))
                {
                    id = numId;
                }
                else if (valueElem.ValueKind == JsonValueKind.String
                    && int.TryParse(valueElem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var strId))
                {
                    id = strId;
                }
                else
                {
                    continue;
                }

                var rawCategory = (Text(option, "category") ?? Text(option, "group") ?? string.Empty).Trim();
                var category = rawCategory.Length > 0 ? rawCategory : GoveeDeviceScene.InferCategory(name, kind);
                var scene = new GoveeDeviceScene
                {
                    Id = id,
                    ParamId = paramId,
                    Name = name,
                    Kind = kind,
                    Category = category,
                    CapabilityType = capType.Length > 0 ? capType : GoveeDeviceScene.DynamicSceneCapabilityType,
                    Instance = instance.Length > 0 ? instance : defaultInstance,
                };

                if (seenKeys.Add(scene.Key))
                {
                    scenes.Add(scene);
                }
            }
        }

        return scenes;
    }

    /// <summary>Validates a <c>/router/api/v1/device/control</c> JSON reply and throws on OpenAPI error codes.</summary>
    public static void ParseControlResponse(string json)
    {
        using var document = ParseJsonDocument(json);
        ThrowIfJsonError(document.RootElement);
    }

    private static string ValidateApiKeyFormat(string apiKey)
    {
        apiKey = (apiKey ?? string.Empty).Trim();
        if (apiKey.Length == 0)
        {
            throw new GoveeCloudException("Paste your Govee API key first.", errorKind: GoveeCloudErrorKind.InvalidKey);
        }

        if (apiKey.Any(c => char.IsControl(c) || c > '~'))
        {
            throw new GoveeCloudException(BadKey, errorKind: GoveeCloudErrorKind.InvalidKey);
        }

        return apiKey;
    }

    private static JsonDocument ParseJsonDocument(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new GoveeCloudException("Govee's reply couldn't be read.", ex, GoveeCloudErrorKind.InvalidResponse);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new GoveeCloudException("Govee's reply couldn't be read.", errorKind: GoveeCloudErrorKind.InvalidResponse);
        }

        return document;
    }

    private static void ThrowIfJsonError(JsonElement root)
    {
        if (Number(root, "code") is int code && code != 200)
        {
            throw code switch
            {
                401 or 403 => new GoveeCloudException(BadKey, canFallback: false, GoveeCloudErrorKind.Unauthorized),
                429 => new GoveeCloudException(RateLimited, canFallback: false, GoveeCloudErrorKind.RateLimited),
                _ => new GoveeCloudException(
                    $"Govee said: {Text(root, "message") ?? Text(root, "msg") ?? code.ToString(CultureInfo.InvariantCulture)}.",
                    canFallback: false,
                    code >= 500 ? GoveeCloudErrorKind.Server : GoveeCloudErrorKind.InvalidResponse),
            };
        }
    }

    private async Task<string> PostJsonAsync(Uri uri, string apiKey, string jsonBody, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.TryAddWithoutValidation("Govee-API-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
        return await SendAndReadBodyAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SendAndReadBodyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new GoveeCloudException($"Couldn't reach Govee ({ex.Message}). Check that this PC is online.", ex, GoveeCloudErrorKind.Network);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GoveeCloudException("Govee didn't answer in time. Try again in a moment.", ex, GoveeCloudErrorKind.Timeout);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new GoveeCloudException(BadKey, canFallback: false, GoveeCloudErrorKind.Unauthorized);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new GoveeCloudException(RateLimited, canFallback: false, GoveeCloudErrorKind.RateLimited);
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var canFallback = statusCode is >= 500 and < 600
                    || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
                throw new GoveeCloudException(
                    $"Govee answered {statusCode} {response.ReasonPhrase}. Try again later.",
                    canFallback,
                    statusCode >= 500 ? GoveeCloudErrorKind.Server : GoveeCloudErrorKind.InvalidResponse);
            }

            try
            {
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new GoveeCloudException($"Govee's reply was cut off ({ex.Message}). Try again.", ex, GoveeCloudErrorKind.Network);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GoveeCloudException("Govee didn't answer in time. Try again in a moment.", ex, GoveeCloudErrorKind.Timeout);
            }
        }
    }

    /// <summary>Reads the device list from either API's reply. Lights without a name are left out.</summary>
    public static IReadOnlyList<GoveeName> Parse(string json)
    {
        using var document = ParseJsonDocument(json);
        var root = document.RootElement;
        ThrowIfJsonError(root);

        // The current API puts the list in "data"; the original one in "data.devices".
        var list = Property(root, "data") is { } data
            ? data.ValueKind == JsonValueKind.Array ? data : Property(data, "devices")
            : null;
        if (list is not { ValueKind: JsonValueKind.Array } devices)
        {
            throw new GoveeCloudException("Govee's reply had no list of lights.", errorKind: GoveeCloudErrorKind.InvalidResponse);
        }

        var names = new List<GoveeName>();
        foreach (var item in devices.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = (Text(item, "deviceName") ?? Text(item, "name") ?? string.Empty).Trim();
            var id = (Text(item, "device") ?? string.Empty).Trim();
            var sku = (Text(item, "sku") ?? Text(item, "model") ?? string.Empty).Trim().ToUpperInvariant();
            if (name.Length > 0 && (id.Length > 0 || sku.Length > 0))
            {
                names.Add(new GoveeName { DeviceId = id, Sku = sku, Name = name });
            }
        }

        return names;
    }

    private async Task<IReadOnlyList<GoveeName>> FetchAsync(Uri uri, string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Govee-API-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var body = await SendAndReadBodyAsync(request, cancellationToken).ConfigureAwait(false);
        return Parse(body);
    }

    /// <summary>A property by name, ignoring case (Govee's two APIs don't spell their fields alike).</summary>
    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string? Text(JsonElement element, string name) => Property(element, name) is { } value
        ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        }
        : null;

    private static int? Number(JsonElement element, string name) => Property(element, name) is { } value
        ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number
        : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number
        : null
        : null;
}

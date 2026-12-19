using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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

/// <summary>Why the names couldn't be fetched, worded for people.</summary>
public sealed class GoveeCloudException(string message, Exception? inner = null) : Exception(message, inner)
{
    internal GoveeCloudException(string message, bool canFallback) : this(message)
    {
        CanFallback = canFallback;
    }

    internal bool CanFallback { get; init; }
}

/// <summary>
/// Reads the lights on a Govee account, with the names they were given in the Govee Home app, through Govee's developer
/// API. That needs an API key, which Govee emails on request (Govee Home app: Profile, Settings, Apply for API Key).
/// Sparkie only uses it to read names: colours never go through the cloud. Govee lists lights that connect to Wi-Fi;
/// lights that only have Bluetooth may be missing.
/// </summary>
public sealed class GoveeCloudClient(HttpClient http)
{
    /// <summary>The current API, which lists the most models.</summary>
    public static readonly Uri DevicesUri = new("https://openapi.api.govee.com/router/api/v1/user/devices");

    /// <summary>The original API, tried when the current one fails.</summary>
    public static readonly Uri LegacyDevicesUri = new("https://developer-api.govee.com/v1/devices");

    private const string BadKey = "Govee didn't accept that API key. Copy it again from Govee's email, all of it.";

    private const string RateLimited = "Govee is limiting requests from this key right now. Try again in a minute.";

    public async Task<IReadOnlyList<GoveeName>> GetNamesAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        apiKey = (apiKey ?? string.Empty).Trim();
        if (apiKey.Length == 0)
        {
            throw new GoveeCloudException("Paste your Govee API key first.");
        }

        if (apiKey.Any(c => char.IsControl(c) || c > '~'))
        {
            throw new GoveeCloudException(BadKey);
        }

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

    /// <summary>Reads the device list from either API's reply. Lights without a name are left out.</summary>
    public static IReadOnlyList<GoveeName> Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new GoveeCloudException("Govee's reply couldn't be read.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new GoveeCloudException("Govee's reply couldn't be read.");
            }

            // Errors can also arrive as a successful reply with an error code inside.
            if (Number(root, "code") is int code && code != 200)
            {
                throw code switch
                {
                    401 or 403 => new GoveeCloudException(BadKey, canFallback: false),
                    429 => new GoveeCloudException(RateLimited, canFallback: false),
                    _ => new GoveeCloudException($"Govee said: {Text(root, "message") ?? Text(root, "msg") ?? code.ToString(CultureInfo.InvariantCulture)}."),
                };
            }

            // The current API puts the list in "data"; the original one in "data.devices".
            var list = Property(root, "data") is { } data
                ? data.ValueKind == JsonValueKind.Array ? data : Property(data, "devices")
                : null;
            if (list is not { ValueKind: JsonValueKind.Array } devices)
            {
                throw new GoveeCloudException("Govee's reply had no list of lights.");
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
    }

    private async Task<IReadOnlyList<GoveeName>> FetchAsync(Uri uri, string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Govee-API-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new GoveeCloudException($"Couldn't reach Govee ({ex.Message}). Check that this PC is online.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GoveeCloudException("Govee didn't answer in time. Try again in a moment.", ex);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new GoveeCloudException(BadKey, canFallback: false);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new GoveeCloudException(RateLimited, canFallback: false);
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var canFallback = statusCode is >= 500 and < 600
                    || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
                throw new GoveeCloudException($"Govee answered {statusCode} {response.ReasonPhrase}. Try again later.")
                {
                    CanFallback = canFallback,
                };
            }

            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new GoveeCloudException($"Govee's reply was cut off ({ex.Message}). Try again.", ex);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GoveeCloudException("Govee didn't answer in time. Try again in a moment.", ex);
            }

            return Parse(body);
        }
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

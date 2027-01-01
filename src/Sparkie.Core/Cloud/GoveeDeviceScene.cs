using System.Globalization;
using System.Text.Json.Serialization;

namespace Sparkie.Core.Cloud;

/// <summary>Whether a native Govee device scene is a built-in firmware preset or a user-saved DIY mode.</summary>
public enum GoveeDeviceSceneKind
{
    BuiltIn,
    Diy,
}

/// <summary>High-level classification of Govee cloud failures for UI recovery actions.</summary>
public enum GoveeCloudErrorKind
{
    None,
    InvalidKey,
    Unauthorized,
    RateLimited,
    Network,
    Timeout,
    Server,
    InvalidResponse,
}

/// <summary>A native Govee firmware scene or saved DIY mode returned by Govee OpenAPI v2.</summary>
public sealed class GoveeDeviceScene
{
    public const string DynamicSceneCapabilityType = "devices.capabilities.dynamic_scene";
    public const string BuiltInInstance = "lightScene";
    public const string DiyInstance = "diyScene";

    /// <summary>Numeric scene identifier from Govee OpenAPI v2.</summary>
    public int Id { get; set; }

    /// <summary>Optional parameter identifier paired with <see cref="Id"/> for built-in scenes.</summary>
    public int? ParamId { get; set; }

    /// <summary>Display name returned by Govee (e.g. "Sunset Glow" or "My Gaming DIY").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether this scene is a built-in firmware scene or a saved DIY mode.</summary>
    public GoveeDeviceSceneKind Kind { get; set; } = GoveeDeviceSceneKind.BuiltIn;

    /// <summary>Category label used for UI filtering (e.g. Nature, Mood, Festival, Life).</summary>
    public string Category { get; set; } = "Mood";

    /// <summary>OpenAPI capability type (defaults to <see cref="DynamicSceneCapabilityType"/>).</summary>
    public string CapabilityType { get; set; } = DynamicSceneCapabilityType;

    /// <summary>OpenAPI capability instance (<see cref="BuiltInInstance"/> or <see cref="DiyInstance"/>).</summary>
    public string Instance { get; set; } = BuiltInInstance;

    /// <summary>Stable key identifying this scene variant.</summary>
    [JsonIgnore]
    public string Key => Kind == GoveeDeviceSceneKind.Diy
        ? $"diy:{Id.ToString(CultureInfo.InvariantCulture)}"
        : ParamId is int paramId
            ? $"builtin:{Id.ToString(CultureInfo.InvariantCulture)}:{paramId.ToString(CultureInfo.InvariantCulture)}"
            : $"builtin:{Id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Key used to intersect equivalent scenes across different Govee models in a room.</summary>
    [JsonIgnore]
    public string MatchKey => $"{Kind}:{(Name ?? string.Empty).Trim().ToUpperInvariant()}";

    public GoveeDeviceScene Clone() => (GoveeDeviceScene)MemberwiseClone();

    /// <summary>Infers a UI category when Govee's OpenAPI payload does not provide an explicit category name.</summary>
    public static string InferCategory(string? name, GoveeDeviceSceneKind kind)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return kind == GoveeDeviceSceneKind.Diy ? "Life" : "Mood";
        }

        var lower = name.ToLowerInvariant();
        if (ContainsAny(lower, "sunset", "sunrise", "aurora", "ocean", "sea", "wave", "forest", "breeze", "rain", "snow", "sky", "star", "moon", "cloud", "mountain", "river", "spring", "summer", "autumn", "winter", "nature", "rainbow", "flower", "leaf", "meadow", "sun", "glacier", "desert"))
        {
            return "Nature";
        }

        if (ContainsAny(lower, "christmas", "halloween", "party", "festival", "holiday", "new year", "valentine", "easter", "disco", "neon", "carnival", "firework", "celebrat", "birthday", "thanksgiving", "diwali", "hanukkah", "lunar"))
        {
            return "Festival";
        }

        if (ContainsAny(lower, "study", "work", "read", "sleep", "wake", "morning", "night", "movie", "game", "gaming", "focus", "dinner", "coffee", "yoga", "meditat", "workout", "kitchen", "desk", "life"))
        {
            return "Life";
        }

        return "Mood";
    }

    private static bool ContainsAny(string text, params ReadOnlySpan<string> keywords)
    {
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

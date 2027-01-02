using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sparkie.Core.Color;

/// <summary>
/// How each screen zone extracts its colour from the pixels inside it.
/// Member names are saved in the settings file, so never rename them.
/// </summary>
[JsonConverter(typeof(TolerantColorExtractionModeConverter))]
public enum ColorExtractionMode
{
    /// <summary>True linear-light average of the zone (UI label: "Natural").</summary>
    Faithful = 0,

    /// <summary>Blends the zone average with the temporally locked dominant hue (UI label: "Balanced").</summary>
    Balanced = 1,

    /// <summary>Strongly locks onto the boldest scene accent hue without muddy mixing (UI label: "Vivid").</summary>
    Vivid = 2,
}

/// <summary>
/// Tolerant JSON converter for <see cref="ColorExtractionMode"/> so unknown future enum strings
/// or out-of-range numbers fall back safely to <see cref="ColorExtractionMode.Faithful"/> instead
/// of failing config deserialization.
/// </summary>
internal sealed class TolerantColorExtractionModeConverter : JsonConverter<ColorExtractionMode>
{
    public override ColorExtractionMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            if (!string.IsNullOrWhiteSpace(text) &&
                Enum.TryParse<ColorExtractionMode>(text, ignoreCase: true, out var parsed) &&
                Enum.IsDefined(parsed))
            {
                return parsed;
            }

            return ColorExtractionMode.Faithful;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
        {
            var cast = (ColorExtractionMode)value;
            return Enum.IsDefined(cast) ? cast : ColorExtractionMode.Faithful;
        }

        return ColorExtractionMode.Faithful;
    }

    public override void Write(Utf8JsonWriter writer, ColorExtractionMode value, JsonSerializerOptions options)
    {
        var safe = Enum.IsDefined(value) ? value : ColorExtractionMode.Faithful;
        writer.WriteStringValue(safe.ToString());
    }
}

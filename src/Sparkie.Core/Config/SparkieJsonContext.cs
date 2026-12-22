using System.Text.Json;
using System.Text.Json.Serialization;
using Sparkie.Core.Updates;

namespace Sparkie.Core.Config;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(UpdateTicket))]
[JsonSerializable(typeof(UpdateOutcome))]
internal sealed partial class SparkieJsonContext : JsonSerializerContext;

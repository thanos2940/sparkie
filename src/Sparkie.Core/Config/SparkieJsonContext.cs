using System.Text.Json;
using System.Text.Json.Serialization;
using Sparkie.Core.Cloud;
using Sparkie.Core.Devices;
using Sparkie.Core.Updates;

namespace Sparkie.Core.Config;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(GoveeSceneCacheDocument))]
[JsonSerializable(typeof(UpdateTicket))]
[JsonSerializable(typeof(UpdateOutcome))]
[JsonSerializable(typeof(List<ModelCatalog.ModelEntryDto>))]
internal sealed partial class SparkieJsonContext : JsonSerializerContext;

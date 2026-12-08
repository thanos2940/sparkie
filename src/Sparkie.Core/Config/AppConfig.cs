using System.Text.Json;
using System.Text.Json.Serialization;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.Core.Config;

public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;

    public CaptureSettings Capture { get; set; } = new();

    public ColorSettings Color { get; set; } = new();

    public List<DeviceConfig> Devices { get; set; } = [];

    /// <summary>Extra addresses to send discovery to directly (lights on another subnet or VLAN).</summary>
    public List<string> ExtraLanAddresses { get; set; } = [];

    public bool StartSyncOnLaunch { get; set; }

    public bool StartMinimized { get; set; }

    public bool MinimizeToTray { get; set; } = true;

    /// <summary>
    /// Names from the Govee Home app, as last read with an API key (the key itself is never saved). They name lights
    /// as they are found.
    /// </summary>
    public List<GoveeName> GoveeNames { get; set; } = [];

    public AppConfig Clone() => ConfigStore.Deserialize(ConfigStore.Serialize(this));
}

public static class ConfigStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sparkie");

    public static string DefaultPath => Path.Combine(DefaultDirectory, "config.json");

    public static string Serialize(AppConfig config) => JsonSerializer.Serialize(config, JsonOptions);

    public static AppConfig Deserialize(string json) => JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();

    /// <summary>Loads the config; a corrupt file is set aside (config.json.broken) and defaults are returned.</summary>
    public static AppConfig Load(string path, out string? problem)
    {
        problem = null;
        if (!File.Exists(path))
        {
            return new AppConfig();
        }

        try
        {
            var config = Deserialize(File.ReadAllText(path));
            Normalize(config);
            return config;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var broken = path + ".broken";
            try
            {
                File.Copy(path, broken, overwrite: true);
            }
            catch (IOException)
            {
            }

            problem = $"Settings file was unreadable ({ex.Message}); started with defaults. The old file was saved as {broken}.";
            return new AppConfig();
        }
    }

    /// <summary>Atomic save: write to a temp file, then replace.</summary>
    public static void Save(AppConfig config, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Serialize(config));
        File.Move(temp, path, overwrite: true);
    }

    private static void Normalize(AppConfig config)
    {
        config.Capture ??= new CaptureSettings();
        config.Color ??= new ColorSettings();
        config.Devices ??= [];
        config.ExtraLanAddresses ??= [];
        config.GoveeNames ??= [];
        config.GoveeNames.RemoveAll(n => n is null || string.IsNullOrWhiteSpace(n.Name));
        foreach (var device in config.Devices)
        {
            device.Runs ??= [];
            device.Groups ??= [];
            device.Address ??= string.Empty;
            device.LanDeviceId ??= string.Empty;
            device.SegmentCount = Math.Clamp(device.SegmentCount, 1, Protocol.GoveeRazer.MaxColors);
            if (string.IsNullOrWhiteSpace(device.Id))
            {
                device.Id = Guid.NewGuid().ToString("N");
            }
        }
    }
}

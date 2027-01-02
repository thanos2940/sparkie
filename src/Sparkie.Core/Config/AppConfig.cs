using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;

namespace Sparkie.Core.Config;

public enum ConfigDirectorySource
{
    Default,
    PortableMarker,
    SiblingConfig,
    CommandLine,
}

public sealed record ConfigDirectoryResolution(
    string Directory,
    ConfigDirectorySource Source,
    string? Warning = null)
{
    public bool IsPortable => Source is ConfigDirectorySource.PortableMarker or ConfigDirectorySource.SiblingConfig;

    public bool IsCustom => Source != ConfigDirectorySource.Default;

    public string ConfigPath => Path.Combine(Directory, ConfigStore.ConfigFileName);

    public string LogPath => Path.Combine(Directory, ConfigStore.LogFileName);
}

public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;

    public CaptureSettings Capture { get; set; } = new();

    public ColorSettings Color { get; set; } = new();

    public LightingSettings Lighting { get; set; } = new();

    public List<DeviceConfig> Devices { get; set; } = [];

    /// <summary>Extra addresses to send discovery to directly (lights on another subnet or VLAN).</summary>
    public List<string> ExtraLanAddresses { get; set; } = [];

    public bool StartSyncOnLaunch { get; set; }

    public bool StartMinimized { get; set; }

    public bool MinimizeToTray { get; set; } = true;

    public bool CheckForUpdatesOnLaunch { get; set; } = true;

    /// <summary>
    /// Names from the Govee Home app, as last read with an API key (the key itself is never saved). They name lights
    /// as they are found.
    /// </summary>
    public List<GoveeName> GoveeNames { get; set; } = [];

    public AppConfig Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Capture = Capture.Clone(),
        Color = Color.Clone(),
        Lighting = Lighting.Clone(),
        Devices = Devices.ConvertAll(static d => d.Clone()),
        ExtraLanAddresses = [.. ExtraLanAddresses],
        StartSyncOnLaunch = StartSyncOnLaunch,
        StartMinimized = StartMinimized,
        MinimizeToTray = MinimizeToTray,
        CheckForUpdatesOnLaunch = CheckForUpdatesOnLaunch,
        GoveeNames = GoveeNames.ConvertAll(static n => n.Clone()),
    };
}

public static class ConfigStore
{
    public const string ConfigFileName = "config.json";
    public const string LogFileName = "sparkie.log";
    public const string PortableMarkerFileName = "sparkie.portable";
    public const string ConfigDirArgument = "--config-dir";

    private static readonly HashSet<string> RecognizedRootProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "schemaVersion",
        "capture",
        "color",
        "lighting",
        "devices",
        "extraLanAddresses",
        "startSyncOnLaunch",
        "startMinimized",
        "minimizeToTray",
        "checkForUpdatesOnLaunch",
        "goveeNames",
    };

    public static readonly JsonSerializerOptions JsonOptions = SparkieJsonContext.Default.Options;

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sparkie");

    public static string DefaultPath => Path.Combine(DefaultDirectory, ConfigFileName);

    /// <summary>
    /// Resolves the active config directory in priority order:
    /// 1. <c>--config-dir &lt;path&gt;</c> (absolute path),
    /// 2. portable mode when <c>sparkie.portable</c> or <c>config.json</c> exists beside the executable,
    /// 3. <see cref="DefaultDirectory"/>.
    /// Invalid CLI arguments or read-only portable folders fall back to <see cref="DefaultDirectory"/> with a warning.
    /// </summary>
    public static ConfigDirectoryResolution ResolveDirectory(
        IReadOnlyList<string>? args = null,
        string? processPath = null,
        string? defaultDirectory = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? canWriteDirectory = null)
    {
        var fallback = string.IsNullOrWhiteSpace(defaultDirectory) ? DefaultDirectory : defaultDirectory;
        var exists = fileExists ?? File.Exists;
        var isWritable = canWriteDirectory ?? CanWriteToDirectory;

        if (TryFindConfigDirArgument(args, out var cliValue))
        {
            if (string.IsNullOrWhiteSpace(cliValue))
            {
                return new ConfigDirectoryResolution(
                    fallback,
                    ConfigDirectorySource.Default,
                    $"Ignored {ConfigDirArgument} because no folder path was provided; using {fallback}.");
            }

            if (!Path.IsPathFullyQualified(cliValue))
            {
                return new ConfigDirectoryResolution(
                    fallback,
                    ConfigDirectorySource.Default,
                    $"Ignored {ConfigDirArgument} '{cliValue}' because it must be a full path; using {fallback}.");
            }

            try
            {
                var fullPath = Path.GetFullPath(cliValue);
                return new ConfigDirectoryResolution(fullPath, ConfigDirectorySource.CommandLine);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new ConfigDirectoryResolution(
                    fallback,
                    ConfigDirectorySource.Default,
                    $"Ignored {ConfigDirArgument} '{cliValue}' ({ex.Message}); using {fallback}.");
            }
        }

        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var exeDir = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                ConfigDirectorySource? portableSource = null;
                if (exists(Path.Combine(exeDir, PortableMarkerFileName)))
                {
                    portableSource = ConfigDirectorySource.PortableMarker;
                }
                else if (exists(Path.Combine(exeDir, ConfigFileName)))
                {
                    portableSource = ConfigDirectorySource.SiblingConfig;
                }

                if (portableSource is { } source)
                {
                    if (!isWritable(exeDir))
                    {
                        return new ConfigDirectoryResolution(
                            fallback,
                            ConfigDirectorySource.Default,
                            $"Portable settings folder '{exeDir}' is not writable; using {fallback} instead.");
                    }

                    return new ConfigDirectoryResolution(exeDir, source);
                }
            }
        }

        return new ConfigDirectoryResolution(fallback, ConfigDirectorySource.Default);
    }

    private static bool TryFindConfigDirArgument(IReadOnlyList<string>? args, out string? value)
    {
        value = null;
        if (args is null || args.Count == 0)
        {
            return false;
        }

        const string equalsPrefix = ConfigDirArgument + "=";
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.IsNullOrEmpty(arg))
            {
                continue;
            }

            if (string.Equals(arg, ConfigDirArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Count && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-'))
                {
                    value = args[i + 1].Trim();
                }
                else
                {
                    value = null;
                }

                return true;
            }

            if (arg.StartsWith(equalsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var inline = arg[equalsPrefix.Length..].Trim();
                value = inline.Length > 0 ? inline : null;
                return true;
            }
        }

        return false;
    }

    private static bool CanWriteToDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            var probePath = Path.Combine(directory, $".sparkie-write-probe-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public static string Serialize(AppConfig config) => JsonSerializer.Serialize(config, SparkieJsonContext.Default.AppConfig);

    public static AppConfig Deserialize(string json) => JsonSerializer.Deserialize(json, SparkieJsonContext.Default.AppConfig) ?? new AppConfig();

    /// <summary>
    /// Strictly validates and deserializes a settings JSON file for import without mutating any file on disk.
    /// Rejects missing, unreadable, empty, corrupt, non-object, or unrecognized JSON files.
    /// </summary>
    public static bool TryLoadForImport(
        string path,
        [NotNullWhen(true)] out AppConfig? config,
        [NotNullWhen(false)] out string? error)
    {
        config = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "Settings file was not found.";
            return false;
        }

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Couldn't read settings file: {FileErrorText.Describe(ex)}";
            return false;
        }

        return TryParseForImport(json, out config, out error);
    }

    internal static bool TryParseForImport(
        string json,
        [NotNullWhen(true)] out AppConfig? config,
        [NotNullWhen(false)] out string? error)
    {
        config = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Settings file is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Settings file must contain a JSON object.";
                return false;
            }

            var hasRecognizedProperty = false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (RecognizedRootProperties.Contains(property.Name))
                {
                    hasRecognizedProperty = true;
                    break;
                }
            }

            if (!hasRecognizedProperty)
            {
                error = "Settings file does not appear to be a valid Sparkie configuration.";
                return false;
            }

            var parsed = JsonSerializer.Deserialize(json, SparkieJsonContext.Default.AppConfig);
            if (parsed is null)
            {
                error = "Settings file could not be parsed.";
                return false;
            }

            Normalize(parsed);
            config = parsed;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            error = $"Settings file is not valid JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>Loads the config; a corrupt file is set aside (config.json.broken) and defaults are returned.</summary>
    public static AppConfig Load(string path, out string? problem) =>
        Load(path, out problem, File.ReadAllText);

    internal static AppConfig Load(string path, out string? problem, Func<string, string> readAllText)
    {
        problem = null;
        if (!File.Exists(path))
        {
            return new AppConfig();
        }

        try
        {
            var config = Deserialize(readAllText(path));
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
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
            {
            }

            problem = $"Settings file was unreadable ({ex.Message}); started with defaults. The old file was saved as {broken}.";
            return new AppConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = $"Couldn't read settings from {path} ({ex.Message}); started with defaults without changing the existing file.";
            return new AppConfig();
        }
    }

    /// <summary>Atomic save: write and flush to a temp file, then replace.</summary>
    public static void Save(AppConfig config, string path) =>
        Save(config, path, static stream => stream.Flush(flushToDisk: true));

    internal static void Save(AppConfig config, string path, Action<FileStream> flushToDisk)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        var bytes = System.Text.Encoding.UTF8.GetBytes(Serialize(config));
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            flushToDisk(stream);
        }

        File.Move(temp, path, overwrite: true);
    }

    internal static void Normalize(AppConfig config)
    {
        config.Capture ??= new CaptureSettings();
        if (!Enum.IsDefined(config.Capture.Backend))
        {
            config.Capture.Backend = CaptureBackendKind.Auto;
        }

        if (config.Capture.DisplayBackend is { } displayBackend && !Enum.IsDefined(displayBackend))
        {
            config.Capture.DisplayBackend = null;
        }

        if (!Enum.IsDefined(config.Capture.TargetKind))
        {
            config.Capture.TargetKind = CaptureTargetKind.Display;
        }

        config.Capture.SampleWidth = Math.Clamp(config.Capture.SampleWidth, 16, 1024);
        config.Capture.TargetFps = Math.Clamp(config.Capture.TargetFps, 5, 120);

        config.Color ??= new ColorSettings();
        config.Color.Saturation = FiniteOr(config.Color.Saturation, 1.25, 0, 4);
        config.Color.Gamma = FiniteOr(config.Color.Gamma, 1.2, 0.1, 4);
        config.Color.Brightness = FiniteOr(config.Color.Brightness, 1.0, 0, 1);
        config.Color.SmoothingMs = FiniteOr(config.Color.SmoothingMs, 90, 0, 2000);
        config.Color.BlackThreshold = Math.Clamp(config.Color.BlackThreshold, 0, 255);
        config.Color.MinBrightness = float.IsFinite(config.Color.MinBrightness) ? Math.Clamp(config.Color.MinBrightness, 0f, 0.25f) : 0f;
        config.Color.RelativeBrightness = float.IsFinite(config.Color.RelativeBrightness) ? Math.Clamp(config.Color.RelativeBrightness, 0f, 1f) : 0f;
        config.Color.FastChangeThreshold = Math.Clamp(config.Color.FastChangeThreshold, 0, 255);
        config.Color.ChromaWeight = float.IsFinite(config.Color.ChromaWeight) ? Math.Clamp(config.Color.ChromaWeight, 0f, 1f) : 0.35f;
        config.Color.SpatialBlend = float.IsFinite(config.Color.SpatialBlend) ? Math.Clamp(config.Color.SpatialBlend, 0f, 1f) : 0.25f;
        config.Color.EdgeInset = float.IsFinite(config.Color.EdgeInset) ? Math.Clamp(config.Color.EdgeInset, 0f, 0.10f) : 0.02f;
        if (!Enum.IsDefined(config.Color.ExtractionMode))
        {
            config.Color.ExtractionMode = ColorExtractionMode.Faithful;
        }

        config.Color.SceneAdaptation = float.IsFinite(config.Color.SceneAdaptation) ? Math.Clamp(config.Color.SceneAdaptation, 0f, 1f) : 0f;
        config.Color.Vibrance = float.IsFinite(config.Color.Vibrance) ? Math.Clamp(config.Color.Vibrance, 0f, 1f) : 0f;
        config.Color.SceneCutBoost = float.IsFinite(config.Color.SceneCutBoost) ? Math.Clamp(config.Color.SceneCutBoost, 0f, 1f) : 0f;
        if (!Enum.IsDefined(config.Color.SyncMode))
        {
            config.Color.SyncMode = SyncMode.Part;
        }

        if (!Enum.IsDefined(config.Color.Transition))
        {
            config.Color.Transition = TransitionStyle.Responsive;
        }

        config.Color.BlendDeadband = float.IsFinite(config.Color.BlendDeadband)
            ? Math.Clamp(config.Color.BlendDeadband, 0f, ColorSettings.MaxBlendDeadband)
            : ColorSettings.DefaultBlendDeadband;

        SyncPresets.TryMigrateLegacyPreset(config.Color);

        config.Lighting ??= new LightingSettings();
        NormalizeLighting(config.Lighting);

        config.Devices ??= [];
        config.Devices.RemoveAll(d => d is null);
        config.ExtraLanAddresses ??= [];
        config.ExtraLanAddresses.RemoveAll(string.IsNullOrWhiteSpace);
        config.GoveeNames ??= [];
        config.GoveeNames.RemoveAll(n => n is null || string.IsNullOrWhiteSpace(n.Name));
        foreach (var device in config.Devices)
        {
            device.Runs ??= [];
            device.Runs.RemoveAll(r => r is null);
            device.Groups ??= [];
            device.Groups.RemoveAll(g => g is null);
            foreach (var group in device.Groups)
            {
                group.NormalizeMembers();
            }

            if (device.CustomLayout is { } custom)
            {
                custom.Normalize();
                if (custom.Nodes.Count == 0)
                {
                    device.CustomLayout = null;
                }
            }

            if (device.HasRoomTransform && RoomTransform.FromDevice(device) is { } roomTransform)
            {
                roomTransform.ApplyTo(device);
            }
            device.Name ??= "Govee light";
            device.Sku ??= string.Empty;
            device.Room = (device.Room ?? string.Empty).Trim();
            device.NormalizeAddresses();
            device.LanDeviceId ??= string.Empty;
            device.SegmentCount = Math.Clamp(device.SegmentCount, 1, Protocol.GoveeRazer.MaxColors);
            device.Calibration ??= new SegmentCalibration();
            if (!SegmentCalibration.IsValidBijection(device.Calibration.VisualToHardware, device.EffectiveSegmentCount))
            {
                device.Calibration.VisualToHardware = null;
            }

            var maxRegions = Math.Max(1, device.EffectiveSegmentCount);
            device.SegmentRegions ??= [];
            if (device.SegmentRegions.Count > 0)
            {
                var deduped = new Dictionary<int, SegmentRegionMapping>(device.SegmentRegions.Count);
                foreach (var mapping in device.SegmentRegions)
                {
                    if (mapping is null || mapping.SegmentIndex < 0 || mapping.SegmentIndex >= maxRegions)
                    {
                        continue;
                    }

                    mapping.Area = mapping.Area.Clamped();
                    deduped[mapping.SegmentIndex] = mapping;
                }

                device.SegmentRegions = deduped.Values.OrderBy(r => r.SegmentIndex).ToList();
            }

            device.ExcludedSegments ??= [];
            if (device.ExcludedSegments.Count > 0)
            {
                device.ExcludedSegments = device.ExcludedSegments
                    .Where(i => i >= 0 && i < maxRegions)
                    .Distinct()
                    .OrderBy(i => i)
                    .ToList();
            }

            device.MaxFps = Math.Clamp(device.MaxFps, 1, 120);
            device.BlePacketsPerSecond = Math.Clamp(device.BlePacketsPerSecond, 1, 200);
            device.RazerStartDelayMs = Math.Clamp(device.RazerStartDelayMs, 0, 5000);
            device.SyncDelayMs = Math.Clamp(device.SyncDelayMs, 0, DeviceConfig.MaxSyncDelayMs);
            device.Brightness = FiniteOr(device.Brightness, 1.0, 0, 1);
            device.RedGain = FiniteOr(device.RedGain, 1.0, 0, 2);
            device.GreenGain = FiniteOr(device.GreenGain, 1.0, 0, 2);
            device.BlueGain = FiniteOr(device.BlueGain, 1.0, 0, 2);
            device.ColorTemperatureK = Math.Clamp(device.ColorTemperatureK, 2000, 10000);
            device.Gamma = float.IsFinite(device.Gamma) ? Math.Clamp(device.Gamma, 0.5f, 3.0f) : 1.0f;
            device.RelativeBrightness = float.IsFinite(device.RelativeBrightness) ? Math.Clamp(device.RelativeBrightness, 0f, 1f) : 0f;
            if (device.LightingOverride is { } lightingOverride)
            {
                NormalizeLighting(lightingOverride);
            }

            if (string.IsNullOrWhiteSpace(device.Id))
            {
                device.Id = Guid.NewGuid().ToString("N");
            }
        }

        if (config.Devices.Count > 1)
        {
            var ordered = config.Devices
                .Select((device, index) => (device, index))
                .OrderBy(x => x.device.SortOrder)
                .ThenBy(x => x.index)
                .Select(x => x.device)
                .ToList();
            config.Devices.Clear();
            config.Devices.AddRange(ordered);
        }

        for (var i = 0; i < config.Devices.Count; i++)
        {
            config.Devices[i].SortOrder = i;
        }
    }

    private static void NormalizeLighting(LightingSettings lighting)
    {
        if (!Enum.IsDefined(lighting.Mode))
        {
            lighting.Mode = LightingMode.ScreenSync;
        }

        lighting.Brightness = FiniteOr(lighting.Brightness, 0.85, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
        if (lighting.SolidKelvin is int kelvin)
        {
            lighting.SolidKelvin = Math.Clamp(kelvin, LightingSettings.MinKelvin, LightingSettings.MaxKelvin);
        }

        lighting.SceneSpeed = FiniteOr(lighting.SceneSpeed, 1.0, LightingSettings.MinSceneSpeed, LightingSettings.MaxSceneSpeed);
        lighting.SceneId = LightingScenes.Find(lighting.SceneId).Id;
        lighting.SceneDirectionDegrees = NormalizeDegrees(lighting.SceneDirectionDegrees);
        lighting.GradientStops = LightingSettings.NormalizeGradientStops(lighting.GradientStops);
        lighting.GradientAngleDegrees = NormalizeDegrees(lighting.GradientAngleDegrees);
        lighting.HardwareMetric ??= new HardwareMetricSettings();
        lighting.HardwareMetric.Normalize();
        lighting.DeviceScene?.Normalize();
        lighting.SegmentPaint ??= new SegmentPaintSettings { BaseColor = lighting.SolidColor };
        lighting.SegmentPaint.Normalize();
        if (lighting.Mode == LightingMode.DeviceScene && lighting.DeviceScene is not { HasSelection: true })
        {
            // There is no scene to play, so the light would get nothing at all.
            lighting.Mode = LightingMode.ScreenSync;
        }
    }

    private static double FiniteOr(double value, double fallback, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static double NormalizeDegrees(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0.0;
        }

        var wrapped = degrees % 360.0;
        if (wrapped < 0.0)
        {
            wrapped += 360.0;
        }

        return wrapped >= 360.0 || wrapped == 0.0 ? 0.0 : wrapped;
    }
}

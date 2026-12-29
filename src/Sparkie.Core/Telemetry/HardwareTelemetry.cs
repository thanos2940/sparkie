using Sparkie.Core.Lighting;

namespace Sparkie.Core.Telemetry;

/// <summary>Health state of a single hardware telemetry metric.</summary>
public enum HardwareMetricHealth
{
    Live,
    WarmingUp,
    Stalled,
    Unavailable,
}

/// <summary>Immutable point-in-time snapshot of live system hardware metrics.</summary>
public sealed record HardwareTelemetrySnapshot(
    double? GpuTemperatureC,
    double? GpuLoadPercent,
    double? CpuLoadPercent,
    double? VramUsagePercent,
    double? RamUsagePercent,
    DateTimeOffset TimestampUtc,
    string? GpuTemperatureSource = null)
{
    /// <summary>Duration a supported sensor may return missing readings before entering the stalled fallback state.</summary>
    public static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(5);

    public static HardwareTelemetrySnapshot Unavailable { get; } = new(
        GpuTemperatureC: null,
        GpuLoadPercent: null,
        CpuLoadPercent: null,
        VramUsagePercent: null,
        RamUsagePercent: null,
        TimestampUtc: DateTimeOffset.MinValue,
        GpuTemperatureSource: null);

    public double? GetValue(HardwareMetricKind metric) =>
        metric switch
        {
            HardwareMetricKind.GpuTemperature => GpuTemperatureC,
            HardwareMetricKind.GpuLoad => GpuLoadPercent,
            HardwareMetricKind.CpuLoad => CpuLoadPercent,
            HardwareMetricKind.VramUsage => VramUsagePercent,
            HardwareMetricKind.RamUsage => RamUsagePercent,
            _ => null,
        };

    public bool HasValidValue(HardwareMetricKind metric) =>
        GetValue(metric) is double v && double.IsFinite(v);
}

/// <summary>
/// Platform-specific hardware telemetry provider polled asynchronously on a background timer.
/// Readers access <see cref="Current"/> without blocking.
/// </summary>
public interface IHardwareTelemetryProvider : IDisposable
{
    /// <summary>Latest immutable telemetry snapshot. Must be non-blocking and thread-safe.</summary>
    HardwareTelemetrySnapshot Current { get; }

    /// <summary>Raised on a background thread whenever a new telemetry snapshot is published.</summary>
    event Action<HardwareTelemetrySnapshot>? Updated;

    /// <summary>Returns true when this platform/hardware can supply readings for <paramref name="metric"/>.</summary>
    bool IsMetricSupported(HardwareMetricKind metric);

    /// <summary>Returns the current health state for <paramref name="metric"/>.</summary>
    HardwareMetricHealth GetMetricHealth(HardwareMetricKind metric);

    /// <summary>Optional brief user-facing reason explaining why <paramref name="metric"/> is unavailable.</summary>
    string? GetUnavailableReason(HardwareMetricKind metric);

    /// <summary>Disposes and re-initializes native sensor handles, then triggers an immediate poll.</summary>
    void Reprobe();
}

/// <summary>No-op telemetry provider used on non-Windows platforms and headless fallback builds.</summary>
public sealed class NullHardwareTelemetryProvider : IHardwareTelemetryProvider
{
    public static NullHardwareTelemetryProvider Instance { get; } = new();

    private NullHardwareTelemetryProvider()
    {
    }

    public HardwareTelemetrySnapshot Current => HardwareTelemetrySnapshot.Unavailable;

    public event Action<HardwareTelemetrySnapshot>? Updated
    {
        add { }
        remove { }
    }

    public bool IsMetricSupported(HardwareMetricKind metric) => false;

    public HardwareMetricHealth GetMetricHealth(HardwareMetricKind metric) => HardwareMetricHealth.Unavailable;

    public string? GetUnavailableReason(HardwareMetricKind metric) => "Hardware telemetry is only available on Windows.";

    public void Reprobe()
    {
    }

    public void Dispose()
    {
    }
}

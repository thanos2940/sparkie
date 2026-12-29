using Sparkie.Core.Lighting;

namespace Sparkie.Core.Telemetry;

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

    /// <summary>Optional brief user-facing reason explaining why <paramref name="metric"/> is unavailable.</summary>
    string? GetUnavailableReason(HardwareMetricKind metric);

    /// <summary>
    /// Acquires an active demand lease for hardware telemetry polling.
    /// Providers may defer native sensor initialization and pause background polling while no leases are held.
    /// Disposing the returned handle is idempotent.
    /// </summary>
    IDisposable AcquireLease() => NoOpTelemetryLease.Instance;
}

internal sealed class NoOpTelemetryLease : IDisposable
{
    public static NoOpTelemetryLease Instance { get; } = new();

    private NoOpTelemetryLease()
    {
    }

    public void Dispose()
    {
    }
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

    public string? GetUnavailableReason(HardwareMetricKind metric) => "Hardware telemetry is only available on Windows.";

    public IDisposable AcquireLease() => NoOpTelemetryLease.Instance;

    public void Dispose()
    {
    }
}

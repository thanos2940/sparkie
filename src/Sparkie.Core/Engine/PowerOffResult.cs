using Sparkie.Core.Devices;

namespace Sparkie.Core.Engine;

/// <summary>Structured outcome of a hardware power-off command for a single light.</summary>
public sealed record PowerOffResult(
    string DeviceId,
    string DeviceName,
    TransportKind Transport,
    bool Succeeded,
    bool TimedOut = false,
    string? ErrorMessage = null);

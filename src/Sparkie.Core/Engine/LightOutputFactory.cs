using System.Net;
using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;

namespace Sparkie.Core.Engine;

public sealed class LightOutputFactory(GoveeLanClient lan, IBluetoothPlatform? bluetooth, ILog log)
{
    private readonly BleConnectHistory _connectHistory = new();
    private readonly BleRateMemory _rateMemory = new();
    private readonly BleReconnectCoordinator _reconnectCoordinator = new();

    public GoveeLanClient Lan { get; } = lan;

    public IBluetoothPlatform? Bluetooth { get; } = bluetooth;

    /// <summary>
    /// Bluetooth lights connect one at a time. Windows handles parallel connection attempts poorly (they slow
    /// each other down or fail), so every Bluetooth output made here waits its turn.
    /// </summary>
    public SemaphoreSlim BluetoothConnectGate { get; } = new(1, 1);

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public ILightOutput Create(DeviceConfig device) => device.Transport switch
    {
        TransportKind.Lan => new LanLightOutput(device, Lan, log),
        _ when Bluetooth is null => new UnavailableOutput(device, "Bluetooth control needs the Windows build of Sparkie"),
        _ => new BleLightOutput(device, Bluetooth.Links, log, BluetoothConnectGate)
        {
            ConnectHistory = _connectHistory,
            RateMemory = _rateMemory,
            ReconnectCoordinator = _reconnectCoordinator,
            TimeProvider = TimeProvider,
        },
    };

    /// <summary>Sends a one-shot hardware power-off command to an idle light (outside an active sync session).</summary>
    public Task PowerOffAsync(DeviceConfig device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (string.IsNullOrWhiteSpace(device.Address))
        {
            return Task.CompletedTask;
        }

        return device.Transport switch
        {
            TransportKind.Lan => LanLightOutput.PowerOffDeviceAsync(device, Lan, ct),
            _ when Bluetooth is null => Task.CompletedTask,
            _ => BleLightOutput.PowerOffDeviceAsync(device, Bluetooth.Links, log, BluetoothConnectGate, ct, TimeProvider),
        };
    }

    /// <summary>
    /// Settings that need a new connection when they change. Everything else (colours, layout, segment count,
    /// frame and packet rates, gradient, start options) is passed to the running output with
    /// <see cref="ILightOutput.UpdateSettings"/>.
    /// </summary>
    public static string ConnectionKey(DeviceConfig d) => string.Join('|',
        d.Transport,
        d.Address.Trim().ToUpperInvariant(),
        d.LanMode,
        d.BleMode,
        d.BleEncryption);

    /// <summary>
    /// Normalized physical endpoint identifiers for a device, used to gate replacement startups only against
    /// pending stops targeting the same physical light.
    /// </summary>
    public static string[] EndpointKeys(DeviceConfig d)
    {
        if (d.Transport == TransportKind.Ble)
        {
            var normalized = BleAddress.Normalize(d.Address).ToUpperInvariant();
            return normalized.Length > 0 ? [$"ble:{normalized}"] : [];
        }

        var keys = new List<string>(2);
        var address = (d.Address ?? string.Empty).Trim();
        if (address.Length > 0)
        {
            var normalizedIp = IPAddress.TryParse(address, out var ip)
                ? ip.ToString()
                : address.ToUpperInvariant();
            keys.Add($"lan-ip:{normalizedIp}");
        }

        var lanDeviceId = (d.LanDeviceId ?? string.Empty).Trim();
        if (lanDeviceId.Length > 0)
        {
            keys.Add($"lan-id:{lanDeviceId.ToUpperInvariant()}");
        }

        return [.. keys];
    }
}

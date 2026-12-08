using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;

namespace Sparkie.Core.Engine;

public sealed class LightOutputFactory(GoveeLanClient lan, IBluetoothPlatform? bluetooth, ILog log)
{
    public GoveeLanClient Lan { get; } = lan;

    public IBluetoothPlatform? Bluetooth { get; } = bluetooth;

    /// <summary>
    /// Bluetooth lights connect one at a time. Windows handles parallel connection attempts poorly (they slow
    /// each other down or fail), so every Bluetooth output made here waits its turn.
    /// </summary>
    public SemaphoreSlim BluetoothConnectGate { get; } = new(1, 1);

    public ILightOutput Create(DeviceConfig device) => device.Transport switch
    {
        TransportKind.Lan => new LanLightOutput(device, Lan, log),
        _ when Bluetooth is null => new UnavailableOutput(device, "Bluetooth control needs the Windows build of Sparkie"),
        _ => new BleLightOutput(device, Bluetooth.Links, log, BluetoothConnectGate),
    };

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
}

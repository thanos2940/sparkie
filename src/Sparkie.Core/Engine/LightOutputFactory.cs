using Sparkie.Core.Ble;
using Sparkie.Core.Devices;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;

namespace Sparkie.Core.Engine;

public sealed class LightOutputFactory(GoveeLanClient lan, IBluetoothPlatform? bluetooth, ILog log)
{
    public GoveeLanClient Lan { get; } = lan;

    public IBluetoothPlatform? Bluetooth { get; } = bluetooth;

    public ILightOutput Create(DeviceConfig device) => device.Transport switch
    {
        TransportKind.Lan => new LanLightOutput(device, Lan, log),
        _ when Bluetooth is null => new UnavailableOutput(device, "Bluetooth control needs the Windows build of Sparkie"),
        _ => new BleLightOutput(device, Bluetooth.Links, log),
    };

    /// <summary>Settings that require reconnecting when they change. Colour and layout changes apply live.</summary>
    public static string ConnectionKey(DeviceConfig d) => string.Join('|',
        d.Transport,
        d.Address.Trim().ToUpperInvariant(),
        d.LanMode,
        d.BleMode,
        d.BleEncryption,
        d.EffectiveSegmentCount,
        d.RazerGradient,
        d.RazerStartDelayMs,
        d.TurnOnWhenSyncStarts,
        d.BlePacketsPerSecond,
        d.MaxFps);
}

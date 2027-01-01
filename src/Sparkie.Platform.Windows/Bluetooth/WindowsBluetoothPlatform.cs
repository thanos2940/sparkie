using System.Runtime.InteropServices;
using Sparkie.Core.Ble;
using Sparkie.Core.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Radios;

namespace Sparkie.Platform.Windows.Bluetooth;

public sealed class WindowsBluetoothPlatform(ILog log) : IBluetoothPlatform, IBleLinkFactory
{
    public IBleLinkFactory Links => this;

    public IBleLink Create(string address, bool highThroughput) => new WinRtBleLink(address, log, preferHighThroughput: highThroughput);

    public IBleLink CreateOneShot(string address, bool needsNotifications) =>
        new WinRtBleLink(address, log, preferHighThroughput: false, oneShot: true, needsNotifications: needsNotifications);

    public IBleScanner CreateScanner() => new WinRtBleScanner();

    public async Task<string?> CheckAvailabilityAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is null)
            {
                return "No Bluetooth adapter was found.";
            }

            if (!adapter.IsLowEnergySupported || !adapter.IsCentralRoleSupported)
            {
                return "This Bluetooth adapter doesn't support Bluetooth Low Energy.";
            }

            var radio = await adapter.GetRadioAsync();
            return radio?.State switch
            {
                RadioState.Off => "Bluetooth is turned off.",
                RadioState.Disabled => "Bluetooth is disabled.",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"Bluetooth is unavailable: {ex.Message}";
        }
    }
}

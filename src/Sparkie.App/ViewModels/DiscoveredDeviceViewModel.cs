using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Devices;

namespace Sparkie.App.ViewModels;

/// <summary>A light found on the network or over Bluetooth that can be added with one click.</summary>
public sealed class DiscoveredDeviceViewModel(TransportKind transport, string address, Action<DiscoveredDeviceViewModel> add) : ObservableObject
{
    private string? _sku;
    private string _name = string.Empty;
    private short? _rssi;
    private bool _isAdded;

    public TransportKind Transport { get; } = transport;

    public IRelayCommand AddCommand => field ??= new RelayCommand(() => add(this));

    public string Address
    {
        get => address;
        set
        {
            if (SetProperty(ref address, value))
            {
                OnPropertyChanged(nameof(Detail));
            }
        }
    }

    /// <summary>Govee device id of a Wi-Fi light (empty for Bluetooth).</summary>
    public string DeviceId { get; set; } = string.Empty;

    public bool LooksLikeGovee { get; set; } = true;

    public string? Sku
    {
        get => _sku;
        set
        {
            if (SetProperty(ref _sku, value))
            {
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(Detail));
            }
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                OnPropertyChanged(nameof(Title));
            }
        }
    }

    public short? Rssi
    {
        get => _rssi;
        set
        {
            if (SetProperty(ref _rssi, value))
            {
                OnPropertyChanged(nameof(Detail));
            }
        }
    }

    public bool IsAdded
    {
        get => _isAdded;
        set
        {
            if (SetProperty(ref _isAdded, value))
            {
                OnPropertyChanged(nameof(CanAdd));
            }
        }
    }

    public bool CanAdd => !IsAdded;

    public string TransportLabel => Transport == TransportKind.Lan ? "Wi-Fi" : "Bluetooth";

    public string Title => ModelCatalog.Find(Sku)?.Name is { } model
        ? model
        : !string.IsNullOrWhiteSpace(Name) ? Name : Sku ?? "Govee light";

    public string Detail
    {
        get
        {
            var parts = new List<string> { Address };
            if (!string.IsNullOrEmpty(Sku))
            {
                parts.Add(Sku);
            }

            if (Rssi is short rssi)
            {
                parts.Add($"{rssi} dBm");
            }

            return string.Join(" · ", parts);
        }
    }
}

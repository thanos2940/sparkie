using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Cloud;
using Sparkie.Core.Devices;

namespace Sparkie.App.ViewModels;

/// <summary>A light found on the network or over Bluetooth that can be added with one click.</summary>
public sealed partial class DiscoveredDeviceViewModel : ObservableObject
{
    private readonly Action<DiscoveredDeviceViewModel> _add;
    private string _deviceId = string.Empty;
    private string? _goveeName;
    private short? _rssi;
    private short? _sortRssi;

    public DiscoveredDeviceViewModel(TransportKind transport, string address, Action<DiscoveredDeviceViewModel> add)
    {
        Transport = transport;
        _add = add;
        Address = address;
        Name = string.Empty;
    }

    public TransportKind Transport { get; }

    [RelayCommand]
    private void Add() => _add(this);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail), nameof(Title))]
    public partial string Address { get; set; }

    /// <summary>Govee device id of a Wi-Fi light (empty for Bluetooth).</summary>
    public string DeviceId
    {
        get => _deviceId;
        set
        {
            if (SetProperty(ref _deviceId, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(Title));
            }
        }
    }

    /// <summary>The light's name in the Govee Home app, when Sparkie has read the names (see the Lights page).</summary>
    public string? GoveeName
    {
        get => _goveeName;
        set
        {
            if (SetProperty(ref _goveeName, string.IsNullOrWhiteSpace(value) ? null : value.Trim()))
            {
                OnPropertyChanged(nameof(BaseTitle));
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(Detail));
            }
        }
    }

    /// <summary>
    /// The last four characters of the Bluetooth address or Wi-Fi device id ("E14F", as in ihoment_H6008_E14F), which
    /// tell lights of one model apart.
    /// </summary>
    public string ShortId => GoveeNameMatcher.ShortId(Transport == TransportKind.Lan ? DeviceId : Address);

    /// <summary>Set when another light in the list would have the same title.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial bool ShowShortId { get; set; }

    public bool LooksLikeGovee { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BaseTitle), nameof(Title), nameof(Detail))]
    public partial string? Sku { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BaseTitle), nameof(Title))]
    public partial string Name { get; set; }

    public short? Rssi
    {
        get => _rssi;
        set
        {
            if (value is not null && _sortRssi is null)
            {
                _sortRssi = value;
            }

            if (SetProperty(ref _rssi, value))
            {
                OnPropertyChanged(nameof(Detail));
            }
        }
    }

    /// <summary>First RSSI observed during discovery, used for stable sorting so live RSSI jitter never moves rows under the cursor.</summary>
    internal short? SortRssi => _sortRssi;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAdd))]
    public partial bool IsAdded { get; set; }

    public bool CanAdd => !IsAdded;

    public bool IsLan => Transport == TransportKind.Lan;

    public string TransportLabel => IsLan ? "Wi-Fi" : "Bluetooth";

    /// <summary>
    /// The name from the Govee Home app, else the model's name ("Smart LED Bulb"), else "Govee H617C" for models Sparkie
    /// doesn't know, rather than Bluetooth names like ihoment_H6008_E14F.
    /// </summary>
    public string BaseTitle => GoveeName ?? ModelCatalog.Find(Sku)?.Name
        ?? (!string.IsNullOrWhiteSpace(Sku) ? $"Govee {Sku}"
        : !string.IsNullOrWhiteSpace(Name) ? Name : "Govee light");

    /// <summary>The title, with the short id when another light in the list has the same one ("Smart LED Bulb (E14F)").</summary>
    public string Title => ShowShortId && ShortId.Length > 0 ? $"{BaseTitle} ({ShortId})" : BaseTitle;

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (GoveeName is not null && ModelCatalog.Find(Sku)?.Name is { } model)
            {
                parts.Add(model);
            }

            parts.Add(Address);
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

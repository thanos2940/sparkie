using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Sparkie.App.ViewModels;

/// <summary>A named room (or "Ungrouped") grouping lights in sort order with a one-click batch enable toggle.</summary>
public sealed partial class DeviceRoomGroupViewModel : ObservableObject
{
    public const string UngroupedName = "Ungrouped";

    private readonly Action<DeviceRoomGroupViewModel, bool> _setEnabled;

    public DeviceRoomGroupViewModel(
        string key,
        string name,
        bool isUngrouped,
        IEnumerable<DeviceViewModel> devices,
        Action<DeviceRoomGroupViewModel, bool> setEnabled)
    {
        Key = key;
        Name = name;
        IsUngrouped = isUngrouped;
        _setEnabled = setEnabled;
        Devices = new ObservableCollection<DeviceViewModel>(devices);
    }

    /// <summary>Normalized room key (trimmed room name, or empty string for ungrouped).</summary>
    public string Key { get; }

    /// <summary>Display header text for this room.</summary>
    public string Name { get; }

    public bool IsUngrouped { get; }

    public ObservableCollection<DeviceViewModel> Devices { get; }

    public int EnabledCount => Devices.Count(d => d.Enabled);

    public int TotalCount => Devices.Count;

    /// <summary>
    /// True when every light in the room is enabled. Clicking the toggle turns all lights off when all are on,
    /// or turns all lights on when any light is off.
    /// </summary>
    public bool IsAllEnabled
    {
        get => Devices.Count > 0 && Devices.All(d => d.Enabled);
        set
        {
            if (IsAllEnabled != value)
            {
                _setEnabled(this, value);
            }
        }
    }

    public bool AnyEnabled => Devices.Any(d => d.Enabled);

    public bool IsPartiallyEnabled => AnyEnabled && !IsAllEnabled;

    public string CountSummary
    {
        get
        {
            var total = Devices.Count;
            var enabled = EnabledCount;
            if (total == 0)
            {
                return "0 lights";
            }

            return enabled == total
                ? (total == 1 ? "1 light" : $"{total} lights")
                : $"{enabled} of {total} on";
        }
    }

    public string CompactCount => $"{EnabledCount}/{Devices.Count}";

    public string ToggleToolTip => IsAllEnabled
        ? $"Turn off all lights in {Name}"
        : IsPartiallyEnabled
            ? $"{EnabledCount} of {TotalCount} lights on in {Name} — click to turn on all lights in {Name}"
            : $"Turn on all lights in {Name}";

    public string ToggleAutomationName => IsPartiallyEnabled
        ? $"Toggle all lights in {Name} ({EnabledCount} of {TotalCount} lights on, turns all on)"
        : $"Toggle all lights in {Name}";

    [RelayCommand]
    private void ToggleRoom() => _setEnabled(this, !IsAllEnabled);

    /// <summary>Re-evaluates group toggle state and counts after member enabled states change.</summary>
    public void RefreshState()
    {
        OnPropertyChanged(nameof(EnabledCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(IsAllEnabled));
        OnPropertyChanged(nameof(AnyEnabled));
        OnPropertyChanged(nameof(IsPartiallyEnabled));
        OnPropertyChanged(nameof(CountSummary));
        OnPropertyChanged(nameof(CompactCount));
        OnPropertyChanged(nameof(ToggleToolTip));
        OnPropertyChanged(nameof(ToggleAutomationName));
    }
}

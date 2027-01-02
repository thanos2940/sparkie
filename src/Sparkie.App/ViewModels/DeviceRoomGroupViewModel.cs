using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Sparkie.App.ViewModels;

/// <summary>A named room (or "Ungrouped") grouping lights in sort order with a one-click batch enable toggle and brightness slider.</summary>
public sealed partial class DeviceRoomGroupViewModel : ObservableObject
{
    public const string UngroupedName = "Ungrouped";

    private readonly Action<DeviceRoomGroupViewModel, bool> _setEnabled;
    private readonly Action<DeviceRoomGroupViewModel, double>? _setBrightness;
    private readonly Func<DeviceRoomGroupViewModel, Task>? _powerOff;
    private double _lastBrightnessPercent;

    public DeviceRoomGroupViewModel(
        string key,
        string name,
        bool isUngrouped,
        IEnumerable<DeviceViewModel> devices,
        Action<DeviceRoomGroupViewModel, bool> setEnabled,
        Action<DeviceRoomGroupViewModel, double>? setBrightness = null,
        bool isFiltered = false,
        int? totalRoomCount = null,
        Func<DeviceRoomGroupViewModel, Task>? powerOff = null)
    {
        Key = key;
        Name = name;
        IsUngrouped = isUngrouped;
        IsFiltered = isFiltered;
        _setEnabled = setEnabled;
        _setBrightness = setBrightness;
        _powerOff = powerOff;
        Devices = new ObservableCollection<DeviceViewModel>(devices);
        TotalRoomCount = Math.Max(totalRoomCount ?? Devices.Count, Devices.Count);
        _lastBrightnessPercent = BrightnessPercent;
    }

    /// <summary>Normalized room key (trimmed room name, or empty string for ungrouped).</summary>
    public string Key { get; }

    /// <summary>Display header text for this room.</summary>
    public string Name { get; }

    public bool IsUngrouped { get; }

    /// <summary>True when this group represents search-filtered lights rather than the full room.</summary>
    public bool IsFiltered { get; }

    /// <summary>Total number of lights in this room before search filtering.</summary>
    public int TotalRoomCount { get; }

    public ObservableCollection<DeviceViewModel> Devices { get; }

    public int EnabledCount => Devices.Count(d => d.Enabled);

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

    /// <summary>
    /// Rounded mean brightness (0–100) of enabled lights in this room, or all lights when none are enabled.
    /// Setting updates enabled lights in the room in one batch.
    /// </summary>
    public double BrightnessPercent
    {
        get
        {
            if (Devices.Count == 0)
            {
                return 0;
            }

            var sum = 0.0;
            var count = 0;
            foreach (var device in Devices)
            {
                if (device.Enabled)
                {
                    sum += device.BrightnessPercent;
                    count++;
                }
            }

            if (count == 0)
            {
                foreach (var device in Devices)
                {
                    sum += device.BrightnessPercent;
                }

                count = Devices.Count;
            }

            return Math.Round(sum / count);
        }
        set
        {
            if (!double.IsFinite(value) || _setBrightness is null)
            {
                return;
            }

            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(BrightnessPercent - clamped) > 1e-6)
            {
                _setBrightness(this, clamped);
            }
        }
    }

    public string BrightnessToolTip => IsFiltered
        ? $"Light cap for matching enabled lights in {Name}"
        : $"Light cap for enabled lights in {Name}";

    public string CountSummary
    {
        get
        {
            var total = Devices.Count;
            if (IsFiltered && TotalRoomCount > total)
            {
                return $"{total} of {TotalRoomCount} lights";
            }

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

    private string Scope => IsFiltered ? "matching" : "all";

    public string ToggleToolTip => IsAllEnabled
        ? $"Turn off {Scope} lights in {Name}"
        : IsPartiallyEnabled
            ? $"{EnabledCount} of {Devices.Count} {(IsFiltered ? "matching lights" : "lights")} on in {Name} — click to turn on {Scope} lights in {Name}"
            : $"Turn on {Scope} lights in {Name}";

    public string ToggleAutomationName => IsPartiallyEnabled
        ? $"Toggle {Scope} lights in {Name} ({EnabledCount} of {Devices.Count} lights on, turns {(IsFiltered ? "matching lights" : "all")} on)"
        : $"Toggle {Scope} lights in {Name}";

    public bool HasAddressedDevice => Devices.Any(d => d.HasValidAddress);

    public bool IsAnyPoweringOff => Devices.Any(d => d.IsPoweringOff);

    public bool IsPoweringOff => IsAnyPoweringOff;

    public bool CanPowerOffRoom => !IsAnyPoweringOff && Devices.Any(d => d.CanPowerOff);

    public string PowerOffToolTip => IsAnyPoweringOff
        ? $"Powering off {Scope} lights in {Name}…"
        : !HasAddressedDevice
            ? $"Add an address to power off {Scope} lights in {Name}"
            : $"Power off {Scope} lights in {Name}";

    /// <summary>Tooltip of the button itself, which also says why it can't be used when it's disabled.</summary>
    public string PowerOffHint => IsAnyPoweringOff || CanPowerOffRoom
        ? PowerOffToolTip
        : HasAddressedDevice
            ? $"Power off {Scope} lights in {Name} (available once Sparkie has finished starting or stopping)"
            : PowerOffToolTip;

    public string PowerOffAutomationName => $"Power off {Scope} lights in {Name}";

    [RelayCommand]
    private void ToggleRoom() => _setEnabled(this, !IsAllEnabled);

    [RelayCommand(CanExecute = nameof(CanPowerOffRoom))]
    private Task PowerOffRoomAsync() => CanPowerOffRoom ? (_powerOff?.Invoke(this) ?? Task.CompletedTask) : Task.CompletedTask;

    /// <summary>Re-evaluates only the room brightness, and only notifies when the shown value moved.</summary>
    internal void RefreshBrightness()
    {
        if (Math.Abs(BrightnessPercent - _lastBrightnessPercent) > 1e-6)
        {
            NotifyBrightness();
        }
    }

    private void NotifyBrightness()
    {
        _lastBrightnessPercent = BrightnessPercent;
        OnPropertyChanged(nameof(BrightnessPercent));
    }

    /// <summary>Re-evaluates group toggle state, brightness, power-off guards, and counts after member states change.</summary>
    public void RefreshState()
    {
        OnPropertyChanged(nameof(EnabledCount));
        OnPropertyChanged(nameof(IsAllEnabled));
        OnPropertyChanged(nameof(AnyEnabled));
        OnPropertyChanged(nameof(IsPartiallyEnabled));
        NotifyBrightness();
        OnPropertyChanged(nameof(CountSummary));
        OnPropertyChanged(nameof(CompactCount));
        OnPropertyChanged(nameof(ToggleToolTip));
        OnPropertyChanged(nameof(ToggleAutomationName));
        OnPropertyChanged(nameof(HasAddressedDevice));
        OnPropertyChanged(nameof(IsAnyPoweringOff));
        OnPropertyChanged(nameof(IsPoweringOff));
        OnPropertyChanged(nameof(CanPowerOffRoom));
        OnPropertyChanged(nameof(PowerOffToolTip));
        OnPropertyChanged(nameof(PowerOffHint));
        PowerOffRoomCommand.NotifyCanExecuteChanged();
    }
}

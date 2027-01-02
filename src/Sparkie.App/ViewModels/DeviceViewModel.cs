using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Ble;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Protocol;

namespace Sparkie.App.ViewModels;

/// <summary>One configured light: edits write straight through to its <see cref="DeviceConfig"/>.</summary>
public sealed partial class DeviceViewModel : ViewModelBase
{
    private static readonly LightingSettings DefaultLighting = new();
    private readonly Action<DeviceViewModel, DeviceChangeScope> _changed;
    private readonly Func<LightingSettings>? _getGlobalLighting;
    private readonly Func<DeviceViewModel, Task>? _powerOff;
    private readonly Func<DeviceViewModel, Task>? _wake;
    private readonly Func<bool>? _isGlobalBusy;
    private readonly Action<DeviceViewModel>? _pickDeviceScene;
    private bool _wasRunning;
    private string? _powerOffError;
    private DevicePhysicalLayout? _physicalLayout;
    private int[]? _visualToHardware;
    private int[]? _excludedSegments;
    private string _addressInput;

    public DeviceViewModel(
        DeviceConfig model,
        Action<DeviceViewModel> changed,
        Func<LightingSettings>? getGlobalLighting = null,
        Func<DeviceViewModel, Task>? powerOff = null,
        Func<bool>? isGlobalBusy = null,
        Func<DeviceViewModel, Task>? wake = null)
        : this(model, (device, _) => changed(device), getGlobalLighting, powerOff, isGlobalBusy, wake)
    {
    }

    public DeviceViewModel(
        DeviceConfig model,
        Action<DeviceViewModel, DeviceChangeScope> changed,
        Func<LightingSettings>? getGlobalLighting = null,
        Func<DeviceViewModel, Task>? powerOff = null,
        Func<bool>? isGlobalBusy = null,
        Func<DeviceViewModel, Task>? wake = null,
        Action<DeviceViewModel>? pickDeviceScene = null)
    {
        Model = model;
        Model.NormalizeAddresses();
        _addressInput = Model.Address;
        _changed = changed;
        _getGlobalLighting = getGlobalLighting;
        _powerOff = powerOff;
        _wake = wake;
        _isGlobalBusy = isGlobalBusy;
        _pickDeviceScene = pickDeviceScene;
        StatusText = "Not syncing";
        Colors = [];
        VisualColors = [];
    }

    public DeviceConfig Model { get; }

    public bool HasLightingOverride => Model.LightingOverride is not null;

    public LightingSettings EffectiveLighting => Model.LightingOverride ?? _getGlobalLighting?.Invoke() ?? DefaultLighting;

    public LightingMode EffectiveLightingMode => EffectiveLighting.Mode;

    public bool IsAmbientEffective => EffectiveLightingMode != LightingMode.ScreenSync;

    /// <summary>Whether Govee's cloud can start this light's own scenes: it must be on Wi-Fi, with a known model and device ID.</summary>
    public bool CanPlayDeviceScenes =>
        Model.Transport == TransportKind.Lan && !string.IsNullOrWhiteSpace(Model.LanDeviceId) && !string.IsNullOrWhiteSpace(Model.Sku);

    public string LightingModeBadge => EffectiveLightingMode switch
    {
        LightingMode.ScreenSync => "Screen sync",
        LightingMode.SolidColor => "Solid",
        LightingMode.Gradient => "Gradient",
        LightingMode.Scene => LightingScenes.Find(EffectiveLighting.SceneId).Name,
        LightingMode.HardwareMetric => HardwareMetricSettings.GetShortName((EffectiveLighting.HardwareMetric ?? new HardwareMetricSettings()).Metric),
        LightingMode.DeviceScene => EffectiveLighting.DeviceScene?.DisplayName ?? "Device scene",
        _ => "Screen sync",
    };

    public string LightingModeToolTip => HasLightingOverride
        ? $"Custom mode: {LightingModeBadge} (click to change)"
        : $"Shared mode: {LightingModeBadge} (click to override)";

    public void SetLightingOverride(LightingSettings? lightingOverride, bool notify = true)
    {
        Model.LightingOverride = lightingOverride?.Clone();
        NotifyLightingModeChanged();
        if (notify)
        {
            _changed(this, DeviceChangeScope.ConfigOnly | DeviceChangeScope.LightingState);
        }
    }

    public void SetLightingModeOverride(LightingMode mode)
    {
        var global = _getGlobalLighting?.Invoke();
        var next = EffectiveLighting.Clone();
        next.Mode = mode;

        if (global is not null && next.MatchesForActiveMode(global))
        {
            if (Model.LightingOverride is null)
            {
                return;
            }

            Model.LightingOverride = null;
        }
        else
        {
            Model.LightingOverride = next;
        }

        NotifyLightingModeChanged();
        _changed(this, DeviceChangeScope.ConfigOnly | DeviceChangeScope.LightingState);
    }

    public bool ClearLightingOverride(bool notify = true)
    {
        if (Model.LightingOverride is null)
        {
            return false;
        }

        Model.LightingOverride = null;
        NotifyLightingModeChanged();
        if (notify)
        {
            _changed(this, DeviceChangeScope.ConfigOnly | DeviceChangeScope.LightingState);
        }

        return true;
    }

    [RelayCommand]
    private void SetLightingMode(LightingMode mode)
    {
        if (mode == LightingMode.DeviceScene && !(CanPlayDeviceScenes && EffectiveLighting.DeviceScene is { HasSelection: true }))
        {
            // There is no scene to go back to, so let the user pick one (or read why this light can't play any).
            _pickDeviceScene?.Invoke(this);
            return;
        }

        SetLightingModeOverride(mode);
    }

    [RelayCommand]
    private void ClearLightingOverride() => ClearLightingOverride(notify: true);

    public void NotifyLightingModeChanged()
    {
        OnPropertyChanged(nameof(HasLightingOverride));
        OnPropertyChanged(nameof(EffectiveLighting));
        OnPropertyChanged(nameof(EffectiveLightingMode));
        OnPropertyChanged(nameof(IsAmbientEffective));
        OnPropertyChanged(nameof(LightingModeBadge));
        OnPropertyChanged(nameof(LightingModeToolTip));
    }

    public string Id => Model.Id;

    /// <summary>True when this light has a non-empty valid address for its configured transport.</summary>
    public bool HasValidAddress => IsValidAddress(Model.Transport, _addressInput) && IsValidAddress(Model.Transport, Model.Address);

    public bool HasAddress => HasValidAddress;

    /// <summary>True while a hardware power-off command is currently in flight for this light.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPowerOff), nameof(PowerOffToolTip), nameof(PowerOffButtonText))]
    public partial bool IsPoweringOff { get; internal set; }

    partial void OnIsPoweringOffChanged(bool value) => PowerOffCommand.NotifyCanExecuteChanged();

    /// <summary>True when this light was powered off during the current sync session without mutating persisted <see cref="Enabled"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem), nameof(ProblemToolTip), nameof(CanPowerOff), nameof(PowerOffToolTip), nameof(ShowWakeButton))]
    public partial bool IsSessionPoweredOff { get; internal set; }

    public bool ShowWakeButton => IsSessionPoweredOff && Enabled && HasAddress && !IsPoweringOff;

    /// <summary>Inline error text shown when the last hardware power-off attempt for this light failed.</summary>
    public string PowerOffErrorText => _powerOffError ?? string.Empty;

    /// <summary>True when the last hardware power-off attempt for this light failed (shown even when <see cref="Enabled"/> is false).</summary>
    public bool HasPowerOffError => !string.IsNullOrEmpty(_powerOffError);

    public bool CanPowerOff => !IsPoweringOff && !(_isGlobalBusy?.Invoke() ?? false) && HasValidAddress;

    public string PowerOffButtonText => IsPoweringOff ? "Powering off…" : "Power off";

    public string PowerOffToolTip => IsPoweringOff
        ? $"Powering off {Title}…"
        : !HasValidAddress
            ? $"Add an address to power off {Title}"
            : _isGlobalBusy?.Invoke() ?? false
                ? $"Power off {Title} (available once Sparkie has finished starting or stopping)"
                : HasPowerOffError
                    ? $"Retry power off for {Title}"
                    : IsSessionPoweredOff
                        ? $"{Title} is powered off for this session (send power off again)"
                        : $"Power off {Title}";

    public string PowerOffAutomationName => $"Power off {Title}";

    [RelayCommand(CanExecute = nameof(CanPowerOff))]
    private Task PowerOffAsync() => CanPowerOff ? (_powerOff?.Invoke(this) ?? Task.CompletedTask) : Task.CompletedTask;

    [RelayCommand]
    private Task WakeAsync() => ShowWakeButton ? (_wake?.Invoke(this) ?? Task.CompletedTask) : Task.CompletedTask;

    internal void NotifyPowerOffStateChanged()
    {
        OnPropertyChanged(nameof(HasAddress));
        OnPropertyChanged(nameof(HasValidAddress));
        OnPropertyChanged(nameof(CanPowerOff));
        OnPropertyChanged(nameof(PowerOffToolTip));
        OnPropertyChanged(nameof(ShowWakeButton));
        PowerOffCommand.NotifyCanExecuteChanged();
    }

    internal void SetPowerOffError(string? error)
    {
        var normalized = string.IsNullOrWhiteSpace(error) ? null : error;
        if (string.Equals(_powerOffError, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _powerOffError = normalized;
        OnPropertyChanged(nameof(HasPowerOffError));
        OnPropertyChanged(nameof(PowerOffErrorText));
        OnPropertyChanged(nameof(PowerOffToolTip));
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(IsProblemError));
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(ProblemToolTip));
    }

    internal void ClearPowerOffError() => SetPowerOffError(null);

    public string Name
    {
        get => Model.Name;
        set => SetScoped(
            Model.Name,
            value ?? string.Empty,
            v => Model.Name = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.IdentityRoom | DeviceChangeScope.GeometryLayout,
            [nameof(Title), nameof(PowerOffToolTip)]);
    }

    public bool Enabled
    {
        get => Model.Enabled;
        set => SetScoped(
            Model.Enabled,
            value,
            v => Model.Enabled = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.LightingState | DeviceChangeScope.GeometryLayout | DeviceChangeScope.IdentityRoom,
            [nameof(Subtitle), nameof(HasProblem)]);
    }

    public string Sku
    {
        get => Model.Sku;
        set => SetScoped(
            Model.Sku,
            (value ?? string.Empty).Trim().ToUpperInvariant(),
            v => Model.Sku = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.GeometryLayout | DeviceChangeScope.IdentityRoom,
            [nameof(ModelDescription), nameof(Subtitle), nameof(CanApplyModelDefaults), nameof(ModelName), nameof(DetailsLine), nameof(ListMeta), nameof(DetailLine)]);
    }

    public string Room
    {
        get => Model.Room;
        set => SetScoped(
            Model.Room,
            value ?? string.Empty,
            v => Model.Room = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.IdentityRoom,
            [nameof(HasRoom)]);
    }

    public bool HasRoom => !string.IsNullOrWhiteSpace(Model.Room);

    public int SortOrder
    {
        get => Model.SortOrder;
        set => SetScoped(
            Model.SortOrder,
            value,
            v => Model.SortOrder = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.IdentityRoom);
    }

    /// <summary>UI selection state for grouped rows on the Lights page.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; internal set; }

    /// <summary>Updates <see cref="Enabled"/> without invoking the per-device change callback (used for batch room toggles).</summary>
    internal bool SetEnabledSilent(bool value)
    {
        if (Model.Enabled == value)
        {
            return false;
        }

        Model.Enabled = value;
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(HasProblem));
        return true;
    }

    /// <summary>Updates <see cref="BrightnessPercent"/> without invoking the per-device change callback (used for batch room dimming).</summary>
    internal bool SetBrightnessSilent(double brightness)
    {
        var clamped = Math.Clamp(brightness, 0.0, 1.0);
        if (Math.Abs(Model.Brightness - clamped) < 1e-6)
        {
            return false;
        }

        Model.Brightness = clamped;
        OnPropertyChanged(nameof(BrightnessPercent));
        return true;
    }

    /// <summary>Updates <see cref="SortOrder"/> without invoking the per-device change callback (used for batch reordering).</summary>
    internal bool SetSortOrderSilent(int value)
    {
        if (Model.SortOrder == value)
        {
            return false;
        }

        Model.SortOrder = value;
        OnPropertyChanged(nameof(SortOrder));
        return true;
    }

    public Choice<TransportKind> Transport
    {
        get => Choices.Find(Choices.Transports, Model.Transport);
        set
        {
            var next = value?.Value ?? Model.Transport;
            if (Model.Transport == next)
            {
                return;
            }

            var previousAddress = Model.Address;
            Model.Transport = next;
            var nextAddress = Model.GetTransportAddress(next);
            Model.Address = nextAddress;
            _addressInput = nextAddress;

            if (!string.Equals(previousAddress, nextAddress, StringComparison.Ordinal))
            {
                SignalDbm = null;
            }

            ClearPowerOffError();

            OnPropertyChanged(nameof(Transport));
            OnPropertyChanged(nameof(Address));
            OnPropertyChanged(nameof(HasAddress));
            OnPropertyChanged(nameof(CanPowerOff));
            OnPropertyChanged(nameof(IsAddressEmpty));
            OnPropertyChanged(nameof(IsAddressInvalid));
            OnPropertyChanged(nameof(AddressValidationError));
            OnPropertyChanged(nameof(HasAddressValidationError));
            OnPropertyChanged(nameof(HasValidAddress));
            OnPropertyChanged(nameof(CanPowerOff));
            OnPropertyChanged(nameof(PowerOffToolTip));
            PowerOffCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(IsLan));
            OnPropertyChanged(nameof(IsBle));
            OnPropertyChanged(nameof(TransportBadge));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(ChannelSummary));
            OnPropertyChanged(nameof(SupportsMultipleSegments));
            OnPropertyChanged(nameof(MaxSegmentCount));
            OnPropertyChanged(nameof(AddressHint));
            OnPropertyChanged(nameof(DetailsLine));
            OnPropertyChanged(nameof(DetailLine));
            OnPropertyChanged(nameof(ListMeta));
            OnPropertyChanged(nameof(UseWifi));
            OnPropertyChanged(nameof(UseBluetooth));
            OnPropertyChanged(nameof(ModeLabel));
            OnPropertyChanged(nameof(HasSignal));
            _changed(this, DeviceChangeScope.ConfigOnly | DeviceChangeScope.LightingState | DeviceChangeScope.GeometryLayout | DeviceChangeScope.IdentityRoom);
        }
    }

    public string Address
    {
        get => _addressInput;
        set
        {
            var raw = value ?? string.Empty;
            if (string.Equals(_addressInput, raw, StringComparison.Ordinal))
            {
                return;
            }

            _addressInput = raw;
            OnPropertyChanged(nameof(Address));
            OnPropertyChanged(nameof(IsAddressEmpty));
            OnPropertyChanged(nameof(IsAddressInvalid));
            OnPropertyChanged(nameof(AddressValidationError));
            OnPropertyChanged(nameof(HasAddressValidationError));

            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || IsValidAddress(Model.Transport, trimmed))
            {
                var before = Model.Address;
                if (!string.Equals(before, trimmed, StringComparison.Ordinal))
                {
                    Model.SetTransportAddress(Model.Transport, trimmed);
                    OnPropertyChanged(nameof(HasAddress));
                    OnPropertyChanged(nameof(CanPowerOff));
                    OnPropertyChanged(nameof(Subtitle));
                    OnPropertyChanged(nameof(DetailLine));
                    // A signal measured at the old address says nothing about the new one.
                    SignalDbm = null;
                    ClearPowerOffError();
                    _changed(this, DeviceChangeScope.ConfigOnly | DeviceChangeScope.LightingState | DeviceChangeScope.IdentityRoom);
                }
            }

            OnPropertyChanged(nameof(HasValidAddress));
            OnPropertyChanged(nameof(CanPowerOff));
            OnPropertyChanged(nameof(PowerOffToolTip));
            PowerOffCommand.NotifyCanExecuteChanged();
        }
    }

    public static bool IsValidAddress(TransportKind transport, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return transport == TransportKind.Lan
            ? IPAddress.TryParse(text.Trim(), out _)
            : BleAddress.TryParse(text, out _);
    }

    public bool IsAddressEmpty => string.IsNullOrWhiteSpace(_addressInput);

    public bool IsAddressInvalid => !IsAddressEmpty && !IsValidAddress(Model.Transport, _addressInput);

    public string AddressValidationError
    {
        get
        {
            if (IsAddressEmpty)
            {
                return IsLan
                    ? "Enter a Wi-Fi IP address, e.g. 192.168.1.42."
                    : "Enter a Bluetooth address, e.g. A4:C1:38:12:34:56.";
            }

            if (IsAddressInvalid)
            {
                return IsLan
                    ? "Enter a valid Wi-Fi IP address, e.g. 192.168.1.42."
                    : "Enter a valid Bluetooth address, e.g. A4:C1:38:12:34:56.";
            }

            return string.Empty;
        }
    }

    public bool HasAddressValidationError => !string.IsNullOrEmpty(AddressValidationError);

    public decimal? SegmentCount
    {
        get => Model.SegmentCount;
        set
        {
            var max = SupportsMultipleSegments ? Model.SegmentChannelLimit : GoveeRazer.MaxColors;
            var next = (int)Math.Clamp(value ?? 1, 1, max);
            SetScoped(
                Model.SegmentCount,
                next,
                Model.SetSegmentCount,
                DeviceChangeScope.ConfigOnly | DeviceChangeScope.GeometryLayout | DeviceChangeScope.IdentityRoom,
                [nameof(ChannelSummary), nameof(ListMeta)]);
        }
    }

    /// <summary>True when the chosen transport and mode can colour more than one segment.</summary>
    public bool SupportsMultipleSegments => Model.SegmentChannelLimit > 1;

    /// <summary>
    /// Upper bound for the Overview segment counter: the active protocol's limit when multi-segment, or
    /// <see cref="GoveeRazer.MaxColors"/> while disabled in single-colour mode so switching temporarily to
    /// single-colour does not coerce a saved multi-segment count down to 1.
    /// </summary>
    public decimal MaxSegmentCount => SupportsMultipleSegments ? Model.SegmentChannelLimit : GoveeRazer.MaxColors;

    public Choice<LanStreamMode> LanMode
    {
        get => Choices.Find(Choices.LanModes, Model.LanMode);
        set => SetScoped(
            Model.LanMode,
            value?.Value ?? Model.LanMode,
            v => Model.LanMode = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.GeometryLayout | DeviceChangeScope.IdentityRoom,
            [nameof(ChannelSummary), nameof(SupportsMultipleSegments), nameof(MaxSegmentCount), nameof(IsRazer), nameof(ListMeta), nameof(ModeLabel), nameof(IsDreamViewMode), nameof(IsSingleColourMode)]);
    }

    public bool RazerGradient
    {
        get => Model.RazerGradient;
        set => SetScoped(Model.RazerGradient, value, v => Model.RazerGradient = v, DeviceChangeScope.ConfigOnly);
    }

    public decimal? RazerStartDelayMs
    {
        get => Model.RazerStartDelayMs;
        set => SetScoped(Model.RazerStartDelayMs, (int)Math.Clamp(value ?? 100, 0, 5000), v => Model.RazerStartDelayMs = v, DeviceChangeScope.ConfigOnly);
    }

    public Choice<BleStreamMode> BleMode
    {
        get => Choices.Find(Choices.BleModes, Model.BleMode);
        set => SetScoped(
            Model.BleMode,
            value?.Value ?? Model.BleMode,
            v => Model.BleMode = v,
            DeviceChangeScope.ConfigOnly | DeviceChangeScope.GeometryLayout | DeviceChangeScope.IdentityRoom,
            [nameof(ChannelSummary), nameof(SupportsMultipleSegments), nameof(MaxSegmentCount), nameof(ListMeta), nameof(ModeLabel)]);
    }

    public Choice<BleEncryptionMode> BleEncryption
    {
        get => Choices.Find(Choices.Encryption, Model.BleEncryption);
        set => SetScoped(Model.BleEncryption, value?.Value ?? Model.BleEncryption, v => Model.BleEncryption = v, DeviceChangeScope.ConfigOnly);
    }

    public decimal? BlePacketsPerSecond
    {
        get => Model.BlePacketsPerSecond;
        set => SetScoped(Model.BlePacketsPerSecond, (int)Math.Clamp(value ?? 40, 5, 200), v => Model.BlePacketsPerSecond = v, DeviceChangeScope.ConfigOnly);
    }

    public decimal? MaxFps
    {
        get => Model.MaxFps;
        set => SetScoped(Model.MaxFps, (int)Math.Clamp(value ?? 30, 1, 60), v => Model.MaxFps = v, DeviceChangeScope.ConfigOnly);
    }

    /// <summary>How long colours are held back before they go to this light, so it changes together with slower ones.</summary>
    public double SyncDelayMs
    {
        get => Model.SyncDelayMs;
        set => SetScoped(
            Model.SyncDelayMs,
            double.IsFinite(value) ? (int)Math.Clamp(Math.Round(value), 0, DeviceConfig.MaxSyncDelayMs) : 0,
            v => Model.SyncDelayMs = v,
            DeviceChangeScope.ConfigOnly,
            [nameof(SyncDelayText)]);
    }

    public string SyncDelayText => Model.SyncDelayMs == 0 ? "Off" : $"{Model.SyncDelayMs} ms";

    public bool TurnOnWhenSyncStarts
    {
        get => Model.TurnOnWhenSyncStarts;
        set => SetScoped(Model.TurnOnWhenSyncStarts, value, v => Model.TurnOnWhenSyncStarts = v, DeviceChangeScope.ConfigOnly);
    }

    public double BrightnessPercent
    {
        get => Math.Round(Model.Brightness * 100);
        set => SetScoped(Model.Brightness, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.Brightness = v, DeviceChangeScope.ConfigOnly);
    }

    public double RelativeBrightnessPercent
    {
        get => Math.Round(Model.RelativeBrightness * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            SetScoped(Model.RelativeBrightness, clamped, v => Model.RelativeBrightness = v, DeviceChangeScope.ConfigOnly);
        }
    }

    public double RedGainPercent
    {
        get => Math.Round(Model.RedGain * 100);
        set => SetScoped(Model.RedGain, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.RedGain = v, DeviceChangeScope.ConfigOnly);
    }

    public double GreenGainPercent
    {
        get => Math.Round(Model.GreenGain * 100);
        set => SetScoped(Model.GreenGain, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.GreenGain = v, DeviceChangeScope.ConfigOnly);
    }

    public double BlueGainPercent
    {
        get => Math.Round(Model.BlueGain * 100);
        set => SetScoped(Model.BlueGain, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.BlueGain = v, DeviceChangeScope.ConfigOnly);
    }

    public double ColorTemperatureK
    {
        get => Model.ColorTemperatureK;
        set => SetScoped(
            Model.ColorTemperatureK,
            (int)Math.Clamp(Math.Round(value), ColorTemperature.MinKelvin, ColorTemperature.MaxKelvin),
            v => Model.ColorTemperatureK = v,
            DeviceChangeScope.ConfigOnly,
            [nameof(ColorTemperatureText)]);
    }

    public string ColorTemperatureText => Model.ColorTemperatureK switch
    {
        <= 3200 => $"{Model.ColorTemperatureK} K (Very warm)",
        <= 5000 => $"{Model.ColorTemperatureK} K (Warm)",
        <= 6000 => $"{Model.ColorTemperatureK} K (Soft)",
        <= 7000 => $"{Model.ColorTemperatureK} K (Neutral)",
        <= 8500 => $"{Model.ColorTemperatureK} K (Cool)",
        _ => $"{Model.ColorTemperatureK} K (Daylight)",
    };

    public double Gamma
    {
        get => Math.Round(Model.Gamma, 2);
        set => SetScoped(Model.Gamma, (float)Math.Clamp(Math.Round(value, 2), 0.5, 3.0), v => Model.Gamma = v, DeviceChangeScope.ConfigOnly);
    }

    public void ResetColorCalibration()
    {
        Model.Brightness = 1.0;
        Model.RelativeBrightness = 0.0f;
        Model.RedGain = 1.0;
        Model.GreenGain = 1.0;
        Model.BlueGain = 1.0;
        Model.ColorTemperatureK = ColorTemperature.NeutralKelvin;
        Model.Gamma = 1.0f;
        NotifyColorCalibrationChanged();
        _changed(this, DeviceChangeScope.ConfigOnly);
    }

    public void RestoreColorCalibration(
        double brightness,
        float relativeBrightness,
        double redGain,
        double greenGain,
        double blueGain,
        int colorTemperatureK,
        float gamma)
    {
        Model.Brightness = brightness;
        Model.RelativeBrightness = relativeBrightness;
        Model.RedGain = redGain;
        Model.GreenGain = greenGain;
        Model.BlueGain = blueGain;
        Model.ColorTemperatureK = colorTemperatureK;
        Model.Gamma = gamma;
        NotifyColorCalibrationChanged();
        _changed(this, DeviceChangeScope.ConfigOnly);
    }

    private void NotifyColorCalibrationChanged()
    {
        OnPropertyChanged(nameof(BrightnessPercent));
        OnPropertyChanged(nameof(RelativeBrightnessPercent));
        OnPropertyChanged(nameof(RedGainPercent));
        OnPropertyChanged(nameof(GreenGainPercent));
        OnPropertyChanged(nameof(BlueGainPercent));
        OnPropertyChanged(nameof(ColorTemperatureK));
        OnPropertyChanged(nameof(ColorTemperatureText));
        OnPropertyChanged(nameof(Gamma));
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public IReadOnlyList<Choice<LanStreamMode>> LanModeChoices => Choices.LanModes;

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public IReadOnlyList<Choice<BleStreamMode>> BleModeChoices => Choices.BleModes;

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property for Avalonia compiled bindings.")]
    public IReadOnlyList<Choice<BleEncryptionMode>> EncryptionChoices => Choices.Encryption;

    public string Title => string.IsNullOrWhiteSpace(Model.Name) ? "Unnamed light" : Model.Name;

    public bool IsLan => Model.Transport == TransportKind.Lan;

    public bool IsBle => Model.Transport == TransportKind.Ble;

    public bool IsRazer => Model.LanMode == LanStreamMode.Razer;

    public string TransportBadge => IsLan ? "Wi-Fi" : "Bluetooth";

    /// <summary>Two-option "Connect with" choice: true picks Wi-Fi (setting false is ignored; pick Bluetooth instead).</summary>
    public bool UseWifi
    {
        get => IsLan;
        set
        {
            if (value)
            {
                Transport = Choices.Find(Choices.Transports, TransportKind.Lan);
            }
        }
    }

    /// <summary>Two-option "Connect with" choice: true picks Bluetooth (setting false is ignored; pick Wi-Fi instead).</summary>
    public bool UseBluetooth
    {
        get => IsBle;
        set
        {
            if (value)
            {
                Transport = Choices.Find(Choices.Transports, TransportKind.Ble);
            }
        }
    }

    /// <summary>Wi-Fi mode choice: DreamView streaming (setting false is ignored).</summary>
    public bool IsDreamViewMode
    {
        get => Model.LanMode == LanStreamMode.Razer;
        set
        {
            if (value)
            {
                LanMode = Choices.Find(Choices.LanModes, LanStreamMode.Razer);
            }
        }
    }

    /// <summary>Wi-Fi mode choice: the official single-colour LAN command (setting false is ignored).</summary>
    public bool IsSingleColourMode
    {
        get => Model.LanMode == LanStreamMode.ColorWc;
        set
        {
            if (value)
            {
                LanMode = Choices.Find(Choices.LanModes, LanStreamMode.ColorWc);
            }
        }
    }

    /// <summary>A short name for how colours are sent, for the Lights page's stat chips.</summary>
    public string ModeLabel => IsLan
        ? Model.LanMode switch
        {
            LanStreamMode.Razer => "DreamView streaming",
            LanStreamMode.ColorWc => "Single colour",
            LanStreamMode.PtRealSegments => "Per-segment (experimental)",
            _ => LanMode.Label,
        }
        : ShortLabel(BleMode.Label);

    /// <summary>"Model · N segments · status" for the light's row in the Lights list.</summary>
    public string ListMeta
    {
        get
        {
            var count = Model.EffectiveSegmentCount;
            return $"{ModelName} · {count} {(count == 1 ? "segment" : "segments")} · {StatusText}";
        }
    }

    /// <summary>"Model · transport · address" under the light's name on the Lights page.</summary>
    public string DetailLine => $"{ModelName} · {TransportBadge} · {(string.IsNullOrWhiteSpace(Model.Address) ? "no address yet" : Model.Address)}";

    /// <summary>The light's natural physical shape (built once, until <see cref="InvalidateGeometry"/>).</summary>
    public DevicePhysicalLayout PhysicalLayout => _physicalLayout ??= DeviceGeometryBuilder.Build(Model);

    /// <summary>Visual (physical) segment index to hardware segment index, from the light's orientation calibration.</summary>
    public IReadOnlyList<int> VisualToHardware => _visualToHardware ??= Model.Calibration.ResolveVisualToHardware(PhysicalLayout);

    /// <summary>Visual segment indices turned off / excluded from sync output.</summary>
    public IReadOnlyList<int> ExcludedSegments => _excludedSegments ??= Model.ExcludedSegments.Count > 0 ? [.. Model.ExcludedSegments] : [];

    /// <summary>Forgets the cached shape after the model, segment count or calibration changed.</summary>
    public void InvalidateGeometry()
    {
        _physicalLayout = null;
        _visualToHardware = null;
        _excludedSegments = null;
        OnPropertyChanged(nameof(PhysicalLayout));
        OnPropertyChanged(nameof(VisualToHardware));
        OnPropertyChanged(nameof(ExcludedSegments));
    }

    private static string ShortLabel(string label)
    {
        var cut = label.IndexOf(" (", StringComparison.Ordinal);
        return cut > 0 ? label[..cut] : label;
    }

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Model.Sku))
            {
                parts.Add(Model.Sku);
            }

            parts.Add(string.IsNullOrWhiteSpace(Model.Address) ? "no address yet" : Model.Address);
            if (!Model.Enabled)
            {
                parts.Add("off");
            }

            return string.Join(" · ", parts);
        }
    }

    public string AddressHint => IsLan ? "IP address, e.g. 192.168.1.42" : "Bluetooth address, e.g. A4:C1:38:12:34:56";

    public bool CanApplyModelDefaults => ModelCatalog.Find(Model.Sku) is not null;

    public string ModelDescription
    {
        get
        {
            if (ModelCatalog.Find(Model.Sku) is { } info)
            {
                return $"{info.Name}. {info.Notes}";
            }

            return string.IsNullOrWhiteSpace(Model.Sku)
                ? "Enter the model number (on the box or in the Govee Home app, e.g. H6056) to get suggested settings."
                : "This model isn't in Sparkie's list yet. Use the segment walk test to count its segments.";
        }
    }

    public string ChannelSummary
    {
        get
        {
            var count = Model.EffectiveSegmentCount;
            var limit = Model.SegmentChannelLimit;
            if (Model.SegmentCount > limit)
            {
                return limit == 1
                    ? "Sends one colour for the whole light (current mode supports 1 segment)."
                    : $"Sends {count} colours (current mode supports up to {limit} segments).";
            }

            return count == 1 ? "Sends one colour for the whole light." : $"Sends {count} colours, one per segment.";
        }
    }

    /// <summary>The model's catalogue name, or its SKU when Sparkie doesn't know it.</summary>
    public string ModelName => ModelCatalog.Find(Model.Sku)?.Name ?? (string.IsNullOrWhiteSpace(Model.Sku) ? "Unknown model" : Model.Sku);

    [ObservableProperty]
    public partial OutputState? State { get; private set; }

    partial void OnStateChanging(OutputState? value)
    {
        if (value == OutputState.Running)
        {
            _wasRunning = true;
            if (_powerOffError is not null)
            {
                _powerOffError = null;
                OnPropertyChanged(nameof(HasPowerOffError));
                OnPropertyChanged(nameof(PowerOffErrorText));
                OnPropertyChanged(nameof(PowerOffToolTip));
            }
        }
    }

    partial void OnStateChanged(OutputState? value) => RaiseRuntimeDerived();

    [ObservableProperty]
    public partial string StatusText { get; private set; }

    partial void OnStatusTextChanged(string value) => RaiseRuntimeDerived();

    /// <summary>Colour updates per second sent to the light while it is running; 0 otherwise.</summary>
    [ObservableProperty]
    public partial double FramesPerSecond { get; private set; }

    partial void OnFramesPerSecondChanged(double value) => RaiseRuntimeDerived();

    /// <summary>
    /// The Bluetooth signal strength last measured for this light (its advertisements seen by a Find lights scan), or
    /// null when it hasn't been measured. Sparkie can't read it over a connection, so it is the last known value.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignal), nameof(SignalText))]
    public partial short? SignalDbm { get; set; }

    /// <summary>A Bluetooth light whose signal has been measured (Wi-Fi lights have no signal to show).</summary>
    public bool HasSignal => IsBle && SignalDbm is not null;

    /// <summary>"Signal good · −68 dBm", or empty when not measured.</summary>
    public string SignalText => SignalDbm is short dbm ? $"Signal {SignalQuality(dbm)} · {dbm} dBm" : string.Empty;

    /// <summary>A plain word for a Bluetooth RSSI.</summary>
    public static string SignalQuality(short dbm) => dbm switch
    {
        >= -60 => "strong",
        >= -75 => "good",
        >= -85 => "fair",
        _ => "weak",
    };

    /// <summary>True while the light is connected and receiving colours.</summary>
    public bool IsRunning => State == OutputState.Running;

    /// <summary>"30 updates/s", "Up to date" when a still screen leaves nothing new to send, or "—" when not running.</summary>
    public string UpdatesText => State != OutputState.Running ? "—"
        : FramesPerSecond >= 1 ? $"{FramesPerSecond:0} updates/s"
        : "Up to date";

    /// <summary>
    /// True when a light has a power-off error, or when an enabled light needs attention: it is retrying, unavailable,
    /// or connecting again after it had been running. A first connection is not a problem.
    /// </summary>
    public bool HasProblem => HasPowerOffError || (Enabled && !IsSessionPoweredOff && (State is OutputState.Retrying or OutputState.Unavailable || (State == OutputState.Connecting && _wasRunning)));

    public bool IsProblemError => HasPowerOffError || State == OutputState.Unavailable;

    public string ProblemText => HasPowerOffError ? _powerOffError! : State == OutputState.Unavailable ? StatusText : "Reconnecting…";

    /// <summary>Full problem text for hover tooltips, or null when there is no active problem so no empty tooltip appears.</summary>
    public string? ProblemToolTip => HasProblem && !string.IsNullOrWhiteSpace(ProblemText) ? ProblemText : null;

    /// <summary>Model · transport · updates per second (or the status while not running), for the Details view.</summary>
    public string DetailsLine => $"{ModelName} · {TransportBadge} · {(State == OutputState.Running ? UpdatesText : StatusText)}";

    [ObservableProperty]
    public partial IReadOnlyList<Rgb> Colors { get; private set; }

    /// <summary>The light's colours in visual (physical) order, segment 1 first, for drawings of the light.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Rgb> VisualColors { get; private set; }

    /// <summary>Re-reads every property (after the model was changed in code, e.g. model defaults applied).</summary>
    public void Refresh()
    {
        Model.NormalizeAddresses();
        _addressInput = Model.Address;
        _physicalLayout = null;
        _visualToHardware = null;
        _excludedSegments = null;
        OnPropertyChanged(string.Empty);
        PowerOffCommand.NotifyCanExecuteChanged();
    }

    public void ApplyRuntime(DeviceSnapshot snapshot, bool updateColors = true)
    {
        State = snapshot.State;
        StatusText = snapshot.Status;
        FramesPerSecond = snapshot.State == OutputState.Running ? snapshot.FramesPerSecond : 0;
        if (updateColors)
        {
            Colors = snapshot.Colors;
        }
    }

    /// <summary>Just the colours, for updates between status refreshes.</summary>
    public void ApplyColors(IReadOnlyList<Rgb> colors) => Colors = colors;

    /// <summary>Colours in visual order (segment 1 first), for the light's drawings.</summary>
    public void ApplyVisualColors(IReadOnlyList<Rgb> colors) => VisualColors = colors;

    public void ApplyRuntime(OutputState state, string status)
    {
        State = state;
        StatusText = status;
        FramesPerSecond = 0;
    }

    public void ClearRuntime(string status)
    {
        _wasRunning = false;
        State = null;
        StatusText = status;
        FramesPerSecond = 0;
        Colors = [];
        VisualColors = [];
        RaiseRuntimeDerived();
    }

    private void RaiseRuntimeDerived()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(IsProblemError));
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(ProblemToolTip));
        OnPropertyChanged(nameof(UpdatesText));
        OnPropertyChanged(nameof(DetailsLine));
        OnPropertyChanged(nameof(ListMeta));
    }

    private void SetScoped<T>(
        T current,
        T value,
        Action<T> assign,
        DeviceChangeScope scope,
        string[]? alsoChanged = null,
        [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        assign(value);
        OnPropertyChanged(property);
        if (alsoChanged is not null)
        {
            foreach (var other in alsoChanged)
            {
                OnPropertyChanged(other);
            }
        }

        _changed(this, scope);
    }

    protected override void OnModelChanged() => _changed(this, DeviceChangeScope.All);
}

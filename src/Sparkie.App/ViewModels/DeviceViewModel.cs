using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    private readonly Action<DeviceViewModel> _changed;
    private readonly Func<LightingSettings>? _getGlobalLighting;
    private bool _wasRunning;
    private DevicePhysicalLayout? _physicalLayout;
    private int[]? _visualToHardware;

    public DeviceViewModel(DeviceConfig model, Action<DeviceViewModel> changed, Func<LightingSettings>? getGlobalLighting = null)
    {
        Model = model;
        _changed = changed;
        _getGlobalLighting = getGlobalLighting;
        SetLightingModeCommand = new RelayCommand<LightingMode>(SetLightingModeOverride);
        ClearLightingOverrideCommand = new RelayCommand(() => ClearLightingOverride());
        StatusText = "Not syncing";
        RateText = string.Empty;
        Colors = [];
        VisualColors = [];
    }

    public DeviceConfig Model { get; }

    public IRelayCommand<LightingMode> SetLightingModeCommand { get; }

    public IRelayCommand ClearLightingOverrideCommand { get; }

    public bool HasLightingOverride => Model.LightingOverride is not null;

    public LightingSettings EffectiveLighting => Model.LightingOverride ?? _getGlobalLighting?.Invoke() ?? DefaultLighting;

    public LightingMode EffectiveLightingMode => EffectiveLighting.Mode;

    public bool IsScreenSyncEffective => EffectiveLightingMode == LightingMode.ScreenSync;

    public bool IsAmbientEffective => EffectiveLightingMode != LightingMode.ScreenSync;

    public string LightingModeBadge => EffectiveLightingMode switch
    {
        LightingMode.ScreenSync => "Screen sync",
        LightingMode.SolidColor => "Solid",
        LightingMode.Scene => LightingScenes.Find(EffectiveLighting.SceneId).Name,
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
            NotifyModelChanged(nameof(HasLightingOverride));
        }
    }

    public void SetLightingModeOverride(LightingMode mode)
    {
        var next = EffectiveLighting.Clone();
        next.Mode = mode;
        Model.LightingOverride = next;
        NotifyLightingModeChanged();
        NotifyModelChanged(nameof(HasLightingOverride));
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
            NotifyModelChanged(nameof(HasLightingOverride));
        }

        return true;
    }

    public void NotifyLightingModeChanged()
    {
        OnPropertyChanged(nameof(HasLightingOverride));
        OnPropertyChanged(nameof(EffectiveLighting));
        OnPropertyChanged(nameof(EffectiveLightingMode));
        OnPropertyChanged(nameof(IsScreenSyncEffective));
        OnPropertyChanged(nameof(IsAmbientEffective));
        OnPropertyChanged(nameof(LightingModeBadge));
        OnPropertyChanged(nameof(LightingModeToolTip));
    }

    public string Id => Model.Id;

    public string Name
    {
        get => Model.Name;
        set => Set(Model.Name, value ?? string.Empty, v => Model.Name = v, [nameof(Title)]);
    }

    public bool Enabled
    {
        get => Model.Enabled;
        set => Set(Model.Enabled, value, v => Model.Enabled = v, [nameof(Subtitle), nameof(HasProblem)]);
    }

    public string Sku
    {
        get => Model.Sku;
        set => Set(Model.Sku, (value ?? string.Empty).Trim().ToUpperInvariant(), v => Model.Sku = v, [nameof(ModelDescription), nameof(Subtitle), nameof(CanApplyModelDefaults), nameof(ModelName), nameof(DetailsLine), nameof(ListMeta), nameof(DetailLine)]);
    }

    public string Room
    {
        get => Model.Room;
        set => Set(Model.Room, value ?? string.Empty, v => Model.Room = v, [nameof(HasRoom)]);
    }

    public bool HasRoom => !string.IsNullOrWhiteSpace(Model.Room);

    public int SortOrder
    {
        get => Model.SortOrder;
        set => Set(Model.SortOrder, value, v => Model.SortOrder = v);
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
        set => Set(Model.Transport, value?.Value ?? Model.Transport, v => Model.Transport = v, [nameof(IsLan), nameof(IsBle), nameof(TransportBadge), nameof(Subtitle), nameof(ChannelSummary), nameof(SupportsMultipleSegments), nameof(MaxSegmentCount), nameof(AddressHint), nameof(DetailsLine), nameof(DetailLine), nameof(ListMeta), nameof(UseWifi), nameof(UseBluetooth), nameof(ModeLabel), nameof(HasSignal)]);
    }

    public string Address
    {
        get => Model.Address;
        set
        {
            var before = Model.Address;
            Set(Model.Address, (value ?? string.Empty).Trim(), v => Model.Address = v, [nameof(Subtitle), nameof(DetailLine)]);
            if (!string.Equals(before, Model.Address, StringComparison.Ordinal))
            {
                // A signal measured at the old address says nothing about the new one.
                SignalDbm = null;
            }
        }
    }

    public decimal? SegmentCount
    {
        get => Model.SegmentCount;
        set
        {
            var max = SupportsMultipleSegments ? Model.SegmentChannelLimit : GoveeRazer.MaxColors;
            var next = (int)Math.Clamp(value ?? 1, 1, max);
            Set(Model.SegmentCount, next, Model.SetSegmentCount, [nameof(ChannelSummary), nameof(ListMeta)]);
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
        set => Set(Model.LanMode, value?.Value ?? Model.LanMode, v => Model.LanMode = v, [nameof(ChannelSummary), nameof(SupportsMultipleSegments), nameof(MaxSegmentCount), nameof(IsRazer), nameof(ListMeta), nameof(ModeLabel), nameof(IsDreamViewMode), nameof(IsSingleColourMode)]);
    }

    public bool RazerGradient
    {
        get => Model.RazerGradient;
        set => Set(Model.RazerGradient, value, v => Model.RazerGradient = v);
    }

    public decimal? RazerStartDelayMs
    {
        get => Model.RazerStartDelayMs;
        set => Set(Model.RazerStartDelayMs, (int)Math.Clamp(value ?? 100, 0, 5000), v => Model.RazerStartDelayMs = v);
    }

    public Choice<BleStreamMode> BleMode
    {
        get => Choices.Find(Choices.BleModes, Model.BleMode);
        set => Set(Model.BleMode, value?.Value ?? Model.BleMode, v => Model.BleMode = v, [nameof(ChannelSummary), nameof(SupportsMultipleSegments), nameof(MaxSegmentCount), nameof(ListMeta), nameof(ModeLabel)]);
    }

    public Choice<BleEncryptionMode> BleEncryption
    {
        get => Choices.Find(Choices.Encryption, Model.BleEncryption);
        set => Set(Model.BleEncryption, value?.Value ?? Model.BleEncryption, v => Model.BleEncryption = v);
    }

    public decimal? BlePacketsPerSecond
    {
        get => Model.BlePacketsPerSecond;
        set => Set(Model.BlePacketsPerSecond, (int)Math.Clamp(value ?? 40, 5, 200), v => Model.BlePacketsPerSecond = v);
    }

    public decimal? MaxFps
    {
        get => Model.MaxFps;
        set => Set(Model.MaxFps, (int)Math.Clamp(value ?? 30, 1, 60), v => Model.MaxFps = v);
    }

    public bool TurnOnWhenSyncStarts
    {
        get => Model.TurnOnWhenSyncStarts;
        set => Set(Model.TurnOnWhenSyncStarts, value, v => Model.TurnOnWhenSyncStarts = v);
    }

    public double BrightnessPercent
    {
        get => Math.Round(Model.Brightness * 100);
        set => Set(Model.Brightness, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.Brightness = v);
    }

    public double RelativeBrightnessPercent
    {
        get => Math.Round(Model.RelativeBrightness * 100);
        set
        {
            var clamped = double.IsFinite(value) ? (float)Math.Clamp(Math.Round(value) / 100.0, 0.0, 1.0) : 0f;
            Set(Model.RelativeBrightness, clamped, v => Model.RelativeBrightness = v);
        }
    }

    public double RedGainPercent
    {
        get => Math.Round(Model.RedGain * 100);
        set => Set(Model.RedGain, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.RedGain = v);
    }

    public double GreenGainPercent
    {
        get => Math.Round(Model.GreenGain * 100);
        set => Set(Model.GreenGain, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.GreenGain = v);
    }

    public double BlueGainPercent
    {
        get => Math.Round(Model.BlueGain * 100);
        set => Set(Model.BlueGain, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.BlueGain = v);
    }

    public double ColorTemperatureK
    {
        get => Model.ColorTemperatureK;
        set => Set(
            Model.ColorTemperatureK,
            (int)Math.Clamp(Math.Round(value), ColorTemperature.MinKelvin, ColorTemperature.MaxKelvin),
            v => Model.ColorTemperatureK = v,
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
        set => Set(Model.Gamma, (float)Math.Clamp(Math.Round(value, 2), 0.5, 3.0), v => Model.Gamma = v);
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
        Refresh();
        NotifyModelChanged(nameof(Gamma));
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
        Refresh();
        NotifyModelChanged(nameof(Gamma));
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

    /// <summary>Forgets the cached shape after the model, segment count or calibration changed.</summary>
    public void InvalidateGeometry()
    {
        _physicalLayout = null;
        _visualToHardware = null;
        OnPropertyChanged(nameof(PhysicalLayout));
        OnPropertyChanged(nameof(VisualToHardware));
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
        }
    }

    partial void OnStateChanged(OutputState? value) => RaiseRuntimeDerived();

    [ObservableProperty]
    public partial string StatusText { get; private set; }

    partial void OnStatusTextChanged(string value) => RaiseRuntimeDerived();

    [ObservableProperty]
    public partial string RateText { get; private set; }

    partial void OnRateTextChanged(string value) => RaiseRuntimeDerived();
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
    /// True when an enabled light needs attention: it is retrying, unavailable, or connecting again after it had been
    /// running. A first connection is not a problem.
    /// </summary>
    public bool HasProblem => Enabled && (State is OutputState.Retrying or OutputState.Unavailable || (State == OutputState.Connecting && _wasRunning));

    public bool IsProblemError => State == OutputState.Unavailable;

    public string ProblemText => State == OutputState.Unavailable ? StatusText : "Reconnecting…";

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
        _physicalLayout = null;
        _visualToHardware = null;
        OnPropertyChanged(string.Empty);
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
        OnPropertyChanged(nameof(UpdatesText));
        OnPropertyChanged(nameof(DetailsLine));
        OnPropertyChanged(nameof(ListMeta));
    }

    /// <summary>The property name that triggered the current model-changed callback, or null for bulk/external updates.</summary>
    internal string? LastChangedProperty { get; private set; }

    protected override void OnModelChanged(string? propertyName) => NotifyModelChanged(propertyName);

    private void NotifyModelChanged(string? propertyName)
    {
        LastChangedProperty = propertyName;
        try
        {
            _changed(this);
        }
        finally
        {
            LastChangedProperty = null;
        }
    }
}

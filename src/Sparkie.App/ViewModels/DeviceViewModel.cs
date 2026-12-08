using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;

namespace Sparkie.App.ViewModels;

/// <summary>One configured light: edits write straight through to its <see cref="DeviceConfig"/>.</summary>
public sealed class DeviceViewModel : ObservableObject
{
    private readonly Action<DeviceViewModel> _changed;
    private OutputState? _state;
    private string _statusText = "Not syncing";
    private string _rateText = string.Empty;
    private IReadOnlyList<Rgb> _colors = [];
    private long _runningSince;

    public DeviceViewModel(DeviceConfig model, Action<DeviceViewModel> changed)
    {
        Model = model;
        _changed = changed;
    }

    public DeviceConfig Model { get; }

    public string Id => Model.Id;

    public string Name
    {
        get => Model.Name;
        set => Set(Model.Name, value ?? string.Empty, v => Model.Name = v, [nameof(Title)]);
    }

    public bool Enabled
    {
        get => Model.Enabled;
        set => Set(Model.Enabled, value, v => Model.Enabled = v, [nameof(Subtitle)]);
    }

    public string Sku
    {
        get => Model.Sku;
        set => Set(Model.Sku, (value ?? string.Empty).Trim().ToUpperInvariant(), v => Model.Sku = v, [nameof(ModelDescription), nameof(Subtitle), nameof(CanApplyModelDefaults)]);
    }

    public Choice<TransportKind> Transport
    {
        get => Choices.Find(Choices.Transports, Model.Transport);
        set => Set(Model.Transport, value?.Value ?? Model.Transport, v => Model.Transport = v, [nameof(IsLan), nameof(IsBle), nameof(TransportBadge), nameof(Subtitle), nameof(ChannelSummary), nameof(AddressHint)]);
    }

    public string Address
    {
        get => Model.Address;
        set => Set(Model.Address, (value ?? string.Empty).Trim(), v => Model.Address = v, [nameof(Subtitle)]);
    }

    public decimal? SegmentCount
    {
        get => Model.SegmentCount;
        set => Set(Model.SegmentCount, (int)Math.Clamp(value ?? 1, 1, 255), v => Model.SegmentCount = v, [nameof(ChannelSummary)]);
    }

    public Choice<LanStreamMode> LanMode
    {
        get => Choices.Find(Choices.LanModes, Model.LanMode);
        set => Set(Model.LanMode, value?.Value ?? Model.LanMode, v => Model.LanMode = v, [nameof(ChannelSummary), nameof(IsRazer)]);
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
        set => Set(Model.BleMode, value?.Value ?? Model.BleMode, v => Model.BleMode = v, [nameof(ChannelSummary)]);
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
        _changed(this);
    }

    public IReadOnlyList<Choice<TransportKind>> TransportChoices => Choices.Transports;

    public IReadOnlyList<Choice<LanStreamMode>> LanModeChoices => Choices.LanModes;

    public IReadOnlyList<Choice<BleStreamMode>> BleModeChoices => Choices.BleModes;

    public IReadOnlyList<Choice<BleEncryptionMode>> EncryptionChoices => Choices.Encryption;

    public string Title => string.IsNullOrWhiteSpace(Model.Name) ? "Unnamed light" : Model.Name;

    public bool IsLan => Model.Transport == TransportKind.Lan;

    public bool IsBle => Model.Transport == TransportKind.Ble;

    public bool IsRazer => Model.LanMode == LanStreamMode.Razer;

    public string TransportBadge => IsLan ? "Wi-Fi" : "Bluetooth";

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
            return count == 1 ? "Sends one colour for the whole light." : $"Sends {count} colours, one per segment.";
        }
    }

    public OutputState? State
    {
        get => _state;
        private set => SetProperty(ref _state, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string RateText
    {
        get => _rateText;
        private set => SetProperty(ref _rateText, value);
    }

    public IReadOnlyList<Rgb> Colors
    {
        get => _colors;
        private set => SetProperty(ref _colors, value);
    }

    /// <summary>Re-reads every property (after the model was changed in code, e.g. model defaults applied).</summary>
    public void Refresh() => OnPropertyChanged(string.Empty);

    public void ApplyRuntime(DeviceSnapshot snapshot, bool updateColors = true)
    {
        var now = Environment.TickCount64;
        if (snapshot.State == OutputState.Running && State != OutputState.Running)
        {
            _runningSince = now;
        }

        State = snapshot.State;
        StatusText = snapshot.Status;
        RateText = snapshot.State != OutputState.Running ? string.Empty
            : snapshot.FramesPerSecond >= 1 ? $"{snapshot.FramesPerSecond:0} fps · {snapshot.PacketsPerSecond:0} packets/s"

            // Colours that don't change aren't sent again (only kept alive), so a still screen is quiet, not stuck.
            // Rates need a second to settle after connecting, so say nothing until then.
            : now - _runningSince >= 2000 ? "Up to date: nothing new to send"
            : string.Empty;
        if (updateColors)
        {
            Colors = snapshot.Colors;
        }
    }

    /// <summary>Just the colours, for updates between status refreshes.</summary>
    public void ApplyColors(IReadOnlyList<Rgb> colors) => Colors = colors;

    public void ApplyRuntime(OutputState state, string status)
    {
        State = state;
        StatusText = status;
        RateText = string.Empty;
    }

    public void ClearRuntime(string status)
    {
        State = null;
        StatusText = status;
        RateText = string.Empty;
        Colors = [];
    }

    private void Set<T>(T current, T value, Action<T> assign, string[]? alsoChanged = null, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return;
        }

        assign(value);
        OnPropertyChanged(property);
        foreach (var other in alsoChanged ?? [])
        {
            OnPropertyChanged(other);
        }

        _changed(this);
    }
}

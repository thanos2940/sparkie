using Avalonia;
using Avalonia.Controls;
using Sparkie.App.ViewModels;

namespace Sparkie.App.Controls;

public partial class DeviceCalibrationSliders : UserControl
{
    public static readonly StyledProperty<DeviceViewModel?> DeviceProperty =
        AvaloniaProperty.Register<DeviceCalibrationSliders, DeviceViewModel?>(nameof(Device));

    public static readonly StyledProperty<bool> ShowWarmthProperty =
        AvaloniaProperty.Register<DeviceCalibrationSliders, bool>(nameof(ShowWarmth), true);

    public static readonly StyledProperty<bool> ShowBrightnessProperty =
        AvaloniaProperty.Register<DeviceCalibrationSliders, bool>(nameof(ShowBrightness), true);

    public static readonly StyledProperty<bool> ShowRelativeBrightnessProperty =
        AvaloniaProperty.Register<DeviceCalibrationSliders, bool>(nameof(ShowRelativeBrightness), true);

    public static readonly StyledProperty<bool> ShowGammaProperty =
        AvaloniaProperty.Register<DeviceCalibrationSliders, bool>(nameof(ShowGamma), true);

    public static readonly StyledProperty<bool> ShowRgbGainsProperty =
        AvaloniaProperty.Register<DeviceCalibrationSliders, bool>(nameof(ShowRgbGains), true);

    public DeviceCalibrationSliders()
    {
        InitializeComponent();
    }

    public DeviceViewModel? Device
    {
        get => GetValue(DeviceProperty);
        set => SetValue(DeviceProperty, value);
    }

    public bool ShowWarmth
    {
        get => GetValue(ShowWarmthProperty);
        set => SetValue(ShowWarmthProperty, value);
    }

    public bool ShowBrightness
    {
        get => GetValue(ShowBrightnessProperty);
        set => SetValue(ShowBrightnessProperty, value);
    }

    public bool ShowRelativeBrightness
    {
        get => GetValue(ShowRelativeBrightnessProperty);
        set => SetValue(ShowRelativeBrightnessProperty, value);
    }

    public bool ShowGamma
    {
        get => GetValue(ShowGammaProperty);
        set => SetValue(ShowGammaProperty, value);
    }

    public bool ShowRgbGains
    {
        get => GetValue(ShowRgbGainsProperty);
        set => SetValue(ShowRgbGainsProperty, value);
    }
}

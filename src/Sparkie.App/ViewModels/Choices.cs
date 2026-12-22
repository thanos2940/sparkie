using Sparkie.Core.Capture;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>An option in a drop-down: a value and the text shown for it.</summary>
public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public static class Choices
{
    public static readonly IReadOnlyList<Choice<TransportKind>> Transports =
    [
        new(TransportKind.Lan, "Wi-Fi (Govee LAN API)"),
        new(TransportKind.Ble, "Bluetooth"),
    ];

    public static readonly IReadOnlyList<Choice<LanStreamMode>> LanModes =
    [
        new(LanStreamMode.Razer, "Segments: DreamView streaming (recommended)"),
        new(LanStreamMode.ColorWc, "Single colour: official LAN command"),
        new(LanStreamMode.PtRealSegments, "Segments: Bluetooth commands over Wi-Fi (experimental)"),
    ];

    public static readonly IReadOnlyList<Choice<BleStreamMode>> BleModes =
    [
        new(BleStreamMode.Segments, "Segments (RGBIC strips, bars, TV backlights)"),
        new(BleStreamMode.SingleColorAlt, "Single colour (newer bulbs and strips)"),
        new(BleStreamMode.SingleColor, "Single colour (older lights)"),
        new(BleStreamMode.RazerExperimental, "DreamView streaming over Bluetooth (experimental)"),
    ];

    public static readonly IReadOnlyList<Choice<BleEncryptionMode>> Encryption =
    [
        new(BleEncryptionMode.Auto, "Automatic"),
        new(BleEncryptionMode.Off, "Off (older lights)"),
        new(BleEncryptionMode.On, "On (newer lights)"),
    ];

    public static readonly IReadOnlyList<Choice<EdgePreset>> Edges =
    [
        new(EdgePreset.Left, "Left edge"),
        new(EdgePreset.Top, "Top edge"),
        new(EdgePreset.Right, "Right edge"),
        new(EdgePreset.Bottom, "Bottom edge"),
        new(EdgePreset.FullScreen, "Whole screen"),
        new(EdgePreset.Center, "Centre"),
        new(EdgePreset.Custom, "Custom area"),
    ];

    public static readonly IReadOnlyList<Choice<StartCorner>> Corners =
    [
        new(StartCorner.BottomLeft, "Bottom-left corner"),
        new(StartCorner.TopLeft, "Top-left corner"),
        new(StartCorner.TopRight, "Top-right corner"),
        new(StartCorner.BottomRight, "Bottom-right corner"),
    ];

    public static readonly IReadOnlyList<Choice<CaptureBackendKind>> Backends =
    [
        new(CaptureBackendKind.Auto, "Automatic"),
        new(CaptureBackendKind.DesktopDuplication, "Desktop Duplication (fast, GPU)"),
        new(CaptureBackendKind.WindowsGraphicsCapture, "Windows Graphics Capture (GPU)"),
        new(CaptureBackendKind.Gdi, "GDI (compatible)"),
        new(CaptureBackendKind.TestRainbow, "Test pattern: rainbow"),
        new(CaptureBackendKind.TestEdges, "Test pattern: coloured edges"),
    ];

    public static readonly IReadOnlyList<Choice<int>> SampleWidths =
    [
        new(64, "64 px (lowest CPU)"),
        new(96, "96 px"),
        new(160, "160 px (default)"),
        new(240, "240 px"),
        new(320, "320 px (finest detail)"),
    ];

    public static Choice<T> Find<T>(IReadOnlyList<Choice<T>> choices, T value) =>
        choices.FirstOrDefault(c => EqualityComparer<T>.Default.Equals(c.Value, value)) ?? choices[0];
}

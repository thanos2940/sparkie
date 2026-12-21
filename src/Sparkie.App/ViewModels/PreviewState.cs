using CommunityToolkit.Mvvm.ComponentModel;
using Sparkie.App.Controls;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>What the screen previews draw: the latest captured frame and every light's zones and colours.</summary>
public sealed partial class PreviewState : ObservableObject
{
    public PreviewState()
    {
        Content = RectN.Full;
        Layers = [];
        AspectRatio = 16.0 / 9.0;
    }

    [ObservableProperty]
    public partial ScreenFrame? Frame { get; set; }

    [ObservableProperty]
    public partial RectN Content { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<PreviewLayer> Layers { get; set; }

    /// <summary>The average colour of the whole screen (black bars trimmed), or null when sync is off.</summary>
    [ObservableProperty]
    public partial Rgb? ScreenAverage { get; set; }

    [ObservableProperty]
    public partial double AspectRatio { get; set; }

    partial void OnFrameChanged(ScreenFrame? value)
    {
        if (value is { Width: > 0, Height: > 0 })
        {
            AspectRatio = value.Width / (double)value.Height;
        }
    }
}

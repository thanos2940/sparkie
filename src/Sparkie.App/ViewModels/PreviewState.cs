using CommunityToolkit.Mvvm.ComponentModel;
using Sparkie.App.Controls;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>What the screen previews draw: the latest captured frame and every light's zones and colours.</summary>
public sealed class PreviewState : ObservableObject
{
    private ScreenFrame? _frame;
    private RectN _content = RectN.Full;
    private IReadOnlyList<PreviewLayer> _layers = [];
    private double _aspectRatio = 16.0 / 9.0;
    private Rgb? _screenAverage;

    public ScreenFrame? Frame
    {
        get => _frame;
        set
        {
            if (SetProperty(ref _frame, value) && value is { Width: > 0, Height: > 0 })
            {
                AspectRatio = value.Width / (double)value.Height;
            }
        }
    }

    public RectN Content
    {
        get => _content;
        set => SetProperty(ref _content, value);
    }

    public IReadOnlyList<PreviewLayer> Layers
    {
        get => _layers;
        set => SetProperty(ref _layers, value);
    }

    /// <summary>The average colour of the whole screen (black bars trimmed), or null when sync is off.</summary>
    public Rgb? ScreenAverage
    {
        get => _screenAverage;
        set => SetProperty(ref _screenAverage, value);
    }

    public double AspectRatio
    {
        get => _aspectRatio;
        set => SetProperty(ref _aspectRatio, value);
    }
}

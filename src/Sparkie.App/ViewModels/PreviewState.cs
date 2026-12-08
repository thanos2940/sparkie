using CommunityToolkit.Mvvm.ComponentModel;
using Sparkie.App.Controls;
using Sparkie.Core.Capture;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>What the screen previews draw: the latest captured frame and every light's zones and colours.</summary>
public sealed class PreviewState : ObservableObject
{
    private ScreenFrame? _frame;
    private RectN _content = RectN.Full;
    private IReadOnlyList<PreviewLayer> _layers = [];
    private double _aspectRatio = 16.0 / 9.0;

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

    public double AspectRatio
    {
        get => _aspectRatio;
        set => SetProperty(ref _aspectRatio, value);
    }
}

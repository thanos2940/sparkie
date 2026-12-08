using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>One run of consecutive segments laid along an edge or area of the screen.</summary>
public sealed class RunViewModel : ObservableObject
{
    private readonly Action _changed;

    public RunViewModel(SegmentRun model, Action changed, Action<RunViewModel> remove)
    {
        Model = model;
        _changed = changed;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public IRelayCommand RemoveCommand { get; }

    public SegmentRun Model { get; }

    public IReadOnlyList<Choice<EdgePreset>> EdgeChoices => Choices.Edges;

    /// <summary>1-based number of the run's first segment, as shown to people.</summary>
    public decimal? FirstSegment
    {
        get => Model.Start + 1;
        set => Set(Model.Start, (int)Math.Clamp((value ?? 1) - 1, 0, 254), v => Model.Start = v, [nameof(Summary)]);
    }

    public decimal? Count
    {
        get => Model.Count;
        set => Set(Model.Count, (int)Math.Clamp(value ?? 1, 1, 255), v => Model.Count = v, [nameof(Summary)]);
    }

    public Choice<EdgePreset> Edge
    {
        get => Choices.Find(Choices.Edges, Model.Edge);
        set => Set(Model.Edge, value?.Value ?? Model.Edge, v => Model.Edge = v,
            [nameof(IsEdge), nameof(IsCustom), nameof(DirectionText), nameof(Summary)]);
    }

    public double FromPercent
    {
        get => Math.Round(Model.From * 100);
        set => Set(Model.From, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.From = v);
    }

    public double ToPercent
    {
        get => Math.Round(Model.To * 100);
        set => Set(Model.To, Math.Clamp(Math.Round(value) / 100, 0, 1), v => Model.To = v);
    }

    public double DepthPercent
    {
        get => Math.Round(Model.Depth * 100);
        set => Set(Model.Depth, Math.Clamp(Math.Round(value) / 100, 0.01, 1), v => Model.Depth = v);
    }

    public bool Reverse
    {
        get => Model.Reverse;
        set => Set(Model.Reverse, value, v => Model.Reverse = v, [nameof(DirectionText)]);
    }

    public double CustomXPercent
    {
        get => Math.Round(Model.CustomArea.X * 100);
        set => SetArea(Model.CustomArea with { X = Math.Clamp(value / 100, 0, 1) });
    }

    public double CustomYPercent
    {
        get => Math.Round(Model.CustomArea.Y * 100);
        set => SetArea(Model.CustomArea with { Y = Math.Clamp(value / 100, 0, 1) });
    }

    public double CustomWidthPercent
    {
        get => Math.Round(Model.CustomArea.W * 100);
        set => SetArea(Model.CustomArea with { W = Math.Clamp(value / 100, 0.01, 1) });
    }

    public double CustomHeightPercent
    {
        get => Math.Round(Model.CustomArea.H * 100);
        set => SetArea(Model.CustomArea with { H = Math.Clamp(value / 100, 0.01, 1) });
    }

    public bool CustomVertical
    {
        get => Model.CustomAxis == RunAxis.Vertical;
        set => Set(Model.CustomAxis, value ? RunAxis.Vertical : RunAxis.Horizontal, v => Model.CustomAxis = v, [nameof(DirectionText)]);
    }

    public bool IsEdge => Model.Edge is EdgePreset.Left or EdgePreset.Right or EdgePreset.Top or EdgePreset.Bottom;

    public bool IsCustom => Model.Edge == EdgePreset.Custom;

    public string DirectionText => Model.Resolve().Axis == RunAxis.Vertical
        ? (Model.Reverse ? "Bottom → top" : "Top → bottom")
        : (Model.Reverse ? "Right → left" : "Left → right");

    public string Summary => Model.Count == 1
        ? $"Segment {Model.Start + 1}"
        : $"Segments {Model.Start + 1}–{Model.Start + Model.Count}";

    private void SetArea(RectN area) => Set(Model.CustomArea, area, v => Model.CustomArea = v,
        [nameof(CustomXPercent), nameof(CustomYPercent), nameof(CustomWidthPercent), nameof(CustomHeightPercent)]);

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

        _changed();
    }
}

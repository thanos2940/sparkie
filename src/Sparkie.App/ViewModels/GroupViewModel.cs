using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>Segments of a light that act as one (one colour from their combined area).</summary>
public sealed class GroupViewModel(SegmentGroup model, Action<GroupViewModel> separate, Action<GroupViewModel>? select = null)
{
    public SegmentGroup Model { get; } = model;

    public string Description => SegmentGroups.Describe(Model);

    public IRelayCommand SeparateCommand => field ??= new RelayCommand(() => separate(this));

    /// <summary>Picks the group's segments (to give them a screen area, say).</summary>
    public IRelayCommand SelectCommand => field ??= new RelayCommand(() => select?.Invoke(this));
}

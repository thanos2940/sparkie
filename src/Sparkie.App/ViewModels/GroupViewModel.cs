using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>Segments of a light that act as one (one colour from their combined area).</summary>
public sealed class GroupViewModel(SegmentGroup model, Action<GroupViewModel> separate)
{
    public SegmentGroup Model { get; } = model;

    public string Description => SegmentGroups.Describe(Model);

    public IRelayCommand SeparateCommand => field ??= new RelayCommand(() => separate(this));
}

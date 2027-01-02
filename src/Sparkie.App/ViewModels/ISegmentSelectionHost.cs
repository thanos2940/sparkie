using System.Windows.Input;

namespace Sparkie.App.ViewModels;

/// <summary>
/// Shared selection contract for <see cref="Controls.SegmentPickerBar"/> so both Layout and Ambient pages can host it.
/// </summary>
public interface ISegmentSelectionHost
{
    ICommand SelectAllSegmentsCommand { get; }

    ICommand ClearSegmentSelectionCommand { get; }

    ICommand InvertSegmentSelectionCommand { get; }

    ICommand SelectUnplacedCommand { get; }

    string SelectUnplacedText { get; }

    bool HasUnplacedSegments { get; }

    ICommand SelectExcludedCommand { get; }

    string SelectExcludedText { get; }

    bool HasExcludedSegments { get; }

    IReadOnlyList<string> PartHeaders { get; }

    bool HasMultiplePartHeaders { get; }

    ICommand SelectPartCommand { get; }

    string SegmentRangeText { get; set; }

    ICommand SelectRangeCommand { get; }

    ICommand PickPreviousCommand { get; }

    ICommand PickNextCommand { get; }

    bool HasSelectedSegments { get; }

    string RangeError { get; }

    bool HasRangeError { get; }
}

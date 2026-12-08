using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>The Layout page: where each light's segments sit relative to the screen.</summary>
public sealed partial class LayoutPageViewModel : ObservableObject, IRunGrouping
{
    private readonly MainViewModel _main;
    private DeviceViewModel? _selectedDevice;
    private decimal? _combineFirst = 1;
    private decimal? _combineLast = 2;
    private string _groupStatus = string.Empty;
    private decimal? _perimeterLeft = 10;
    private decimal? _perimeterTop = 18;
    private decimal? _perimeterRight = 10;
    private decimal? _perimeterBottom = 18;
    private Choice<StartCorner> _perimeterStart = Choices.Corners[0];
    private bool _perimeterClockwise = true;
    private string _mappingSummary = string.Empty;
    private bool _hasMappingWarning;

    public LayoutPageViewModel(MainViewModel main)
    {
        _main = main;
        main.Devices.CollectionChanged += (_, _) =>
        {
            if (SelectedDevice is null || !main.Devices.Contains(SelectedDevice))
            {
                SelectedDevice = main.Devices.FirstOrDefault();
            }

            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
        };
        SelectedDevice = main.Devices.FirstOrDefault();
    }

    public MainViewModel Main => _main;

    public ObservableCollection<DeviceViewModel> Devices => _main.Devices;

    public ObservableCollection<RunViewModel> Runs { get; } = [];

    /// <summary>The selected light's segments that act as one.</summary>
    public ObservableCollection<GroupViewModel> Groups { get; } = [];

    public bool HasGroups => Groups.Count > 0;

    /// <summary>First segment (1-based) of the range to combine.</summary>
    public decimal? CombineFirst
    {
        get => _combineFirst;
        set => SetProperty(ref _combineFirst, Math.Clamp(value ?? 1, 1, 255));
    }

    /// <summary>Last segment (1-based) of the range to combine.</summary>
    public decimal? CombineLast
    {
        get => _combineLast;
        set => SetProperty(ref _combineLast, Math.Clamp(value ?? 1, 1, 255));
    }

    public string GroupStatus
    {
        get => _groupStatus;
        private set
        {
            if (SetProperty(ref _groupStatus, value))
            {
                OnPropertyChanged(nameof(HasGroupStatus));
            }
        }
    }

    public bool HasGroupStatus => GroupStatus.Length > 0;

    public IReadOnlyList<Choice<StartCorner>> CornerChoices => Choices.Corners;

    public bool HasDevices => Devices.Count > 0;

    public bool HasNoDevices => Devices.Count == 0;

    public DeviceViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedDeviceId));
                if (value is not null)
                {
                    SeedPerimeter(value.Model.SegmentCount);
                }

                RebuildRuns();
            }
        }
    }

    public bool HasSelection => SelectedDevice is not null;

    public string? SelectedDeviceId => SelectedDevice?.Id;

    public string MappingSummary
    {
        get => _mappingSummary;
        private set => SetProperty(ref _mappingSummary, value);
    }

    public bool HasMappingWarning
    {
        get => _hasMappingWarning;
        private set => SetProperty(ref _hasMappingWarning, value);
    }

    public decimal? PerimeterLeft
    {
        get => _perimeterLeft;
        set => SetPerimeter(ref _perimeterLeft, value);
    }

    public decimal? PerimeterTop
    {
        get => _perimeterTop;
        set => SetPerimeter(ref _perimeterTop, value);
    }

    public decimal? PerimeterRight
    {
        get => _perimeterRight;
        set => SetPerimeter(ref _perimeterRight, value);
    }

    public decimal? PerimeterBottom
    {
        get => _perimeterBottom;
        set => SetPerimeter(ref _perimeterBottom, value);
    }

    public Choice<StartCorner> PerimeterStart
    {
        get => _perimeterStart;
        set => SetProperty(ref _perimeterStart, value ?? Choices.Corners[0]);
    }

    public bool PerimeterClockwise
    {
        get => _perimeterClockwise;
        set => SetProperty(ref _perimeterClockwise, value);
    }

    public int PerimeterTotal => (int)((PerimeterLeft ?? 0) + (PerimeterTop ?? 0) + (PerimeterRight ?? 0) + (PerimeterBottom ?? 0));

    public string PerimeterTotalText
    {
        get
        {
            var segments = SelectedDevice?.Model.SegmentCount ?? 0;
            return PerimeterTotal == segments
                ? $"Uses all {segments} segments."
                : $"Uses {PerimeterTotal} segments; this light has {segments}.";
        }
    }

    [RelayCommand]
    private void ApplyEdge(string? edge)
    {
        if (SelectedDevice is not { } device || !Enum.TryParse<EdgePreset>(edge, out var preset))
        {
            return;
        }

        // Vertical edges count bottom to top by default: most strips and bars start at the bottom.
        var reverse = preset is EdgePreset.Left or EdgePreset.Right;
        SetRuns(device, [LayoutBuilder.EdgeRun(preset, device.Model.SegmentCount, reverse)]);
    }

    [RelayCommand]
    private void ApplySideBars()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var total = Math.Max(2, device.Model.SegmentCount);
        var first = total / 2;
        SetRuns(device,
        [
            new SegmentRun { Start = 0, Count = first, Edge = EdgePreset.Left, Reverse = true, Depth = 0.2 },
            new SegmentRun { Start = first, Count = total - first, Edge = EdgePreset.Right, Reverse = true, Depth = 0.2 },
        ]);
    }

    [RelayCommand]
    private void ApplyPerimeter()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var runs = LayoutBuilder.Perimeter(
            (int)(PerimeterLeft ?? 0), (int)(PerimeterTop ?? 0), (int)(PerimeterRight ?? 0), (int)(PerimeterBottom ?? 0),
            PerimeterStart.Value, PerimeterClockwise);
        if (runs.Count > 0)
        {
            SetRuns(device, runs);
        }
    }

    [RelayCommand]
    private void AddRun()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var next = device.Model.Runs.Count == 0 ? 0 : device.Model.Runs.Max(r => r.Start + r.Count);
        var start = Math.Min(next, Math.Max(0, device.Model.SegmentCount - 1));
        var count = Math.Max(1, device.Model.SegmentCount - start);
        device.Model.Runs.Add(new SegmentRun { Start = start, Count = count, Edge = EdgePreset.Bottom });
        RebuildRuns();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void RemoveRun(RunViewModel? run)
    {
        if (SelectedDevice is not { } device || run is null)
        {
            return;
        }

        device.Model.Runs.Remove(run.Model);
        RebuildRuns();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void ReverseAll()
    {
        if (SelectedDevice is not { } device || device.Model.Runs.Count == 0)
        {
            return;
        }

        // Mirror the whole strip: every run flips direction, the run order reverses, and combined groups remap.
        var total = device.Model.Runs.Max(r => r.Start + r.Count);
        foreach (var run in device.Model.Runs)
        {
            run.Reverse = !run.Reverse;
            run.Start = total - run.Start - run.Count;
        }

        device.Model.Runs.Sort((a, b) => a.Start.CompareTo(b.Start));
        foreach (var group in device.Model.Groups)
        {
            group.Start = total - group.Start - group.Count;
        }

        device.Model.Groups.RemoveAll(g => g.Start < 0 || g.Start + g.Count > total);
        device.Model.Groups.Sort((a, b) => a.Start.CompareTo(b.Start));
        RebuildRuns();
        _main.NotifyDeviceChanged(device);
    }

    [RelayCommand]
    private void Combine()
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        var segments = device.Model.SegmentCount;
        var first = (int)(CombineFirst ?? 1);
        var last = (int)(CombineLast ?? 1);
        if (last < first)
        {
            (first, last) = (last, first);
        }

        last = Math.Min(last, segments);
        if (first >= last)
        {
            GroupStatus = segments < 2
                ? "This light has only one segment."
                : $"Pick two or more segments, from 1 to {segments}.";
            return;
        }

        var replaced = SegmentGroups.Combine(device.Model.Groups, first - 1, last - first + 1);
        GroupStatus = replaced.Count == 0
            ? $"Segments {first}–{last} now act as one."
            : $"Segments {first}–{last} now act as one (replacing {string.Join(", ", replaced.Select(g => $"{g.Start + 1}–{g.End}"))}).";
        OnGroupsChanged(device);
    }

    /// <summary>Re-reads the selected light's runs (after they were changed elsewhere).</summary>
    public void Refresh() => RebuildRuns();

    bool IRunGrouping.IsGrouped(int start, int count) =>
        SelectedDevice?.Model.Groups.Any(g => g.Start == start && g.Count == count) ?? false;

    void IRunGrouping.SetGrouped(int start, int count, bool grouped)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        if (grouped)
        {
            SegmentGroups.Combine(device.Model.Groups, start, count);
        }
        else
        {
            device.Model.Groups.RemoveAll(g => g.Start == start && g.Count == count);
        }

        GroupStatus = string.Empty;
        OnGroupsChanged(device);
    }

    private void Separate(GroupViewModel group)
    {
        if (SelectedDevice is not { } device)
        {
            return;
        }

        device.Model.Groups.Remove(group.Model);
        GroupStatus = $"{group.Description} show their own colours again.";
        OnGroupsChanged(device);
    }

    private void OnGroupsChanged(DeviceViewModel device)
    {
        RebuildGroups();
        foreach (var run in Runs)
        {
            run.RefreshGrouping();
        }

        _main.NotifyDeviceChanged(device);
    }

    private void RebuildGroups()
    {
        Groups.Clear();
        if (SelectedDevice is { } device)
        {
            foreach (var group in device.Model.Groups.OrderBy(g => g.Start))
            {
                Groups.Add(new GroupViewModel(group, Separate));
            }
        }

        OnPropertyChanged(nameof(HasGroups));
    }

    private void SetRuns(DeviceViewModel device, List<SegmentRun> runs)
    {
        device.Model.Runs = runs;
        device.Model.Groups.Clear();
        RebuildRuns();
        _main.NotifyDeviceChanged(device);
    }

    private void SeedPerimeter(int total)
    {
        int left, top, right, bottom;
        if (total <= 0)
        {
            left = top = right = bottom = 0;
        }
        else if (total < 4)
        {
            left = total >= 2 ? 1 : 0;
            top = total >= 1 ? 1 : 0;
            right = total >= 3 ? 1 : 0;
            bottom = 0;
        }
        else
        {
            var side = Math.Max(1, (int)Math.Round(total * 9.0 / 50.0));
            var horizontal = Math.Max(2, total - (2 * side));
            left = side;
            right = side;
            top = (horizontal + 1) / 2;
            bottom = horizontal - top;
        }

        _perimeterLeft = left;
        _perimeterTop = top;
        _perimeterRight = right;
        _perimeterBottom = bottom;
        OnPropertyChanged(nameof(PerimeterLeft));
        OnPropertyChanged(nameof(PerimeterTop));
        OnPropertyChanged(nameof(PerimeterRight));
        OnPropertyChanged(nameof(PerimeterBottom));
        OnPropertyChanged(nameof(PerimeterTotal));
        OnPropertyChanged(nameof(PerimeterTotalText));
    }

    private void RebuildRuns()
    {
        Runs.Clear();
        if (SelectedDevice is { } device)
        {
            foreach (var run in device.Model.Runs)
            {
                Runs.Add(new RunViewModel(run, () => OnRunChanged(device), RemoveRun, this));
            }
        }

        RebuildGroups();
        GroupStatus = string.Empty;
        UpdateSummary();
        OnPropertyChanged(nameof(PerimeterTotalText));
    }

    private void OnRunChanged(DeviceViewModel device)
    {
        UpdateSummary();
        _main.NotifyDeviceChanged(device);
    }

    private void UpdateSummary()
    {
        if (SelectedDevice is not { } device)
        {
            MappingSummary = string.Empty;
            HasMappingWarning = false;
            return;
        }

        var count = device.Model.SegmentCount;
        var covered = new int[count];
        foreach (var run in device.Model.Runs)
        {
            for (var i = 0; i < run.Count; i++)
            {
                var segment = run.Start + i;
                if (segment >= 0 && segment < count)
                {
                    covered[segment]++;
                }
            }
        }

        var unmapped = Ranges(Enumerable.Range(0, count).Where(i => covered[i] == 0));
        var overlapping = Ranges(Enumerable.Range(0, count).Where(i => covered[i] > 1));
        var beyond = device.Model.Runs.Any(r => r.Start + r.Count > count);
        var problems = new List<string>();
        if (unmapped.Length > 0)
        {
            problems.Add($"Segments {unmapped} aren't placed and will stay dark.");
        }

        if (overlapping.Length > 0)
        {
            problems.Add($"Segments {overlapping} are in more than one run (the last run wins).");
        }

        if (beyond)
        {
            problems.Add($"Some runs go past segment {count}; raise the segment count on the Lights page if the light has more.");
        }

        HasMappingWarning = problems.Count > 0;
        MappingSummary = problems.Count > 0
            ? string.Join(" ", problems)
            : count == 1 ? "The light's colour is the average of its area." : $"All {count} segments are placed.";
    }

    private static string Ranges(IEnumerable<int> indices)
    {
        var parts = new List<string>();
        int? start = null, end = null;
        foreach (var i in indices)
        {
            if (start is null)
            {
                start = end = i;
            }
            else if (i == end + 1)
            {
                end = i;
            }
            else
            {
                parts.Add(Format(start.Value, end!.Value));
                start = end = i;
            }
        }

        if (start is not null)
        {
            parts.Add(Format(start.Value, end!.Value));
        }

        return string.Join(", ", parts);

        static string Format(int a, int b) => a == b ? $"{a + 1}" : $"{a + 1}–{b + 1}";
    }

    private void SetPerimeter(ref decimal? field, decimal? value)
    {
        if (SetProperty(ref field, Math.Clamp(value ?? 0, 0, 255)))
        {
            OnPropertyChanged(nameof(PerimeterTotal));
            OnPropertyChanged(nameof(PerimeterTotalText));
        }
    }
}

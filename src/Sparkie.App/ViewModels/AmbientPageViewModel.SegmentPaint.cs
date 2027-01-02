using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;

namespace Sparkie.App.ViewModels;

public enum SegmentPaintTool
{
    SelectAndFill,
    Brush,
    Eyedropper,
    Eraser,
}

public sealed partial class AmbientPageViewModel : ISegmentSelectionHost
{
    private static readonly DeviceConfig DefaultPaintPreviewDevice = new()
    {
        Name = "Strip",
        SegmentCount = 15,
    };

    private SegmentPaintTool _activePaintTool = SegmentPaintTool.Brush;
    private Rgb _paintBrushColor = new(45, 212, 191);
    private DevicePhysicalLayout? _paintDeviceLayout;
    private Rgb[] _paintPreviewColors = [];
    private int[] _paintSelectedSegments = [];
    private int[] _paintExcludedSegments = [];
    private int[]? _paintGroupIds;
    private string _paintSegmentRangeText = string.Empty;
    private Color? _lastPaintBaseBrushColor;
    private IBrush _paintBaseColorBrush = Brushes.Transparent;

    ICommand ISegmentSelectionHost.SelectAllSegmentsCommand => SelectAllSegmentsCommand;

    ICommand ISegmentSelectionHost.ClearSegmentSelectionCommand => ClearSegmentSelectionCommand;

    ICommand ISegmentSelectionHost.InvertSegmentSelectionCommand => InvertSegmentSelectionCommand;

    ICommand ISegmentSelectionHost.SelectUnplacedCommand => SelectUnplacedCommand;

    ICommand ISegmentSelectionHost.SelectExcludedCommand => SelectExcludedCommand;

    ICommand ISegmentSelectionHost.SelectPartCommand => SelectPartCommand;

    ICommand ISegmentSelectionHost.SelectRangeCommand => SelectRangeCommand;

    ICommand ISegmentSelectionHost.PickPreviousCommand => PickPreviousCommand;

    ICommand ISegmentSelectionHost.PickNextCommand => PickNextCommand;

    public ObservableCollection<LightingSwatchItemViewModel> PaintColorSwatches { get; } = [];

    public bool IsSegmentPaintMode
    {
        get => _activeAmbientTab == LightingMode.SegmentPaint;
        set
        {
            if (value)
            {
                SetTab(LightingMode.SegmentPaint);
            }
        }
    }

    public SegmentPaintTool ActivePaintTool
    {
        get => _activePaintTool;
        set
        {
            if (!SetProperty(ref _activePaintTool, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsSelectAndFillTool));
            OnPropertyChanged(nameof(IsBrushTool));
            OnPropertyChanged(nameof(IsEyedropperTool));
            OnPropertyChanged(nameof(IsEraserTool));
            OnPropertyChanged(nameof(IsPaintCanvasDirectMode));
            OnPropertyChanged(nameof(AllowPaintCanvasDrag));
        }
    }

    public bool IsSelectAndFillTool
    {
        get => _activePaintTool == SegmentPaintTool.SelectAndFill;
        set
        {
            if (value)
            {
                ActivePaintTool = SegmentPaintTool.SelectAndFill;
            }
        }
    }

    public bool IsBrushTool
    {
        get => _activePaintTool == SegmentPaintTool.Brush;
        set
        {
            if (value)
            {
                ActivePaintTool = SegmentPaintTool.Brush;
            }
        }
    }

    public bool IsEyedropperTool
    {
        get => _activePaintTool == SegmentPaintTool.Eyedropper;
        set
        {
            if (value)
            {
                ActivePaintTool = SegmentPaintTool.Eyedropper;
            }
        }
    }

    public bool IsEraserTool
    {
        get => _activePaintTool == SegmentPaintTool.Eraser;
        set
        {
            if (value)
            {
                ActivePaintTool = SegmentPaintTool.Eraser;
            }
        }
    }

    public bool IsPaintCanvasDirectMode => _activePaintTool != SegmentPaintTool.SelectAndFill;

    public bool AllowPaintCanvasDrag => _activePaintTool is SegmentPaintTool.Brush or SegmentPaintTool.Eraser;

    public Rgb PaintBrushColor => _paintBrushColor;

    public DevicePhysicalLayout? PaintDeviceLayout => _paintDeviceLayout;

    public IReadOnlyList<Rgb> PaintPreviewColors => _paintPreviewColors;

    public IReadOnlyList<int> PaintSelectedSegments
    {
        get => _paintSelectedSegments;
        set
        {
            var next = NormalizeSelectionIndices(value, _paintDeviceLayout?.Nodes.Count ?? 0);
            if (AreIntListsEqual(_paintSelectedSegments, next))
            {
                return;
            }

            _paintSelectedSegments = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedSegments));
            OnPropertyChanged(nameof(PaintSelectionSummary));
            OnPropertyChanged(nameof(CanFillSelectedSegments));
            FillSelectedSegmentsCommand.NotifyCanExecuteChanged();
            SyncPaintRangeTextFromSelection();
        }
    }

    public IReadOnlyList<int> PaintExcludedSegments => _paintExcludedSegments;

    public IReadOnlyList<int>? PaintGroupIds => _paintGroupIds;

    public string PaintCanvasTitle
    {
        get
        {
            var count = _paintDeviceLayout?.Nodes.Count ?? 1;
            var segWord = count == 1 ? "segment" : "addressable segments";
            if (_selectedTarget.Device is { } device)
            {
                return $"{device.Title} · {count} {segWord}";
            }

            if (_selectedTarget.RoomName is { } roomName)
            {
                var preview = ResolvePaintPreviewDevice();
                return preview is not null
                    ? $"{roomName} · {preview.Title} ({count} {segWord})"
                    : $"{roomName} · {count} {segWord}";
            }

            var defaultPreview = ResolvePaintPreviewDevice();
            return defaultPreview is not null
                ? $"All lights · {defaultPreview.Title} ({count} {segWord})"
                : $"All lights · {count} {segWord}";
        }
    }

    public string PaintSelectionSummary => _paintSelectedSegments.Length == 0
        ? "No segments selected"
        : $"Selected: {SegmentGroups.Ranges(_paintSelectedSegments)} ({_paintSelectedSegments.Length} {(_paintSelectedSegments.Length == 1 ? "segment" : "segments")})";

    public bool CanFillSelectedSegments => _paintSelectedSegments.Length > 0;

    public string PaintBaseColorHex => GetTargetPaintBaseColor().ToHex();

    public IBrush PaintBaseColorBrush => _paintBaseColorBrush;

    public bool ShowSingleSegmentPaintNotice => !string.IsNullOrEmpty(SingleSegmentPaintNoticeText);

    public string SingleSegmentPaintNoticeText
    {
        get
        {
            if (_selectedTarget.Device is { } device)
            {
                return IsWholeLightOrSingleSegment(device.Model)
                    ? $"{device.Title} only supports one colour ({DescribeSingleSegmentReason(device.Model)}). It will show the base colour."
                    : string.Empty;
            }

            var scopedDevices = _selectedTarget.IsRoom
                ? GetSelectedRoomDevices()
                : [.. _main.Devices];
            if (scopedDevices.Count == 0)
            {
                return string.Empty;
            }

            var singleSegmentDevices = new List<string>();
            foreach (var d in scopedDevices)
            {
                if (IsWholeLightOrSingleSegment(d.Model))
                {
                    singleSegmentDevices.Add(d.Title);
                }
            }

            if (singleSegmentDevices.Count == 0)
            {
                return string.Empty;
            }

            if (singleSegmentDevices.Count == scopedDevices.Count)
            {
                return "Single-segment lights show one colour (the base colour).";
            }

            return singleSegmentDevices.Count == 1
                ? $"{singleSegmentDevices[0]} is a single-segment light and will show the base colour while multi-segment lights show painted segments."
                : $"{singleSegmentDevices.Count} single-segment lights ({string.Join(", ", singleSegmentDevices)}) will show the base colour while multi-segment lights show painted segments.";
        }
    }

    // ---- ISegmentSelectionHost --------------------------------------------------------------------

    public bool HasUnplacedSegments { get; }

    public string SelectUnplacedText { get; } = string.Empty;

    public bool HasExcludedSegments => _paintExcludedSegments.Length > 0;

    public string SelectExcludedText => $"Turned off ({_paintExcludedSegments.Length})";

    public IReadOnlyList<string> PartHeaders => _paintDeviceLayout?.PartHeaders ?? [];

    public bool HasMultiplePartHeaders => PartHeaders.Count > 1;

    public string SegmentRangeText
    {
        get => _paintSegmentRangeText;
        set
        {
            if (SetProperty(ref _paintSegmentRangeText, value ?? string.Empty))
            {
                RangeError = string.Empty;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRangeError))]
    public partial string RangeError { get; private set; }

    public bool HasRangeError => RangeError.Length > 0;

    public bool HasSelectedSegments => _paintSelectedSegments.Length > 0;

    [RelayCommand]
    private void SelectAllSegments()
    {
        var count = _paintDeviceLayout?.Nodes.Count ?? 0;
        if (count > 0)
        {
            PaintSelectedSegments = Enumerable.Range(0, count).ToArray();
        }
    }

    [RelayCommand]
    private void ClearSegmentSelection() => PaintSelectedSegments = [];

    [RelayCommand]
    private void InvertSegmentSelection()
    {
        var count = _paintDeviceLayout?.Nodes.Count ?? 0;
        if (count == 0)
        {
            return;
        }

        var current = new HashSet<int>(_paintSelectedSegments);
        PaintSelectedSegments = Enumerable.Range(0, count).Where(i => !current.Contains(i)).ToArray();
    }

    [RelayCommand]
    private static void SelectUnplaced()
    {
    }

    [RelayCommand]
    private void SelectExcluded()
    {
        if (_paintExcludedSegments.Length > 0)
        {
            PaintSelectedSegments = [.. _paintExcludedSegments];
        }
    }

    [RelayCommand]
    private void SelectPart(string? partHeader)
    {
        if (_paintDeviceLayout is null || string.IsNullOrWhiteSpace(partHeader))
        {
            return;
        }

        PaintSelectedSegments = _paintDeviceLayout.Nodes
            .Where(n => string.Equals(n.PartLabel, partHeader, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.VisualIndex)
            .OrderBy(i => i)
            .ToArray();
    }

    [RelayCommand]
    private void SelectRange()
    {
        var count = _paintDeviceLayout?.Nodes.Count ?? 0;
        if (count == 0)
        {
            return;
        }

        if (!SegmentGroups.TryParseRanges(SegmentRangeText, count, out var segments, out var error))
        {
            RangeError = error;
            return;
        }

        RangeError = string.Empty;
        PaintSelectedSegments = segments;
    }

    [RelayCommand]
    private void PickPrevious() => ShiftPaintSelection(-1);

    [RelayCommand]
    private void PickNext() => ShiftPaintSelection(1);

    private void ShiftPaintSelection(int direction)
    {
        var count = _paintDeviceLayout?.Nodes.Count ?? 0;
        if (count == 0 || _paintSelectedSegments.Length == 0)
        {
            return;
        }

        var span = _paintSelectedSegments.Max() - _paintSelectedSegments.Min() + 1;
        var shifted = _paintSelectedSegments
            .Select(i => i + (direction * span))
            .Where(i => i >= 0 && i < count)
            .Order()
            .ToArray();
        if (shifted.Length > 0)
        {
            PaintSelectedSegments = shifted;
        }
    }

    // ---- Paint Actions ----------------------------------------------------------------------------

    [RelayCommand]
    private void PaintNode(int visualIndex)
    {
        var count = _paintDeviceLayout?.Nodes.Count ?? 0;
        if ((uint)visualIndex >= (uint)count || visualIndex > SegmentPaintSettings.MaxSegmentIndex)
        {
            return;
        }

        switch (_activePaintTool)
        {
            case SegmentPaintTool.Eyedropper:
                var sampled = ResolveTargetSegmentColor(visualIndex);
                SetPaintBrushColor(sampled, updateHsb: true, fillIfSelecting: false);
                break;

            case SegmentPaintTool.Brush:
                ApplyPaintMutation(paint =>
                {
                    if (_paintBrushColor == paint.BaseColor)
                    {
                        paint.SegmentColors.Remove(visualIndex);
                    }
                    else
                    {
                        paint.SegmentColors[visualIndex] = _paintBrushColor;
                    }
                });
                break;

            case SegmentPaintTool.Eraser:
                ApplyPaintMutation(paint => paint.SegmentColors.Remove(visualIndex));
                break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanFillSelectedSegments))]
    private void FillSelectedSegments()
    {
        if (_paintSelectedSegments.Length == 0)
        {
            return;
        }

        var indices = _paintSelectedSegments;
        var color = _paintBrushColor;
        ApplyPaintMutation(paint =>
        {
            for (var i = 0; i < indices.Length; i++)
            {
                var idx = indices[i];
                if ((uint)idx > (uint)SegmentPaintSettings.MaxSegmentIndex)
                {
                    continue;
                }

                if (color == paint.BaseColor)
                {
                    paint.SegmentColors.Remove(idx);
                }
                else
                {
                    paint.SegmentColors[idx] = color;
                }
            }
        });
    }

    [RelayCommand]
    private void SetBaseColorFromBrush()
    {
        var color = _paintBrushColor;
        ApplyPaintMutation(paint =>
        {
            paint.BaseColor = color;
            paint.Normalize();
        });
    }

    [RelayCommand]
    private void ClearAllPaintedSegments()
    {
        ApplyPaintMutation(static paint => paint.SegmentColors.Clear());
    }

    public void SelectPaintSwatch(LightingSwatch swatch) => SelectPaintSwatch(swatch.Color);

    public void SelectPaintSwatch(Rgb color) => SetPaintBrushColor(color, updateHsb: true, fillIfSelecting: true);

    private void InitializeSegmentPaintMode()
    {
        RangeError = string.Empty;
        _paintBrushColor = TargetLighting.SegmentPaint?.BaseColor ?? TargetLighting.SolidColor;
        foreach (var swatch in LightingScenes.ColorSwatches)
        {
            PaintColorSwatches.Add(new LightingSwatchItemViewModel(swatch, SelectPaintSwatch));
        }

        if (LightingScenes.WhiteSwatches.Count > 0)
        {
            PaintColorSwatches.Add(new LightingSwatchItemViewModel(LightingScenes.WhiteSwatches[0], SelectPaintSwatch));
        }

        RefreshSegmentPaintState(syncSelection: false);
    }

    private void SetPaintBrushColor(Rgb color, bool updateHsb, bool fillIfSelecting)
    {
        _paintBrushColor = color;
        OnPropertyChanged(nameof(PaintBrushColor));
        if (_activeAmbientTab == LightingMode.SegmentPaint)
        {
            SyncFromSolidColor(color, solidKelvin: null, updateHsb);
        }

        RefreshPaintSwatchSelections();
        if (fillIfSelecting && _activePaintTool == SegmentPaintTool.SelectAndFill && _paintSelectedSegments.Length > 0)
        {
            FillSelectedSegments();
        }
    }

    private void ApplyPaintMutation(Action<SegmentPaintSettings> mutate)
    {
        var modeChanged = AnyTargetDiffers(static l => l.Mode != LightingMode.SegmentPaint);
        var shouldActivate = IsTargetingAllLights
            ? (!IsAmbientActive || TargetLighting.Mode != LightingMode.SegmentPaint)
            : (!_main.IsSyncing || modeChanged);
        if (shouldActivate)
        {
            SetActiveAmbientTab(LightingMode.SegmentPaint);
        }

        MutateTargetLighting(
            differs: null,
            apply: editable =>
            {
                var paint = editable.GetOrCreateSegmentPaint();
                mutate(paint);
                paint.Normalize();
                if (shouldActivate)
                {
                    editable.Mode = LightingMode.SegmentPaint;
                }
            },
            notifySpecific: () =>
            {
                RefreshSegmentPaintColorsAndBase();
                if (shouldActivate)
                {
                    OnPropertyChanged(nameof(IsSolidMode));
                    OnPropertyChanged(nameof(IsGradientMode));
                    OnPropertyChanged(nameof(IsSceneMode));
                    OnPropertyChanged(nameof(IsHardwareMode));
                    OnPropertyChanged(nameof(IsDeviceSceneMode));
                    OnPropertyChanged(nameof(IsSegmentPaintMode));
                }
            },
            updateEngineImmediately: !shouldActivate,
            commitConfig: !shouldActivate);

        if (shouldActivate)
        {
            _ = EnsureAmbientRunningAsync(modeChanged);
        }
    }

    private void RefreshSegmentPaintState(bool syncSelection = true)
    {
        var previewDevice = ResolvePaintPreviewDevice();
        var layout = previewDevice is not null
            ? DeviceGeometryBuilder.Build(previewDevice.Model)
            : DeviceGeometryBuilder.Build(DefaultPaintPreviewDevice);

        var count = Math.Max(1, layout.Nodes.Count);
        _paintDeviceLayout = layout;
        _paintExcludedSegments = previewDevice is not null && previewDevice.Model.ExcludedSegments is { Count: > 0 } excluded
            ? excluded.Where(i => (uint)i < (uint)count).Distinct().Order().ToArray()
            : [];
        _paintGroupIds = BuildPaintGroupIds(previewDevice?.Model.Groups, count);

        if (syncSelection)
        {
            var clamped = NormalizeSelectionIndices(_paintSelectedSegments, count);
            if (!AreIntListsEqual(_paintSelectedSegments, clamped))
            {
                _paintSelectedSegments = clamped;
                OnPropertyChanged(nameof(PaintSelectedSegments));
                OnPropertyChanged(nameof(HasSelectedSegments));
                OnPropertyChanged(nameof(PaintSelectionSummary));
                OnPropertyChanged(nameof(CanFillSelectedSegments));
                FillSelectedSegmentsCommand.NotifyCanExecuteChanged();
                SyncPaintRangeTextFromSelection();
            }
        }

        OnPropertyChanged(nameof(PaintDeviceLayout));
        OnPropertyChanged(nameof(PaintExcludedSegments));
        OnPropertyChanged(nameof(PaintGroupIds));
        OnPropertyChanged(nameof(PaintCanvasTitle));
        OnPropertyChanged(nameof(HasExcludedSegments));
        OnPropertyChanged(nameof(SelectExcludedText));
        OnPropertyChanged(nameof(PartHeaders));
        OnPropertyChanged(nameof(HasMultiplePartHeaders));
        OnPropertyChanged(nameof(ShowSingleSegmentPaintNotice));
        OnPropertyChanged(nameof(SingleSegmentPaintNoticeText));

        RefreshSegmentPaintColorsAndBase();
        RefreshPaintSwatchSelections();
    }

    private void RefreshSegmentPaintColorsAndBase()
    {
        var count = Math.Max(1, _paintDeviceLayout?.Nodes.Count ?? 1);
        var baseColor = GetTargetPaintBaseColor();
        var segmentColors = TargetLighting.SegmentPaint?.SegmentColors;
        var next = new Rgb[count];
        for (var i = 0; i < count; i++)
        {
            next[i] = segmentColors is not null && segmentColors.TryGetValue(i, out var painted)
                ? painted
                : baseColor;
        }

        _paintPreviewColors = next;
        UpdatePaintBaseColorBrush(baseColor);
        OnPropertyChanged(nameof(PaintPreviewColors));
        OnPropertyChanged(nameof(PaintBaseColorHex));
        OnPropertyChanged(nameof(PaintBaseColorBrush));
    }

    private void UpdatePaintBaseColorBrush(Rgb baseColor)
    {
        var avaloniaColor = Color.FromRgb(baseColor.R, baseColor.G, baseColor.B);
        if (_lastPaintBaseBrushColor == avaloniaColor)
        {
            return;
        }

        _lastPaintBaseBrushColor = avaloniaColor;
        _paintBaseColorBrush = new ImmutableSolidColorBrush(avaloniaColor);
    }

    private void RefreshPaintSwatchSelections()
    {
        for (var i = 0; i < PaintColorSwatches.Count; i++)
        {
            PaintColorSwatches[i].IsSelected = PaintColorSwatches[i].Rgb == _paintBrushColor;
        }
    }

    private Rgb GetTargetPaintBaseColor() => TargetLighting.SegmentPaint?.BaseColor ?? TargetLighting.SolidColor;

    private Rgb ResolveTargetSegmentColor(int visualIndex)
    {
        var paint = TargetLighting.SegmentPaint;
        return paint is not null ? paint.ResolveColor(visualIndex) : TargetLighting.SolidColor;
    }

    private DeviceViewModel? ResolvePaintPreviewDevice()
    {
        if (_selectedTarget.Device is { } direct)
        {
            return direct;
        }

        var candidates = _selectedTarget.IsRoom
            ? GetSelectedRoomDevices()
            : [.. _main.Devices];

        DeviceViewModel? firstFallback = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            firstFallback ??= candidate;
            if (candidate.Enabled && !IsWholeLightOrSingleSegment(candidate.Model))
            {
                return candidate;
            }
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            if (!IsWholeLightOrSingleSegment(candidates[i].Model))
            {
                return candidates[i];
            }
        }

        return firstFallback;
    }

    private static bool IsWholeLightOrSingleSegment(DeviceConfig model) =>
        model.EffectiveSegmentCount <= 1 ||
        (model.Transport == TransportKind.Lan && model.LanMode == LanStreamMode.ColorWc) ||
        (model.Transport == TransportKind.Ble && model.BleMode is BleStreamMode.SingleColor or BleStreamMode.SingleColorAlt);

    private static string DescribeSingleSegmentReason(DeviceConfig model)
    {
        if (model.Transport == TransportKind.Lan && model.LanMode == LanStreamMode.ColorWc)
        {
            return "LAN whole-light ColorWc mode";
        }

        if (model.Transport == TransportKind.Ble && model.BleMode is BleStreamMode.SingleColor or BleStreamMode.SingleColorAlt)
        {
            return $"BLE whole-light {model.BleMode} mode";
        }

        return "1 segment";
    }

    private static int[]? BuildPaintGroupIds(List<SegmentGroup>? groups, int count)
    {
        if (groups is null || groups.Count == 0 || count < 2)
        {
            return null;
        }

        var leaders = SegmentGroups.Leaders(count, groups);
        if (leaders is null)
        {
            return null;
        }

        var ids = new int[count];
        Array.Fill(ids, -1);
        var leaderToGroup = new Dictionary<int, int>();
        var nextId = 0;
        for (var i = 0; i < count; i++)
        {
            var leader = leaders[i];
            var memberCount = 0;
            for (var j = 0; j < count; j++)
            {
                if (leaders[j] == leader)
                {
                    memberCount++;
                }
            }

            if (memberCount < 2)
            {
                continue;
            }

            if (!leaderToGroup.TryGetValue(leader, out var groupId))
            {
                groupId = nextId++;
                leaderToGroup[leader] = groupId;
            }

            ids[i] = groupId;
        }

        return nextId > 0 ? ids : null;
    }

    private void SyncPaintRangeTextFromSelection()
    {
        var text = _paintSelectedSegments.Length > 0 ? SegmentGroups.Ranges(_paintSelectedSegments) : string.Empty;
        if (SetProperty(ref _paintSegmentRangeText, text, nameof(SegmentRangeText)))
        {
            RangeError = string.Empty;
        }
    }

    private static int[] NormalizeSelectionIndices(IReadOnlyList<int>? indices, int count)
    {
        if (indices is null || indices.Count == 0 || count <= 0)
        {
            return [];
        }

        return indices.Where(i => (uint)i < (uint)count).Distinct().Order().ToArray();
    }

    private static bool AreIntListsEqual(int[] left, int[] right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }
}

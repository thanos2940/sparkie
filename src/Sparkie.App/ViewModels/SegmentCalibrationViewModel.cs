using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Layout;

namespace Sparkie.App.ViewModels;

/// <summary>
/// Interactive step-by-step segment calibration wizard.
/// Lights raw hardware segments <c>0..N-1</c> one at a time via <see cref="MainViewModel.RunStaticFrameAsync"/>
/// and records a strict bijection <c>VisualToHardware</c> as the user clicks matching nodes on <c>DeviceShapeView</c>.
/// </summary>
public sealed partial class SegmentCalibrationViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan DefaultSweepDelay = TimeSpan.FromMilliseconds(120);

    private readonly MainViewModel _main;
    private readonly Func<bool, Task> _onClosed;
    private readonly SegmentCalibration _originalCalibration;
    private readonly TimeSpan _sweepDelay;
    private readonly int?[] _assigned;
    private readonly List<(int VisualIndex, int HardwareIndex)> _clicks = [];
    private int _currentStep;
    private string _statusHint = string.Empty;
    private bool _isHintError;
    private bool _isSweeping;
    private int? _highlightedVisualIndex;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _sweepCts;
    private bool _closed;
    private bool _disposed;

    public SegmentCalibrationViewModel(
        MainViewModel main,
        DeviceViewModel device,
        Func<bool, Task> onClosed,
        TimeSpan? sweepDelay = null)
    {
        _main = main;
        Device = device;
        _onClosed = onClosed;
        _sweepDelay = sweepDelay ?? DefaultSweepDelay;
        _originalCalibration = device.Model.Calibration.Clone();
        Layout = DeviceGeometryBuilder.Build(device.Model);
        SegmentCount = Layout.Nodes.Count;
        _assigned = new int?[SegmentCount];
    }

    public DeviceViewModel Device { get; }

    public DevicePhysicalLayout Layout { get; }

    public int SegmentCount { get; }

    public int CurrentHardwareStep => _currentStep;

    public bool IsComplete => _currentStep >= SegmentCount;

    public int AssignedCount => _clicks.Count;

    public IReadOnlyList<int?> AssignedVisualToHardware => [.. _assigned];

    public string PromptText => IsComplete
        ? $"All {SegmentCount} segments mapped. Run Verify sweep to check, or Save to keep."
        : $"Hardware segment {_currentStep + 1} of {SegmentCount} is lit on your device. Click the matching segment on the diagram.";

    public string ProgressText => $"{_clicks.Count} of {SegmentCount} mapped";

    public string StatusHint
    {
        get => _statusHint;
        private set
        {
            if (SetProperty(ref _statusHint, value))
            {
                OnPropertyChanged(nameof(HasStatusHint));
            }
        }
    }

    public bool HasStatusHint => StatusHint.Length > 0;

    public bool IsHintError
    {
        get => _isHintError;
        private set => SetProperty(ref _isHintError, value);
    }

    public bool IsSweeping
    {
        get => _isSweeping;
        private set
        {
            if (SetProperty(ref _isSweeping, value))
            {
                NotifyStepStateChanged();
            }
        }
    }

    public int? HighlightedVisualIndex
    {
        get => _highlightedVisualIndex;
        private set => SetProperty(ref _highlightedVisualIndex, value);
    }

    public bool CanStepBack => _clicks.Count > 0 && !IsSweeping;

    public bool CanAutoComplete => !IsComplete && !IsSweeping && TryGetAutoCompleteDelta(out _);

    public bool CanVerifySweep => IsComplete && !IsSweeping;

    public bool CanSave => IsComplete && !IsSweeping;

    public Task StartAsync() => LightStepAsync(0);

    [RelayCommand]
    private async Task AssignVisualNodeAsync(int visualIndex)
    {
        if (_closed || _disposed || IsSweeping || IsComplete || (uint)visualIndex >= (uint)SegmentCount)
        {
            return;
        }

        var lifetimeToken = _lifetimeCts.Token;
        if (_assigned[visualIndex] is not null)
        {
            IsHintError = true;
            StatusHint = "Segment already mapped — use Back to undo";
            return;
        }

        IsHintError = false;
        StatusHint = string.Empty;
        _assigned[visualIndex] = _currentStep;
        _clicks.Add((visualIndex, _currentStep));
        _currentStep++;
        NotifyStepStateChanged();

        if (_currentStep < SegmentCount)
        {
            await LightStepAsync(_currentStep);
        }
        else
        {
            await _main.RunStaticFrameAsync(Device, new Rgb[SegmentCount], ct: lifetimeToken);
        }
    }

    [RelayCommand]
    private async Task StepBackAsync()
    {
        if (_closed || IsSweeping || _clicks.Count == 0)
        {
            return;
        }

        var (visualIndex, hardwareIndex) = _clicks[^1];
        _clicks.RemoveAt(_clicks.Count - 1);
        _assigned[visualIndex] = null;
        _currentStep = hardwareIndex;
        IsHintError = false;
        StatusHint = string.Empty;
        NotifyStepStateChanged();

        await LightStepAsync(_currentStep);
    }

    [RelayCommand]
    private async Task AutoCompleteRemainingAsync()
    {
        if (_closed || _disposed || !CanAutoComplete || !TryGetAutoCompleteDelta(out var delta))
        {
            return;
        }

        var lifetimeToken = _lifetimeCts.Token;
        var cursor = _clicks[^1].VisualIndex;
        while (_currentStep < SegmentCount)
        {
            var found = -1;
            for (var probe = 1; probe <= SegmentCount; probe++)
            {
                var candidate = (((cursor + (probe * delta)) % SegmentCount) + SegmentCount) % SegmentCount;
                if (_assigned[candidate] is null)
                {
                    found = candidate;
                    break;
                }
            }

            if (found < 0)
            {
                break;
            }

            _assigned[found] = _currentStep;
            _clicks.Add((found, _currentStep));
            _currentStep++;
            cursor = found;
        }

        IsHintError = false;
        StatusHint = $"Auto-completed remaining segments ({(delta > 0 ? "+1" : "-1")} order).";
        NotifyStepStateChanged();
        await _main.RunStaticFrameAsync(Device, new Rgb[SegmentCount], ct: lifetimeToken);
    }

    [RelayCommand]
    private async Task VerifySweepAsync()
    {
        if (_closed || _disposed || !CanVerifySweep)
        {
            return;
        }

        var lifetimeToken = _lifetimeCts.Token;
        var v2h = new int[SegmentCount];
        for (var v = 0; v < SegmentCount; v++)
        {
            v2h[v] = _assigned[v] ?? v;
        }

        CancelSweep();
        var cts = new CancellationTokenSource();
        var sweepToken = cts.Token;
        _sweepCts = cts;
        IsSweeping = true;
        IsHintError = false;
        StatusHint = "Sweeping visual segments 1 to " + SegmentCount + "...";

        try
        {
            var frame = new Rgb[SegmentCount];
            for (var v = 0; v < SegmentCount; v++)
            {
                sweepToken.ThrowIfCancellationRequested();
                lifetimeToken.ThrowIfCancellationRequested();
                HighlightedVisualIndex = v;
                Array.Clear(frame);
                frame[v2h[v]] = Rgb.White;
                await _main.RunStaticFrameAsync(Device, frame, ct: lifetimeToken);
                await Task.Delay(_sweepDelay, sweepToken);
            }

            if (!_closed && !_disposed && !lifetimeToken.IsCancellationRequested)
            {
                Array.Clear(frame);
                await _main.RunStaticFrameAsync(Device, frame, ct: lifetimeToken);
                StatusHint = "Sweep complete.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_sweepCts, cts))
            {
                _sweepCts = null;
            }

            cts.Dispose();
            HighlightedVisualIndex = null;
            IsSweeping = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_closed || !IsComplete)
        {
            return;
        }

        _closed = true;
        if (!_disposed)
        {
            await _lifetimeCts.CancelAsync();
        }

        CancelSweep();
        var map = new List<int>(SegmentCount);
        for (var v = 0; v < SegmentCount; v++)
        {
            map.Add(_assigned[v]!.Value);
        }

        Device.Model.Calibration.VisualToHardware = map;
        _main.NotifyDeviceChanged(Device);
        await _onClosed(true);
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        if (!_disposed)
        {
            await _lifetimeCts.CancelAsync();
        }

        CancelSweep();
        RestoreOriginalSnapshot();
        await _onClosed(false);
    }

    internal void AbortAndRestoreSnapshot()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        if (!_disposed)
        {
            _lifetimeCts.Cancel();
        }

        CancelSweep();
        RestoreOriginalSnapshot();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _closed = true;
        _disposed = true;
        CancelSweep();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }

    private void RestoreOriginalSnapshot()
    {
        Device.Model.Calibration = _originalCalibration.Clone();
        _main.NotifyDeviceChanged(Device);
    }

    private Task LightStepAsync(int hardwareIndex)
    {
        if (_closed || _disposed || (uint)hardwareIndex >= (uint)SegmentCount)
        {
            return Task.CompletedTask;
        }

        var lifetimeToken = _lifetimeCts.Token;
        if (lifetimeToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var frame = new Rgb[SegmentCount];
        frame[hardwareIndex] = Rgb.White;
        return _main.RunStaticFrameAsync(Device, frame, ct: lifetimeToken);
    }

    private bool TryGetAutoCompleteDelta(out int delta)
    {
        delta = 0;
        if (_clicks.Count < 2)
        {
            return false;
        }

        var diff = _clicks[^1].VisualIndex - _clicks[^2].VisualIndex;
        if (diff is 1 or -1)
        {
            delta = diff;
            return true;
        }

        return false;
    }

    private void CancelSweep()
    {
        var cts = _sweepCts;
        _sweepCts = null;
        cts?.Cancel();
    }

    private void NotifyStepStateChanged()
    {
        OnPropertyChanged(nameof(CurrentHardwareStep));
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(AssignedCount));
        OnPropertyChanged(nameof(AssignedVisualToHardware));
        OnPropertyChanged(nameof(PromptText));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(CanStepBack));
        OnPropertyChanged(nameof(CanAutoComplete));
        OnPropertyChanged(nameof(CanVerifySweep));
        OnPropertyChanged(nameof(CanSave));
    }
}

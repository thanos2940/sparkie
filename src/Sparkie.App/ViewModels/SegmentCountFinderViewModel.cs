using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Color;
using Sparkie.Core.Devices;

namespace Sparkie.App.ViewModels;

/// <summary>
/// "Find the number of segments" on the Lights page: lights one segment at a time and asks whether it can be seen,
/// homing in on the light's real segment count (see <see cref="SegmentCountProbe"/>) in a handful of questions.
/// </summary>
public sealed partial class SegmentCountFinderViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly Func<Task> _close;
    private readonly CancellationTokenSource _cts = new();
    private SegmentCountProbe _probe;
    private bool _isBusy;
    private bool _closed;
    private bool _disposed;
    private bool _isReading;
    private int? _reportedCount;

    public SegmentCountFinderViewModel(MainViewModel main, DeviceViewModel device, Func<Task> close)
    {
        _main = main;
        _close = close;
        Device = device;
        _probe = SegmentCountProbe.For(device.Model);
    }

    public DeviceViewModel Device { get; }

    public bool IsComplete => _probe.IsComplete;

    public bool IsAsking => !_probe.IsComplete;

    /// <summary>The count found, once every question needed was answered.</summary>
    public int? Result => _probe.Result;

    /// <summary>The 1-based segment lit for the current question.</summary>
    public int? LitSegmentNumber => _probe.ProbeIndex + 1;

    /// <summary>Sparkie is asking the light for its segment count before the first question.</summary>
    public bool IsReading => _isReading;

    /// <summary>The count the light reported about itself (Bluetooth readback), if it answered.</summary>
    public int? ReportedCount => _reportedCount;

    public string ReportedText => _reportedCount is int reported
        ? $"The light says it has {reported} segments. Two quick questions confirm it."
        : string.Empty;

    public bool HasReportedText => _reportedCount is not null;

    public string PromptText => _isReading
        ? "Asking the light how many segments it has…"
        : _probe.ProbeIndex is int index
        ? $"Look at your light: is a segment lit white? (Segment 1 glows dim red so you can tell the light is listening. Sparkie is lighting segment {index + 1}.)"
        : _probe.ReachedUpperBound
            ? $"Every segment up to {_probe.UpperBound} lit up. Either the light really has {_probe.UpperBound} segments, or it spreads colours across itself (Wi-Fi DreamView lights can), so single segments can't be counted this way."
            : $"Your light has {_probe.Result} segments. Segment 1 is red and segment {_probe.Result} is green: check they are the two ends.";

    public string ProgressText => _isReading
        ? "Checking light…"
        : IsComplete
            ? $"Found in {_probe.QuestionsAnswered} {(_probe.QuestionsAnswered == 1 ? "question" : "questions")}"
            : _probe.QuestionsLeft == 1
                ? $"Question {_probe.QuestionsAnswered + 1} · last question"
                : $"Question {_probe.QuestionsAnswered + 1} · up to {_probe.QuestionsLeft} left";

    public string ApplyText => Result is int count ? $"Use {count} segments" : "Use";

    public bool CanAnswer => IsAsking && !_isBusy && !_isReading;

    public bool CanUndo => _probe.CanUndo && !_isBusy;

    public bool CanApply => IsComplete && !_isBusy && Result != (int?)Device.SegmentCount;

    /// <summary>The result matches what the light is already set to.</summary>
    public bool IsAlreadySet => IsComplete && Result == (int?)Device.SegmentCount;

    /// <summary>
    /// Connects with only the reference segment lit, asks the light for its segment count (Bluetooth lights answer
    /// with their segment readback), then starts the questions with that count as the first guess.
    /// </summary>
    public async Task StartAsync()
    {
        if (_closed || _disposed)
        {
            return;
        }

        var ct = _cts.Token;
        _isReading = true;
        try
        {
            await ShowFrameAsync(SegmentCountProbe.Frame(-1, SegmentCountProbe.ProbeDevice(Device.Model).SegmentCount));
            if (!_closed && !_disposed && await _main.ReadSegmentCountAsync(Device, ct) is int reported &&
                reported >= 1 && reported <= _probe.UpperBound)
            {
                _reportedCount = reported;
                _probe = new SegmentCountProbe(_probe.UpperBound, reported);
            }
        }
        finally
        {
            _isReading = false;
        }

        if (!_closed && !_disposed)
        {
            await ShowAsync();
        }
    }

    [RelayCommand]
    private Task AnswerLitAsync() => AnswerAsync(true);

    [RelayCommand]
    private Task AnswerDarkAsync() => AnswerAsync(false);

    [RelayCommand]
    private async Task UndoAsync()
    {
        if (!CanUndo)
        {
            return;
        }

        _probe.Undo();
        await ShowAsync();
    }

    [RelayCommand]
    private async Task RestartAsync()
    {
        var fresh = SegmentCountProbe.For(Device.Model);
        _probe = _reportedCount is int reported ? new SegmentCountProbe(fresh.UpperBound, reported) : fresh;
        await ShowAsync();
    }

    /// <summary>Sets the light's segment count to the result (stretching a single run that covered every segment).</summary>
    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (Result is not int count)
        {
            return;
        }

        var model = Device.Model;
        var before = model.SegmentCount;
        if (model.Runs.Count == 1 && model.Runs[0].Count == before)
        {
            model.Runs[0].Count = count;
        }

        Device.SegmentCount = count;
        await CloseAsync();
    }

    [RelayCommand]
    private Task CancelAsync() => CloseAsync();

    /// <summary>Stops driving the light (called by the page when the finder is closed from outside).</summary>
    internal void Abort()
    {
        _closed = true;
        if (!_disposed)
        {
            _cts.Cancel();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _closed = true;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task CloseAsync()
    {
        if (_closed)
        {
            return;
        }

        await _close();
    }

    private async Task AnswerAsync(bool lit)
    {
        if (!CanAnswer)
        {
            return;
        }

        _probe.Answer(lit);
        await ShowAsync();
    }

    /// <summary>Lights the current question's segment (or the result's two ends) and refreshes the text.</summary>
    private async Task ShowAsync()
    {
        Notify();
        if (_closed)
        {
            return;
        }

        var length = SegmentCountProbe.ProbeDevice(Device.Model).SegmentCount;
        await ShowFrameAsync(_probe.ProbeIndex is int index
            ? SegmentCountProbe.Frame(index, length)
            : SegmentCountProbe.ResultFrame(_probe.Result ?? 1, length));
    }

    private async Task ShowFrameAsync(Rgb[] frame)
    {
        if (_closed || _disposed)
        {
            return;
        }

        var ct = _cts.Token;
        var model = SegmentCountProbe.ProbeDevice(Device.Model);
        _isBusy = true;
        Notify();
        try
        {
            await _main.RunStaticFrameAsync(Device, frame, model, "Finding the number of segments.", ct);
        }
        finally
        {
            _isBusy = false;
            Notify();
        }
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(IsReading));
        OnPropertyChanged(nameof(ReportedCount));
        OnPropertyChanged(nameof(ReportedText));
        OnPropertyChanged(nameof(HasReportedText));
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(IsAsking));
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(LitSegmentNumber));
        OnPropertyChanged(nameof(PromptText));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(ApplyText));
        OnPropertyChanged(nameof(CanAnswer));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(IsAlreadySet));
    }
}

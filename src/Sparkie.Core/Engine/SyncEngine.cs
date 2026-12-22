using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;

namespace Sparkie.Core.Engine;

/// <summary>
/// The capture-to-lights loop. Runs on its own thread: grab a downscaled frame, measure each device's zones in
/// linear light, colour-correct and smooth, then hand the colours to each light's output (which sends on its own
/// schedule). Layout and colour changes apply live; connection-level changes restart only the affected light.
/// </summary>
public sealed class SyncEngine : IAsyncDisposable
{
    private const string Source = "Sync";
    /// <summary>About 30 previews a second while someone watches them, a few a second for status otherwise.</summary>
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan HiddenSnapshotInterval = TimeSpan.FromMilliseconds(250);

    private readonly IScreenCaptureProvider _captures;
    private readonly Func<DeviceConfig, ILightOutput> _createOutput;
    private readonly ILog _log;
    private readonly IPrecisionTiming? _timing;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DeviceSlot> _slots = [];
    private readonly ConcurrentDictionary<string, TestPattern> _tests = new();
    private readonly ConcurrentDictionary<string, Rgb[]> _staticFrames = new();
    private readonly LogThrottle _throttle = new(TimeSpan.FromSeconds(30));
    private readonly RateCounter _captureRate = new();
    private readonly RateCounter _loopRate = new();
    private readonly List<PendingStop> _pendingStops = [];

    // Preview copies handed out with snapshots come back through ReturnPreviewFrame once shown, so a visible preview
    // reuses a few screen-sized buffers instead of allocating one for every snapshot.
    private readonly Stack<byte[]> _previewPool = new();
    private readonly ManualResetEventSlim _wakeSignal = new(false);
    private volatile Pipeline? _pipeline;
    private volatile bool _stopRequested;
    private volatile bool _previewFrames = true;
    private volatile bool _previewRefreshRequested;
    private long _previewCopyCount;
    private Thread? _thread;
    private Task? _stopTask;
    private IDisposable? _timingPeriod;
    private long _loopIterationCount;
    private long _lightingProcessLinearCount;
    private long _configUpdateCount;
    private double _processMs;
    private string _captureDescription = string.Empty;
    private string? _captureError;
    private string? _captureNotice;

    /// <param name="timing">Raises timer precision while syncing (Windows); null leaves timers alone.</param>
    public SyncEngine(IScreenCaptureProvider captures, LightOutputFactory factory, ILog log, IPrecisionTiming? timing = null)
        : this(captures, factory.Create, log, timing)
    {
    }

    internal SyncEngine(IScreenCaptureProvider captures, Func<DeviceConfig, ILightOutput> createOutput, ILog log, IPrecisionTiming? timing = null)
    {
        _captures = captures;
        _createOutput = createOutput;
        _log = log;
        _timing = timing;
    }

    /// <summary>Raised on the engine thread about 30 times per second while running (4 while previews are off).</summary>
    public event Action<EngineSnapshot>? SnapshotReady;

    /// <summary>
    /// Whether snapshots carry a copy of the screen for previews. Turn it off while no preview is visible (the window
    /// is in the tray) to skip the copies and send fewer snapshots.
    /// </summary>
    public bool PreviewFrames
    {
        get => _previewFrames;
        set
        {
            if (value && !_previewFrames)
            {
                _previewRefreshRequested = true;
            }

            _previewFrames = value;
        }
    }

    public bool IsRunning => Volatile.Read(ref _thread) is not null;

    internal long LoopIterationCount => Volatile.Read(ref _loopIterationCount);

    internal long LightingProcessLinearCount => Volatile.Read(ref _lightingProcessLinearCount);

    internal long ConfigUpdateCount => Interlocked.Read(ref _configUpdateCount);

    internal long PreviewCopyCount => Volatile.Read(ref _previewCopyCount);

    /// <summary>Most preview buffers kept for reuse.</summary>
    public const int MaxPooledPreviewFrames = 4;

    /// <summary>
    /// Gives back a snapshot's preview frame once its pixels have been copied out (or it was skipped), so a later
    /// snapshot can reuse the buffer. The frame must not be read afterwards. Frames never given back are simply collected.
    /// </summary>
    public void ReturnPreviewFrame(ScreenFrame? frame)
    {
        if (frame?.Bgra is not { Length: > 0 } pixels)
        {
            return;
        }

        lock (_previewPool)
        {
            if (_previewPool.Count < MaxPooledPreviewFrames && !_previewPool.Contains(pixels))
            {
                _previewPool.Push(pixels);
            }
        }
    }

    public IReadOnlyList<ILightOutput> Outputs
    {
        get
        {
            lock (_gate)
            {
                return _slots.Values.Select(s => s.Output).ToArray();
            }
        }
    }

    public void Start(AppConfig config)
    {
        lock (_gate)
        {
            if (_thread is not null || _stopTask is not null)
            {
                throw new InvalidOperationException("Sync is already running.");
            }

            _stopRequested = false;
            _wakeSignal.Reset();
            ApplyLocked(config);
            _timingPeriod = BeginPreciseTiming();
            _thread = new Thread(Loop) { IsBackground = true, Name = "Sparkie sync", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        _log.Info(Source, $"Sync started with {config.Devices.Count(d => d.Enabled)} light(s).");
    }

    /// <summary>Applies an edited config while running (no-op when stopped or stopping).</summary>
    public void UpdateConfig(AppConfig config)
    {
        lock (_gate)
        {
            if (_thread is not null && !_stopRequested)
            {
                Interlocked.Increment(ref _configUpdateCount);
                ApplyLocked(config);
                _wakeSignal.Set();
            }
        }
    }

    /// <summary>Overrides a light's colours with a test pattern while syncing (null restores screen colours).</summary>
    public void SetTestPattern(string deviceId, TestPattern? pattern)
    {
        if (pattern is TestPattern p)
        {
            _tests[deviceId] = p;
        }
        else
        {
            _tests.TryRemove(deviceId, out _);
        }

        _wakeSignal.Set();
    }

    /// <summary>
    /// Overrides a light's colours with raw hardware-order colours while syncing, sent as they are (no colour
    /// processing, smoothing or calibration remapping), e.g. to light the segments selected on the Layout page.
    /// Null restores screen colours. Takes precedence over <see cref="SetTestPattern"/>.
    /// </summary>
    public void SetStaticFrame(string deviceId, ReadOnlySpan<Rgb> hardwareColors)
    {
        _staticFrames[deviceId] = hardwareColors.ToArray();
        _wakeSignal.Set();
    }

    /// <summary>Gives a light overridden with <see cref="SetStaticFrame"/> back to the screen.</summary>
    public void ClearStaticFrame(string deviceId)
    {
        _staticFrames.TryRemove(deviceId, out _);
        _wakeSignal.Set();
    }

    public bool HasOutputFor(string deviceId)
    {
        lock (_gate)
        {
            return _slots.ContainsKey(deviceId);
        }
    }

    public Task StopAsync()
    {
        Thread thread;
        DeviceSlot[] slots;
        Task[] pending;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }

            if (_thread is null)
            {
                return Task.CompletedTask;
            }

            thread = _thread;
            _stopRequested = true;
            _wakeSignal.Set();
            slots = [.. _slots.Values];
            _slots.Clear();
            pending = [.. _pendingStops.Select(s => s.Task)];
            _pendingStops.Clear();
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = completion.Task;
        }

        _ = StopCoreAsync(thread, slots, pending, completion);
        return completion.Task;
    }

    private async Task StopCoreAsync(Thread thread, DeviceSlot[] slots, Task[] pending, TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            await Task.Run(() => thread.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            await DisposeOutputsAsync(slots, pending).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            IDisposable? timingPeriod;
            lock (_gate)
            {
                _thread = null;
                _pipeline = null;
                _stopTask = null;
                timingPeriod = _timingPeriod;
                _timingPeriod = null;
            }

            _tests.Clear();
            _staticFrames.Clear();
            try
            {
                timingPeriod?.Dispose();
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            completion.TrySetException(failure);
            return;
        }

        _log.Info(Source, "Sync stopped.");
        completion.TrySetResult();
    }

    private static Task DisposeOutputsAsync(DeviceSlot[] slots, Task[] pending)
    {
        var tasks = new List<Task>(slots.Length + pending.Length);
        foreach (var slot in slots)
        {
            try
            {
                tasks.Add(slot.Output.DisposeAsync().AsTask());
            }
            catch (Exception ex)
            {
                tasks.Add(Task.FromException(ex));
            }
        }

        tasks.AddRange(pending);
        return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void ApplyLocked(AppConfig config)
    {
        if (_stopRequested)
        {
            return;
        }

        var wanted = config.Devices
            .Where(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address))
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First().Clone());

        _pendingStops.RemoveAll(s => s.Task.IsCompleted);

        foreach (var (id, slot) in _slots.ToArray())
        {
            if (wanted.TryGetValue(id, out var device) && slot.AcceptsKey(LightOutputFactory.ConnectionKey(device)))
            {
                continue;
            }

            _slots.Remove(id);
            _pendingStops.RemoveAll(s => s.Task.IsCompleted);
            _pendingStops.Add(new PendingStop(slot.Output.DisposeAsync().AsTask(), slot.SnapshotEndpointKeys()));
        }

        foreach (var device in wanted.Values)
        {
            var effectiveLighting = (device.LightingOverride ?? config.Lighting).Clone();
            var effectiveScene = effectiveLighting.Mode == LightingMode.Scene
                ? LightingScenes.Find(effectiveLighting.SceneId)
                : null;

            if (_slots.TryGetValue(device.Id, out var slot))
            {
                slot.Update(device, config.Color, effectiveLighting, effectiveScene);
                slot.Output.UpdateSettings(device.Clone());
                continue;
            }

            var endpointKeys = LightOutputFactory.EndpointKeys(device);
            var output = _createOutput(device.Clone());
            slot = new DeviceSlot(device, output, LightOutputFactory.ConnectionKey(device), endpointKeys, config.Color, effectiveLighting, effectiveScene);
            _slots[device.Id] = slot;
            var moving = slot;
            var deviceId = device.Id;
            output.AddressChanged += (_, address) => OnAddressChanged(moving, address);

            // Let a previous connection to the same physical light close first (Bluetooth allows one at a time,
            // and LAN Razer teardown sends disable packets before a replacement session starts).
            var previousStops = _pendingStops
                .Where(s => !s.Task.IsCompleted && s.Overlaps(endpointKeys))
                .Select(s => s.Task)
                .ToArray();
            if (previousStops.Length == 0)
            {
                output.Start();
            }
            else
            {
                _ = Task.WhenAll(previousStops).ContinueWith(
                    _ =>
                    {
                        lock (_gate)
                        {
                            if (_stopRequested || !_slots.TryGetValue(deviceId, out var current) || !ReferenceEquals(current, moving))
                            {
                                return;
                            }

                            output.Start();
                        }
                    },
                    TaskScheduler.Default);
            }
        }

        var orderedSlots = new DeviceSlot[wanted.Count];
        var slotIdx = 0;
        foreach (var id in wanted.Keys)
        {
            orderedSlots[slotIdx++] = _slots[id];
        }

        AssignSpatialCoordinates(orderedSlots);

        var lightingCopy = config.Lighting.Clone();
        var hasScreenSync = orderedSlots.Length == 0
            ? lightingCopy.Mode == LightingMode.ScreenSync
            : orderedSlots.Any(static s => s.LightingMode == LightingMode.ScreenSync);
        var hasAmbient = orderedSlots.Length == 0
            ? lightingCopy.Mode != LightingMode.ScreenSync
            : orderedSlots.Any(static s => s.LightingMode != LightingMode.ScreenSync);
        var ambientDescription = DescribeAmbient(orderedSlots, lightingCopy);
        _pipeline = new Pipeline(config.Capture.Clone(), config.Color.Clone(), hasScreenSync, hasAmbient, ambientDescription, orderedSlots);
    }

    private static string DescribeAmbient(DeviceSlot[] slots, LightingSettings fallback)
    {
        if (slots.Length == 0)
        {
            return fallback.Mode == LightingMode.SolidColor
                ? "Solid colour"
                : $"Scene · {LightingScenes.Find(fallback.SceneId).Name}";
        }

        LightingMode? firstMode = null;
        string? firstSceneId = null;
        foreach (var slot in slots)
        {
            var mode = slot.LightingMode;
            if (mode == LightingMode.ScreenSync)
            {
                continue;
            }

            if (firstMode is null)
            {
                firstMode = mode;
                firstSceneId = slot.SceneId;
            }
            else if (firstMode != mode || (mode == LightingMode.Scene && !string.Equals(firstSceneId, slot.SceneId, StringComparison.OrdinalIgnoreCase)))
            {
                return "Mixed ambient";
            }
        }

        return firstMode switch
        {
            LightingMode.SolidColor => "Solid colour",
            LightingMode.Scene => $"Scene · {LightingScenes.Find(firstSceneId).Name}",
            _ => fallback.Mode == LightingMode.SolidColor
                ? "Solid colour"
                : $"Scene · {LightingScenes.Find(fallback.SceneId).Name}",
        };
    }

    /// <summary>
    /// A Wi-Fi light answered at a new IP address and its output already follows it. The app saves the new
    /// address soon after; until then, either address is accepted so the light isn't reconnected.
    /// </summary>
    private void OnAddressChanged(DeviceSlot slot, string address)
    {
        lock (_gate)
        {
            slot.AcceptAddress(address);
        }

        _log.Info(Source, $"{slot.Name} is now at {address}.");
    }

    private void EnsurePreciseTiming()
    {
        lock (_gate)
        {
            if (_stopRequested || _timingPeriod is not null)
            {
                return;
            }

            _timingPeriod = BeginPreciseTiming();
        }
    }

    private void ReleasePreciseTiming()
    {
        lock (_gate)
        {
            _timingPeriod?.Dispose();
            _timingPeriod = null;
        }
    }

    private IDisposable? BeginPreciseTiming()
    {
        try
        {
            return _timing?.Begin();
        }
        catch (Exception ex)
        {
            _log.Warn(Source, "Couldn't raise timer precision; frame pacing may be less even.", ex);
            return null;
        }
    }

    private void Loop()
    {
        IScreenCapture? capture = null;
        CaptureSettings? activeSettings = null;
        ScreenFrame? last = null;
        var sampler = new FrameSampler();
        var letterbox = new LetterboxDetector();
        var content = RectN.Full;
        long lastLetterboxSeq = -1;
        long lastPreviewSeq = -1;
        ScreenFrame? lastPreviewFrame = null;
        var letterboxEnabled = false;
        var clock = Stopwatch.StartNew();
        var lastLoop = clock.Elapsed;
        var lastSnapshot = TimeSpan.Zero;
        TimeSpan? nextTick = null;
        TimeSpan? captureRetryAt = null;
        bool? lastScreenSync = null;
        var solidColorParked = false;
        var failures = 0;
        string? loggedCaptureDescription = null;
        var hadCaptureFailure = false;

        while (!_stopRequested)
        {
            _wakeSignal.Reset();
            if (_stopRequested)
            {
                break;
            }

            Interlocked.Increment(ref _loopIterationCount);

            var pipeline = _pipeline;
            if (pipeline is null)
            {
                nextTick = null;
                _wakeSignal.Wait(50);
                continue;
            }

            var anyScreenSync = pipeline.HasScreenSync;
            if (lastScreenSync != anyScreenSync)
            {
                nextTick = null;
                lastScreenSync = anyScreenSync;
            }

            var targetFps = anyScreenSync
                ? Math.Clamp(pipeline.Capture.TargetFps, 5, 120)
                : ResolveAmbientFps(pipeline.Slots.AsSpan(), static slot => slot.EffectiveMaxFps, pipeline.Capture.TargetFps);
            var interval = TimeSpan.FromSeconds(1.0 / targetFps);
            var deadline = AdvanceDeadline(nextTick, clock.Elapsed, interval);
            nextTick = deadline;

            if (!anyScreenSync)
            {
                if (capture is not null)
                {
                    capture.Dispose();
                    capture = null;
                    activeSettings = null;
                    last = null;
                    lastLetterboxSeq = -1;
                    lastPreviewSeq = -1;
                    lastPreviewFrame = null;
                    content = RectN.Full;
                }

                failures = 0;
                hadCaptureFailure = false;
                loggedCaptureDescription = null;
                captureRetryAt = null;
                _captureError = null;
                _captureNotice = null;
                _captureDescription = pipeline.AmbientDescription;

                var nowLighting = clock.Elapsed;
                var dtLighting = Math.Min((nowLighting - lastLoop).TotalSeconds, 0.5);
                lastLoop = nowLighting;

                var isSolidColor = pipeline.Slots.All(static s => s.LightingMode == LightingMode.SolidColor);
                var hasOverrides = !_tests.IsEmpty || !_staticFrames.IsEmpty;

                if (solidColorParked)
                {
                    var stillIdle = isSolidColor && !hasOverrides;
                    if (stillIdle)
                    {
                        foreach (var slot in pipeline.Slots)
                        {
                            TestPattern? test = _tests.TryGetValue(slot.DeviceId, out var p) ? p : null;
                            var staticFrame = _staticFrames.TryGetValue(slot.DeviceId, out var sf) ? sf : null;
                            if (!slot.IsSolidColorIdle(test, staticFrame))
                            {
                                stillIdle = false;
                                break;
                            }
                        }
                    }

                    if (stillIdle)
                    {
                        _processMs *= 0.9;
                        _loopRate.Add();

                        if (nowLighting - lastSnapshot >= HiddenSnapshotInterval)
                        {
                            lastSnapshot = nowLighting;
                            PublishSnapshot(pipeline, null, RectN.Full, null, ref lastPreviewSeq, ref lastPreviewFrame);
                        }

                        _wakeSignal.Wait(HiddenSnapshotInterval);
                        nextTick = null;
                        lastLoop = clock.Elapsed - interval;
                        continue;
                    }

                    EnsurePreciseTiming();
                    solidColorParked = false;
                }

                var allSlotsIdle = isSolidColor && !hasOverrides;
                var lightingWorkStart = Stopwatch.GetTimestamp();
                foreach (var slot in pipeline.Slots)
                {
                    TestPattern? test = _tests.TryGetValue(slot.DeviceId, out var p) ? p : null;
                    var staticFrame = _staticFrames.TryGetValue(slot.DeviceId, out var sf) ? sf : null;
                    try
                    {
                        if (!slot.ProcessLighting(dtLighting, nowLighting.TotalSeconds, test, staticFrame, ref _lightingProcessLinearCount))
                        {
                            allSlotsIdle = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        allSlotsIdle = false;
                        if (_throttle.ShouldLog("process" + slot.DeviceId))
                        {
                            _log.Error(Source, $"Processing failed for {slot.Name}", ex);
                        }
                    }
                }

                _processMs = (_processMs * 0.9) + (Stopwatch.GetElapsedTime(lightingWorkStart).TotalMilliseconds * 0.1);
                _loopRate.Add();

                if (nowLighting - lastSnapshot >= (_previewFrames ? SnapshotInterval : HiddenSnapshotInterval))
                {
                    lastSnapshot = nowLighting;
                    PublishSnapshot(pipeline, null, RectN.Full, null, ref lastPreviewSeq, ref lastPreviewFrame);
                }

                if (allSlotsIdle)
                {
                    ReleasePreciseTiming();
                    solidColorParked = true;
                    _wakeSignal.Wait(HiddenSnapshotInterval);
                    nextTick = null;
                    lastLoop = clock.Elapsed - interval;
                    continue;
                }

                var lightingRemaining = deadline - clock.Elapsed;
                if (lightingRemaining > TimeSpan.FromMilliseconds(1))
                {
                    Thread.Sleep(lightingRemaining);
                }

                continue;
            }

            if (solidColorParked)
            {
                EnsurePreciseTiming();
                solidColorParked = false;
            }

            if (!SameSource(activeSettings, pipeline.Capture))
            {
                captureRetryAt = null;
            }

            if (captureRetryAt is null || clock.Elapsed >= captureRetryAt.Value)
            {
                try
                {
                    if (capture is null || !SameSource(activeSettings, pipeline.Capture))
                    {
                        capture?.Dispose();
                        capture = null;
                        capture = _captures.Create(pipeline.Capture);
                        activeSettings = pipeline.Capture;
                        letterbox.Reset();
                        content = RectN.Full;
                        lastLetterboxSeq = -1;
                        lastPreviewSeq = -1;
                        lastPreviewFrame = null;
                        last = null;
                        _captureDescription = capture.Description;
                    }

                    var frame = capture.CaptureFrame(Math.Max(1, (int)interval.TotalMilliseconds));
                    if (frame is not null)
                    {
                        last = frame;
                        _captureRate.Add();
                    }

                    failures = 0;
                    captureRetryAt = null;
                    _captureError = null;
                    _captureDescription = capture.Description;
                    _captureNotice = capture.Notice;

                    var descriptionChanged = !string.Equals(loggedCaptureDescription, _captureDescription, StringComparison.Ordinal);
                    if (frame is not null ? (hadCaptureFailure || descriptionChanged) : (!hadCaptureFailure && descriptionChanged))
                    {
                        _log.Info(Source, $"Capturing: {_captureDescription}");
                        loggedCaptureDescription = _captureDescription;
                        if (frame is not null)
                        {
                            hadCaptureFailure = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    capture?.Dispose();
                    capture = null;
                    last = null;
                    lastLetterboxSeq = -1;
                    lastPreviewSeq = -1;
                    lastPreviewFrame = null;
                    content = RectN.Full;
                    failures++;
                    hadCaptureFailure = true;
                    _captureError = ex.Message;
                    if (_throttle.ShouldLog("capture" + ex.GetType().Name))
                    {
                        _log.Warn(Source, "Screen capture failed; retrying", ex);
                    }

                    var retryDelay = DxgiCapturePolicy.GetCaptureRecreateDelay(failures, ex is IOException);
                    if (!pipeline.HasAmbient)
                    {
                        PublishSnapshot(pipeline, null, RectN.Full, null, ref lastPreviewSeq, ref lastPreviewFrame);
                        SleepWhileRunning(retryDelay);
                        nextTick = null;
                        continue;
                    }

                    // In mixed mode, schedule capture retry without blocking ambient slots.
                    captureRetryAt = clock.Elapsed + retryDelay;
                }
            }

            var now = clock.Elapsed;
            var dt = Math.Min((now - lastLoop).TotalSeconds, 0.5);
            lastLoop = now;

            if (!anyScreenSync || !pipeline.Capture.LetterboxDetection)
            {
                if (letterboxEnabled)
                {
                    letterbox.Reset();
                    letterboxEnabled = false;
                }

                content = RectN.Full;
                lastLetterboxSeq = -1;
            }
            else
            {
                letterboxEnabled = true;
                if (last is null)
                {
                    content = RectN.Full;
                    lastLetterboxSeq = -1;
                }
                else if (last.Sequence != lastLetterboxSeq)
                {
                    content = letterbox.Update(last);
                    lastLetterboxSeq = last.Sequence;
                }
            }

            var workStart = Stopwatch.GetTimestamp();
            Rgb? screenAverage = null;
            Vector3? allModeLinear = null;
            if (anyScreenSync && last is not null)
            {
                // Measured once per new frame; every zone of every light then costs a few lookups.
                sampler.Load(last);

                // The whole picture (black bars trimmed) in linear light: what every light shows in All mode.
                screenAverage = sampler.Sum(content).Average;
                if (pipeline.Color.SyncMode == SyncMode.All)
                {
                    allModeLinear = sampler.SumLinear(content, pipeline.Color.ChromaWeight);
                }
            }

            foreach (var slot in pipeline.Slots)
            {
                TestPattern? test = _tests.TryGetValue(slot.DeviceId, out var p) ? p : null;
                var staticFrame = _staticFrames.TryGetValue(slot.DeviceId, out var sf) ? sf : null;
                try
                {
                    if (slot.LightingMode == LightingMode.ScreenSync)
                    {
                        slot.Process(last is null ? null : sampler, content, pipeline.Color, allModeLinear, dt, now.TotalSeconds, test, staticFrame);
                    }
                    else
                    {
                        slot.ProcessLighting(dt, now.TotalSeconds, test, staticFrame, ref _lightingProcessLinearCount);
                    }
                }
                catch (Exception ex)
                {
                    if (_throttle.ShouldLog("process" + slot.DeviceId))
                    {
                        _log.Error(Source, $"Processing failed for {slot.Name}", ex);
                    }
                }
            }

            _processMs = (_processMs * 0.9) + (Stopwatch.GetElapsedTime(workStart).TotalMilliseconds * 0.1);
            _loopRate.Add();

            if (now - lastSnapshot >= (_previewFrames ? SnapshotInterval : HiddenSnapshotInterval))
            {
                lastSnapshot = now;
                PublishSnapshot(pipeline, anyScreenSync ? last : null, anyScreenSync ? content : RectN.Full, anyScreenSync ? screenAverage : null, ref lastPreviewSeq, ref lastPreviewFrame);
            }

            // Backends that return immediately (test patterns, GDI, ambient) need pacing; Desktop Duplication already waited.
            var remaining = deadline - clock.Elapsed;
            if (remaining > TimeSpan.FromMilliseconds(1))
            {
                Thread.Sleep(remaining);
            }
        }

        capture?.Dispose();
    }

    internal static double AdvanceSceneTime(double currentPhase, double dt, double speed)
    {
        var basePhase = double.IsFinite(currentPhase) ? currentPhase : 0.0;
        if (!double.IsFinite(dt) || dt <= 0.0)
        {
            return basePhase;
        }

        var clampedSpeed = double.IsFinite(speed)
            ? Math.Clamp(speed, LightingSettings.MinSceneSpeed, LightingSettings.MaxSceneSpeed)
            : 1.0;

        var next = basePhase + (dt * clampedSpeed);
        return double.IsFinite(next) ? next : basePhase;
    }

    private void SleepWhileRunning(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        var start = Stopwatch.GetTimestamp();
        while (!_stopRequested)
        {
            var remaining = delay - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            var sliceMs = Math.Clamp((int)Math.Ceiling(remaining.TotalMilliseconds), 1, 50);
            Thread.Sleep(sliceMs);
        }
    }

    private void PublishSnapshot(Pipeline pipeline, ScreenFrame? frame, RectN content, Rgb? screenAverage, ref long lastPreviewSeq, ref ScreenFrame? lastPreviewFrame)
    {
        var handler = SnapshotReady;
        if (handler is null)
        {
            return;
        }

        var slots = pipeline.Slots;
        var devices = new DeviceSnapshot[slots.Length];
        for (var i = 0; i < slots.Length; i++)
        {
            devices[i] = slots[i].Snapshot();
        }

        // Captures reuse their pixel buffers, so the preview gets its own copy only when the frame changed or a
        // preview page just became visible again.
        ScreenFrame? copy = null;
        if (frame is not null && _previewFrames)
        {
            var isSameFrame = frame.Sequence > 0
                ? frame.Sequence == lastPreviewSeq
                : ReferenceEquals(frame, lastPreviewFrame);
            if (!isSameFrame || _previewRefreshRequested)
            {
                copy = CopyForPreview(frame);
                lastPreviewSeq = frame.Sequence;
                lastPreviewFrame = frame;
                _previewRefreshRequested = false;
            }
        }

        try
        {
            handler(new EngineSnapshot(copy, content, devices, _captureRate.Rate, _loopRate.Rate, _processMs, _captureDescription, _captureError, _captureNotice, screenAverage));
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog("snapshot"))
            {
                _log.Warn(Source, "Preview update failed", ex);
            }
        }
    }

    private ScreenFrame CopyForPreview(ScreenFrame frame)
    {
        Interlocked.Increment(ref _previewCopyCount);
        byte[]? pixels = null;
        lock (_previewPool)
        {
            // Buffers of another size (the capture size changed) are dropped.
            while (pixels is null && _previewPool.TryPop(out var pooled))
            {
                pixels = pooled.Length == frame.Bgra.Length ? pooled : null;
            }
        }

        pixels ??= new byte[frame.Bgra.Length];
        Buffer.BlockCopy(frame.Bgra, 0, pixels, 0, pixels.Length);
        return new ScreenFrame(frame.Width, frame.Height, pixels, frame.Sequence);
    }

    private static bool SameSource(CaptureSettings? a, CaptureSettings b) =>
        a is not null && a.Backend == b.Backend && a.MonitorId == b.MonitorId && a.SampleWidth == b.SampleWidth;

    /// <summary>
    /// Advances a monotonic tick deadline by one <paramref name="interval"/> without accumulating sleep overshoot.
    /// If execution stalled past the next scheduled tick, resyncs to <paramref name="now"/> + <paramref name="interval"/>
    /// instead of firing catch-up bursts.
    /// </summary>
    internal static TimeSpan AdvanceDeadline(TimeSpan? nextTick, TimeSpan now, TimeSpan interval)
    {
        if (nextTick is not TimeSpan deadline)
        {
            return now + interval;
        }

        var next = deadline + interval;
        return next <= now ? now + interval : next;
    }

    internal static int EffectiveMaxFps(DeviceConfig device) =>
        device.Transport == TransportKind.Lan && device.LanMode == LanStreamMode.ColorWc
            ? Math.Min(device.MaxFps, 15)
            : device.MaxFps;

    internal static int ResolveAmbientFps<T>(ReadOnlySpan<T> items, Func<T, int> effectiveMaxFps, int fallbackTargetFps)
    {
        if (items.IsEmpty)
        {
            return Math.Clamp(fallbackTargetFps, 5, 120);
        }

        var maxFps = 0;
        for (var i = 0; i < items.Length; i++)
        {
            maxFps = Math.Max(maxFps, effectiveMaxFps(items[i]));
        }

        return Math.Clamp(maxFps, 5, 120);
    }

    private sealed record PendingStop(Task Task, HashSet<string> EndpointKeys)
    {
        public bool Overlaps(string[] keys)
        {
            for (var i = 0; i < keys.Length; i++)
            {
                if (EndpointKeys.Contains(keys[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static void AssignSpatialCoordinates(DeviceSlot[] slots)
    {
        if (slots.Length == 0)
        {
            return;
        }

        var specs = new (RectN?[] Zones, int[]? Leaders, int Channels, DeviceConfig? Device, DevicePhysicalLayout? Layout)[slots.Length];
        for (var i = 0; i < slots.Length; i++)
        {
            var cfg = slots[i].Config;
            specs[i] = (cfg.Zones, cfg.Leaders, Math.Max(1, cfg.Device.EffectiveSegmentCount), cfg.Device, cfg.PhysicalLayout);
        }

        var resolved = ResolveSpatialCoordinates(specs);
        for (var i = 0; i < slots.Length; i++)
        {
            slots[i].SetSpatialCoords(resolved[i]);
        }
    }

    internal static Vector2[][] ResolveSpatialCoordinates(IReadOnlyList<(RectN?[] Zones, int[]? Leaders, int Channels)> slots)
    {
        var specs = new (RectN?[] Zones, int[]? Leaders, int Channels, DeviceConfig? Device, DevicePhysicalLayout? Layout)[slots.Count];
        for (var i = 0; i < slots.Count; i++)
        {
            var (zones, leaders, channels) = slots[i];
            specs[i] = (zones, leaders, channels, null, null);
        }

        return ResolveSpatialCoordinates(specs);
    }

    internal static Vector2[][] ResolveSpatialCoordinates(
        IReadOnlyList<(RectN?[] Zones, int[]? Leaders, int Channels, DeviceConfig? Device, DevicePhysicalLayout? Layout)> slots)
    {
        var result = new Vector2[slots.Count][];
        var anyRoomTransform = false;

        for (var s = 0; s < slots.Count; s++)
        {
            var (zones, leaders, rawChannels, device, physicalLayout) = slots[s];
            var channels = Math.Max(1, rawChannels);
            Vector2[] coords;
            if (device is { HasRoomTransform: true } && RoomTransform.FromDevice(device) is { } transform)
            {
                anyRoomTransform = true;
                var layout = physicalLayout ?? DeviceGeometryBuilder.Build(device);
                coords = BuildRoomSpatialCoordinates(layout, transform, zones, leaders, channels);
            }
            else
            {
                coords = BuildDeviceSpatialCoordinates(zones, leaders, channels);
            }

            result[s] = coords;
        }

        if (anyRoomTransform)
        {
            NormalizeRoomSpatialCoordinates(result);
        }

        var singlePointBuckets = new Dictionary<(int X, int Y), List<(int SlotIndex, float CenterY)>>();
        for (var s = 0; s < result.Length; s++)
        {
            if (TryGetSinglePointCenter(result[s], out var center))
            {
                var key = ((int)Math.Round(center.X * 10000f), (int)Math.Round(center.Y * 10000f));
                if (!singlePointBuckets.TryGetValue(key, out var bucket))
                {
                    bucket = [];
                    singlePointBuckets[key] = bucket;
                }

                bucket.Add((s, center.Y));
            }
        }

        foreach (var bucket in singlePointBuckets.Values)
        {
            if (bucket.Count < 2)
            {
                continue;
            }

            for (var k = 0; k < bucket.Count; k++)
            {
                var (slotIndex, centerY) = bucket[k];
                var fallbackX = (k + 0.5f) / bucket.Count;
                result[slotIndex].AsSpan().Fill(new Vector2(fallbackX, centerY));
            }
        }

        return result;
    }

    private static Vector2[] BuildRoomSpatialCoordinates(
        DevicePhysicalLayout layout,
        RoomTransform transform,
        RectN?[] zones,
        int[]? leaders,
        int channels)
    {
        var coords = new Vector2[channels];
        var hasCoord = new bool[channels];

        if (channels == 1)
        {
            var sum = Vector2.Zero;
            var count = 0;
            for (var i = 0; i < layout.Nodes.Count; i++)
            {
                var node = layout.Nodes[i];
                var localCx = node.Bounds.X + (node.Bounds.W * 0.5);
                var localCy = node.Bounds.Y + (node.Bounds.H * 0.5);
                var (nx, ny) = RoomPlacement.MapLocalPoint(layout, transform, localCx, localCy);
                sum += new Vector2((float)nx, (float)ny);
                count++;
            }

            coords[0] = count > 0
                ? sum / count
                : new Vector2((float)transform.X, (float)transform.Y);
            return coords;
        }

        for (var i = 0; i < layout.Nodes.Count; i++)
        {
            var node = layout.Nodes[i];
            if ((uint)node.VisualIndex >= (uint)channels)
            {
                continue;
            }

            var localCx = node.Bounds.X + (node.Bounds.W * 0.5);
            var localCy = node.Bounds.Y + (node.Bounds.H * 0.5);
            var (nx, ny) = RoomPlacement.MapLocalPoint(layout, transform, localCx, localCy);
            coords[node.VisualIndex] = new Vector2((float)nx, (float)ny);
            hasCoord[node.VisualIndex] = true;
        }

        for (var i = 0; i < channels; i++)
        {
            if (hasCoord[i])
            {
                continue;
            }

            if (i < zones.Length && zones[i] is RectN z)
            {
                coords[i] = ZoneCenter(z);
                hasCoord[i] = true;
            }
            else
            {
                coords[i] = new Vector2((float)transform.X, (float)transform.Y);
            }
        }

        ApplyGroupCentroids(coords, hasCoord, leaders, channels);
        return coords;
    }

    private static void NormalizeRoomSpatialCoordinates(Vector2[][] allCoords)
    {
        var minX = 0f;
        var maxX = 1f;
        var minY = 0f;
        var maxY = 1f;

        for (var s = 0; s < allCoords.Length; s++)
        {
            var coords = allCoords[s];
            for (var i = 0; i < coords.Length; i++)
            {
                var p = coords[i];
                if (float.IsFinite(p.X))
                {
                    if (p.X < minX) minX = p.X;
                    if (p.X > maxX) maxX = p.X;
                }

                if (float.IsFinite(p.Y))
                {
                    if (p.Y < minY) minY = p.Y;
                    if (p.Y > maxY) maxY = p.Y;
                }
            }
        }

        var spanX = maxX - minX;
        var spanY = maxY - minY;
        if (MathF.Abs(minX) < 1e-6f && MathF.Abs(spanX - 1f) < 1e-6f &&
            MathF.Abs(minY) < 1e-6f && MathF.Abs(spanY - 1f) < 1e-6f)
        {
            return;
        }

        var invSpanX = spanX > 1e-6f ? 1f / spanX : 1f;
        var invSpanY = spanY > 1e-6f ? 1f / spanY : 1f;
        for (var s = 0; s < allCoords.Length; s++)
        {
            var coords = allCoords[s];
            for (var i = 0; i < coords.Length; i++)
            {
                var p = coords[i];
                var nx = float.IsFinite(p.X) ? (p.X - minX) * invSpanX : 0.5f;
                var ny = float.IsFinite(p.Y) ? (p.Y - minY) * invSpanY : 0.5f;
                coords[i] = new Vector2(nx, ny);
            }
        }
    }

    private static void ApplyGroupCentroids(Vector2[] coords, bool[] hasValid, int[]? leaders, int channels)
    {
        if (leaders is null)
        {
            return;
        }

        var limit = Math.Min(leaders.Length, channels);
        var sumValid = new Vector2[limit];
        var countValid = new int[limit];
        var sumAll = new Vector2[limit];
        var countAll = new int[limit];

        for (var i = 0; i < limit; i++)
        {
            var leader = leaders[i];
            if ((uint)leader < (uint)limit)
            {
                sumAll[leader] += coords[i];
                countAll[leader]++;
                if (hasValid[i])
                {
                    sumValid[leader] += coords[i];
                    countValid[leader]++;
                }
            }
        }

        for (var i = 0; i < limit; i++)
        {
            var leader = leaders[i];
            if ((uint)leader < (uint)limit && countAll[leader] > 1)
            {
                coords[i] = countValid[leader] > 0
                    ? sumValid[leader] / countValid[leader]
                    : sumAll[leader] / countAll[leader];
            }
        }
    }

    private static Vector2[] BuildDeviceSpatialCoordinates(RectN?[] zones, int[]? leaders, int channels)
    {
        var coords = new Vector2[channels];
        var hasZone = new bool[channels];

        if (channels == 1)
        {
            var sum = Vector2.Zero;
            var count = 0;
            for (var i = 0; i < zones.Length; i++)
            {
                if (zones[i] is RectN z)
                {
                    sum += ZoneCenter(z);
                    count++;
                }
            }

            if (count > 0)
            {
                coords[0] = sum / count;
                hasZone[0] = true;
            }
            else
            {
                coords[0] = new Vector2(0.5f, 0.5f);
            }

            return coords;
        }

        for (var i = 0; i < channels; i++)
        {
            if (i < zones.Length && zones[i] is RectN z)
            {
                coords[i] = ZoneCenter(z);
                hasZone[i] = true;
            }
            else
            {
                coords[i] = new Vector2((i + 0.5f) / channels, 0.5f);
            }
        }

        ApplyGroupCentroids(coords, hasZone, leaders, channels);
        return coords;
    }

    private static Vector2 ZoneCenter(RectN zone) =>
        new((float)(zone.X + (zone.W * 0.5)), (float)(zone.Y + (zone.H * 0.5)));

    private static bool TryGetSinglePointCenter(Vector2[] coords, out Vector2 center)
    {
        if (coords.Length == 0)
        {
            center = new Vector2(0.5f, 0.5f);
            return true;
        }

        center = coords[0];
        for (var i = 1; i < coords.Length; i++)
        {
            if (MathF.Abs(coords[i].X - center.X) > 1e-4f || MathF.Abs(coords[i].Y - center.Y) > 1e-4f)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record Pipeline(
        CaptureSettings Capture,
        ColorSettings Color,
        bool HasScreenSync,
        bool HasAmbient,
        string AmbientDescription,
        DeviceSlot[] Slots);

    /// <summary>Per-light state owned by the engine thread (layout config is swapped atomically).</summary>
    private sealed class DeviceSlot
    {
        /// <summary>
        /// Colours that stop changing (a paused video, a still desktop) are passed on this many more times, in case a
        /// Wi-Fi packet was lost, then left to each light's own keep-alive instead of being re-sent every frame.
        /// </summary>
        private const int UnchangedRepeats = 2;

        private readonly ColorProcessor _processor = new();
        private readonly ColorSettings _lightingColor = new()
        {
            Saturation = 1.0,
            Gamma = 1.0,
            BlackThreshold = 0,
            MinBrightness = 0f,
            RelativeBrightness = 0f,
            Transition = TransitionStyle.Blend,
            SmoothingMs = 180,
            BlendDeadband = 0f,
            EyeComfortDamping = false,
            ChromaWeight = 0f,
            SpatialBlend = 0f,
            EdgeInset = 0f,
        };
        private volatile SlotConfig _config;
        private Vector3[] _visualRawLinear = [];
        private Vector3[] _zoneLinear = [];
        private Rgb[] _visualOutput = [];
        private Rgb[] _hardwareOutput = [];
        private Rgb[] _submitted = [];
        private int _repeats;
        private volatile PublishedColors _published = PublishedColors.Empty;
        private ScreenFrame? _lastFrame;
        private long _lastFrameSequence = -1;
        private RectN _lastContent;
        private ColorSettings? _lastColorSettings;
        private SlotConfig? _lastSlotConfig;
        private LightingMode? _lastLightingMode;
        private Rgb _lastSolidColor;
        private double _lastLightingBrightness;
        private bool _wasTest;
        private double _sceneTime;

        private readonly HashSet<string> _endpointKeys;
        private string? _movedKey;

        public DeviceSlot(DeviceConfig device, ILightOutput output, string connectionKey, string[] endpointKeys, ColorSettings? color, LightingSettings lighting, LightingScene? activeScene)
        {
            Output = output;
            ConnectionKey = connectionKey;
            _endpointKeys = new HashSet<string>(endpointKeys, StringComparer.Ordinal);
            _config = SlotConfig.For(device, color, lighting, activeScene);
        }

        public ILightOutput Output { get; }

        public string ConnectionKey { get; private set; }

        public HashSet<string> SnapshotEndpointKeys() => new(_endpointKeys, StringComparer.Ordinal);

        /// <summary>True when <paramref name="key"/> needs no new connection: the current key, or the address the light moved to.</summary>
        public bool AcceptsKey(string key)
        {
            if (key == ConnectionKey)
            {
                return true;
            }

            if (key != _movedKey)
            {
                return false;
            }

            ConnectionKey = key;
            _movedKey = null;
            return true;
        }

        public void AcceptAddress(string address)
        {
            var moved = _config.Device.Clone();
            moved.Address = address;
            _movedKey = LightOutputFactory.ConnectionKey(moved);
            foreach (var key in LightOutputFactory.EndpointKeys(moved))
            {
                _endpointKeys.Add(key);
            }
        }

        public string DeviceId => _config.Device.Id;

        public string Name => _config.Device.Name;

        public int EffectiveMaxFps => SyncEngine.EffectiveMaxFps(_config.Device);

        public SlotConfig Config => _config;

        public LightingMode LightingMode => _config.Lighting.Mode;

        public string SceneId => _config.Lighting.SceneId;

        public void Update(DeviceConfig device, ColorSettings? color, LightingSettings lighting, LightingScene? activeScene)
        {
            foreach (var key in LightOutputFactory.EndpointKeys(device))
            {
                _endpointKeys.Add(key);
            }

            _config = SlotConfig.For(device, color, lighting, activeScene);
        }

        public void SetSpatialCoords(Vector2[] spatialCoords) => _config = _config with { SpatialCoords = spatialCoords };

        public bool IsSolidColorIdle(TestPattern? test, Rgb[]? staticFrame)
        {
            var config = _config;
            var lighting = config.Lighting;
            if (test is not null || staticFrame is not null || _wasTest || lighting.Mode != LightingMode.SolidColor)
            {
                return false;
            }

            if (_visualOutput.Length != config.Device.EffectiveSegmentCount)
            {
                return false;
            }

            var brightness = Math.Clamp(lighting.Brightness, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            return _lastLightingMode == LightingMode.SolidColor &&
                lighting.SolidColor == _lastSolidColor &&
                brightness == _lastLightingBrightness &&
                ReferenceEquals(config, _lastSlotConfig) &&
                _processor.IsSettled &&
                _repeats >= UnchangedRepeats;
        }

        public bool ProcessLighting(double dt, double seconds, TestPattern? test, Rgb[]? staticFrame, ref long processLinearCount)
        {
            var config = _config;
            var device = config.Device;
            var lighting = config.Lighting;
            var channels = device.EffectiveSegmentCount;
            EnsureChannelBuffers(channels);

            if (TryHandleOverrides(config, channels, seconds, test, staticFrame))
            {
                return false;
            }

            _lastFrame = null;
            _lastFrameSequence = -1;

            var brightness = Math.Clamp(lighting.Brightness, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            if (!_wasTest &&
                lighting.Mode == LightingMode.SolidColor &&
                _lastLightingMode == LightingMode.SolidColor &&
                lighting.SolidColor == _lastSolidColor &&
                brightness == _lastLightingBrightness &&
                ReferenceEquals(config, _lastSlotConfig) &&
                _processor.IsSettled)
            {
                var cachedHardware = config.IsIdentityMapping || config.VisualToHardware.Length != channels ? _visualOutput : _hardwareOutput;
                Submit(_visualOutput, cachedHardware, config.IsIdentityMapping);
                return _repeats >= UnchangedRepeats;
            }

            _wasTest = false;

            _lightingColor.Brightness = brightness;
            var ambientAdjust = device.ColorAdjust with { RelativeBrightness = 0f };
            Interlocked.Increment(ref processLinearCount);
            if (lighting.Mode == LightingMode.SolidColor)
            {
                var c = lighting.SolidColor;
                var linear = new Vector3(
                    (float)Srgb.ToLinear(c.R),
                    (float)Srgb.ToLinear(c.G),
                    (float)Srgb.ToLinear(c.B));
                _processor.ProcessUniformLinear(linear, _visualOutput, _lightingColor, ambientAdjust, dt, ShouldSpatialDither(device, channels));
                _lastLightingMode = LightingMode.SolidColor;
                _lastSolidColor = lighting.SolidColor;
                _lastLightingBrightness = brightness;
                _lastSlotConfig = config;
            }
            else
            {
                ClearLightingCache();
                _sceneTime = AdvanceSceneTime(_sceneTime, dt, lighting.SceneSpeed);
                var scene = config.ActiveScene ?? LightingScenes.Find(lighting.SceneId);
                var dst = _visualRawLinear.AsSpan(0, channels);
                if (lighting.SpatialScenes && config.SpatialCoords.Length >= channels)
                {
                    var angleRadians = (float)(lighting.SceneDirectionDegrees * (Math.PI / 180.0));
                    scene.RenderSpatial(dst, config.SpatialCoords.AsSpan(0, channels), _sceneTime, angleRadians);
                }
                else
                {
                    scene.RenderLinear(dst, _sceneTime);
                }

                var groupLeaders = lighting.SpatialScenes && channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, _lightingColor, ambientAdjust, dt, ShouldSpatialDither(device, channels), groupLeaders);
            }
            MapAndSubmit(config, channels);
            return lighting.Mode == LightingMode.SolidColor && _processor.IsSettled && _repeats >= UnchangedRepeats;
        }

        /// <param name="screenAverageLinear">
        /// The whole-screen linear average when the sync mode is <see cref="SyncMode.All"/>: every segment then shows it
        /// and the light's own screen areas are ignored. Null in <see cref="SyncMode.Part"/> mode.
        /// </param>
        /// <param name="staticFrame">Raw hardware-order colours that replace everything else (see <see cref="SetStaticFrame"/>).</param>
        public void Process(FrameSampler? frame, RectN content, ColorSettings color, Vector3? screenAverageLinear, double dt, double seconds, TestPattern? test, Rgb[]? staticFrame = null)
        {
            var config = _config;
            if (config.EdgeInset != color.EdgeInset || config.SpatialBlend != color.SpatialBlend)
            {
                config = SlotConfig.For(config.Device, color, config.Lighting, config.ActiveScene) with { SpatialCoords = config.SpatialCoords };
                _config = config;
            }

            var device = config.Device;
            var channels = device.EffectiveSegmentCount;
            EnsureChannelBuffers(channels);

            if (TryHandleOverrides(config, channels, seconds, test, staticFrame))
            {
                return;
            }

            ClearLightingCache();

            if (frame is null)
            {
                return;
            }

            if (!_wasTest &&
                frame.Frame is { } f &&
                ReferenceEquals(f, _lastFrame) &&
                f.Sequence == _lastFrameSequence &&
                content == _lastContent &&
                ReferenceEquals(color, _lastColorSettings) &&
                ReferenceEquals(config, _lastSlotConfig) &&
                _processor.IsSettled)
            {
                var cachedHardware = config.IsIdentityMapping ? _visualOutput : _hardwareOutput;
                Submit(_visualOutput, cachedHardware, config.IsIdentityMapping);
                return;
            }

            _wasTest = false;

            if (screenAverageLinear is Vector3 averageLinear)
            {
                // All mode: every segment shows the screen's average colour; zones and groups do not matter.
                _processor.ProcessUniformLinear(averageLinear, _visualOutput, color, device.ColorAdjust, dt, ShouldSpatialDither(device, channels));
            }
            else
            {
                var zones = config.Zones;
                if (_zoneLinear.Length != zones.Length)
                {
                    _zoneLinear = new Vector3[zones.Length];
                }

                for (var i = 0; i < zones.Length; i++)
                {
                    _zoneLinear[i] = zones[i] is RectN zone
                        ? frame.SumLinear(zone.Within(content), color.ChromaWeight)
                        : Vector3.Zero;
                }

                if (channels == 1 && zones.Length > 1)
                {
                    // Single-colour light: all of its screen area mixed together, as one big zone would be.
                    var total = Vector3.Zero;
                    var count = 0;
                    for (var i = 0; i < zones.Length; i++)
                    {
                        if (zones[i] is not null)
                        {
                            total += _zoneLinear[i];
                            count++;
                        }
                    }

                    _visualRawLinear[0] = count > 0 ? total / count : Vector3.Zero;
                }
                else
                {
                    for (var i = 0; i < channels; i++)
                    {
                        _visualRawLinear[i] = i < _zoneLinear.Length ? _zoneLinear[i] : Vector3.Zero;
                    }

                    if (color.SpatialBlend > 0f && channels > 1 && device.Runs.Count > 0)
                    {
                        foreach (var run in device.Runs)
                        {
                            var start = Math.Max(0, run.Start);
                            var end = Math.Min(channels, run.Start + run.Count);
                            var count = end - start;
                            if (count > 1)
                            {
                                ColorProcessor.SpatialBlend(_visualRawLinear, start, count, color.SpatialBlend);
                            }
                        }
                    }

                    if (config.Leaders is { } leaders && channels > 1)
                    {
                        // Grouped segments act as one: each takes the average light of all of its group's areas together.
                        var limit = Math.Min(leaders.Length, channels);
                        Span<int> counts = limit <= 64 ? stackalloc int[limit] : new int[limit];
                        for (var i = 0; i < limit; i++)
                        {
                            var leader = leaders[i];
                            if ((uint)leader < (uint)limit)
                            {
                                counts[leader]++;
                                if (leader != i)
                                {
                                    _visualRawLinear[leader] += _visualRawLinear[i];
                                }
                            }
                        }

                        for (var i = 0; i < limit; i++)
                        {
                            if (leaders[i] == i && counts[i] > 1)
                            {
                                _visualRawLinear[i] /= counts[i];
                            }
                        }

                        for (var i = 0; i < limit; i++)
                        {
                            var leader = leaders[i];
                            if (leader != i && (uint)leader < (uint)limit)
                            {
                                _visualRawLinear[i] = _visualRawLinear[leader];
                            }
                        }
                    }
                }
                var groupLeaders = channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, color, device.ColorAdjust, dt, ShouldSpatialDither(device, channels), groupLeaders);
            }

            _lastFrame = frame.Frame;
            _lastFrameSequence = frame.Frame?.Sequence ?? -1;
            _lastContent = content;
            _lastColorSettings = color;
            _lastSlotConfig = config;

            MapAndSubmit(config, channels);
        }

        private void ClearLightingCache()
        {
            _lastLightingMode = null;
        }

        private void EnsureChannelBuffers(int channels)
        {
            if (_visualOutput.Length == channels)
            {
                return;
            }

            _visualOutput = new Rgb[channels];
            _visualRawLinear = new Vector3[channels];
            _hardwareOutput = new Rgb[channels];
            _processor.Reset();
            _lastFrame = null;
            _lastFrameSequence = -1;
            ClearLightingCache();
        }

        private bool TryHandleOverrides(SlotConfig config, int channels, double seconds, TestPattern? test, Rgb[]? staticFrame)
        {
            if (staticFrame is not null)
            {
                _wasTest = true;
                _lastFrame = null;
                _lastFrameSequence = -1;
                ClearLightingCache();
                _hardwareOutput.AsSpan().Clear();
                staticFrame.AsSpan(0, Math.Min(staticFrame.Length, channels)).CopyTo(_hardwareOutput);

                // Publish the same colours in visual order, so previews show what the light shows.
                var v2h = config.VisualToHardware;
                for (var v = 0; v < channels; v++)
                {
                    var h = !config.IsIdentityMapping && v < v2h.Length ? v2h[v] : v;
                    _visualOutput[v] = (uint)h < (uint)channels ? _hardwareOutput[h] : Rgb.Black;
                }

                Submit(_visualOutput, config.IsIdentityMapping ? _visualOutput : _hardwareOutput, config.IsIdentityMapping);
                return true;
            }

            if (test is TestPattern pattern)
            {
                _wasTest = true;
                _lastFrame = null;
                _lastFrameSequence = -1;
                ClearLightingCache();
                TestPatterns.Fill(pattern, _visualOutput, seconds);
                MapAndSubmit(config, channels);
                return true;
            }

            return false;
        }

        private static bool ShouldSpatialDither(DeviceConfig device, int channels) =>
            device.Transport == TransportKind.Lan &&
            device.LanMode == LanStreamMode.Razer &&
            channels >= 16;

        private void MapAndSubmit(SlotConfig config, int channels)
        {
            var hardware = MapToHardware(config, _visualOutput, _hardwareOutput, channels);
            Submit(_visualOutput, hardware, config.IsIdentityMapping);
        }

        private static Rgb[] MapToHardware(SlotConfig config, Rgb[] visual, Rgb[] hardware, int channels)
        {
            if (config.IsIdentityMapping || config.VisualToHardware.Length != channels)
            {
                return visual;
            }

            var v2h = config.VisualToHardware;
            for (var v = 0; v < channels; v++)
            {
                hardware[v2h[v]] = visual[v];
            }

            return hardware;
        }

        private void Submit(Rgb[] visual, Rgb[] hardware, bool isIdentity)
        {
            var hardwareSame = hardware.AsSpan().SequenceEqual(_submitted);
            var published = _published;
            var visualSame = isIdentity
                ? ReferenceEquals(published.Hardware, published.Visual) && hardwareSame
                : !ReferenceEquals(published.Hardware, published.Visual) && visual.AsSpan().SequenceEqual(published.Visual);

            if (!hardwareSame || !visualSame)
            {
                if (!hardwareSame)
                {
                    _submitted = (Rgb[])hardware.Clone();
                }

                // A new immutable array each time, so snapshots taken on other threads never see a mutated buffer.
                var visualSnapshot = isIdentity ? _submitted : (Rgb[])visual.Clone();
                _published = new PublishedColors(_submitted, visualSnapshot);
            }

            if (hardwareSame)
            {
                if (_repeats >= UnchangedRepeats)
                {
                    return;
                }

                _repeats++;
            }
            else
            {
                _repeats = 0;
            }

            Output.Submit(hardware);
        }

        public DeviceSnapshot Snapshot()
        {
            var config = _config;
            var published = _published;
            return new DeviceSnapshot(
                config.Device.Id,
                config.Device.Name,
                config.Zones,
                published.Hardware,
                Output.State,
                Output.Status,
                Output.FramesPerSecond,
                Output.PacketsPerSecond,
                published.Visual);
        }

        private sealed record PublishedColors(Rgb[] Hardware, Rgb[] Visual)
        {
            public static readonly PublishedColors Empty = new([], []);
        }

        /// <param name="Leaders">For each segment, the first segment of its group; null when nothing is grouped.</param>
        internal sealed record SlotConfig(
            DeviceConfig Device,
            DevicePhysicalLayout PhysicalLayout,
            RectN?[] Zones,
            int[]? Leaders,
            int[] VisualToHardware,
            bool IsIdentityMapping,
            float EdgeInset,
            float SpatialBlend,
            Vector2[] SpatialCoords,
            LightingSettings Lighting,
            LightingScene? ActiveScene)
        {
            public static SlotConfig For(DeviceConfig device, ColorSettings? color, LightingSettings lighting, LightingScene? activeScene)
            {
                var edgeInset = color?.EdgeInset ?? 0.02f;
                var spatialBlend = color?.SpatialBlend ?? 0.25f;
                var overlap = spatialBlend * 0.35;
                var zones = LayoutBuilder.ResolveVisualZones(device, overlap, edgeInset);
                var leaders = SegmentGroups.Leaders(zones.Length, device.Groups);
                var layout = DeviceGeometryBuilder.Build(device);
                var v2h = (device.Calibration ?? new SegmentCalibration()).ResolveVisualToHardware(layout);
                var isIdentity = true;
                for (var i = 0; i < v2h.Length; i++)
                {
                    if (v2h[i] != i)
                    {
                        isIdentity = false;
                        break;
                    }
                }

                var spatialCoords = BuildDeviceSpatialCoordinates(zones, leaders, Math.Max(1, device.EffectiveSegmentCount));
                return new SlotConfig(device, layout, zones, leaders, v2h, isIdentity, edgeInset, spatialBlend, spatialCoords, lighting, activeScene);
            }
        }
    }
}

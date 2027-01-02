using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Telemetry;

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
    /// <summary>
    /// Longer capture wait used once all screen-sync outputs have settled on a still desktop.
    /// DXGI AcquireNextFrame and WGC wait handles still wake immediately on the next GPU present (0 ms added motion latency).
    /// </summary>
    internal const int IdleCaptureWaitMs = 75;

    private const int RecoveryNone = 0;
    private const int RecoverySuggested = 1;
    private const int RecoveryDisplaysChanged = 2;

    private readonly IScreenCaptureProvider _captures;
    private readonly Func<DeviceConfig, ILightOutput> _createOutput;
    private readonly ILog _log;
    private readonly IPrecisionTiming? _timing;
    private readonly IHardwareTelemetryProvider _telemetry;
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
    private Task<IReadOnlyList<PowerOffResult>>? _stopTask;
    private IDisposable? _timingPeriod;
    private IDisposable? _telemetryLease;
    private long _loopIterationCount;
    private long _lightingProcessLinearCount;
    private long _screenAverageComputeCount;
    private long _allModeLinearComputeCount;
    private long _configUpdateCount;
    private long _telemetryVersion;
    private bool _telemetrySubscribed;
    private volatile bool _hardwareMetricActive;
    private double _processMs;
    private string _captureDescription = string.Empty;
    private string? _captureError;
    private string? _captureNotice;
    private CaptureHealthState _captureState = CaptureHealthState.Active;
    private int _captureRetryRequested;
    private int _captureRecovery;
    private DeviceSnapshot[]? _lastPublishedDevices;

    /// <param name="timing">Raises timer precision while syncing (Windows); null leaves timers alone.</param>
    /// <param name="telemetry">Non-blocking hardware telemetry provider for <see cref="LightingMode.HardwareMetric"/>.</param>
    public SyncEngine(
        IScreenCaptureProvider captures,
        LightOutputFactory factory,
        ILog log,
        IPrecisionTiming? timing = null,
        IHardwareTelemetryProvider? telemetry = null)
        : this(captures, factory.Create, log, timing, telemetry)
    {
    }

    internal SyncEngine(
        IScreenCaptureProvider captures,
        Func<DeviceConfig, ILightOutput> createOutput,
        ILog log,
        IPrecisionTiming? timing = null,
        IHardwareTelemetryProvider? telemetry = null)
    {
        _captures = captures;
        _createOutput = createOutput;
        _log = log;
        _timing = timing;
        _telemetry = telemetry ?? NullHardwareTelemetryProvider.Instance;
    }

    /// <summary>Raised on the engine thread about 30 times per second while running (4 while previews are off).</summary>
    public event Action<EngineSnapshot>? SnapshotReady;

    /// <summary>What the loop measures its frame times with.</summary>
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Waits until the next frame is due, on the engine thread.</summary>
    internal Action<TimeSpan> Sleep { get; init; } = Thread.Sleep;

    /// <summary>Maximum time to wait for a single active light's hardware power-off command.</summary>
    public TimeSpan PowerOffTimeout { get; set; } = TimeSpan.FromSeconds(10);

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

    internal long ScreenAverageComputeCount => Volatile.Read(ref _screenAverageComputeCount);

    internal long AllModeLinearComputeCount => Volatile.Read(ref _allModeLinearComputeCount);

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
            Interlocked.Exchange(ref _captureRetryRequested, 0);
            Interlocked.Exchange(ref _captureRecovery, RecoveryNone);
            _captureState = CaptureHealthState.Active;
            _wakeSignal.Reset();
            ApplyLocked(config);
            _timingPeriod = BeginPreciseTiming();
            _telemetry.Updated += OnTelemetryUpdated;
            _telemetrySubscribed = true;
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

    /// <summary>Requests immediate capture recreation on the engine loop without waiting for retry backoff.</summary>
    public void RetryCapture()
    {
        if (Volatile.Read(ref _thread) is null || _stopRequested)
        {
            return;
        }

        Interlocked.Exchange(ref _captureRetryRequested, 1);
        _wakeSignal.Set();
    }

    /// <summary>
    /// Tells the engine that the PC woke up, was unlocked or changed displays, so a capture that failed meanwhile is
    /// tried again now instead of after its backoff. A working capture is only recreated when displays changed.
    /// </summary>
    public void RecoverCapture(bool displaysChanged)
    {
        if (Volatile.Read(ref _thread) is null || _stopRequested)
        {
            return;
        }

        if (displaysChanged)
        {
            Interlocked.Exchange(ref _captureRecovery, RecoveryDisplaysChanged);
        }
        else
        {
            Interlocked.CompareExchange(ref _captureRecovery, RecoverySuggested, RecoveryNone);
        }

        _wakeSignal.Set();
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

    /// <summary>
    /// Applies <paramref name="config"/> to the running engine and waits for any released outputs matching
    /// <paramref name="deviceIds"/> to finish stopping (including sending <c>GoveeRazer.Disable</c>) before returning.
    /// Used when handing Wi-Fi lights over to native Govee firmware scenes via OpenAPI v2.
    /// </summary>
    public async Task UpdateConfigAndReleaseAsync(
        AppConfig config,
        IReadOnlyCollection<string> deviceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(deviceIds);

        Task[] stopsToAwait;
        lock (_gate)
        {
            if (_thread is null || _stopRequested)
            {
                return;
            }

            var targetEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in deviceIds)
            {
                if (_slots.TryGetValue(id, out var existingSlot))
                {
                    targetEndpoints.UnionWith(existingSlot.SnapshotEndpointKeys());
                }
            }

            foreach (var device in config.Devices)
            {
                if (deviceIds.Contains(device.Id))
                {
                    targetEndpoints.UnionWith(LightOutputFactory.EndpointKeys(device));
                }
            }

            Interlocked.Increment(ref _configUpdateCount);
            ApplyLocked(config);
            _wakeSignal.Set();

            var targetEndpointArray = targetEndpoints.ToArray();
            stopsToAwait = _pendingStops
                .Where(s => !s.Task.IsCompleted && (targetEndpointArray.Length == 0 || s.Overlaps(targetEndpointArray)))
                .Select(s => s.Task)
                .ToArray();
        }

        if (stopsToAwait.Length > 0)
        {
            await Task.WhenAll(stopsToAwait).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public Task StopAsync() => StopCoreEntryAsync(powerOffOutputs: false, CancellationToken.None);

    /// <summary>Stops sync and sends hardware power-off to all active outputs before disposing them.</summary>
    public Task<IReadOnlyList<PowerOffResult>> StopAndPowerOffAsync(CancellationToken ct = default) =>
        StopCoreEntryAsync(powerOffOutputs: true, ct);

    /// <summary>
    /// Removes the specified active lights from the running pipeline, applies <paramref name="updatedConfig"/> so
    /// no more frames are sent to them, and sends hardware power-off to those outputs before disposing them.
    /// Returns per-device outcomes for every device that had an active output in the engine.
    /// </summary>
    public async Task<IReadOnlyList<PowerOffResult>> PowerOffDevicesAsync(
        IReadOnlyCollection<string> deviceIds,
        AppConfig updatedConfig,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        ArgumentNullException.ThrowIfNull(updatedConfig);

        var powerOffTasks = new List<Task<PowerOffResult>>();
        lock (_gate)
        {
            if (_thread is null || _stopRequested || deviceIds.Count == 0)
            {
                return [];
            }

            _pendingStops.RemoveAll(s => s.Task.IsCompleted);
            foreach (var id in deviceIds)
            {
                if (_slots.Remove(id, out var slot))
                {
                    var task = PowerOffAndDisposeOutputAsync(slot.Output, ct);
                    _pendingStops.Add(new PendingStop(task, slot.SnapshotEndpointKeys()));
                    powerOffTasks.Add(task);
                }
            }

            Interlocked.Increment(ref _configUpdateCount);
            ApplyLocked(updatedConfig);
            _wakeSignal.Set();
        }

        if (powerOffTasks.Count == 0)
        {
            return [];
        }

        return await Task.WhenAll(powerOffTasks).ConfigureAwait(false);
    }

    private Task<IReadOnlyList<PowerOffResult>> StopCoreEntryAsync(bool powerOffOutputs, CancellationToken ct)
    {
        Thread thread;
        DeviceSlot[] slots;
        Task[] pending;
        TaskCompletionSource<IReadOnlyList<PowerOffResult>> completion;
        lock (_gate)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }

            if (_thread is null)
            {
                return Task.FromResult<IReadOnlyList<PowerOffResult>>([]);
            }

            thread = _thread;
            _stopRequested = true;
            _wakeSignal.Set();
            slots = [.. _slots.Values];
            _slots.Clear();
            pending = [.. _pendingStops.Select(s => s.Task)];
            _pendingStops.Clear();
            completion = new TaskCompletionSource<IReadOnlyList<PowerOffResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = completion.Task;
        }

        _ = StopCoreAsync(thread, slots, pending, powerOffOutputs, completion, ct);
        return completion.Task;
    }

    private async Task StopCoreAsync(
        Thread thread,
        DeviceSlot[] slots,
        Task[] pending,
        bool powerOffOutputs,
        TaskCompletionSource<IReadOnlyList<PowerOffResult>> completion,
        CancellationToken ct)
    {
        Exception? failure = null;
        IReadOnlyList<PowerOffResult> results = [];
        try
        {
            await Task.Run(() => thread.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            results = await DisposeOutputsAsync(slots, pending, powerOffOutputs, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            IDisposable? timingPeriod;
            IDisposable? telemetryLease;
            bool unsubscribeTelemetry;
            lock (_gate)
            {
                _thread = null;
                _pipeline = null;
                _stopTask = null;
                timingPeriod = _timingPeriod;
                _timingPeriod = null;
                telemetryLease = _telemetryLease;
                _telemetryLease = null;
                unsubscribeTelemetry = _telemetrySubscribed;
                _telemetrySubscribed = false;
            }

            if (unsubscribeTelemetry)
            {
                try
                {
                    _telemetry.Updated -= OnTelemetryUpdated;
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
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

            try
            {
                telemetryLease?.Dispose();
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

        _log.Info(Source, powerOffOutputs ? "Sync stopped and lights powered off." : "Sync stopped.");
        completion.TrySetResult(results);
    }

    private async Task<IReadOnlyList<PowerOffResult>> DisposeOutputsAsync(DeviceSlot[] slots, Task[] pending, bool powerOffOutputs, CancellationToken ct)
    {
        if (powerOffOutputs)
        {
            var powerOffTasks = new List<Task<PowerOffResult>>(slots.Length);
            foreach (var slot in slots)
            {
                try
                {
                    powerOffTasks.Add(PowerOffAndDisposeOutputAsync(slot.Output, ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var device = slot.Output.Device;
                    _log.Warn(Source, $"Couldn't power off {device.Name}", ex);
                    powerOffTasks.Add(Task.FromResult(new PowerOffResult(
                        device.Id,
                        device.Name,
                        device.Transport,
                        Succeeded: false,
                        TimedOut: ex is TimeoutException,
                        ErrorMessage: ex.Message)));
                }
            }

            var results = powerOffTasks.Count == 0
                ? []
                : await Task.WhenAll(powerOffTasks).ConfigureAwait(false);
            if (pending.Length > 0)
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }

            return results;
        }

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
        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        return [];
    }

    private async Task<PowerOffResult> PowerOffAndDisposeOutputAsync(ILightOutput output, CancellationToken ct)
    {
        var device = output.Device;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(PowerOffTimeout);
            await output.PowerOffAsync(timeoutCts.Token).ConfigureAwait(false);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _log.Warn(Source, $"Couldn't power off {device.Name}: timed out", ex);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: false, TimedOut: true, ErrorMessage: "Timed out");
        }
        catch (TimeoutException ex)
        {
            _log.Warn(Source, $"Couldn't power off {device.Name}: timed out", ex);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: false, TimedOut: true, ErrorMessage: ex.Message);
        }
        catch (Exception ex)
        {
            _log.Warn(Source, $"Couldn't power off {device.Name}", ex);
            return new PowerOffResult(device.Id, device.Name, device.Transport, Succeeded: false, TimedOut: false, ErrorMessage: ex.Message);
        }
        finally
        {
            await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        IDisposable? telemetryLease;
        lock (_gate)
        {
            telemetryLease = _telemetryLease;
            _telemetryLease = null;
        }

        telemetryLease?.Dispose();
    }

    internal bool TryGetSlotConfig(string deviceId, out DeviceSlot.SlotConfig config)
    {
        var pipeline = _pipeline;
        if (pipeline is not null)
        {
            foreach (var entry in pipeline.Slots)
            {
                if (string.Equals(entry.Config.Device.Id, deviceId, StringComparison.Ordinal))
                {
                    config = entry.Config;
                    return true;
                }
            }
        }

        config = null!;
        return false;
    }

    private void ApplyLocked(AppConfig config)
    {
        if (_stopRequested)
        {
            return;
        }

        var priorPipeline = _pipeline;
        if (priorPipeline is not null && TryApplyLightingOnlyFastPath(config, priorPipeline))
        {
            return;
        }

        var wanted = new Dictionary<string, DeviceConfig>(config.Devices.Count, StringComparer.Ordinal);
        foreach (var device in config.Devices)
        {
            var effectiveMode = (device.LightingOverride ?? config.Lighting).Mode;
            if (device.Enabled && !string.IsNullOrWhiteSpace(device.Address) && effectiveMode != LightingMode.DeviceScene)
            {
                wanted.TryAdd(device.Id, device);
            }
        }

        _pendingStops.RemoveAll(s => s.Task.IsCompleted);

        var fleetChanged = priorPipeline is null || priorPipeline.Slots.Length != wanted.Count;
        foreach (var (id, slot) in _slots.ToArray())
        {
            if (wanted.TryGetValue(id, out var device) && slot.AcceptsKey(LightOutputFactory.ConnectionKey(device)))
            {
                continue;
            }

            fleetChanged = true;
            _slots.Remove(id);
            _pendingStops.RemoveAll(s => s.Task.IsCompleted);
            _pendingStops.Add(new PendingStop(slot.Output.DisposeAsync().AsTask(), slot.SnapshotEndpointKeys()));
        }

        Dictionary<string, DeviceSlot.SlotConfig>? priorConfigs = null;
        if (priorPipeline is { Slots.Length: > 0 })
        {
            priorConfigs = new Dictionary<string, DeviceSlot.SlotConfig>(priorPipeline.Slots.Length, StringComparer.Ordinal);
            foreach (var priorEntry in priorPipeline.Slots)
            {
                priorConfigs[priorEntry.Config.Device.Id] = priorEntry.Config;
            }
        }

        var colorCopy = config.Color.Clone();
        var entries = new SlotEntry[wanted.Count];
        var entryIdx = 0;
        var allReused = !fleetChanged;

        foreach (var device in wanted.Values)
        {
            var followsGlobalLighting = device.LightingOverride is null;
            var effectiveLighting = (device.LightingOverride ?? config.Lighting).Clone();
            var effectiveScene = effectiveLighting.Mode == LightingMode.Scene
                ? LightingScenes.Find(effectiveLighting.SceneId)
                : null;

            DeviceSlot.SlotConfig slotConfig;
            if (_slots.TryGetValue(device.Id, out var slot))
            {
                if (priorConfigs is not null &&
                    priorConfigs.TryGetValue(device.Id, out var priorConfig) &&
                    CanReuseSlotConfig(device, colorCopy, priorConfig))
                {
                    slotConfig = priorConfig with
                    {
                        Lighting = effectiveLighting,
                        ActiveScene = effectiveScene,
                        FollowsGlobalLighting = followsGlobalLighting,
                    };
                }
                else
                {
                    allReused = false;
                    var deviceCopy = device.Clone();
                    slotConfig = DeviceSlot.SlotConfig.For(deviceCopy, colorCopy, effectiveLighting, effectiveScene, followsGlobalLighting);
                    slot.TrackEndpoints(deviceCopy);
                    slot.Output.UpdateSettings(device.Clone());
                }
            }
            else
            {
                allReused = false;
                var deviceCopy = device.Clone();
                slotConfig = DeviceSlot.SlotConfig.For(deviceCopy, colorCopy, effectiveLighting, effectiveScene, followsGlobalLighting);
                var endpointKeys = LightOutputFactory.EndpointKeys(deviceCopy);
                var output = _createOutput(device.Clone());
                slot = new DeviceSlot(deviceCopy, output, LightOutputFactory.ConnectionKey(deviceCopy), endpointKeys);
                _slots[deviceCopy.Id] = slot;
                var moving = slot;
                var deviceId = deviceCopy.Id;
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

            if (allReused && (priorPipeline is null || !ReferenceEquals(priorPipeline.Slots[entryIdx].Slot, slot)))
            {
                allReused = false;
            }

            entries[entryIdx++] = new SlotEntry(slot, slotConfig);
        }

        if (!allReused)
        {
            AssignSpatialCoordinates(entries);
        }

        PublishPipeline(config, colorCopy, entries);
    }

    private bool TryApplyLightingOnlyFastPath(AppConfig config, Pipeline priorPipeline)
    {
        var priorSlots = priorPipeline.Slots;
        if (_slots.Count != priorSlots.Length)
        {
            return false;
        }

        var color = config.Color;
        var slotIdx = 0;
        for (var i = 0; i < config.Devices.Count; i++)
        {
            var device = config.Devices[i];
            var effectiveMode = (device.LightingOverride ?? config.Lighting).Mode;
            if (!device.Enabled || string.IsNullOrWhiteSpace(device.Address) || effectiveMode == LightingMode.DeviceScene)
            {
                continue;
            }

            if (slotIdx >= priorSlots.Length)
            {
                return false;
            }

            var priorEntry = priorSlots[slotIdx];
            if (!CanReuseSlotConfig(device, color, priorEntry.Config))
            {
                return false;
            }

            if (!_slots.TryGetValue(device.Id, out var activeSlot) || !ReferenceEquals(activeSlot, priorEntry.Slot))
            {
                return false;
            }

            slotIdx++;
        }

        if (slotIdx != priorSlots.Length)
        {
            return false;
        }

        if (_pendingStops.Count > 0)
        {
            _pendingStops.RemoveAll(s => s.Task.IsCompleted);
        }

        var colorCopy = color.Clone();
        var entries = new SlotEntry[priorSlots.Length];
        slotIdx = 0;
        for (var i = 0; i < config.Devices.Count; i++)
        {
            var device = config.Devices[i];
            var effectiveMode = (device.LightingOverride ?? config.Lighting).Mode;
            if (!device.Enabled || string.IsNullOrWhiteSpace(device.Address) || effectiveMode == LightingMode.DeviceScene)
            {
                continue;
            }

            var priorEntry = priorSlots[slotIdx];
            var followsGlobalLighting = device.LightingOverride is null;
            var effectiveLighting = (device.LightingOverride ?? config.Lighting).Clone();
            var effectiveScene = effectiveLighting.Mode == LightingMode.Scene
                ? LightingScenes.Find(effectiveLighting.SceneId)
                : null;
            var slotConfig = priorEntry.Config with
            {
                Lighting = effectiveLighting,
                ActiveScene = effectiveScene,
                FollowsGlobalLighting = followsGlobalLighting,
            };
            entries[slotIdx++] = new SlotEntry(priorEntry.Slot, slotConfig);
        }

        PublishPipeline(config, colorCopy, entries);
        return true;
    }

    private void PublishPipeline(AppConfig config, ColorSettings colorCopy, SlotEntry[] entries)
    {
        var lightingCopy = config.Lighting.Clone();
        var hasScreenSync = entries.Length == 0
            ? lightingCopy.Mode == LightingMode.ScreenSync
            : entries.Any(static e => e.Config.Lighting.Mode == LightingMode.ScreenSync);
        var hasAmbient = entries.Length == 0
            ? lightingCopy.Mode != LightingMode.ScreenSync
            : entries.Any(static e => e.Config.Lighting.Mode != LightingMode.ScreenSync);
        var hasHardwareMetric = entries.Any(static e => e.Config.Lighting.Mode == LightingMode.HardwareMetric);
        _hardwareMetricActive = hasHardwareMetric;
        UpdateTelemetryLeaseLocked(hasHardwareMetric);
        var ambientDescription = DescribeAmbient(entries, lightingCopy);
        _pipeline = new Pipeline(config.Capture.Clone(), colorCopy, lightingCopy, hasScreenSync, hasAmbient, ambientDescription, entries);
    }

    private void UpdateTelemetryLeaseLocked(bool hasHardwareMetric)
    {
        if (hasHardwareMetric)
        {
            _telemetryLease ??= _telemetry.AcquireLease();
        }
        else if (_telemetryLease is not null)
        {
            var lease = _telemetryLease;
            _telemetryLease = null;
            lease.Dispose();
        }
    }

    private static bool CanReuseSlotConfig(DeviceConfig device, ColorSettings color, DeviceSlot.SlotConfig priorConfig) =>
        priorConfig.EdgeInset.Equals(color.EdgeInset) &&
        priorConfig.SpatialBlend.Equals(color.SpatialBlend) &&
        DeviceNonLightingEquals(device, priorConfig.Device);

    private static bool DeviceNonLightingEquals(DeviceConfig a, DeviceConfig b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        return string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
            string.Equals(a.Name, b.Name, StringComparison.Ordinal) &&
            string.Equals(a.Sku, b.Sku, StringComparison.Ordinal) &&
            string.Equals(a.Room, b.Room, StringComparison.Ordinal) &&
            a.SortOrder == b.SortOrder &&
            a.Enabled == b.Enabled &&
            a.Transport == b.Transport &&
            string.Equals(a.Address, b.Address, StringComparison.Ordinal) &&
            string.Equals(a.LanDeviceId, b.LanDeviceId, StringComparison.Ordinal) &&
            a.SegmentCount == b.SegmentCount &&
            a.LanMode == b.LanMode &&
            a.RazerGradient == b.RazerGradient &&
            a.RazerStartDelayMs == b.RazerStartDelayMs &&
            a.BleMode == b.BleMode &&
            a.BleEncryption == b.BleEncryption &&
            a.BlePacketsPerSecond == b.BlePacketsPerSecond &&
            a.MaxFps == b.MaxFps &&
            a.SyncDelayMs == b.SyncDelayMs &&
            a.TurnOnWhenSyncStarts == b.TurnOnWhenSyncStarts &&
            a.Brightness.Equals(b.Brightness) &&
            a.RedGain.Equals(b.RedGain) &&
            a.GreenGain.Equals(b.GreenGain) &&
            a.BlueGain.Equals(b.BlueGain) &&
            a.ColorTemperatureK == b.ColorTemperatureK &&
            a.Gamma.Equals(b.Gamma) &&
            a.RelativeBrightness.Equals(b.RelativeBrightness) &&
            Nullable.Equals(a.CanvasX, b.CanvasX) &&
            Nullable.Equals(a.CanvasY, b.CanvasY) &&
            Nullable.Equals(a.CanvasScale, b.CanvasScale) &&
            Nullable.Equals(a.CanvasRotationDeg, b.CanvasRotationDeg) &&
            a.CanvasFlipX == b.CanvasFlipX &&
            a.CanvasFlipY == b.CanvasFlipY &&
            RunsEqual(a.Runs, b.Runs) &&
            GroupsEqual(a.Groups, b.Groups) &&
            CalibrationEqual(a.Calibration, b.Calibration) &&
            SegmentRegionsEqual(a.SegmentRegions, b.SegmentRegions) &&
            IntListsEqual(a.ExcludedSegments, b.ExcludedSegments, treatNullAsEmpty: true) &&
            CustomLayoutEqual(a.CustomLayout, b.CustomLayout);
    }

    private static bool RunsEqual(List<SegmentRun>? a, List<SegmentRun>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        for (var i = 0; i < countA; i++)
        {
            var ra = a![i];
            var rb = b![i];
            if (ReferenceEquals(ra, rb))
            {
                continue;
            }

            if (ra is null || rb is null ||
                ra.Start != rb.Start ||
                ra.Count != rb.Count ||
                ra.Edge != rb.Edge ||
                !ra.From.Equals(rb.From) ||
                !ra.To.Equals(rb.To) ||
                !ra.Depth.Equals(rb.Depth) ||
                ra.Reverse != rb.Reverse ||
                ra.CustomArea != rb.CustomArea ||
                ra.CustomAxis != rb.CustomAxis)
            {
                return false;
            }
        }

        return true;
    }

    private static bool GroupsEqual(List<SegmentGroup>? a, List<SegmentGroup>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        for (var i = 0; i < countA; i++)
        {
            var ga = a![i];
            var gb = b![i];
            if (ReferenceEquals(ga, gb))
            {
                continue;
            }

            if (ga is null || gb is null ||
                ga.Start != gb.Start ||
                ga.Count != gb.Count ||
                !IntListsEqual(ga.Members, gb.Members, treatNullAsEmpty: false))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CalibrationEqual(SegmentCalibration? a, SegmentCalibration? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return a.Orientation == b.Orientation &&
            a.FlipHorizontal == b.FlipHorizontal &&
            a.FlipVertical == b.FlipVertical &&
            a.Reversed == b.Reversed &&
            IntListsEqual(a.VisualToHardware, b.VisualToHardware, treatNullAsEmpty: false);
    }

    private static bool SegmentRegionsEqual(List<SegmentRegionMapping>? a, List<SegmentRegionMapping>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        for (var i = 0; i < countA; i++)
        {
            var ra = a![i];
            var rb = b![i];
            if (ReferenceEquals(ra, rb))
            {
                continue;
            }

            if (ra is null || rb is null ||
                ra.SegmentIndex != rb.SegmentIndex ||
                ra.Area != rb.Area)
            {
                return false;
            }
        }

        return true;
    }

    private static bool CustomLayoutEqual(CustomSegmentLayout? a, CustomSegmentLayout? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (!a.AspectRatio.Equals(b.AspectRatio) || a.GridRows != b.GridRows)
        {
            return false;
        }

        var countA = a.Nodes?.Count ?? 0;
        var countB = b.Nodes?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        for (var i = 0; i < countA; i++)
        {
            var na = a.Nodes![i];
            var nb = b.Nodes![i];
            if (ReferenceEquals(na, nb))
            {
                continue;
            }

            if (na is null || nb is null ||
                na.Bounds != nb.Bounds ||
                !string.Equals(na.Part, nb.Part, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IntListsEqual(List<int>? a, List<int>? b, bool treatNullAsEmpty)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (!treatNullAsEmpty && (a is null || b is null))
        {
            return false;
        }

        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        for (var i = 0; i < countA; i++)
        {
            if (a![i] != b![i])
            {
                return false;
            }
        }

        return true;
    }

    private static string DescribeAmbient(SlotEntry[] slots, LightingSettings fallback)
    {
        if (slots.Length == 0)
        {
            return DescribeSingleAmbientMode(fallback);
        }

        LightingMode? firstMode = null;
        string? firstSceneId = null;
        HardwareMetricKind? firstMetric = null;
        foreach (var entry in slots)
        {
            var lighting = entry.Config.Lighting;
            var mode = lighting.Mode;
            if (mode == LightingMode.ScreenSync)
            {
                continue;
            }

            var metric = (lighting.HardwareMetric ?? new HardwareMetricSettings()).Metric;
            if (firstMode is null)
            {
                firstMode = mode;
                firstSceneId = lighting.SceneId;
                firstMetric = metric;
            }
            else if (firstMode != mode
                || (mode == LightingMode.Scene && !string.Equals(firstSceneId, lighting.SceneId, StringComparison.OrdinalIgnoreCase))
                || (mode == LightingMode.HardwareMetric && firstMetric != metric))
            {
                return "Mixed ambient";
            }
        }

        return firstMode switch
        {
            LightingMode.SolidColor => "Solid colour",
            LightingMode.Gradient => "Gradient",
            LightingMode.Scene => $"Scene · {LightingScenes.Find(firstSceneId).Name}",
            LightingMode.HardwareMetric => $"Hardware · {HardwareMetricSettings.GetDisplayName(firstMetric ?? HardwareMetricKind.GpuTemperature)}",
            LightingMode.SegmentPaint => "Paint segments",
            _ => DescribeSingleAmbientMode(fallback),
        };
    }

    private static string DescribeSingleAmbientMode(LightingSettings lighting) =>
        lighting.Mode switch
        {
            LightingMode.SolidColor => "Solid colour",
            LightingMode.Gradient => "Gradient",
            LightingMode.HardwareMetric => $"Hardware · {HardwareMetricSettings.GetDisplayName((lighting.HardwareMetric ?? new HardwareMetricSettings()).Metric)}",
            LightingMode.DeviceScene => lighting.DeviceScene is { HasSelection: true } ds
                ? (ds.Kind == Cloud.GoveeDeviceSceneKind.Diy ? $"DIY · {ds.DisplayName}" : $"Device scene · {ds.DisplayName}")
                : "Device scene",
            LightingMode.SegmentPaint => "Paint segments",
            _ => $"Scene · {LightingScenes.Find(lighting.SceneId).Name}",
        };

    /// <summary>
    /// A Wi-Fi light answered at a new IP address and its output already follows it. The app saves the new
    /// address soon after; until then, either address is accepted so the light isn't reconnected.
    /// </summary>
    private void OnAddressChanged(DeviceSlot slot, string address)
    {
        string name;
        lock (_gate)
        {
            name = slot.AcceptAddress(address);
        }

        _log.Info(Source, $"{name} is now at {address}.");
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

    private void OnTelemetryUpdated(HardwareTelemetrySnapshot _)
    {
        Interlocked.Increment(ref _telemetryVersion);

        // The Ambient page can keep sensors polling while no light shows them; don't wake parked lights for that.
        if (_hardwareMetricActive)
        {
            _wakeSignal.Set();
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
        var sceneAnalyzer = new FrameSceneAnalyzer();
        var letterbox = new LetterboxDetector();
        var content = RectN.Full;
        long lastLetterboxSeq = -1;
        long lastPreviewSeq = -1;
        ScreenFrame? lastPreviewFrame = null;
        ScreenFrame? cachedAvgFrame = null;
        long cachedAvgSequence = -1;
        RectN cachedAvgContent = default;
        Rgb cachedScreenAverage = default;
        var hasCachedScreenAverage = false;
        var hasCachedAllModeLinear = false;
        var cachedAllModeChromaWeight = float.NaN;
        var cachedAllModeExtraction = ColorExtractionMode.Faithful;
        Vector3 cachedAllModeLinear = default;
        var allModeAccentLock = default(AccentLock);
        var cachedSceneMetrics = SceneMetrics.None;
        var hasCachedSceneMetrics = false;
        var lastFrameArrived = false;
        var screenSyncIdle = false;
        var letterboxEnabled = false;
        var loopStart = TimeProvider.GetTimestamp();
        TimeSpan Elapsed() => TimeProvider.GetElapsedTime(loopStart);
        var lastLoop = Elapsed();
        var lastSnapshot = TimeSpan.Zero;
        TimeSpan? nextTick = null;
        TimeSpan? captureRetryAt = null;
        bool? lastScreenSync = null;
        var solidColorParked = false;
        var failures = 0;
        string? loggedCaptureDescription = null;
        var hadCaptureFailure = false;
        var globalSceneTime = 0.0;

        while (!_stopRequested)
        {
            _wakeSignal.Reset();
            if (_stopRequested)
            {
                break;
            }

            Interlocked.Increment(ref _loopIterationCount);

            var telemetryVersion = Volatile.Read(ref _telemetryVersion);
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
                : ResolveAmbientFps(pipeline.Slots.AsSpan(), static entry => EffectiveMaxFps(entry.Config.Device), pipeline.Capture.TargetFps);
            var interval = TimeSpan.FromSeconds(1.0 / targetFps);
            var deadline = AdvanceDeadline(nextTick, Elapsed(), interval);
            nextTick = deadline;

            if (!anyScreenSync)
            {
                if (capture is not null)
                {
                    capture.Dispose();
                    capture = null;
                    last = null;
                    lastLetterboxSeq = -1;
                    lastPreviewSeq = -1;
                    lastPreviewFrame = null;
                    cachedAvgFrame = null;
                    hasCachedScreenAverage = false;
                    hasCachedAllModeLinear = false;
                    hasCachedSceneMetrics = false;
                    cachedSceneMetrics = SceneMetrics.None;
                    allModeAccentLock = default;
                    sceneAnalyzer.Reset();
                    lastFrameArrived = false;
                    screenSyncIdle = false;
                    content = RectN.Full;
                }

                activeSettings = null;
                failures = 0;
                hadCaptureFailure = false;
                loggedCaptureDescription = null;
                captureRetryAt = null;
                _captureError = null;
                _captureNotice = null;
                _captureState = CaptureHealthState.Active;
                _captureDescription = pipeline.AmbientDescription;

                var nowLighting = Elapsed();
                var dtLighting = Math.Min((nowLighting - lastLoop).TotalSeconds, 0.5);
                lastLoop = nowLighting;

                var isStaticAmbient = pipeline.Slots.All(static entry => entry.Config.Lighting.Mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.HardwareMetric or LightingMode.SegmentPaint);
                var hasOverrides = !_tests.IsEmpty || !_staticFrames.IsEmpty;

                if (solidColorParked)
                {
                    var stillIdle = isStaticAmbient && !hasOverrides;
                    if (stillIdle)
                    {
                        foreach (var entry in pipeline.Slots)
                        {
                            var deviceId = entry.Config.Device.Id;
                            TestPattern? test = _tests.TryGetValue(deviceId, out var p) ? p : null;
                            var staticFrame = _staticFrames.TryGetValue(deviceId, out var sf) ? sf : null;
                            if (!entry.Slot.IsStaticAmbientIdle(entry.Config, test, staticFrame, _telemetry, telemetryVersion))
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
                        lastLoop = Elapsed() - interval;
                        continue;
                    }

                    EnsurePreciseTiming();
                    solidColorParked = false;
                }

                var allSlotsIdle = isStaticAmbient && !hasOverrides;
                var lightingWorkStart = Stopwatch.GetTimestamp();
                if (pipeline.GlobalLighting.Mode == LightingMode.Scene)
                {
                    globalSceneTime = AdvanceSceneTime(globalSceneTime, dtLighting, pipeline.GlobalLighting.SceneSpeed);
                }

                foreach (var entry in pipeline.Slots)
                {
                    var device = entry.Config.Device;
                    TestPattern? test = _tests.TryGetValue(device.Id, out var p) ? p : null;
                    var staticFrame = _staticFrames.TryGetValue(device.Id, out var sf) ? sf : null;
                    try
                    {
                        entry.Slot.AdvanceDelay(nowLighting, device.SyncDelayMs);
                        if (!entry.Slot.ProcessLighting(entry.Config, dtLighting, nowLighting.TotalSeconds, globalSceneTime, test, staticFrame, _telemetry, telemetryVersion, TimeProvider, _log, _throttle, ref _lightingProcessLinearCount))
                        {
                            allSlotsIdle = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        allSlotsIdle = false;
                        if (_throttle.ShouldLog("process" + device.Id))
                        {
                            _log.Error(Source, $"Processing failed for {device.Name}", ex);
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
                    lastLoop = Elapsed() - interval;
                    continue;
                }

                PaceUntil(deadline, pipeline.Slots, loopStart);
                continue;
            }

            if (solidColorParked)
            {
                EnsurePreciseTiming();
                solidColorParked = false;
            }

            var forceRecreate = Interlocked.Exchange(ref _captureRetryRequested, 0) != 0;
            var recovery = Interlocked.Exchange(ref _captureRecovery, RecoveryNone);
            if (recovery != RecoveryNone)
            {
                forceRecreate |= recovery == RecoveryDisplaysChanged || captureRetryAt is not null;
                (capture as AutoUpgradeCapture)?.ResetUpgradeBackoff();
            }

            if (forceRecreate || !SameSource(activeSettings, pipeline.Capture))
            {
                captureRetryAt = null;
                failures = 0;
            }

            var wasCaptureRetry = captureRetryAt is not null;
            var usedIdleWait = false;

            if (captureRetryAt is null || Elapsed() >= captureRetryAt.Value)
            {
                try
                {
                    if (capture is null || forceRecreate || !SameSource(activeSettings, pipeline.Capture))
                    {
                        capture?.Dispose();
                        capture = null;
                        activeSettings = pipeline.Capture;
                        capture = _captures.Create(pipeline.Capture);
                        letterbox.Reset();
                        sceneAnalyzer.Reset();
                        content = RectN.Full;
                        lastLetterboxSeq = -1;
                        lastPreviewSeq = -1;
                        lastPreviewFrame = null;
                        cachedAvgFrame = null;
                        hasCachedScreenAverage = false;
                        hasCachedAllModeLinear = false;
                        hasCachedSceneMetrics = false;
                        cachedSceneMetrics = SceneMetrics.None;
                        allModeAccentLock = default;
                        lastFrameArrived = false;
                        screenSyncIdle = false;
                        last = null;
                        _captureDescription = capture.Description;
                    }

                    var normalCaptureTimeoutMs = Math.Max(1, (int)interval.TotalMilliseconds);
                    var useIdleWait = screenSyncIdle
                        && !lastFrameArrived
                        && last is not null
                        && _tests.IsEmpty
                        && _staticFrames.IsEmpty
                        && AreAllSlotsSettledForIdleCapture(pipeline, last, content, telemetryVersion);
                    usedIdleWait = useIdleWait;
                    var captureTimeoutMs = useIdleWait ? Math.Max(normalCaptureTimeoutMs, IdleCaptureWaitMs) : normalCaptureTimeoutMs;
                    var frame = capture.CaptureFrame(captureTimeoutMs, settled: useIdleWait);
                    lastFrameArrived = frame is not null;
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
                    _captureState = capture.HealthState;
                    if (_captureState == CaptureHealthState.Paused)
                    {
                        last = null;
                        lastLetterboxSeq = -1;
                        lastPreviewSeq = -1;
                        lastPreviewFrame = null;
                        cachedAvgFrame = null;
                        hasCachedScreenAverage = false;
                        hasCachedAllModeLinear = false;
                        hasCachedSceneMetrics = false;
                        cachedSceneMetrics = SceneMetrics.None;
                        allModeAccentLock = default;
                        sceneAnalyzer.Reset();
                        lastFrameArrived = false;
                        screenSyncIdle = false;
                        content = RectN.Full;
                    }

                    var descriptionChanged = !string.Equals(loggedCaptureDescription, _captureDescription, StringComparison.Ordinal);
                    if (descriptionChanged && loggedCaptureDescription is not null)
                    {
                        // HDR toggle or SDR white level change shifts every cell; suppress false scene cuts.
                        sceneAnalyzer.ResetCutHistory();
                    }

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
                    cachedAvgFrame = null;
                    hasCachedScreenAverage = false;
                    hasCachedAllModeLinear = false;
                    hasCachedSceneMetrics = false;
                    cachedSceneMetrics = SceneMetrics.None;
                    allModeAccentLock = default;
                    sceneAnalyzer.Reset();
                    lastFrameArrived = false;
                    screenSyncIdle = false;
                    content = RectN.Full;
                    failures++;
                    hadCaptureFailure = true;
                    _captureError = ex.Message;
                    _captureNotice = null;
                    _captureState = CaptureHealthState.Error;
                    if (_throttle.ShouldLog("capture" + ex.GetType().Name))
                    {
                        _log.Warn(Source, "Screen capture failed; retrying", ex);
                    }

                    var retryDelay = DxgiCapturePolicy.GetCaptureRecreateDelay(failures, ex is IOException);
                    captureRetryAt = Elapsed() + retryDelay;
                }
            }

            if (captureRetryAt is TimeSpan retryAt && !pipeline.HasAmbient && _tests.IsEmpty && _staticFrames.IsEmpty && NextDelayedFrameDue(pipeline.Slots) is null)
            {
                var remainingRetry = retryAt - Elapsed();
                if (remainingRetry > TimeSpan.Zero)
                {
                    lastSnapshot = Elapsed();
                    PublishSnapshot(pipeline, null, RectN.Full, null, ref lastPreviewSeq, ref lastPreviewFrame);
                    var waitMs = (int)Math.Min(int.MaxValue, Math.Ceiling(remainingRetry.TotalMilliseconds));
                    _wakeSignal.Wait(Math.Max(1, waitMs));
                    nextTick = null;
                    lastLoop = Elapsed() - interval;
                    continue;
                }
            }

            var now = Elapsed();
            var postIdleOrRetry = usedIdleWait || (wasCaptureRetry && captureRetryAt is null && !pipeline.HasAmbient);
            if (postIdleOrRetry)
            {
                lastLoop = now - interval;
                nextTick = null;
            }

            var dt = Math.Min((now - lastLoop).TotalSeconds, postIdleOrRetry ? 0.033 : 0.5);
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
            var frameScene = SceneMetrics.None;
            var zoneClock = ZoneClock.Create(dt, isSceneCut: false);
            if (anyScreenSync && last is not null)
            {
                // Measured once per new frame; every zone of every light then costs a few lookups.
                sampler.Load(last);

                var sameFrameAndContent = hasCachedScreenAverage
                    && ReferenceEquals(last, cachedAvgFrame)
                    && last.Sequence == cachedAvgSequence
                    && content == cachedAvgContent;
                if (!sameFrameAndContent)
                {
                    if (content != cachedAvgContent)
                    {
                        allModeAccentLock = default;
                    }

                    // The whole picture (black bars trimmed) in linear light: what every light shows in All mode.
                    cachedScreenAverage = sampler.Sum(content).Average;
                    cachedAvgFrame = last;
                    cachedAvgSequence = last.Sequence;
                    cachedAvgContent = content;
                    hasCachedScreenAverage = true;
                    hasCachedAllModeLinear = false;
                    hasCachedSceneMetrics = false;
                    Interlocked.Increment(ref _screenAverageComputeCount);
                }

                screenAverage = cachedScreenAverage;

                var color = pipeline.Color;
                var needSceneAnalysis = color.ExtractionMode != ColorExtractionMode.Faithful
                    || color.SceneAdaptation > 0f
                    || color.SceneCutBoost > 0f
                    || (color.Transition == TransitionStyle.Responsive && color.SmoothingMs > 0);
                if (needSceneAnalysis)
                {
                    if (!hasCachedSceneMetrics)
                    {
                        cachedSceneMetrics = sceneAnalyzer.Update(sampler, dt);
                        hasCachedSceneMetrics = true;
                    }
                    else
                    {
                        cachedSceneMetrics = cachedSceneMetrics with { IsCut = false };
                    }

                    frameScene = cachedSceneMetrics;
                }
                else
                {
                    frameScene = SceneMetrics.None;
                }

                zoneClock = ZoneClock.Create(dt, frameScene.IsCut);

                if (color.SyncMode == SyncMode.All)
                {
                    if (cachedAllModeExtraction != color.ExtractionMode)
                    {
                        allModeAccentLock = default;
                        hasCachedAllModeLinear = false;
                    }

                    if (!hasCachedAllModeLinear ||
                        cachedAllModeChromaWeight != color.ChromaWeight ||
                        (color.ExtractionMode != ColorExtractionMode.Faithful && allModeAccentLock.Challenge > 0f))
                    {
                        cachedAllModeLinear = color.ExtractionMode == ColorExtractionMode.Faithful
                            ? sampler.SumLinear(content, color.ChromaWeight)
                            : sampler.SampleZone(content, color.ChromaWeight, AccentTuning.ForMode(color.ExtractionMode), in zoneClock, ref allModeAccentLock);
                        cachedAllModeChromaWeight = color.ChromaWeight;
                        cachedAllModeExtraction = color.ExtractionMode;
                        hasCachedAllModeLinear = true;
                        Interlocked.Increment(ref _allModeLinearComputeCount);
                    }

                    allModeLinear = cachedAllModeLinear;
                }
            }

            if (pipeline.GlobalLighting.Mode == LightingMode.Scene)
            {
                globalSceneTime = AdvanceSceneTime(globalSceneTime, dt, pipeline.GlobalLighting.SceneSpeed);
            }

            foreach (var entry in pipeline.Slots)
            {
                var config = entry.Config;
                var device = config.Device;
                TestPattern? test = _tests.TryGetValue(device.Id, out var p) ? p : null;
                var staticFrame = _staticFrames.TryGetValue(device.Id, out var sf) ? sf : null;
                try
                {
                    entry.Slot.AdvanceDelay(now, device.SyncDelayMs);
                    if (config.Lighting.Mode == LightingMode.ScreenSync)
                    {
                        entry.Slot.Process(config, last is null ? null : sampler, content, pipeline.Color, allModeLinear, dt, now.TotalSeconds, in frameScene, in zoneClock, test, staticFrame);
                    }
                    else
                    {
                        entry.Slot.ProcessLighting(config, dt, now.TotalSeconds, globalSceneTime, test, staticFrame, _telemetry, telemetryVersion, TimeProvider, _log, _throttle, ref _lightingProcessLinearCount);
                    }
                }
                catch (Exception ex)
                {
                    if (_throttle.ShouldLog("process" + device.Id))
                    {
                        _log.Error(Source, $"Processing failed for {device.Name}", ex);
                    }
                }
            }

            _processMs = (_processMs * 0.9) + (Stopwatch.GetElapsedTime(workStart).TotalMilliseconds * 0.1);
            _loopRate.Add();

            screenSyncIdle = !lastFrameArrived
                && last is not null
                && captureRetryAt is null
                && _captureState != CaptureHealthState.Paused
                && _tests.IsEmpty
                && _staticFrames.IsEmpty
                && AreAllSlotsSettledForIdleCapture(pipeline, last, content, telemetryVersion);

            if (now - lastSnapshot >= (_previewFrames ? SnapshotInterval : HiddenSnapshotInterval))
            {
                lastSnapshot = now;
                PublishSnapshot(pipeline, anyScreenSync ? last : null, anyScreenSync ? content : RectN.Full, anyScreenSync ? screenAverage : null, ref lastPreviewSeq, ref lastPreviewFrame);
            }

            // Backends that return immediately (test patterns, GDI, ambient) need pacing; Desktop Duplication already waited.
            PaceUntil(deadline, pipeline.Slots, loopStart);
        }

        capture?.Dispose();
        _lastPublishedDevices = null;
    }

    /// <summary>
    /// Sleeps until the next frame is due, waking in between for lights whose held-back colours are due sooner
    /// (see <see cref="DeviceConfig.SyncDelayMs"/>).
    /// </summary>
    private void PaceUntil(TimeSpan deadline, SlotEntry[] slots, long loopStart)
    {
        var shortest = TimeSpan.FromMilliseconds(1);
        while (!_stopRequested)
        {
            var now = TimeProvider.GetElapsedTime(loopStart);
            var remaining = deadline - now;
            if (remaining <= shortest)
            {
                return;
            }

            if (NextDelayedFrameDue(slots) is not TimeSpan due || due >= deadline)
            {
                Sleep(remaining);
                return;
            }

            var wait = due - now;
            Sleep(wait > shortest ? wait : shortest);
            now = TimeProvider.GetElapsedTime(loopStart);
            foreach (var entry in slots)
            {
                entry.Slot.AdvanceDelay(now, entry.Config.Device.SyncDelayMs);
            }
        }
    }

    private static TimeSpan? NextDelayedFrameDue(SlotEntry[] slots)
    {
        TimeSpan? earliest = null;
        foreach (var entry in slots)
        {
            if (entry.Slot.NextDelayedFrameDue is TimeSpan due && (earliest is null || due < earliest))
            {
                earliest = due;
            }
        }

        return earliest;
    }

    private bool AreAllSlotsSettledForIdleCapture(Pipeline pipeline, ScreenFrame last, RectN content, long telemetryVersion)
    {
        foreach (var entry in pipeline.Slots)
        {
            var deviceId = entry.Config.Device.Id;
            TestPattern? test = _tests.TryGetValue(deviceId, out var p) ? p : null;
            var staticFrame = _staticFrames.TryGetValue(deviceId, out var sf) ? sf : null;
            var mode = entry.Config.Lighting.Mode;
            if (mode == LightingMode.ScreenSync)
            {
                if (!entry.Slot.IsScreenSyncSettled(entry.Config, last, content, pipeline.Color, test, staticFrame))
                {
                    return false;
                }
            }
            else if (mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.HardwareMetric or LightingMode.SegmentPaint)
            {
                if (!entry.Slot.IsStaticAmbientIdle(entry.Config, test, staticFrame, _telemetry, telemetryVersion))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return true;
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

    private void PublishSnapshot(Pipeline pipeline, ScreenFrame? frame, RectN content, Rgb? screenAverage, ref long lastPreviewSeq, ref ScreenFrame? lastPreviewFrame)
    {
        var handler = SnapshotReady;
        if (handler is null)
        {
            return;
        }

        var devices = SnapshotDevices(pipeline.Slots);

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
            handler(new EngineSnapshot(copy, content, devices, _captureRate.Rate, _loopRate.Rate, _processMs, _captureDescription, _captureError, _captureNotice, screenAverage, _captureState));
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog("snapshot"))
            {
                _log.Warn(Source, "Preview update failed", ex);
            }
        }
    }

    internal DeviceSnapshot[] SnapshotDevices(SlotEntry[] slots)
    {
        DeviceSnapshot[] devices;
        if (slots.Length == 0)
        {
            devices = [];
        }
        else
        {
            var previous = _lastPublishedDevices;
            if (previous is not null && previous.Length == slots.Length)
            {
                devices = previous;
                var copied = false;
                for (var i = 0; i < slots.Length; i++)
                {
                    var snapshot = slots[i].Slot.Snapshot(slots[i].Config);
                    if (!copied)
                    {
                        if (ReferenceEquals(devices[i], snapshot))
                        {
                            continue;
                        }

                        var next = new DeviceSnapshot[slots.Length];
                        Array.Copy(devices, next, i);
                        devices = next;
                        copied = true;
                    }

                    devices[i] = snapshot;
                }
            }
            else
            {
                devices = new DeviceSnapshot[slots.Length];
                for (var i = 0; i < slots.Length; i++)
                {
                    devices[i] = slots[i].Slot.Snapshot(slots[i].Config);
                }
            }
        }

        _lastPublishedDevices = devices;
        return devices;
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

    internal static bool SameSource(CaptureSettings? a, CaptureSettings b) =>
        a is not null
        && a.Backend == b.Backend
        && a.TargetKind == b.TargetKind
        && a.SampleWidth == b.SampleWidth
        && (a.TargetKind == CaptureTargetKind.Window
            ? a.WindowHandle == b.WindowHandle
              && string.Equals(a.WindowProcessName, b.WindowProcessName, StringComparison.OrdinalIgnoreCase)
              && string.Equals(a.WindowTitle, b.WindowTitle, StringComparison.Ordinal)
            : string.Equals(a.MonitorId, b.MonitorId, StringComparison.OrdinalIgnoreCase));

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

    private static void AssignSpatialCoordinates(SlotEntry[] entries)
    {
        if (entries.Length == 0)
        {
            return;
        }

        var specs = new (RectN?[] Zones, int[]? Leaders, int Channels, DeviceConfig? Device, DevicePhysicalLayout? Layout)[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var cfg = entries[i].Config;
            specs[i] = (cfg.Zones, cfg.Leaders, Math.Max(1, cfg.Device.EffectiveSegmentCount), cfg.Device, cfg.PhysicalLayout);
        }

        var resolved = ResolveSpatialCoordinates(specs);
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = entries[i] with { Config = entries[i].Config with { SpatialCoords = resolved[i] } };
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
        var keepsPosition = new bool[slots.Count];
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

                // Only lights left at the whole-screen default need spreading out; lights assigned to the same screen
                // edge really are in the same place and stay there.
                keepsPosition[s] = TryGetSinglePointCenter(coords, out var center) && !IsDefaultScreenCenter(center);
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
            if (!keepsPosition[s] && TryGetSinglePointCenter(result[s], out var center))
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

    private static bool IsDefaultScreenCenter(Vector2 center) =>
        MathF.Abs(center.X - 0.5f) <= 1e-4f && MathF.Abs(center.Y - 0.5f) <= 1e-4f;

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

    internal readonly record struct SlotEntry(DeviceSlot Slot, DeviceSlot.SlotConfig Config);

    private sealed record Pipeline(
        CaptureSettings Capture,
        ColorSettings Color,
        LightingSettings GlobalLighting,
        bool HasScreenSync,
        bool HasAmbient,
        string AmbientDescription,
        SlotEntry[] Slots);

    /// <summary>Per-light state owned by the engine thread (immutable slot configs are published via <see cref="Pipeline"/>).</summary>
    internal sealed class DeviceSlot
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
        private Vector3[] _visualRawLinear = [];
        private Vector3[] _zoneLinear = [];
        private AccentLock[] _accentLocks = [];
        private Rgb[] _visualOutput = [];
        private Rgb[] _hardwareOutput = [];
        private Rgb[] _submittedHardware = [];
        private Rgb[] _submittedVisual = [];
        private bool _submittedIsIdentity = true;
        private int _submittedKelvin;
        private int _submittedBrightnessPercent;
        private long _colorVersion;
        private long _lastSnapshotVersion;
        private Rgb[] _snapshotHardware = [];
        private Rgb[] _snapshotVisual = [];
        private DeviceSnapshot? _cachedSnapshot;
        private SlotConfig? _cachedSnapshotConfig;
        private int _repeats;
        private FrameDelayLine? _delayLine;
        private ScreenFrame? _lastFrame;
        private long _lastFrameSequence = -1;
        private RectN _lastContent;
        private ColorSettings? _lastColorSettings;
        private SlotConfig? _lastSlotConfig;
        private LightingMode? _lastLightingMode;
        private Rgb _lastSolidColor;
        private int? _lastSolidKelvin;
        private double _lastLightingBrightness;
        private bool _lastGradientSpatial;
        private double _lastGradientAngleDegrees;
        private readonly GradientStop[] _lastGradientStops = new GradientStop[LightingSettings.MaxGradientStops];
        private int _lastGradientStopCount;
        private Rgb _lastSegmentPaintBaseColor;
        private Rgb[] _lastSegmentPaintResolved = [];
        private int _lastSegmentPaintCount;
        private bool _wasTest;
        private double _sceneTime;
        private static readonly TimeSpan TelemetryHoldDuration = HardwareTelemetrySnapshot.StallThreshold;
        private bool _hasLastTelemetryValue;
        private HardwareMetricKind _lastTelemetryMetric;
        private double _lastTelemetryValue;
        private long _lastTelemetryTimestamp;
        private bool _loggedTelemetryFallback;
        private HardwareMetricKind? _missingTelemetryMetric;
        private long _missingTelemetryTimestamp;
        private long _lastTelemetryVersion;
        private HardwareTelemetrySnapshot? _lastTelemetrySnapshot;
        private bool _lastTelemetryHolding;
        private bool _lastTelemetryCriticalPulse;
        private bool _lastTelemetryReadFailed;

        private readonly HashSet<string> _endpointKeys;
        private DeviceConfig _endpointDevice;
        private string? _movedKey;

        public DeviceSlot(DeviceConfig device, ILightOutput output, string connectionKey, string[] endpointKeys)
        {
            Output = output;
            ConnectionKey = connectionKey;
            _endpointDevice = device;
            _endpointKeys = new HashSet<string>(endpointKeys, StringComparer.Ordinal);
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

        public void TrackEndpoints(DeviceConfig device)
        {
            _endpointDevice = device;
            foreach (var key in LightOutputFactory.EndpointKeys(device))
            {
                _endpointKeys.Add(key);
            }
        }

        public string AcceptAddress(string address)
        {
            var moved = _endpointDevice.Clone();
            moved.SetTransportAddress(moved.Transport, address);
            _movedKey = LightOutputFactory.ConnectionKey(moved);
            foreach (var key in LightOutputFactory.EndpointKeys(moved))
            {
                _endpointKeys.Add(key);
            }

            return _endpointDevice.Name;
        }

        /// <summary>When this light's next held-back colours are due; null when none are waiting.</summary>
        public TimeSpan? NextDelayedFrameDue => _delayLine?.NextDue;

        /// <summary>
        /// Sends the held-back colours that are due at <paramref name="now"/> and sets how long new ones are held back.
        /// Lights without a delay have no delay line, and their colours go straight to the output.
        /// </summary>
        public void AdvanceDelay(TimeSpan now, int delayMs)
        {
            if (delayMs <= 0)
            {
                // Turned off: what is still waiting is due now.
                _delayLine?.Advance(now, TimeSpan.Zero, Output);
                _delayLine = null;
                return;
            }

            _delayLine ??= new FrameDelayLine();
            _delayLine.Advance(now, TimeSpan.FromMilliseconds(Math.Min(delayMs, DeviceConfig.MaxSyncDelayMs)), Output);
        }

        private static int MaxUnchangedRepeats(DeviceConfig device) =>
            device.Transport == TransportKind.Lan && device.LanMode == LanStreamMode.Razer ? UnchangedRepeats : 0;

        private bool HasActiveAccentChallenge(ColorExtractionMode mode)
        {
            if (mode == ColorExtractionMode.Faithful)
            {
                return false;
            }

            for (var i = 0; i < _accentLocks.Length; i++)
            {
                if (_accentLocks[i].Challenge > 0f)
                {
                    return true;
                }
            }

            return false;
        }

        public bool IsStaticAmbientIdle(
            SlotConfig config,
            TestPattern? test,
            Rgb[]? staticFrame,
            IHardwareTelemetryProvider? telemetry = null,
            long telemetryVersion = 0)
        {
            var lighting = config.Lighting;
            if (test is not null || staticFrame is not null || _wasTest || lighting.Mode is not (LightingMode.SolidColor or LightingMode.Gradient or LightingMode.HardwareMetric or LightingMode.SegmentPaint))
            {
                return false;
            }

            if (_visualOutput.Length != config.Device.EffectiveSegmentCount)
            {
                return false;
            }

            var brightness = Math.Clamp(lighting.Brightness, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            return MatchesStaticAmbientCache(config, lighting, brightness, telemetry, telemetryVersion) &&
                _processor.IsSettled &&
                _repeats >= MaxUnchangedRepeats(config.Device) &&
                NextDelayedFrameDue is null;
        }

        public bool IsScreenSyncSettled(SlotConfig config, ScreenFrame? frame, RectN content, ColorSettings color, TestPattern? test, Rgb[]? staticFrame)
        {
            if (test is not null || staticFrame is not null || _wasTest || frame is null)
            {
                return false;
            }

            return ReferenceEquals(frame, _lastFrame)
                && frame.Sequence == _lastFrameSequence
                && content == _lastContent
                && ReferenceEquals(color, _lastColorSettings)
                && ReferenceEquals(config, _lastSlotConfig)
                && !HasActiveAccentChallenge(color.ExtractionMode)
                && _processor.IsSettled
                && _repeats >= MaxUnchangedRepeats(config.Device)
                && NextDelayedFrameDue is null;
        }

        public bool ProcessLighting(SlotConfig config, double dt, double seconds, double globalSceneTime, TestPattern? test, Rgb[]? staticFrame, ref long processLinearCount) =>
            ProcessLighting(config, dt, seconds, globalSceneTime, test, staticFrame, NullHardwareTelemetryProvider.Instance, 0, TimeProvider.System, NullLog.Instance, null, ref processLinearCount);

        public bool ProcessLighting(
            SlotConfig config,
            double dt,
            double seconds,
            double globalSceneTime,
            TestPattern? test,
            Rgb[]? staticFrame,
            IHardwareTelemetryProvider telemetry,
            TimeProvider timeProvider,
            ILog log,
            LogThrottle? throttle,
            ref long processLinearCount) =>
            ProcessLighting(config, dt, seconds, globalSceneTime, test, staticFrame, telemetry, 0, timeProvider, log, throttle, ref processLinearCount);

        public bool ProcessLighting(
            SlotConfig config,
            double dt,
            double seconds,
            double globalSceneTime,
            TestPattern? test,
            Rgb[]? staticFrame,
            IHardwareTelemetryProvider telemetry,
            long telemetryVersion,
            TimeProvider timeProvider,
            ILog log,
            LogThrottle? throttle,
            ref long processLinearCount)
        {
            var lighting = config.Lighting;
            if (lighting.Mode is LightingMode.ScreenSync or LightingMode.DeviceScene)
            {
                // A light playing its own firmware scene has no slot; never send it colours if one turns up here.
                return lighting.Mode == LightingMode.DeviceScene;
            }

            var device = config.Device;
            var channels = device.EffectiveSegmentCount;
            EnsureChannelBuffers(channels);

            if (TryHandleOverrides(config, channels, seconds, test, staticFrame))
            {
                return false;
            }

            _lastFrame = null;
            _lastFrameSequence = -1;

            var brightness = Math.Clamp(lighting.Brightness, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            var effectiveBrightness = brightness * Math.Clamp(device.Brightness, 0.0, 1.0);
            // Native white applies to the whole light, so a light with turned-off segments keeps using per-segment RGB.
            // At 0% effective brightness, fall back to RGB black because hardware brightness commands clamp to 1..100.
            var solidKelvin = lighting.Mode == LightingMode.SolidColor && config.ExcludedMask is null && effectiveBrightness > 0.0 && lighting.SolidKelvin is int k
                ? Math.Clamp(k, LightingSettings.MinKelvin, LightingSettings.MaxKelvin)
                : 0;
            var solidBrightnessPercent = solidKelvin > 0
                ? Math.Clamp((int)Math.Round(effectiveBrightness * 100.0), 1, 100)
                : 0;

            if (!_wasTest &&
                lighting.Mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.HardwareMetric or LightingMode.SegmentPaint &&
                MatchesStaticAmbientCache(config, lighting, brightness, telemetry, telemetryVersion) &&
                _processor.IsSettled)
            {
                var cachedHardware = config.IsIdentityMapping || config.VisualToHardware.Length != channels ? _visualOutput : _hardwareOutput;
                Submit(device, _visualOutput, cachedHardware, config.IsIdentityMapping, solidKelvin, solidBrightnessPercent);
                return _repeats >= MaxUnchangedRepeats(device) && NextDelayedFrameDue is null;
            }

            _wasTest = false;

            _lightingColor.Brightness = brightness;
            var ambientAdjust = device.ColorAdjust with { RelativeBrightness = 0f };
            Interlocked.Increment(ref processLinearCount);
            var canParkAfterSubmit = lighting.Mode is LightingMode.SolidColor or LightingMode.Gradient or LightingMode.SegmentPaint;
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
                _lastSolidKelvin = lighting.SolidKelvin;
                _lastLightingBrightness = brightness;
                _lastGradientStopCount = 0;
                _lastTelemetrySnapshot = null;
                _lastSlotConfig = config;
            }
            else if (lighting.Mode == LightingMode.Gradient)
            {
                var dst = _visualRawLinear.AsSpan(0, channels);
                var stopsSpan = lighting.GradientStops is { } stopList
                    ? CollectionsMarshal.AsSpan(stopList)
                    : ReadOnlySpan<GradientStop>.Empty;
                if (lighting.GradientSpatial && config.SpatialCoords.Length >= channels)
                {
                    var angleRadians = (float)(lighting.GradientAngleDegrees * (Math.PI / 180.0));
                    LightingGradients.RenderSpatial(dst, config.SpatialCoords.AsSpan(0, channels), stopsSpan, angleRadians);
                }
                else
                {
                    LightingGradients.RenderLinear(dst, stopsSpan);
                }

                if (config.Leaders is { } leaders && channels > 1)
                {
                    AverageGroupedLinear(dst, leaders);
                }

                ZeroExcludedLinear(config.ExcludedMask, _visualRawLinear, channels);
                var groupLeaders = channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, _lightingColor, ambientAdjust, dt, ShouldSpatialDither(device, channels), groupLeaders);
                SaveGradientCache(config, lighting, brightness, stopsSpan);
            }
            else if (lighting.Mode == LightingMode.HardwareMetric)
            {
                var hw = lighting.HardwareMetric ?? new HardwareMetricSettings();
                var reading = ResolveTelemetryReading(hw, telemetry, timeProvider, log, throttle, out var snapshot, out var isHoldingStale, out var readFailed);
                var criticalPulseActive = IsCriticalPulseActive(hw, reading);
                var dst = _visualRawLinear.AsSpan(0, channels);
                HardwareMetricRenderer.Render(dst, hw, reading, seconds);

                if (config.Leaders is { } leaders && channels > 1)
                {
                    AverageGroupedLinear(dst, leaders);
                }

                ZeroExcludedLinear(config.ExcludedMask, _visualRawLinear, channels);
                var groupLeaders = channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, _lightingColor, ambientAdjust, dt, ShouldSpatialDither(device, channels), groupLeaders);

                _lastLightingMode = LightingMode.HardwareMetric;
                _lastSolidKelvin = null;
                _lastGradientStopCount = 0;
                _lastLightingBrightness = brightness;
                _lastSlotConfig = config;
                _lastTelemetryVersion = telemetryVersion;
                _lastTelemetrySnapshot = snapshot;
                _lastTelemetryHolding = isHoldingStale;
                _lastTelemetryCriticalPulse = criticalPulseActive;
                _lastTelemetryReadFailed = readFailed;
                canParkAfterSubmit = !isHoldingStale && !criticalPulseActive && !readFailed;
            }
            else if (lighting.Mode == LightingMode.SegmentPaint)
            {
                var paint = lighting.SegmentPaint;
                var baseColor = paint?.BaseColor ?? lighting.SolidColor;
                var segmentColors = paint?.SegmentColors;
                var dst = _visualRawLinear.AsSpan(0, channels);
                for (var i = 0; i < channels; i++)
                {
                    var c = segmentColors is not null && segmentColors.TryGetValue(i, out var painted)
                        ? painted
                        : baseColor;
                    dst[i] = new Vector3(
                        (float)Srgb.ToLinear(c.R),
                        (float)Srgb.ToLinear(c.G),
                        (float)Srgb.ToLinear(c.B));
                }

                if (config.Leaders is { } leaders && channels > 1)
                {
                    AverageGroupedLinear(dst, leaders);
                }

                ZeroExcludedLinear(config.ExcludedMask, _visualRawLinear, channels);
                var groupLeaders = channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, _lightingColor, ambientAdjust, dt, ShouldSpatialDither(device, channels), groupLeaders);
                SaveSegmentPaintCache(config, brightness, baseColor, segmentColors, channels);
            }
            else
            {
                ClearLightingCache();
                double sceneTime;
                if (config.FollowsGlobalLighting)
                {
                    sceneTime = globalSceneTime;
                    _sceneTime = globalSceneTime;
                }
                else
                {
                    _sceneTime = AdvanceSceneTime(_sceneTime, dt, lighting.SceneSpeed);
                    sceneTime = _sceneTime;
                }

                var scene = config.ActiveScene ?? LightingScenes.Find(lighting.SceneId);
                var dst = _visualRawLinear.AsSpan(0, channels);
                if (lighting.SpatialScenes && config.SpatialCoords.Length >= channels)
                {
                    var angleRadians = (float)(lighting.SceneDirectionDegrees * (Math.PI / 180.0));
                    scene.RenderSpatial(dst, config.SpatialCoords.AsSpan(0, channels), sceneTime, angleRadians);
                }
                else
                {
                    scene.RenderLinear(dst, sceneTime);
                    if (config.Leaders is { } leaders && channels > 1)
                    {
                        AverageGroupedLinear(dst, leaders);
                    }
                }

                ZeroExcludedLinear(config.ExcludedMask, _visualRawLinear, channels);
                var groupLeaders = channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, _lightingColor, ambientAdjust, dt, ShouldSpatialDither(device, channels), groupLeaders);
            }

            ApplyExcludedMask(config.ExcludedMask, _visualOutput, channels);
            MapAndSubmit(config, channels, solidKelvin, solidBrightnessPercent);
            return canParkAfterSubmit && _processor.IsSettled && _repeats >= MaxUnchangedRepeats(device) && NextDelayedFrameDue is null;
        }

        private static bool IsCriticalPulseActive(HardwareMetricSettings settings, double reading) =>
            settings.CriticalPulse && double.IsFinite(reading) && reading >= settings.HighThreshold;

        private static bool TryReadCurrentSnapshot(IHardwareTelemetryProvider telemetry, out HardwareTelemetrySnapshot snapshot)
        {
            try
            {
                snapshot = telemetry.Current;
                return true;
            }
            catch
            {
                snapshot = HardwareTelemetrySnapshot.Unavailable;
                return false;
            }
        }

        private double ResolveTelemetryReading(
            HardwareMetricSettings settings,
            IHardwareTelemetryProvider telemetry,
            TimeProvider timeProvider,
            ILog log,
            LogThrottle? throttle,
            out HardwareTelemetrySnapshot snapshot,
            out bool isHoldingStale,
            out bool readFailed)
        {
            var metric = settings.Metric;
            if (_hasLastTelemetryValue && _lastTelemetryMetric != metric)
            {
                _hasLastTelemetryValue = false;
                _loggedTelemetryFallback = false;
            }

            isHoldingStale = false;
            readFailed = false;
            try
            {
                snapshot = telemetry.Current;
            }
            catch (Exception ex)
            {
                snapshot = HardwareTelemetrySnapshot.Unavailable;
                readFailed = true;
                if (throttle?.ShouldLog("telemetry-ex-" + metric) ?? true)
                {
                    log.Warn(Source, $"Hardware telemetry read failed for {HardwareMetricSettings.GetDisplayName(metric)}: {ex.Message}");
                }
            }

            var nowTs = timeProvider.GetTimestamp();
            if (snapshot.GetValue(metric) is double value && double.IsFinite(value))
            {
                _hasLastTelemetryValue = true;
                _lastTelemetryMetric = metric;
                _lastTelemetryValue = value;
                _lastTelemetryTimestamp = nowTs;
                _loggedTelemetryFallback = false;
                _missingTelemetryMetric = null;
                return value;
            }

            if (_hasLastTelemetryValue && timeProvider.GetElapsedTime(_lastTelemetryTimestamp, nowTs) <= TelemetryHoldDuration)
            {
                isHoldingStale = true;
                return _lastTelemetryValue;
            }

            if (!_hasLastTelemetryValue)
            {
                // Sensors start on demand, so the first reading arrives a little after the lights do. Show the
                // low-threshold colour meanwhile and only report a missing sensor once it has had time to start.
                if (_missingTelemetryMetric != metric)
                {
                    _missingTelemetryMetric = metric;
                    _missingTelemetryTimestamp = nowTs;
                    _loggedTelemetryFallback = false;
                }

                if (timeProvider.GetElapsedTime(_missingTelemetryTimestamp, nowTs) <= TelemetryHoldDuration)
                {
                    isHoldingStale = true;
                    return settings.LowThreshold;
                }
            }

            if (!_loggedTelemetryFallback)
            {
                _loggedTelemetryFallback = true;
                if (throttle?.ShouldLog("telemetry-fallback-" + metric) ?? true)
                {
                    log.Warn(Source, $"Hardware sensor {HardwareMetricSettings.GetDisplayName(metric)} unavailable for more than 5 s; falling back to low-threshold colour.");
                }
            }

            return settings.LowThreshold;
        }

        private bool MatchesStaticAmbientCache(
            SlotConfig config,
            LightingSettings lighting,
            double brightness,
            IHardwareTelemetryProvider? telemetry = null,
            long telemetryVersion = 0)
        {
            if (_lastLightingMode != lighting.Mode ||
                brightness != _lastLightingBrightness ||
                !ReferenceEquals(config, _lastSlotConfig))
            {
                return false;
            }

            if (lighting.Mode == LightingMode.SolidColor)
            {
                return lighting.SolidColor == _lastSolidColor &&
                    lighting.SolidKelvin == _lastSolidKelvin;
            }

            if (lighting.Mode == LightingMode.HardwareMetric)
            {
                return telemetry is not null &&
                    !_lastTelemetryHolding &&
                    !_lastTelemetryCriticalPulse &&
                    !_lastTelemetryReadFailed &&
                    telemetryVersion == _lastTelemetryVersion &&
                    TryReadCurrentSnapshot(telemetry, out var currentSnapshot) &&
                    ReferenceEquals(currentSnapshot, _lastTelemetrySnapshot);
            }

            if (lighting.Mode == LightingMode.SegmentPaint)
            {
                var channels = config.Device.EffectiveSegmentCount;
                if (_lastSegmentPaintCount != channels || _lastSegmentPaintResolved.Length < channels)
                {
                    return false;
                }

                var paint = lighting.SegmentPaint;
                var baseColor = paint?.BaseColor ?? lighting.SolidColor;
                if (baseColor != _lastSegmentPaintBaseColor)
                {
                    return false;
                }

                var map = paint?.SegmentColors;
                for (var i = 0; i < channels; i++)
                {
                    var c = map is not null && map.TryGetValue(i, out var painted) ? painted : baseColor;
                    if (c != _lastSegmentPaintResolved[i])
                    {
                        return false;
                    }
                }

                return true;
            }

            if (lighting.Mode != LightingMode.Gradient ||
                lighting.GradientSpatial != _lastGradientSpatial ||
                (lighting.GradientSpatial && lighting.GradientAngleDegrees != _lastGradientAngleDegrees))
            {
                return false;
            }

            var stops = lighting.GradientStops is { } list
                ? CollectionsMarshal.AsSpan(list)
                : ReadOnlySpan<GradientStop>.Empty;
            var count = Math.Min(stops.Length, LightingSettings.MaxGradientStops);
            if (count != _lastGradientStopCount)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (stops[i] != _lastGradientStops[i])
                {
                    return false;
                }
            }

            return true;
        }

        private void SaveGradientCache(SlotConfig config, LightingSettings lighting, double brightness, ReadOnlySpan<GradientStop> stops)
        {
            _lastLightingMode = LightingMode.Gradient;
            _lastSolidKelvin = null;
            _lastLightingBrightness = brightness;
            _lastGradientSpatial = lighting.GradientSpatial;
            _lastGradientAngleDegrees = lighting.GradientAngleDegrees;
            var count = Math.Min(stops.Length, LightingSettings.MaxGradientStops);
            stops[..count].CopyTo(_lastGradientStops);
            _lastGradientStopCount = count;
            _lastSegmentPaintCount = 0;
            _lastTelemetrySnapshot = null;
            _lastSlotConfig = config;
        }

        private void SaveSegmentPaintCache(SlotConfig config, double brightness, Rgb baseColor, Dictionary<int, Rgb>? segmentColors, int channels)
        {
            _lastLightingMode = LightingMode.SegmentPaint;
            _lastSolidKelvin = null;
            _lastLightingBrightness = brightness;
            _lastGradientStopCount = 0;
            _lastTelemetrySnapshot = null;
            _lastSlotConfig = config;
            _lastSegmentPaintBaseColor = baseColor;
            if (_lastSegmentPaintResolved.Length < channels)
            {
                _lastSegmentPaintResolved = new Rgb[channels];
            }

            for (var i = 0; i < channels; i++)
            {
                _lastSegmentPaintResolved[i] = segmentColors is not null && segmentColors.TryGetValue(i, out var painted)
                    ? painted
                    : baseColor;
            }

            _lastSegmentPaintCount = channels;
        }

        /// <param name="screenAverageLinear">
        /// The whole-screen linear average when the sync mode is <see cref="SyncMode.All"/>: every segment then shows it
        /// and the light's own screen areas are ignored. Null in <see cref="SyncMode.Part"/> mode.
        /// </param>
        /// <param name="staticFrame">Raw hardware-order colours that replace everything else (see <see cref="SetStaticFrame"/>).</param>
        public void Process(SlotConfig config, FrameSampler? frame, RectN content, ColorSettings color, Vector3? screenAverageLinear, double dt, double seconds, TestPattern? test, Rgb[]? staticFrame = null)
        {
            var scene = SceneMetrics.None;
            var zoneClock = ZoneClock.Create(dt, isSceneCut: false);
            Process(config, frame, content, color, screenAverageLinear, dt, seconds, in scene, in zoneClock, test, staticFrame);
        }

        public void Process(
            SlotConfig config,
            FrameSampler? frame,
            RectN content,
            ColorSettings color,
            Vector3? screenAverageLinear,
            double dt,
            double seconds,
            in SceneMetrics scene,
            in ZoneClock zoneClock,
            TestPattern? test,
            Rgb[]? staticFrame = null)
        {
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
                !scene.IsCut &&
                frame.Frame is { } f &&
                ReferenceEquals(f, _lastFrame) &&
                f.Sequence == _lastFrameSequence &&
                content == _lastContent &&
                ReferenceEquals(color, _lastColorSettings) &&
                ReferenceEquals(config, _lastSlotConfig) &&
                !HasActiveAccentChallenge(color.ExtractionMode) &&
                _processor.IsSettled)
            {
                var cachedHardware = config.IsIdentityMapping ? _visualOutput : _hardwareOutput;
                Submit(device, _visualOutput, cachedHardware, config.IsIdentityMapping);
                return;
            }

            var configChanged = !ReferenceEquals(config, _lastSlotConfig);
            if (_wasTest || configChanged || content != _lastContent)
            {
                Array.Clear(_accentLocks);
            }

            _wasTest = false;

            if (screenAverageLinear is Vector3 averageLinear)
            {
                // All mode: every segment shows the screen's average colour; zones and groups do not matter.
                _processor.ProcessUniformLinear(averageLinear, _visualOutput, color, device.ColorAdjust, dt, in scene, ShouldSpatialDither(device, channels));
            }
            else
            {
                var zones = config.Zones;
                if (_zoneLinear.Length != zones.Length)
                {
                    _zoneLinear = new Vector3[zones.Length];
                    _accentLocks = new AccentLock[zones.Length];
                }
                else if (_accentLocks.Length != zones.Length)
                {
                    _accentLocks = new AccentLock[zones.Length];
                }

                var extractionMode = color.ExtractionMode;
                if (extractionMode == ColorExtractionMode.Faithful)
                {
                    for (var i = 0; i < zones.Length; i++)
                    {
                        _zoneLinear[i] = zones[i] is RectN zone
                            ? frame.SumLinear(zone.Within(content), color.ChromaWeight)
                            : Vector3.Zero;
                    }
                }
                else
                {
                    var tune = AccentTuning.ForMode(extractionMode);
                    var prevDir = Vector2.Zero;
                    for (var i = 0; i < zones.Length; i++)
                    {
                        if (zones[i] is RectN zone)
                        {
                            _zoneLinear[i] = frame.SampleZone(
                                zone.Within(content),
                                color.ChromaWeight,
                                tune,
                                in zoneClock,
                                ref _accentLocks[i],
                                prevDir);
                            prevDir = new Vector2(_accentLocks[i].A, _accentLocks[i].B);
                        }
                        else
                        {
                            _zoneLinear[i] = Vector3.Zero;
                            _accentLocks[i] = default;
                            prevDir = Vector2.Zero;
                        }
                    }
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

                    if (color.SpatialBlend > 0f && channels > 1 && config.BlendRuns.Length > 0)
                    {
                        foreach (var run in config.BlendRuns)
                        {
                            if (run.WrappedIndices is { Length: >= 2 } wrapped)
                            {
                                ColorProcessor.SpatialBlendWrapped(_visualRawLinear, wrapped, color.SpatialBlend);
                            }
                            else
                            {
                                ColorProcessor.SpatialBlend(_visualRawLinear, run.Start, run.Count, color.SpatialBlend, run.ClosedLoop);
                            }
                        }
                    }

                    if (config.Leaders is { } leaders && channels > 1)
                    {
                        AverageGroupedLinear(_visualRawLinear.AsSpan(0, channels), leaders, config.Zones);
                    }
                }
                ZeroExcludedLinear(config.ExcludedMask, _visualRawLinear, channels);
                var groupLeaders = channels > 1 ? config.Leaders.AsSpan() : default;
                _processor.ProcessLinear(_visualRawLinear, _visualOutput, color, device.ColorAdjust, dt, in scene, ShouldSpatialDither(device, channels), groupLeaders);
            }

            ApplyExcludedMask(config.ExcludedMask, _visualOutput, channels);

            _lastFrame = frame.Frame;
            _lastFrameSequence = frame.Frame?.Sequence ?? -1;
            _lastContent = content;
            _lastColorSettings = color;
            _lastSlotConfig = config;

            MapAndSubmit(config, channels);
        }

        private static void AverageGroupedLinear(Span<Vector3> linear, ReadOnlySpan<int> leaders, ReadOnlySpan<RectN?> zones = default)
        {
            var limit = Math.Min(leaders.Length, linear.Length);
            if (limit <= 1)
            {
                return;
            }

            var filterZones = !zones.IsEmpty;

            // Grouped segments act as one: each takes the average light of all of its group's areas together.
            Span<int> counts = limit <= 64 ? stackalloc int[limit] : new int[limit];
            for (var i = 0; i < limit; i++)
            {
                if (filterZones && (i >= zones.Length || zones[i] is null))
                {
                    continue;
                }

                var leader = leaders[i];
                if ((uint)leader < (uint)limit)
                {
                    if (counts[leader] == 0)
                    {
                        linear[leader] = linear[i];
                    }
                    else
                    {
                        linear[leader] += linear[i];
                    }

                    counts[leader]++;
                }
            }

            for (var i = 0; i < limit; i++)
            {
                if (leaders[i] == i)
                {
                    if (counts[i] > 1)
                    {
                        linear[i] /= counts[i];
                    }
                    else if (filterZones && counts[i] == 0)
                    {
                        linear[i] = Vector3.Zero;
                    }
                }
            }

            for (var i = 0; i < limit; i++)
            {
                var leader = leaders[i];
                if (leader != i && (uint)leader < (uint)limit)
                {
                    linear[i] = linear[leader];
                }
            }
        }

        private void ClearLightingCache()
        {
            _lastLightingMode = null;
            _lastSolidKelvin = null;
            _lastGradientStopCount = 0;
            _lastSegmentPaintCount = 0;
            _lastTelemetrySnapshot = null;
            _lastTelemetryVersion = 0;
            _lastTelemetryHolding = false;
            _lastTelemetryCriticalPulse = false;
            _lastTelemetryReadFailed = false;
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
            Array.Clear(_accentLocks);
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

                Submit(config.Device, _visualOutput, config.IsIdentityMapping ? _visualOutput : _hardwareOutput, config.IsIdentityMapping, holdBack: false);
                return true;
            }

            if (test is TestPattern pattern)
            {
                _wasTest = true;
                _lastFrame = null;
                _lastFrameSequence = -1;
                ClearLightingCache();
                TestPatterns.Fill(pattern, _visualOutput, seconds);
                MapAndSubmit(config, channels, holdBack: false);
                return true;
            }

            return false;
        }

        private static bool ShouldSpatialDither(DeviceConfig device, int channels) =>
            device.Transport == TransportKind.Lan &&
            device.LanMode == LanStreamMode.Razer &&
            channels >= 16;

        private static void ZeroExcludedLinear(bool[]? excludedMask, Vector3[] linear, int channels)
        {
            if (excludedMask is null)
            {
                return;
            }

            var limit = Math.Min(channels, Math.Min(excludedMask.Length, linear.Length));
            for (var i = 0; i < limit; i++)
            {
                if (excludedMask[i])
                {
                    linear[i] = Vector3.Zero;
                }
            }
        }

        private static void ApplyExcludedMask(bool[]? excludedMask, Rgb[] visualOutput, int channels)
        {
            if (excludedMask is null)
            {
                return;
            }

            var limit = Math.Min(channels, Math.Min(excludedMask.Length, visualOutput.Length));
            for (var i = 0; i < limit; i++)
            {
                if (excludedMask[i])
                {
                    visualOutput[i] = Rgb.Black;
                }
            }
        }

        private void MapAndSubmit(SlotConfig config, int channels, int kelvin = 0, int brightnessPercent = 0, bool holdBack = true)
        {
            var hardware = MapToHardware(config, _visualOutput, _hardwareOutput, channels);
            Submit(config.Device, _visualOutput, hardware, config.IsIdentityMapping, kelvin, brightnessPercent, holdBack);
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

        /// <param name="holdBack">False for test patterns and picked segments, which answer a click and skip the light's sync delay.</param>
        private void Submit(DeviceConfig device, Rgb[] visual, Rgb[] hardware, bool isIdentity, int kelvin = 0, int brightnessPercent = 0, bool holdBack = true)
        {
            var hardwareSame = hardware.AsSpan().SequenceEqual(_submittedHardware) &&
                kelvin == _submittedKelvin &&
                brightnessPercent == _submittedBrightnessPercent;
            var visualSame = isIdentity
                ? _submittedIsIdentity && hardwareSame
                : !_submittedIsIdentity && visual.AsSpan().SequenceEqual(_submittedVisual);

            if (!hardwareSame || !visualSame)
            {
                if (!hardwareSame)
                {
                    if (_submittedHardware.Length != hardware.Length)
                    {
                        _submittedHardware = new Rgb[hardware.Length];
                    }

                    hardware.AsSpan().CopyTo(_submittedHardware);
                    _submittedKelvin = kelvin;
                    _submittedBrightnessPercent = brightnessPercent;
                }

                if (!isIdentity)
                {
                    if (_submittedVisual.Length != visual.Length)
                    {
                        _submittedVisual = new Rgb[visual.Length];
                    }

                    visual.AsSpan().CopyTo(_submittedVisual);
                }

                _submittedIsIdentity = isIdentity;
                _colorVersion++;
            }

            if (hardwareSame)
            {
                if (_repeats >= MaxUnchangedRepeats(device))
                {
                    return;
                }

                _repeats++;
            }
            else
            {
                _repeats = 0;
            }

            if (_delayLine is { } delayLine)
            {
                if (holdBack)
                {
                    delayLine.Enqueue(hardware, kelvin, brightnessPercent, Output);
                    return;
                }

                // Older colours still waiting must not replace these later.
                delayLine.Clear();
            }

            Output.Submit(hardware, kelvin, brightnessPercent);
        }

        public DeviceSnapshot Snapshot(SlotConfig config)
        {
            var state = Output.State;
            var status = Output.Status;
            var fps = Output.FramesPerSecond;
            var pps = Output.PacketsPerSecond;

            if (_colorVersion != _lastSnapshotVersion)
            {
                // Immutable arrays cloned only on snapshot publication so UI threads never observe mutated buffers.
                _snapshotHardware = _submittedHardware.Length == 0 ? [] : (Rgb[])_submittedHardware.Clone();
                _snapshotVisual = _submittedIsIdentity ? _snapshotHardware : (Rgb[])_submittedVisual.Clone();
                _lastSnapshotVersion = _colorVersion;
                _cachedSnapshot = null;
            }

            if (_cachedSnapshot is { } cached &&
                ReferenceEquals(config, _cachedSnapshotConfig) &&
                state == cached.State &&
                string.Equals(status, cached.Status, StringComparison.Ordinal) &&
                fps.Equals(cached.FramesPerSecond) &&
                pps.Equals(cached.PacketsPerSecond))
            {
                return cached;
            }

            var snapshot = new DeviceSnapshot(
                config.Device.Id,
                config.Device.Name,
                config.Zones,
                _snapshotHardware,
                state,
                status,
                fps,
                pps,
                _snapshotVisual);
            _cachedSnapshot = snapshot;
            _cachedSnapshotConfig = config;
            return snapshot;
        }

        internal readonly record struct BlendRun(int Start, int Count, bool ClosedLoop = false, int[]? WrappedIndices = null);

        /// <param name="Leaders">For each segment, the first active segment of its group; null when nothing is grouped.</param>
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
            LightingScene? ActiveScene,
            bool FollowsGlobalLighting,
            bool[]? ExcludedMask,
            BlendRun[] BlendRuns)
        {
            public static SlotConfig For(DeviceConfig device, ColorSettings? color, LightingSettings lighting, LightingScene? activeScene, bool followsGlobalLighting = false)
            {
                var edgeInset = color?.EdgeInset ?? 0.02f;
                var spatialBlend = color?.SpatialBlend ?? 0.25f;
                var overlap = spatialBlend * 0.35;
                var zones = LayoutBuilder.ResolveVisualZones(device, overlap, edgeInset);
                var channels = Math.Max(1, device.EffectiveSegmentCount);
                bool[]? excludedMask = null;
                if (device.ExcludedSegments is { Count: > 0 })
                {
                    foreach (var index in device.ExcludedSegments)
                    {
                        if ((uint)index < (uint)channels)
                        {
                            excludedMask ??= new bool[channels];
                            excludedMask[index] = true;
                        }
                    }
                }

                var leaders = SegmentGroups.Leaders(zones.Length, device.Groups, excludedMask);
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

                var blendRuns = BuildBlendRuns(layout, zones, excludedMask, channels);
                var spatialCoords = BuildDeviceSpatialCoordinates(zones, leaders, channels);
                return new SlotConfig(device, layout, zones, leaders, v2h, isIdentity, edgeInset, spatialBlend, spatialCoords, lighting, activeScene, followsGlobalLighting, excludedMask, blendRuns);
            }

            private static BlendRun[] BuildBlendRuns(DevicePhysicalLayout layout, RectN?[] zones, bool[]? excludedMask, int channels)
            {
                if (channels <= 1)
                {
                    return [];
                }

                bool IsActive(int i) =>
                    (uint)i < (uint)channels &&
                    (excludedMask is null || i >= excludedMask.Length || !excludedMask[i]) &&
                    i < zones.Length &&
                    zones[i] is not null;

                if (layout.Shape == DeviceShapeKind.TvPerimeter)
                {
                    // Treat consecutive perimeter edges as one continuous strip (never split at side PartIndex headers).
                    var slices = new List<(int Start, int Count)>();
                    var subStart = -1;
                    for (var i = 0; i < channels; i++)
                    {
                        if (IsActive(i))
                        {
                            if (subStart < 0)
                            {
                                subStart = i;
                            }
                        }
                        else if (subStart >= 0)
                        {
                            slices.Add((subStart, i - subStart));
                            subStart = -1;
                        }
                    }

                    if (subStart >= 0)
                    {
                        slices.Add((subStart, channels - subStart));
                    }

                    if (slices.Count == 0)
                    {
                        return [];
                    }

                    var isFourSided = layout.PartHeaders.Count >= 4;
                    if (isFourSided && slices.Count == 1 && slices[0].Start == 0 && slices[0].Count == channels)
                    {
                        return [new BlendRun(0, channels, ClosedLoop: true)];
                    }

                    if (isFourSided && slices.Count >= 2 && slices[0].Start == 0 && slices[^1].Start + slices[^1].Count == channels)
                    {
                        var last = slices[^1];
                        var first = slices[0];
                        var wrapped = new int[last.Count + first.Count];
                        for (var k = 0; k < last.Count; k++)
                        {
                            wrapped[k] = last.Start + k;
                        }

                        for (var k = 0; k < first.Count; k++)
                        {
                            wrapped[last.Count + k] = first.Start + k;
                        }

                        var runs = new List<BlendRun>(slices.Count - 1)
                        {
                            new(wrapped[0], wrapped.Length, ClosedLoop: false, WrappedIndices: wrapped),
                        };
                        for (var s = 1; s < slices.Count - 1; s++)
                        {
                            if (slices[s].Count >= 2)
                            {
                                runs.Add(new BlendRun(slices[s].Start, slices[s].Count));
                            }
                        }

                        return [.. runs];
                    }

                    List<BlendRun>? openRuns = null;
                    for (var s = 0; s < slices.Count; s++)
                    {
                        if (slices[s].Count >= 2)
                        {
                            openRuns ??= [];
                            openRuns.Add(new BlendRun(slices[s].Start, slices[s].Count));
                        }
                    }

                    return openRuns is { Count: > 0 } ? [.. openRuns] : [];
                }

                // DualLightBars, Custom, LedStrip, TableLamp, and SegmentRegions-only devices:
                // partition active contiguous segments by physical PartIndex so separate bars/parts never cross-bleed.
                Span<int> partByIndex = channels <= 256 ? stackalloc int[channels] : new int[channels];
                partByIndex.Clear();
                for (var i = 0; i < layout.Nodes.Count; i++)
                {
                    var node = layout.Nodes[i];
                    if ((uint)node.VisualIndex < (uint)channels)
                    {
                        partByIndex[node.VisualIndex] = node.PartIndex ?? 0;
                    }
                }

                List<BlendRun>? result = null;
                var runStart = -1;
                var runPart = 0;
                for (var i = 0; i < channels; i++)
                {
                    var active = IsActive(i);
                    var part = partByIndex[i];
                    if (active)
                    {
                        if (runStart < 0)
                        {
                            runStart = i;
                            runPart = part;
                        }
                        else if (part != runPart)
                        {
                            if (i - runStart >= 2)
                            {
                                result ??= [];
                                result.Add(new BlendRun(runStart, i - runStart));
                            }

                            runStart = i;
                            runPart = part;
                        }
                    }
                    else if (runStart >= 0)
                    {
                        if (i - runStart >= 2)
                        {
                            result ??= [];
                            result.Add(new BlendRun(runStart, i - runStart));
                        }

                        runStart = -1;
                    }
                }

                if (runStart >= 0 && channels - runStart >= 2)
                {
                    result ??= [];
                    result.Add(new BlendRun(runStart, channels - runStart));
                }

                return result is { Count: > 0 } ? [.. result] : [];
            }
        }
    }
}

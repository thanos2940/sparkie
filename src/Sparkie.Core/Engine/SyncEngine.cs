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
    private readonly LightOutputFactory _factory;
    private readonly ILog _log;
    private readonly IPrecisionTiming? _timing;
    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceSlot> _slots = [];
    private readonly ConcurrentDictionary<string, TestPattern> _tests = new();
    private readonly ConcurrentDictionary<string, Rgb[]> _staticFrames = new();
    private readonly LogThrottle _throttle = new(TimeSpan.FromSeconds(30));
    private readonly RateCounter _captureRate = new();
    private readonly RateCounter _loopRate = new();
    private readonly List<Task> _pendingStops = [];

    // Preview copies handed out with snapshots come back through ReturnPreviewFrame once shown, so a visible preview
    // reuses a few screen-sized buffers instead of allocating one for every snapshot.
    private readonly Stack<byte[]> _previewPool = new();
    private volatile Pipeline? _pipeline;
    private volatile bool _stopRequested;
    private volatile bool _previewFrames = true;
    private Thread? _thread;
    private IDisposable? _timingPeriod;
    private double _processMs;
    private string _captureDescription = string.Empty;
    private string? _captureError;
    private string? _captureNotice;

    /// <param name="timing">Raises timer precision while syncing (Windows); null leaves timers alone.</param>
    public SyncEngine(IScreenCaptureProvider captures, LightOutputFactory factory, ILog log, IPrecisionTiming? timing = null)
    {
        _captures = captures;
        _factory = factory;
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
        set => _previewFrames = value;
    }

    public bool IsRunning => _thread is not null;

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
            if (_thread is not null)
            {
                throw new InvalidOperationException("Sync is already running.");
            }

            _stopRequested = false;
            ApplyLocked(config);
            _thread = new Thread(Loop) { IsBackground = true, Name = "Sparkie sync", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            _timingPeriod = BeginPreciseTiming();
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
                ApplyLocked(config);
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
    }

    /// <summary>
    /// Overrides a light's colours with raw hardware-order colours while syncing, sent as they are (no colour
    /// processing, smoothing or calibration remapping), e.g. to light the segments selected on the Layout page.
    /// Null restores screen colours. Takes precedence over <see cref="SetTestPattern"/>.
    /// </summary>
    public void SetStaticFrame(string deviceId, ReadOnlySpan<Rgb> hardwareColors)
    {
        _staticFrames[deviceId] = hardwareColors.ToArray();
    }

    /// <summary>Gives a light overridden with <see cref="SetStaticFrame"/> back to the screen.</summary>
    public void ClearStaticFrame(string deviceId) => _staticFrames.TryRemove(deviceId, out _);

    public bool HasOutputFor(string deviceId)
    {
        lock (_gate)
        {
            return _slots.ContainsKey(deviceId);
        }
    }

    public async Task StopAsync()
    {
        Thread? thread;
        DeviceSlot[] slots;
        Task[] pending;
        lock (_gate)
        {
            thread = _thread;
            if (thread is null)
            {
                return;
            }

            _stopRequested = true;
            slots = [.. _slots.Values];
            _slots.Clear();
            pending = [.. _pendingStops];
            _pendingStops.Clear();
        }

        await Task.Run(() => thread.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        await Task.WhenAll(slots.Select(s => s.Output.DisposeAsync().AsTask()).Concat(pending)).ConfigureAwait(false);
        lock (_gate)
        {
            _thread = null;
            _pipeline = null;
            _timingPeriod?.Dispose();
            _timingPeriod = null;
        }

        _tests.Clear();
        _staticFrames.Clear();
        _log.Info(Source, "Sync stopped.");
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

        foreach (var (id, slot) in _slots.ToArray())
        {
            if (wanted.TryGetValue(id, out var device) && slot.AcceptsKey(LightOutputFactory.ConnectionKey(device)))
            {
                continue;
            }

            _slots.Remove(id);
            _pendingStops.RemoveAll(t => t.IsCompleted);
            _pendingStops.Add(slot.Output.DisposeAsync().AsTask());
        }

        foreach (var device in wanted.Values)
        {
            if (_slots.TryGetValue(device.Id, out var slot))
            {
                slot.Update(device, config.Color);
                slot.Output.UpdateSettings(device.Clone());
                continue;
            }

            var output = _factory.Create(device.Clone());
            slot = new DeviceSlot(device, output, LightOutputFactory.ConnectionKey(device), config.Color);
            _slots[device.Id] = slot;
            var moving = slot;
            var deviceId = device.Id;
            output.AddressChanged += (_, address) => OnAddressChanged(moving, address);

            // Let a previous connection to the same light close first (Bluetooth allows one at a time).
            var previousStops = _pendingStops.Where(t => !t.IsCompleted).ToArray();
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
        var activeScene = lightingCopy.Mode == LightingMode.Scene ? LightingScenes.Find(lightingCopy.SceneId) : null;
        var ambientDescription = lightingCopy.Mode == LightingMode.SolidColor
            ? "Solid colour"
            : $"Scene · {(activeScene ?? LightingScenes.Find(lightingCopy.SceneId)).Name}";
        _pipeline = new Pipeline(config.Capture.Clone(), config.Color.Clone(), lightingCopy, activeScene, ambientDescription, orderedSlots);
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
        var letterboxEnabled = false;
        var clock = Stopwatch.StartNew();
        var lastLoop = clock.Elapsed;
        var lastSnapshot = TimeSpan.Zero;
        var sceneTime = 0.0;
        TimeSpan? nextTick = null;
        bool? lastScreenSync = null;
        var failures = 0;

        while (!_stopRequested)
        {
            var pipeline = _pipeline;
            if (pipeline is null)
            {
                nextTick = null;
                Thread.Sleep(50);
                continue;
            }

            var isScreenSync = pipeline.Lighting.Mode == LightingMode.ScreenSync;
            if (lastScreenSync != isScreenSync)
            {
                nextTick = null;
                lastScreenSync = isScreenSync;
            }

            var targetFps = isScreenSync
                ? Math.Clamp(pipeline.Capture.TargetFps, 5, 120)
                : ResolveAmbientFps(pipeline.Slots, pipeline.Capture.TargetFps);
            var interval = TimeSpan.FromSeconds(1.0 / targetFps);
            var deadline = AdvanceDeadline(nextTick, clock.Elapsed, interval);
            nextTick = deadline;

            if (!isScreenSync)
            {
                if (capture is not null)
                {
                    capture.Dispose();
                    capture = null;
                    activeSettings = null;
                    last = null;
                    lastLetterboxSeq = -1;
                    content = RectN.Full;
                }

                failures = 0;
                _captureError = null;
                _captureNotice = null;
                _captureDescription = pipeline.AmbientDescription;

                var nowLighting = clock.Elapsed;
                var dtLighting = Math.Min((nowLighting - lastLoop).TotalSeconds, 0.5);
                lastLoop = nowLighting;

                if (pipeline.Lighting.Mode == LightingMode.Scene)
                {
                    sceneTime = AdvanceSceneTime(sceneTime, dtLighting, pipeline.Lighting.SceneSpeed);
                }

                var lightingWorkStart = Stopwatch.GetTimestamp();
                foreach (var slot in pipeline.Slots)
                {
                    TestPattern? test = _tests.TryGetValue(slot.DeviceId, out var p) ? p : null;
                    var staticFrame = _staticFrames.TryGetValue(slot.DeviceId, out var sf) ? sf : null;
                    try
                    {
                        slot.ProcessLighting(pipeline.Lighting, pipeline.ActiveScene, dtLighting, nowLighting.TotalSeconds, sceneTime, test, staticFrame);
                    }
                    catch (Exception ex)
                    {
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
                    PublishSnapshot(pipeline, null, RectN.Full, null);
                }

                var lightingRemaining = deadline - clock.Elapsed;
                if (lightingRemaining > TimeSpan.FromMilliseconds(1))
                {
                    Thread.Sleep(lightingRemaining);
                }

                continue;
            }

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
                    last = null;
                    _captureDescription = capture.Description;
                    _log.Info(Source, $"Capturing: {capture.Description}");
                }

                var frame = capture.CaptureFrame(Math.Max(1, (int)interval.TotalMilliseconds));
                if (frame is not null)
                {
                    last = frame;
                    _captureRate.Add();
                }

                failures = 0;
                _captureError = null;
                _captureDescription = capture.Description;
                _captureNotice = capture.Notice;
            }
            catch (Exception ex)
            {
                capture?.Dispose();
                capture = null;
                failures++;
                _captureError = ex.Message;
                if (_throttle.ShouldLog("capture" + ex.GetType().Name))
                {
                    _log.Warn(Source, "Screen capture failed; retrying", ex);
                }

                PublishSnapshot(pipeline, null, RectN.Full, null);
                SleepWhileRunning(DxgiCapturePolicy.GetCaptureRecreateDelay(failures, ex is IOException));
                nextTick = null;
                continue;
            }

            var now = clock.Elapsed;
            var dt = Math.Min((now - lastLoop).TotalSeconds, 0.5);
            lastLoop = now;

            if (!pipeline.Capture.LetterboxDetection)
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
            if (last is not null)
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
                    slot.Process(last is null ? null : sampler, content, pipeline.Color, allModeLinear, dt, now.TotalSeconds, test, staticFrame);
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
                PublishSnapshot(pipeline, last, content, screenAverage);
            }

            // Backends that return immediately (test patterns, GDI) need pacing; Desktop Duplication already waited.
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

    private void PublishSnapshot(Pipeline pipeline, ScreenFrame? frame, RectN content, Rgb? screenAverage)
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

        // Captures reuse their pixel buffers, so the preview gets its own copy (only while a preview is shown).
        var copy = frame is null || !_previewFrames ? null : CopyForPreview(frame);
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

    internal static int ResolveAmbientFps(IReadOnlyList<DeviceConfig> activeDevices, int fallbackTargetFps)
    {
        if (activeDevices.Count == 0)
        {
            return Math.Clamp(fallbackTargetFps, 5, 120);
        }

        var maxFps = 0;
        for (var i = 0; i < activeDevices.Count; i++)
        {
            maxFps = Math.Max(maxFps, EffectiveMaxFps(activeDevices[i]));
        }

        return Math.Clamp(maxFps, 5, 120);
    }

    private static int ResolveAmbientFps(DeviceSlot[] slots, int fallbackTargetFps)
    {
        if (slots.Length == 0)
        {
            return Math.Clamp(fallbackTargetFps, 5, 120);
        }

        var maxFps = 0;
        for (var i = 0; i < slots.Length; i++)
        {
            maxFps = Math.Max(maxFps, slots[i].EffectiveMaxFps);
        }

        return Math.Clamp(maxFps, 5, 120);
    }

    private static void AssignSpatialCoordinates(DeviceSlot[] slots)
    {
        if (slots.Length == 0)
        {
            return;
        }

        var specs = new (RectN?[] Zones, int[]? Leaders, int Channels)[slots.Length];
        for (var i = 0; i < slots.Length; i++)
        {
            var cfg = slots[i].Config;
            specs[i] = (cfg.Zones, cfg.Leaders, Math.Max(1, cfg.Device.EffectiveSegmentCount));
        }

        var resolved = ResolveSpatialCoordinates(specs);
        for (var i = 0; i < slots.Length; i++)
        {
            slots[i].SetSpatialCoords(resolved[i]);
        }
    }

    internal static Vector2[][] ResolveSpatialCoordinates(IReadOnlyList<(RectN?[] Zones, int[]? Leaders, int Channels)> slots)
    {
        var result = new Vector2[slots.Count][];
        var singlePointBuckets = new Dictionary<(int X, int Y), List<(int SlotIndex, float CenterY)>>();

        for (var s = 0; s < slots.Count; s++)
        {
            var (zones, leaders, rawChannels) = slots[s];
            var channels = Math.Max(1, rawChannels);
            var coords = BuildDeviceSpatialCoordinates(zones, leaders, channels);
            result[s] = coords;

            if (TryGetSinglePointCenter(coords, out var center))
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

        if (leaders is not null)
        {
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
                    if (hasZone[i])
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
        LightingSettings Lighting,
        LightingScene? ActiveScene,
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
        private bool _wasTest;

        private string? _movedKey;

        public DeviceSlot(DeviceConfig device, ILightOutput output, string connectionKey, ColorSettings? color = null)
        {
            Output = output;
            ConnectionKey = connectionKey;
            _config = SlotConfig.For(device, color);
        }

        public ILightOutput Output { get; }

        public string ConnectionKey { get; private set; }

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
        }

        public string DeviceId => _config.Device.Id;

        public string Name => _config.Device.Name;

        public int EffectiveMaxFps => SyncEngine.EffectiveMaxFps(_config.Device);

        public SlotConfig Config => _config;

        public void Update(DeviceConfig device, ColorSettings? color = null) => _config = SlotConfig.For(device, color);

        public void SetSpatialCoords(Vector2[] spatialCoords) => _config = _config with { SpatialCoords = spatialCoords };

        public void ProcessLighting(LightingSettings lighting, LightingScene? activeScene, double dt, double seconds, double sceneSeconds, TestPattern? test, Rgb[]? staticFrame = null)
        {
            var config = _config;
            var device = config.Device;
            var channels = device.EffectiveSegmentCount;
            EnsureChannelBuffers(channels);

            if (TryHandleOverrides(config, channels, seconds, test, staticFrame))
            {
                return;
            }

            _wasTest = false;
            _lastFrame = null;
            _lastFrameSequence = -1;

            if (lighting.Mode == LightingMode.SolidColor)
            {
                var c = lighting.SolidColor;
                var linear = new Vector3(
                    (float)Srgb.ToLinear(c.R),
                    (float)Srgb.ToLinear(c.G),
                    (float)Srgb.ToLinear(c.B));
                _visualRawLinear.AsSpan(0, channels).Fill(linear);
            }
            else
            {
                var scene = activeScene ?? LightingScenes.Find(lighting.SceneId);
                var dst = _visualRawLinear.AsSpan(0, channels);
                if (lighting.SpatialScenes && config.SpatialCoords.Length >= channels)
                {
                    var angleRadians = (float)(lighting.SceneDirectionDegrees * (Math.PI / 180.0));
                    scene.RenderSpatial(dst, config.SpatialCoords.AsSpan(0, channels), sceneSeconds, angleRadians);
                }
                else
                {
                    scene.RenderLinear(dst, sceneSeconds);
                }
            }

            _lightingColor.Brightness = Math.Clamp(lighting.Brightness, LightingSettings.MinBrightness, LightingSettings.MaxBrightness);
            _processor.ProcessLinear(_visualRawLinear, _visualOutput, _lightingColor, device.ColorAdjust, dt, ShouldSpatialDither(device, channels));

            if (lighting.Mode == LightingMode.Scene && lighting.SpatialScenes && config.Leaders is { } groupLeaders && channels > 1)
            {
                for (var i = 0; i < channels && i < groupLeaders.Length; i++)
                {
                    if (groupLeaders[i] != i)
                    {
                        _visualOutput[i] = _visualOutput[groupLeaders[i]];
                    }
                }
            }

            MapAndSubmit(config, channels);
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
                config = SlotConfig.For(config.Device, color) with { SpatialCoords = config.SpatialCoords };
                _config = config;
            }

            var device = config.Device;
            var channels = device.EffectiveSegmentCount;
            EnsureChannelBuffers(channels);

            if (TryHandleOverrides(config, channels, seconds, test, staticFrame))
            {
                return;
            }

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
                _visualRawLinear.AsSpan(0, channels).Fill(averageLinear);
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

                if (config.Leaders is { } leaders && channels > 1)
                {
                    // Grouped segments act as one: each takes the average light of all of its group's areas together.
                    var limit = Math.Min(leaders.Length, _zoneLinear.Length);
                    Span<int> counts = limit <= 64 ? stackalloc int[limit] : new int[limit];
                    for (var i = 0; i < limit; i++)
                    {
                        var leader = leaders[i];
                        if ((uint)leader < (uint)limit)
                        {
                            counts[leader]++;
                            if (leader != i)
                            {
                                _zoneLinear[leader] += _zoneLinear[i];
                            }
                        }
                    }

                    for (var i = 0; i < limit; i++)
                    {
                        if (leaders[i] == i && counts[i] > 1)
                        {
                            _zoneLinear[i] /= counts[i];
                        }
                    }

                    for (var i = 0; i < limit; i++)
                    {
                        var leader = leaders[i];
                        if (leader != i && (uint)leader < (uint)limit)
                        {
                            _zoneLinear[i] = _zoneLinear[leader];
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
                }
            }

            _processor.ProcessLinear(_visualRawLinear, _visualOutput, color, device.ColorAdjust, dt, ShouldSpatialDither(device, channels));
            if (screenAverageLinear is null && config.Leaders is { } groupLeaders && channels > 1)
            {
                // Smoothing keeps state per segment; a newly made group must not show its old differences.
                for (var i = 0; i < channels && i < groupLeaders.Length; i++)
                {
                    if (groupLeaders[i] != i)
                    {
                        _visualOutput[i] = _visualOutput[groupLeaders[i]];
                    }
                }
            }

            _lastFrame = frame.Frame;
            _lastFrameSequence = frame.Frame?.Sequence ?? -1;
            _lastContent = content;
            _lastColorSettings = color;
            _lastSlotConfig = config;

            MapAndSubmit(config, channels);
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
        }

        private bool TryHandleOverrides(SlotConfig config, int channels, double seconds, TestPattern? test, Rgb[]? staticFrame)
        {
            if (staticFrame is not null)
            {
                _wasTest = true;
                _lastFrame = null;
                _lastFrameSequence = -1;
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
            RectN?[] Zones,
            int[]? Leaders,
            int[] VisualToHardware,
            bool IsIdentityMapping,
            float EdgeInset,
            float SpatialBlend,
            Vector2[] SpatialCoords)
        {
            public static SlotConfig For(DeviceConfig device, ColorSettings? color = null)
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
                return new SlotConfig(device, zones, leaders, v2h, isIdentity, edgeInset, spatialBlend, spatialCoords);
            }
        }
    }
}

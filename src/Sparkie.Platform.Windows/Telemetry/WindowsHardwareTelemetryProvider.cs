using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Telemetry;
using Vortice.DXGI;

namespace Sparkie.Platform.Windows.Telemetry;

/// <summary>
/// Zero-driver, standard user-mode Windows hardware telemetry provider.
/// Polls CPU load and GPU engine load via PDH, RAM usage via GlobalMemoryStatusEx,
/// VRAM usage via Vortice.DXGI, and GPU core temperature via dynamically loaded NVIDIA NVML or AMD ADL.
/// Publishes immutable snapshots on a dedicated background timer without blocking <c>SyncEngine</c>.
/// </summary>
public sealed unsafe class WindowsHardwareTelemetryProvider : IHardwareTelemetryProvider
{
    private const string Source = "Telemetry";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);

    private readonly ILog _log;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _nativeGate = new();
    private readonly Timer _timer;
    private readonly long[] _lastValidTimestamps = new long[5];

    private HardwareTelemetrySnapshot _current = HardwareTelemetrySnapshot.Unavailable;
    private long _probeTimestamp;
    private int _polling;
    private volatile bool _disposed;

    // PDH handles (CPU & GPU engine load)
    private nint _pdhQuery;
    private nint _cpuCounter;
    private nint _gpuCounter;
    private byte[]? _gpuArrayBuffer;

    // DXGI VRAM handle
    private IDXGIAdapter3? _vramAdapter;

    // Dynamic GPU temperature backends (NVIDIA NVML or AMD ADL)
    private NvmlBackend? _nvml;
    private AdlBackend? _adl;

    private volatile bool _cpuSupported;
    private volatile bool _gpuLoadSupported;
    private volatile bool _vramSupported;
    private volatile bool _gpuTempSupported;
    private string? _gpuTempSource;

    public WindowsHardwareTelemetryProvider(ILog log, TimeProvider? timeProvider = null)
    {
        _log = log;
        _timeProvider = timeProvider ?? TimeProvider.System;
        InitializeSensors();
        _timer = new Timer(OnTimerTick, null, TimeSpan.Zero, PollInterval);
    }

    public HardwareTelemetrySnapshot Current => Volatile.Read(ref _current);

    public event Action<HardwareTelemetrySnapshot>? Updated;

    public bool IsMetricSupported(HardwareMetricKind metric) =>
        metric switch
        {
            HardwareMetricKind.GpuTemperature => _gpuTempSupported,
            HardwareMetricKind.GpuLoad => _gpuLoadSupported,
            HardwareMetricKind.CpuLoad => _cpuSupported,
            HardwareMetricKind.VramUsage => _vramSupported,
            HardwareMetricKind.RamUsage => true,
            _ => false,
        };

    public HardwareMetricHealth GetMetricHealth(HardwareMetricKind metric)
    {
        if (!IsMetricSupported(metric))
        {
            return HardwareMetricHealth.Unavailable;
        }

        if (Current.HasValidValue(metric))
        {
            return HardwareMetricHealth.Live;
        }

        var idx = (int)metric;
        var lastValid = (uint)idx < (uint)_lastValidTimestamps.Length
            ? Volatile.Read(ref _lastValidTimestamps[idx])
            : 0;
        var baseline = lastValid != 0 ? lastValid : Volatile.Read(ref _probeTimestamp);
        if (baseline == 0)
        {
            return HardwareMetricHealth.WarmingUp;
        }

        var elapsed = _timeProvider.GetElapsedTime(baseline, _timeProvider.GetTimestamp());
        return elapsed > HardwareTelemetrySnapshot.StallThreshold
            ? HardwareMetricHealth.Stalled
            : HardwareMetricHealth.WarmingUp;
    }

    public string? GetUnavailableReason(HardwareMetricKind metric)
    {
        if (IsMetricSupported(metric))
        {
            return null;
        }

        return metric switch
        {
            HardwareMetricKind.GpuTemperature => "GPU temperature requires a supported NVIDIA or AMD graphics driver.",
            HardwareMetricKind.GpuLoad => "GPU load sensors aren't available on this device.",
            HardwareMetricKind.VramUsage => "Video memory monitoring isn't available on this graphics adapter.",
            HardwareMetricKind.CpuLoad => "CPU load sensors aren't available on this device.",
            _ => "This sensor isn't available on this device.",
        };
    }

    public void Reprobe()
    {
        if (_disposed)
        {
            return;
        }

        _log.Info(Source, "Re-probing Windows hardware telemetry sensors.");
        HardwareTelemetrySnapshot? snapshot = null;
        lock (_nativeGate)
        {
            if (_disposed)
            {
                return;
            }

            CleanupSensorsLocked();
            InitializeSensorsLocked();
            snapshot = ReadSnapshotLocked();
        }

        if (snapshot is not null)
        {
            PublishSnapshot(snapshot);
        }
    }

    private void InitializeSensors()
    {
        lock (_nativeGate)
        {
            InitializeSensorsLocked();
        }
    }

    private void InitializeSensorsLocked()
    {
        ResetHealthTimestamps();
        InitializePdh();
        InitializeDxgiVram();
        InitializeGpuTemperature();
    }

    private void ResetHealthTimestamps()
    {
        Volatile.Write(ref _probeTimestamp, _timeProvider.GetTimestamp());
        for (var i = 0; i < _lastValidTimestamps.Length; i++)
        {
            Volatile.Write(ref _lastValidTimestamps[i], 0);
        }
    }

    private void InitializePdh()
    {
        try
        {
            if (PdhOpenQueryW(null, 0, out _pdhQuery) != 0 || _pdhQuery == 0)
            {
                _pdhQuery = 0;
                return;
            }

            if (PdhAddEnglishCounterW(_pdhQuery, @"\Processor Information(_Total)\% Processor Utility", 0, out _cpuCounter) == 0
                || PdhAddEnglishCounterW(_pdhQuery, @"\Processor(_Total)\% Processor Time", 0, out _cpuCounter) == 0)
            {
                _cpuSupported = true;
            }

            if (PdhAddEnglishCounterW(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage", 0, out _gpuCounter) == 0)
            {
                _gpuLoadSupported = true;
            }

            // Prime PDH rate counters so the first timer tick has valid deltas.
            _ = PdhCollectQueryData(_pdhQuery);
        }
        catch (Exception ex)
        {
            _log.Warn(Source, $"PDH telemetry initialization failed: {ex.Message}");
            CleanupPdh();
        }
    }

    private void InitializeDxgiVram()
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
            IDXGIAdapter3? bestAdapter = null;
            ulong bestDedicatedVram = 0;

            for (uint i = 0; ; i++)
            {
                if (!factory.EnumAdapters1(i, out var adapter1).Success || adapter1 is null)
                {
                    adapter1?.Dispose();
                    break;
                }

                using (adapter1)
                {
                    var desc = adapter1.Description1;
                    if ((desc.Flags & AdapterFlags.Software) != 0)
                    {
                        continue;
                    }

                    var candidate = adapter1.QueryInterfaceOrNull<IDXGIAdapter3>();
                    if (candidate is null)
                    {
                        continue;
                    }

                    var dedicated = (ulong)desc.DedicatedVideoMemory;
                    if (bestAdapter is null || dedicated > bestDedicatedVram)
                    {
                        bestAdapter?.Dispose();
                        bestAdapter = candidate;
                        bestDedicatedVram = dedicated;
                    }
                    else
                    {
                        candidate.Dispose();
                    }
                }
            }

            _vramAdapter = bestAdapter;
            _vramSupported = _vramAdapter is not null;
        }
        catch (Exception ex)
        {
            _log.Warn(Source, $"DXGI VRAM telemetry initialization failed: {ex.Message}");
            _vramAdapter?.Dispose();
            _vramAdapter = null;
            _vramSupported = false;
        }
    }

    private void InitializeGpuTemperature()
    {
        _nvml = NvmlBackend.TryCreate(_log);
        if (_nvml is not null)
        {
            _gpuTempSupported = true;
            _gpuTempSource = "NVIDIA NVML";
            return;
        }

        _adl = AdlBackend.TryCreate(_log);
        if (_adl is not null)
        {
            _gpuTempSupported = true;
            _gpuTempSource = "AMD ADL";
            return;
        }

        _gpuTempSupported = false;
        _gpuTempSource = null;
        _log.Info(Source, "GPU temperature unavailable: neither NVIDIA nvml.dll nor AMD atiadlxx.dll was found.");
    }

    private void OnTimerTick(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }

        try
        {
            HardwareTelemetrySnapshot snapshot;
            lock (_nativeGate)
            {
                if (_disposed)
                {
                    return;
                }

                snapshot = ReadSnapshotLocked();
            }

            PublishSnapshot(snapshot);
        }
        catch (Exception ex)
        {
            _log.Warn(Source, $"Hardware telemetry poll failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    private HardwareTelemetrySnapshot ReadSnapshotLocked()
    {
        var (cpuLoad, gpuLoad) = ReadPdhMetrics();
        var ramUsage = ReadRamUsage();
        var vramUsage = ReadVramUsage();
        var gpuTemp = ReadGpuTemperature();

        return new HardwareTelemetrySnapshot(
            GpuTemperatureC: gpuTemp,
            GpuLoadPercent: gpuLoad,
            CpuLoadPercent: cpuLoad,
            VramUsagePercent: vramUsage,
            RamUsagePercent: ramUsage,
            TimestampUtc: _timeProvider.GetUtcNow(),
            GpuTemperatureSource: _gpuTempSource);
    }

    private void PublishSnapshot(HardwareTelemetrySnapshot snapshot)
    {
        var nowTs = _timeProvider.GetTimestamp();
        if (snapshot.HasValidValue(HardwareMetricKind.GpuTemperature))
        {
            Volatile.Write(ref _lastValidTimestamps[(int)HardwareMetricKind.GpuTemperature], nowTs);
        }

        if (snapshot.HasValidValue(HardwareMetricKind.GpuLoad))
        {
            Volatile.Write(ref _lastValidTimestamps[(int)HardwareMetricKind.GpuLoad], nowTs);
        }

        if (snapshot.HasValidValue(HardwareMetricKind.CpuLoad))
        {
            Volatile.Write(ref _lastValidTimestamps[(int)HardwareMetricKind.CpuLoad], nowTs);
        }

        if (snapshot.HasValidValue(HardwareMetricKind.VramUsage))
        {
            Volatile.Write(ref _lastValidTimestamps[(int)HardwareMetricKind.VramUsage], nowTs);
        }

        if (snapshot.HasValidValue(HardwareMetricKind.RamUsage))
        {
            Volatile.Write(ref _lastValidTimestamps[(int)HardwareMetricKind.RamUsage], nowTs);
        }

        Volatile.Write(ref _current, snapshot);
        Updated?.Invoke(snapshot);
    }

    private (double? CpuLoad, double? GpuLoad) ReadPdhMetrics()
    {
        if (_pdhQuery == 0)
        {
            return (null, null);
        }

        if (PdhCollectQueryData(_pdhQuery) != 0)
        {
            return (null, null);
        }

        double? cpu = null;
        if (_cpuCounter != 0 &&
            PdhGetFormattedCounterValue(_cpuCounter, PdhFmtDouble, out _, out var cpuVal) == 0 &&
            cpuVal.CStatus == 0 &&
            double.IsFinite(cpuVal.DoubleValue))
        {
            cpu = Math.Clamp(cpuVal.DoubleValue, 0.0, 100.0);
        }

        double? gpu = null;
        if (_gpuCounter != 0)
        {
            gpu = ReadGpuEngineUtilization();
        }

        return (cpu, gpu);
    }

    private double? ReadGpuEngineUtilization()
    {
        uint bufferSize = 0;
        uint itemCount = 0;
        var status = PdhGetFormattedCounterArrayW(_gpuCounter, PdhFmtDouble, ref bufferSize, ref itemCount, nint.Zero);
        if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
        {
            return null;
        }

        if (_gpuArrayBuffer is null || _gpuArrayBuffer.Length < bufferSize)
        {
            _gpuArrayBuffer = new byte[bufferSize];
        }

        fixed (byte* ptr = _gpuArrayBuffer)
        {
            var size = (uint)_gpuArrayBuffer.Length;
            status = PdhGetFormattedCounterArrayW(_gpuCounter, PdhFmtDouble, ref size, ref itemCount, (nint)ptr);
            if (status != 0)
            {
                return null;
            }

            var items = (PdhFmtCounterValueItem*)ptr;
            var total = 0.0;
            var anyValid = false;
            for (var i = 0; i < itemCount; i++)
            {
                if (items[i].FmtValue.CStatus == 0 && double.IsFinite(items[i].FmtValue.DoubleValue))
                {
                    total += Math.Max(0.0, items[i].FmtValue.DoubleValue);
                    anyValid = true;
                }
            }

            return anyValid ? Math.Clamp(total, 0.0, 100.0) : null;
        }
    }

    private static double? ReadRamUsage()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return null;
        }

        if (status.TotalPhys > 0)
        {
            var used = status.TotalPhys >= status.AvailPhys ? status.TotalPhys - status.AvailPhys : 0UL;
            return Math.Clamp(used * 100.0 / status.TotalPhys, 0.0, 100.0);
        }

        return Math.Clamp((double)status.MemoryLoad, 0.0, 100.0);
    }

    private double? ReadVramUsage()
    {
        if (_vramAdapter is null)
        {
            return null;
        }

        try
        {
            var info = _vramAdapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            if (info.Budget == 0)
            {
                return null;
            }

            return Math.Clamp(info.CurrentUsage * 100.0 / info.Budget, 0.0, 100.0);
        }
        catch
        {
            return null;
        }
    }

    private double? ReadGpuTemperature()
    {
        if (_nvml is not null)
        {
            return _nvml.ReadTemperatureC();
        }

        if (_adl is not null)
        {
            return _adl.ReadTemperatureC();
        }

        return null;
    }

    private void CleanupPdh()
    {
        if (_pdhQuery != 0)
        {
            _ = PdhCloseQuery(_pdhQuery);
            _pdhQuery = 0;
        }

        _cpuCounter = 0;
        _gpuCounter = 0;
        _cpuSupported = false;
        _gpuLoadSupported = false;
    }

    private void CleanupSensorsLocked()
    {
        CleanupPdh();
        _vramAdapter?.Dispose();
        _vramAdapter = null;
        _vramSupported = false;
        _nvml?.Dispose();
        _nvml = null;
        _adl?.Dispose();
        _adl = null;
        _gpuTempSupported = false;
        _gpuTempSource = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Dispose();

        lock (_nativeGate)
        {
            CleanupSensorsLocked();
        }
    }

    // --- Win32 PDH & GlobalMemoryStatusEx P/Invoke ---

    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)]
        public uint CStatus;

        [FieldOffset(8)]
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public nint Name;
        public PdhFmtCounterValue FmtValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, nuint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nuint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(nint hCounter, uint dwFormat, out uint lpdwType, out PdhFmtCounterValue pValue);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(nint hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, nint itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint hQuery);

    // --- Dynamic NVIDIA NVML Backend (nvml.dll) ---

    private sealed class NvmlBackend : IDisposable
    {
        private const uint NvmlTemperatureGpu = 0;

        private nint _library;
        private nint _device;
        private delegate* unmanaged[Cdecl]<int> _shutdown;
        private delegate* unmanaged[Cdecl]<nint, uint, uint*, int> _getTemperature;
        private bool _initialized;

        private NvmlBackend(
            nint library,
            nint device,
            delegate* unmanaged[Cdecl]<int> shutdown,
            delegate* unmanaged[Cdecl]<nint, uint, uint*, int> getTemperature)
        {
            _library = library;
            _device = device;
            _shutdown = shutdown;
            _getTemperature = getTemperature;
            _initialized = true;
        }

        public static NvmlBackend? TryCreate(ILog log)
        {
            if (!TryLoadNvml(out var lib))
            {
                return null;
            }

            try
            {
                var initPtr = TryExport(lib, "nvmlInit_v2", "nvmlInit");
                var getHandlePtr = TryExport(lib, "nvmlDeviceGetHandleByIndex_v2", "nvmlDeviceGetHandleByIndex");
                var getTempPtr = TryExport(lib, "nvmlDeviceGetTemperature");
                var shutdownPtr = TryExport(lib, "nvmlShutdown");

                if (initPtr == 0 || getHandlePtr == 0 || getTempPtr == 0 || shutdownPtr == 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var init = (delegate* unmanaged[Cdecl]<int>)initPtr;
                var getHandle = (delegate* unmanaged[Cdecl]<uint, nint*, int>)getHandlePtr;
                var getTemp = (delegate* unmanaged[Cdecl]<nint, uint, uint*, int>)getTempPtr;
                var shutdown = (delegate* unmanaged[Cdecl]<int>)shutdownPtr;

                if (init() != 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                nint device = 0;
                if (getHandle(0, &device) != 0 || device == 0)
                {
                    _ = shutdown();
                    NativeLibrary.Free(lib);
                    return null;
                }

                log.Info(Source, "NVIDIA NVML GPU temperature sensor initialized.");
                return new NvmlBackend(lib, device, shutdown, getTemp);
            }
            catch (Exception ex)
            {
                log.Warn(Source, $"NVIDIA NVML initialization failed: {ex.Message}");
                NativeLibrary.Free(lib);
                return null;
            }
        }

        public double? ReadTemperatureC()
        {
            if (!_initialized || _device == 0)
            {
                return null;
            }

            uint temp = 0;
            return _getTemperature(_device, NvmlTemperatureGpu, &temp) == 0 ? temp : null;
        }

        public void Dispose()
        {
            if (_initialized)
            {
                _initialized = false;
                try
                {
                    _ = _shutdown();
                }
                catch
                {
                }
            }

            if (_library != 0)
            {
                NativeLibrary.Free(_library);
                _library = 0;
            }
        }

        private static bool TryLoadNvml(out nint handle)
        {
            if (NativeLibrary.TryLoad("nvml.dll", out handle))
            {
                return true;
            }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                var nvsmiPath = Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", "nvml.dll");
                if (File.Exists(nvsmiPath) && NativeLibrary.TryLoad(nvsmiPath, out handle))
                {
                    return true;
                }
            }

            handle = 0;
            return false;
        }

        private static nint TryExport(nint lib, params string[] names)
        {
            foreach (var name in names)
            {
                if (NativeLibrary.TryGetExport(lib, name, out var address))
                {
                    return address;
                }
            }

            return 0;
        }
    }

    // --- Dynamic AMD ADL2 Backend (atiadlxx.dll) ---

    private sealed class AdlBackend : IDisposable
    {
        private const int AdlOk = 0;
        private const int OverdriveNTemperatureEdge = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlTemperature
        {
            public int Size;
            public int Temperature;
        }

        private nint _library;
        private nint _context;
        private int _adapterIndex;
        private delegate* unmanaged[Cdecl]<nint, int> _destroy;
        private delegate* unmanaged[Cdecl]<nint, int, int, int*, int> _overdriveNTemp;
        private delegate* unmanaged[Cdecl]<nint, int, int, AdlTemperature*, int> _overdrive5Temp;

        private AdlBackend(
            nint library,
            nint context,
            int adapterIndex,
            delegate* unmanaged[Cdecl]<nint, int> destroy,
            delegate* unmanaged[Cdecl]<nint, int, int, int*, int> overdriveNTemp,
            delegate* unmanaged[Cdecl]<nint, int, int, AdlTemperature*, int> overdrive5Temp)
        {
            _library = library;
            _context = context;
            _adapterIndex = adapterIndex;
            _destroy = destroy;
            _overdriveNTemp = overdriveNTemp;
            _overdrive5Temp = overdrive5Temp;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static nint AdlMainMemoryAlloc(int size) => (nint)NativeMemory.Alloc((nuint)Math.Max(1, size));

        public static AdlBackend? TryCreate(ILog log)
        {
            if (!NativeLibrary.TryLoad("atiadlxx.dll", out var lib))
            {
                return null;
            }

            try
            {
                if (!NativeLibrary.TryGetExport(lib, "ADL2_Main_Control_Create", out var createPtr)
                    || !NativeLibrary.TryGetExport(lib, "ADL2_Main_Control_Destroy", out var destroyPtr)
                    || !NativeLibrary.TryGetExport(lib, "ADL2_Adapter_NumberOfAdapters_Get", out var countPtr))
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                NativeLibrary.TryGetExport(lib, "ADL2_OverdriveN_Temperature_Get", out var odNPtr);
                NativeLibrary.TryGetExport(lib, "ADL2_Overdrive5_Temperature_Get", out var od5Ptr);
                if (odNPtr == 0 && od5Ptr == 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var create = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, nint>, int, nint*, int>)createPtr;
                var destroy = (delegate* unmanaged[Cdecl]<nint, int>)destroyPtr;
                var getCount = (delegate* unmanaged[Cdecl]<nint, int*, int>)countPtr;

                nint context = 0;
                if (create(&AdlMainMemoryAlloc, 1, &context) != AdlOk || context == 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var numAdapters = 0;
                if (getCount(context, &numAdapters) != AdlOk || numAdapters <= 0)
                {
                    _ = destroy(context);
                    NativeLibrary.Free(lib);
                    return null;
                }

                var odN = (delegate* unmanaged[Cdecl]<nint, int, int, int*, int>)odNPtr;
                var od5 = (delegate* unmanaged[Cdecl]<nint, int, int, AdlTemperature*, int>)od5Ptr;

                // Find first adapter that yields a valid temperature reading.
                for (var i = 0; i < numAdapters; i++)
                {
                    if (TryReadTemperatureC(context, i, odN, od5) is not null)
                    {
                        log.Info(Source, $"AMD ADL GPU temperature sensor initialized (adapter {i}).");
                        return new AdlBackend(lib, context, i, destroy, odN, od5);
                    }
                }

                _ = destroy(context);
                NativeLibrary.Free(lib);
                return null;
            }
            catch (Exception ex)
            {
                log.Warn(Source, $"AMD ADL initialization failed: {ex.Message}");
                NativeLibrary.Free(lib);
                return null;
            }
        }

        public double? ReadTemperatureC() =>
            _context == 0 ? null : TryReadTemperatureC(_context, _adapterIndex, _overdriveNTemp, _overdrive5Temp);

        private static double? TryReadTemperatureC(
            nint context,
            int adapterIndex,
            delegate* unmanaged[Cdecl]<nint, int, int, int*, int> overdriveNTemp,
            delegate* unmanaged[Cdecl]<nint, int, int, AdlTemperature*, int> overdrive5Temp)
        {
            if (overdriveNTemp is not null)
            {
                int milliC = 0;
                if (overdriveNTemp(context, adapterIndex, OverdriveNTemperatureEdge, &milliC) == AdlOk && milliC > 0)
                {
                    return milliC / 1000.0;
                }
            }

            if (overdrive5Temp is not null)
            {
                var temp = new AdlTemperature { Size = sizeof(AdlTemperature) };
                if (overdrive5Temp(context, adapterIndex, 0, &temp) == AdlOk && temp.Temperature > 0)
                {
                    return temp.Temperature / 1000.0;
                }
            }

            return null;
        }

        public void Dispose()
        {
            if (_context != 0)
            {
                var ctx = _context;
                _context = 0;
                try
                {
                    _ = _destroy(ctx);
                }
                catch
                {
                }
            }

            if (_library != 0)
            {
                NativeLibrary.Free(_library);
                _library = 0;
            }
        }
    }
}

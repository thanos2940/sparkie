using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Sparkie.Core.Engine;
using Sparkie.Core.Logging;

namespace Sparkie.Platform.Windows;

/// <summary>
/// Precise timers while syncing. Raises the timer resolution to 1 ms (so a 25 ms wait isn't rounded up to
/// 31 ms) and opts the process out of two Windows 11 power-throttling behaviours that otherwise apply to a
/// minimised or covered app: ignoring its timer resolution, and EcoQoS (efficiency cores, lower clocks).
/// OpenRGB fixed uneven effects on Windows 11 the same way. Also raises the process priority one step, so a game that
/// uses every core doesn't make colours wait for their turn. All of it is undone when sync stops.
/// </summary>
public sealed partial class WindowsPrecisionTiming(ILog log) : IPrecisionTiming
{
    private const string Source = "Timing";
    private const uint Resolution = 1;
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingExecutionSpeed = 0x1;
    private const uint PowerThrottlingIgnoreTimerResolution = 0x4;

    private readonly Lock _gate = new();
    private int _periods;
    private bool _resolutionRaised;
    private bool _throttlingChanged;
    private bool _priorityRaised;

    public IDisposable Begin()
    {
        lock (_gate)
        {
            if (_periods++ == 0)
            {
                Raise();
            }
        }

        return new Period(this);
    }

    private void End()
    {
        lock (_gate)
        {
            if (--_periods == 0)
            {
                Restore();
            }
        }
    }

    private void Raise()
    {
        _resolutionRaised = timeBeginPeriod(Resolution) == 0;
        if (!_resolutionRaised)
        {
            log.Debug(Source, "Couldn't raise the timer resolution.");
        }

        // Windows 10 doesn't know the timer-resolution flag, so fall back to opting out of EcoQoS only.
        _throttlingChanged = SetPowerThrottling(PowerThrottlingExecutionSpeed | PowerThrottlingIgnoreTimerResolution)
            || SetPowerThrottling(PowerThrottlingExecutionSpeed);
        if (!_throttlingChanged)
        {
            log.Debug(Source, $"Couldn't opt out of power throttling (error {Marshal.GetLastPInvokeError()}).");
        }

        _priorityRaised = ChangePriority(ProcessPriorityClass.Normal, ProcessPriorityClass.AboveNormal);
        log.Debug(
            Source,
            $"Precise timing on (1 ms timer: {_resolutionRaised}, power throttling off: {_throttlingChanged}, higher priority: {_priorityRaised}).");
    }

    private void Restore()
    {
        if (_priorityRaised)
        {
            ChangePriority(ProcessPriorityClass.AboveNormal, ProcessPriorityClass.Normal);
            _priorityRaised = false;
        }

        if (_throttlingChanged)
        {
            // A zero control mask hands both behaviours back to Windows.
            SetPowerThrottling(0);
            _throttlingChanged = false;
        }

        if (_resolutionRaised)
        {
            var result = timeEndPeriod(Resolution);
            if (result != 0)
            {
                log.Debug(Source, $"Couldn't restore the timer resolution (error {result}).");
            }

            _resolutionRaised = false;
        }
    }

    /// <summary>Changes the process priority. Leaves it alone if it isn't <paramref name="from"/>: someone chose another one, in Task Manager for example.</summary>
    private bool ChangePriority(ProcessPriorityClass from, ProcessPriorityClass to)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            if (process.PriorityClass != from)
            {
                return false;
            }

            process.PriorityClass = to;
            return true;
        }
        catch (Win32Exception ex)
        {
            log.Debug(Source, $"Couldn't change the process priority ({ex.Message}).");
            return false;
        }
    }

    /// <summary>Takes control of the given throttling mechanisms with their state off (StateMask 0), i.e. never throttle.</summary>
    private static bool SetPowerThrottling(uint controlMask)
    {
        var state = new PowerThrottlingState
        {
            Version = PowerThrottlingCurrentVersion,
            ControlMask = controlMask,
            StateMask = 0,
        };

        return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint timeBeginPeriod(uint period);

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint timeEndPeriod(uint period);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState information, uint size);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetCurrentProcess();

    private sealed class Period(WindowsPrecisionTiming owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.End();
            }
        }
    }
}

using System.Runtime.InteropServices;
using Sparkie.Core.Engine;
using Sparkie.Core.Logging;

namespace Sparkie.Platform.Windows;

/// <summary>
/// Precise timers while syncing. Raises the timer resolution to 1 ms (so a 25 ms wait isn't rounded up to
/// 31 ms) and opts the process out of two Windows 11 power-throttling behaviours that otherwise apply to a
/// minimised or covered app: ignoring its timer resolution, and EcoQoS (efficiency cores, lower clocks).
/// OpenRGB fixed uneven effects on Windows 11 the same way. Both are undone when sync stops.
/// </summary>
public sealed partial class WindowsPrecisionTiming(ILog log) : IPrecisionTiming
{
    private const string Source = "Timing";
    private const uint Resolution = 1;
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingExecutionSpeed = 0x1;
    private const uint PowerThrottlingIgnoreTimerResolution = 0x4;

    private readonly object _gate = new();
    private int _periods;
    private bool _resolutionRaised;
    private bool _throttlingChanged;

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

        log.Debug(Source, $"Precise timing on (1 ms timer: {_resolutionRaised}, power throttling off: {_throttlingChanged}).");
    }

    private void Restore()
    {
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

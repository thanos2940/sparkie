namespace Sparkie.Core.Engine;

/// <summary>
/// Asks the operating system for precise timers while sync runs. Windows rounds sleeps and timers up to
/// 15.6 ms by default, and Windows 11 also does so on purpose for minimised or hidden apps, which makes
/// frame and packet pacing uneven.
/// </summary>
public interface IPrecisionTiming
{
    /// <summary>Starts a precise-timing period; dispose the result to end it. Periods may overlap.</summary>
    IDisposable Begin();
}

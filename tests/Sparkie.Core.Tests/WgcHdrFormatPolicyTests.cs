using Sparkie.Core.Capture;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class WgcHdrFormatPolicyTests
{
    [Fact]
    public void SdrToHdrToggle_SwitchesToRgba16Float_AndRequestsSdrWhiteRefresh()
    {
        var policy = new WgcHdrFormatPolicy(
            initialHdrOutput: false,
            supportsFp16MipAutogen: true,
            initialMonitorDeviceName: @"\\.\DISPLAY1");

        Assert.False(policy.IsHdrOutput);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, policy.PixelFormat);

        var transition = policy.ApplyObservedHdr(true);
        Assert.True(transition.HdrStateChanged);
        Assert.True(transition.PixelFormatChanged);
        Assert.True(transition.ShouldResetSdrWhite);
        Assert.True(transition.ShouldRefreshSdrWhite);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, transition.PixelFormat);
        Assert.True(policy.IsHdrOutput);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, policy.PixelFormat);

        // Steady-state HDR frames do not trigger repeated pool recreations.
        var steady = policy.ApplyObservedHdr(true);
        Assert.False(steady.HdrStateChanged);
        Assert.False(steady.PixelFormatChanged);
        Assert.False(steady.ShouldResetSdrWhite);
        Assert.False(steady.ShouldRefreshSdrWhite);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, steady.PixelFormat);
    }

    [Fact]
    public void HdrToSdrToggle_SwitchesToBgra8_AndResetsSdrWhiteWithoutQuery()
    {
        var policy = new WgcHdrFormatPolicy(
            initialHdrOutput: true,
            supportsFp16MipAutogen: true,
            initialMonitorDeviceName: @"\\.\DISPLAY1");

        Assert.True(policy.IsHdrOutput);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, policy.PixelFormat);

        var transition = policy.ApplyObservedHdr(false);
        Assert.True(transition.HdrStateChanged);
        Assert.True(transition.PixelFormatChanged);
        Assert.True(transition.ShouldResetSdrWhite);
        Assert.False(transition.ShouldRefreshSdrWhite);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, transition.PixelFormat);
        Assert.False(policy.IsHdrOutput);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, policy.PixelFormat);
    }

    [Fact]
    public void MixedMonitorWindowMove_DetectsMonitorChange_AndTransitionsFormatOnConfirmedHdrResult()
    {
        var policy = new WgcHdrFormatPolicy(
            initialHdrOutput: false,
            supportsFp16MipAutogen: true,
            initialMonitorDeviceName: @"\\.\DISPLAY1");

        // Same monitor (case-insensitive) and transient null lookup do not trigger refresh.
        Assert.False(policy.TryUpdateMonitor(@"\\.\display1"));
        Assert.False(policy.TryUpdateMonitor(null));
        Assert.False(policy.TryUpdateMonitor("   "));

        // Move window from SDR DISPLAY1 to HDR DISPLAY2.
        Assert.True(policy.TryUpdateMonitor(@"\\.\DISPLAY2"));
        Assert.Equal(@"\\.\DISPLAY2", policy.MonitorDeviceName);

        // While async HDR query is in flight (null), keep current format without flapping.
        var pending = policy.ApplyObservedHdr(null);
        Assert.False(pending.HdrStateChanged);
        Assert.False(pending.PixelFormatChanged);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, policy.PixelFormat);

        // Async query confirms DISPLAY2 is HDR.
        var toHdr = policy.ApplyObservedHdr(true);
        Assert.True(toHdr.HdrStateChanged);
        Assert.True(toHdr.PixelFormatChanged);
        Assert.True(toHdr.ShouldResetSdrWhite);
        Assert.True(toHdr.ShouldRefreshSdrWhite);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, toHdr.PixelFormat);

        // Move window from HDR DISPLAY2 to another HDR monitor DISPLAY3.
        Assert.True(policy.TryUpdateMonitor(@"\\.\DISPLAY3"));
        Assert.Equal(@"\\.\DISPLAY3", policy.MonitorDeviceName);
        var stayHdr = policy.ApplyObservedHdr(true);
        Assert.False(stayHdr.HdrStateChanged);
        Assert.False(stayHdr.PixelFormatChanged);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, policy.PixelFormat);

        // Move window back to SDR DISPLAY1.
        Assert.True(policy.TryUpdateMonitor(@"\\.\DISPLAY1"));
        var toSdr = policy.ApplyObservedHdr(false);
        Assert.True(toSdr.HdrStateChanged);
        Assert.True(toSdr.PixelFormatChanged);
        Assert.True(toSdr.ShouldResetSdrWhite);
        Assert.False(toSdr.ShouldRefreshSdrWhite);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, toSdr.PixelFormat);
    }

    [Fact]
    public void Fp16UnsupportedGpu_KeepsBgra8AcrossHdrToggles_WithoutRecreationLoops()
    {
        var policy = new WgcHdrFormatPolicy(
            initialHdrOutput: false,
            supportsFp16MipAutogen: false,
            initialMonitorDeviceName: @"\\.\DISPLAY1");

        Assert.Equal(WgcCapturePixelFormat.Bgra8, policy.PixelFormat);

        var enableHdr = policy.ApplyObservedHdr(true);
        Assert.True(enableHdr.HdrStateChanged);
        Assert.False(enableHdr.PixelFormatChanged);
        Assert.False(enableHdr.ShouldRefreshSdrWhite);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, enableHdr.PixelFormat);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, policy.PixelFormat);

        // Subsequent HDR polls must be no-ops.
        for (var i = 0; i < 5; i++)
        {
            var steady = policy.ApplyObservedHdr(true);
            Assert.False(steady.HdrStateChanged);
            Assert.False(steady.PixelFormatChanged);
            Assert.Equal(WgcCapturePixelFormat.Bgra8, steady.PixelFormat);
        }

        // Disabling HDR keeps Bgra8 with no pool recreation.
        var disableHdr = policy.ApplyObservedHdr(false);
        Assert.True(disableHdr.HdrStateChanged);
        Assert.False(disableHdr.PixelFormatChanged);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, disableHdr.PixelFormat);
    }

    [Fact]
    public void Reset_UpdatesMonitorHdrStateAndPixelFormat()
    {
        var policy = new WgcHdrFormatPolicy(
            initialHdrOutput: false,
            supportsFp16MipAutogen: true,
            initialMonitorDeviceName: null);

        policy.Reset(isHdrOutput: true, monitorDeviceName: @"\\.\DISPLAY2");
        Assert.True(policy.IsHdrOutput);
        Assert.Equal(@"\\.\DISPLAY2", policy.MonitorDeviceName);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, policy.PixelFormat);

        policy.Reset(isHdrOutput: false, monitorDeviceName: @"\\.\DISPLAY1");
        Assert.False(policy.IsHdrOutput);
        Assert.Equal(@"\\.\DISPLAY1", policy.MonitorDeviceName);
        Assert.Equal(WgcCapturePixelFormat.Bgra8, policy.PixelFormat);
    }
}

#if WINDOWS
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;
using Sparkie.Platform.Windows.Capture;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WindowsInteropStructTests
{
    [Fact]
    public void MonitorInfoEx_matches_Win32_MONITORINFOEXW_layout_and_decodes_utf16()
    {
        // MONITORINFOEXW: DWORD cbSize (4) + RECT rcMonitor (16) + RECT rcWork (16) + DWORD dwFlags (4) + WCHAR szDevice[32] (64) = 104
        Assert.Equal(104, Unsafe.SizeOf<NativeMethods.MonitorInfoEx>());
        Assert.Equal(104, Marshal.SizeOf<NativeMethods.MonitorInfoEx>());

        var info = new NativeMethods.MonitorInfoEx();
        WriteUtf16AtOffset(ref info, 40, @"\\.\DISPLAY1", trailingGarbage: "GARBAGE");
        Assert.Equal(@"\\.\DISPLAY1", info.GetDeviceName());

        // Empty string (leading null)
        var empty = new NativeMethods.MonitorInfoEx();
        WriteUtf16AtOffset(ref empty, 40, string.Empty, trailingGarbage: "XYZ");
        Assert.Equal(string.Empty, empty.GetDeviceName());

        // Full 32-char buffer without null terminator
        var full = new NativeMethods.MonitorInfoEx();
        var thirtyTwoChars = new string('A', NativeMethods.MonitorInfoEx.DeviceNameLength);
        WriteUtf16AtOffset(ref full, 40, thirtyTwoChars, trailingGarbage: null);
        Assert.Equal(thirtyTwoChars, full.GetDeviceName());
    }

    [Fact]
    public void SourceDeviceName_matches_Win32_DISPLAYCONFIG_SOURCE_DEVICE_NAME_layout_and_decodes_utf16()
    {
        // DISPLAYCONFIG_SOURCE_DEVICE_NAME: DISPLAYCONFIG_DEVICE_INFO_HEADER (20) + WCHAR viewGdiDeviceName[32] (64) = 84
        Assert.Equal(84, Unsafe.SizeOf<DisplayConfig.SourceDeviceName>());
        Assert.Equal(84, Marshal.SizeOf<DisplayConfig.SourceDeviceName>());

        var source = new DisplayConfig.SourceDeviceName();
        WriteUtf16AtOffset(ref source, 20, @"\\.\DISPLAY2", trailingGarbage: "EXTRA");
        Assert.Equal(@"\\.\DISPLAY2", source.GetViewGdiDeviceName());

        // Empty string (leading null)
        var empty = new DisplayConfig.SourceDeviceName();
        WriteUtf16AtOffset(ref empty, 20, string.Empty, trailingGarbage: "ABC");
        Assert.Equal(string.Empty, empty.GetViewGdiDeviceName());

        // Full 32-char buffer without null terminator
        var full = new DisplayConfig.SourceDeviceName();
        var thirtyTwoChars = new string('B', DisplayConfig.SourceDeviceName.DeviceNameLength);
        WriteUtf16AtOffset(ref full, 20, thirtyTwoChars, trailingGarbage: null);
        Assert.Equal(thirtyTwoChars, full.GetViewGdiDeviceName());
    }

    [Fact]
    public void GdiScreenCapture_declares_finalizer_and_disposes_idempotently()
    {
        var finalizeMethod = typeof(GdiScreenCapture).GetMethod(
            "Finalize",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(finalizeMethod);
        Assert.Equal(typeof(GdiScreenCapture), finalizeMethod.DeclaringType);

        var capture = (GdiScreenCapture)RuntimeHelpers.GetUninitializedObject(typeof(GdiScreenCapture));
        capture.Dispose();
        capture.Dispose();

        Assert.Throws<ObjectDisposedException>(() => capture.CaptureFrame(0));
    }

    [Fact]
    public void DisplayConfig_TryResolveSdrWhiteLevel_continues_across_cloned_targets_on_failure_and_zero()
    {
        var adapter = new DisplayConfig.Luid { LowPart = 1, HighPart = 0 };
        DisplayConfig.PathInfo[] paths =
        [
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 10 },
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 11 },
            new() { SourceAdapter = adapter, SourceId = 2, TargetAdapter = adapter, TargetId = 20 },
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 12 },
        ];

        var queriedTargets = new List<uint>();
        var result = DisplayConfig.TryResolveSdrWhiteLevel(
            @"\\.\DISPLAY1",
            paths,
            tryGetSourceName: (_, sourceId) => sourceId switch
            {
                1 => @"\\.\display1", // Case-insensitive match
                2 => @"\\.\DISPLAY2",
                _ => null,
            },
            tryGetTargetWhiteLevel: (_, targetId) =>
            {
                queriedTargets.Add(targetId);
                return targetId switch
                {
                    10 => null,  // Win32 query failed on first cloned target
                    11 => 0u,    // Zero level on second cloned target
                    12 => 3000u, // 240 nits (3.0x 80 nits) on third cloned target
                    _ => 9999u,
                };
            });

        Assert.Equal(3.0f, result);
        Assert.Equal([10u, 11u, 12u], queriedTargets);
    }

    [Theory]
    [InlineData(100u, 0.5f)]
    [InlineData(500u, 0.5f)]
    [InlineData(1000u, 1.0f)]
    [InlineData(2500u, 2.5f)]
    [InlineData(12500u, 12.5f)]
    [InlineData(20000u, 12.5f)]
    public void DisplayConfig_TryResolveSdrWhiteLevel_clamps_to_supported_range(uint rawLevel, float expected)
    {
        var adapter = new DisplayConfig.Luid { LowPart = 2, HighPart = 0 };
        DisplayConfig.PathInfo[] paths =
        [
            new() { SourceAdapter = adapter, SourceId = 0, TargetAdapter = adapter, TargetId = 1 },
        ];

        var result = DisplayConfig.TryResolveSdrWhiteLevel(
            @"\\.\DISPLAY1",
            paths,
            tryGetSourceName: (_, _) => @"\\.\DISPLAY1",
            tryGetTargetWhiteLevel: (_, _) => rawLevel);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void DisplayConfig_TryResolveSdrWhiteLevel_returns_null_when_all_matching_targets_fail_or_report_zero()
    {
        var adapter = new DisplayConfig.Luid { LowPart = 3, HighPart = 0 };
        DisplayConfig.PathInfo[] paths =
        [
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 10 },
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 11 },
            new() { SourceAdapter = adapter, SourceId = 2, TargetAdapter = adapter, TargetId = 20 },
        ];

        var result = DisplayConfig.TryResolveSdrWhiteLevel(
            @"\\.\DISPLAY1",
            paths,
            tryGetSourceName: (_, sourceId) => sourceId == 1 ? @"\\.\DISPLAY1" : null,
            tryGetTargetWhiteLevel: (_, targetId) => targetId == 10 ? null : 0u);

        Assert.Null(result);
    }

    [Fact]
    public async Task MipDownscaler_keeps_200_nit_default_on_midstream_hdr_switch_until_valid_level_arrives()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var firstQueryStarted = new ManualResetEventSlim(false);
        using var releaseFirstQuery = new ManualResetEventSlim(false);
        var queryCount = 0;
        var completedCount = 0;

        var capture = (D3D11MipDownscaler)RuntimeHelpers.GetUninitializedObject(typeof(D3D11MipDownscaler));
        capture.InitializeSdrWhiteTracking(
            hdrOutput: false,
            querySdrWhiteLevel: () =>
            {
                var call = Interlocked.Increment(ref queryCount);
                try
                {
                    if (call == 1)
                    {
                        firstQueryStarted.Set();
                        releaseFirstQuery.Wait(TimeSpan.FromSeconds(5), ct);
                        return null;
                    }

                    return 1.0f; // 80 nits explicitly configured by user
                }
                finally
                {
                    Interlocked.Increment(ref completedCount);
                }
            },
            timeProvider: time);

        try
        {
            // SDR startup defaults to 200 nits (2.5f) without firing an unneeded DisplayConfig query.
            Assert.Equal(ScRgb.DefaultSdrWhite, capture.SdrWhite);
            Assert.Equal(0, Volatile.Read(ref queryCount));

            // Mid-stream HDR frame triggers the async query and keeps 200 nits while pending.
            capture.RefreshSdrWhite();
            Assert.True(firstQueryStarted.Wait(TimeSpan.FromSeconds(5), ct), "Background SDR white query did not start.");
            Assert.Equal(ScRgb.DefaultSdrWhite, capture.SdrWhite);

            // When the first query returns null, fallback stays at 200 nits.
            releaseFirstQuery.Set();
            await WaitUntilAsync(() => Volatile.Read(ref completedCount) == 1 && !capture.SdrWhiteRefresher!.IsRefreshing, ct);
            capture.RefreshSdrWhite();
            Assert.Equal(ScRgb.DefaultSdrWhite, capture.SdrWhite);

            // Once Windows reports an explicit 80-nit level (1.0f), _sdrWhite updates accordingly.
            time.Advance(TimeSpan.FromSeconds(3));
            capture.RefreshSdrWhite();
            await WaitUntilAsync(() => Volatile.Read(ref completedCount) == 2 && !capture.SdrWhiteRefresher!.IsRefreshing, ct);
            capture.RefreshSdrWhite();
            Assert.Equal(1.0f, capture.SdrWhite);
        }
        finally
        {
            capture.SdrWhiteRefresher?.Dispose();
        }
    }

    [Fact]
    public async Task MipDownscaler_resets_stale_hdr_white_level_when_leaving_hdr_or_monitor_returns_null()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        float? currentMonitorWhite = 6.0f; // 480 nits on HDR monitor A
        var completedCount = 0;

        var downscaler = (D3D11MipDownscaler)RuntimeHelpers.GetUninitializedObject(typeof(D3D11MipDownscaler));
        downscaler.InitializeSdrWhiteTracking(
            hdrOutput: true,
            querySdrWhiteLevel: () =>
            {
                try
                {
                    return currentMonitorWhite;
                }
                finally
                {
                    Interlocked.Increment(ref completedCount);
                }
            },
            timeProvider: time);

        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref completedCount) == 1 && !downscaler.SdrWhiteRefresher!.IsRefreshing, ct);
            Assert.True(downscaler.RefreshSdrWhite());
            Assert.Equal(6.0f, downscaler.SdrWhite);

            // Moving to a monitor whose DisplayConfig.TryGetSdrWhiteLevel returns null must fall back to DefaultSdrWhite.
            currentMonitorWhite = null;
            Assert.True(downscaler.ResetSdrWhite(triggerRefresh: true));
            Assert.Equal(ScRgb.DefaultSdrWhite, downscaler.SdrWhite);

            await WaitUntilAsync(() => Volatile.Read(ref completedCount) == 2 && !downscaler.SdrWhiteRefresher!.IsRefreshing, ct);
            Assert.False(downscaler.RefreshSdrWhite());
            Assert.Equal(ScRgb.DefaultSdrWhite, downscaler.SdrWhite);

            // Setting another HDR level then receiving null on periodic refresh also clears the stale level.
            currentMonitorWhite = 5.0f;
            time.Advance(TimeSpan.FromSeconds(3));
            downscaler.RefreshSdrWhite();
            await WaitUntilAsync(() => Volatile.Read(ref completedCount) == 3 && !downscaler.SdrWhiteRefresher!.IsRefreshing, ct);
            Assert.True(downscaler.RefreshSdrWhite());
            Assert.Equal(5.0f, downscaler.SdrWhite);

            currentMonitorWhite = null;
            time.Advance(TimeSpan.FromSeconds(3));
            downscaler.RefreshSdrWhite();
            await WaitUntilAsync(() => Volatile.Read(ref completedCount) == 4 && !downscaler.SdrWhiteRefresher!.IsRefreshing, ct);
            Assert.True(downscaler.RefreshSdrWhite());
            Assert.Equal(ScRgb.DefaultSdrWhite, downscaler.SdrWhite);
        }
        finally
        {
            downscaler.SdrWhiteRefresher?.Dispose();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for background SDR white refresh.");
            await Task.Delay(5, ct);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond * 100;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private static void WriteUtf16AtOffset<T>(ref T value, int byteOffset, string text, string? trailingGarbage)
        where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));
        var chars = MemoryMarshal.Cast<byte, char>(bytes[byteOffset..]);
        text.AsSpan().CopyTo(chars);
        if (trailingGarbage is not null && text.Length < chars.Length)
        {
            chars[text.Length] = '\0';
            var remaining = chars[(text.Length + 1)..];
            trailingGarbage.AsSpan()[..Math.Min(trailingGarbage.Length, remaining.Length)].CopyTo(remaining);
        }
    }
}
#endif

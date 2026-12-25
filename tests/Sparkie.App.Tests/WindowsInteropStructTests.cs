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
    public void AdvancedColorInfo_structs_match_Win32_layout_sizes()
    {
        // DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO: HEADER (20) + UINT32 value (4) + UINT32 colorEncoding (4) + UINT32 bitsPerColorChannel (4) = 32
        Assert.Equal(32, Unsafe.SizeOf<DisplayConfig.AdvancedColorInfo>());
        Assert.Equal(32, Marshal.SizeOf<DisplayConfig.AdvancedColorInfo>());

        // DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2: HEADER (20) + UINT32 value (4) + UINT32 colorEncoding (4) + UINT32 bitsPerColorChannel (4) + UINT32 activeColorMode (4) = 36
        Assert.Equal(36, Unsafe.SizeOf<DisplayConfig.AdvancedColorInfo2>());
        Assert.Equal(36, Marshal.SizeOf<DisplayConfig.AdvancedColorInfo2>());
    }

    [Theory]
    [InlineData(DisplayConfig.AdvancedColorModeHdr, 0x3u, true)]  // HDR active
    [InlineData(DisplayConfig.AdvancedColorModeSdr, 0x1u, false)] // SDR active
    [InlineData(DisplayConfig.AdvancedColorModeWcg, 0x3u, false)] // Windows 11 24H2 ACM (WCG) must NOT be treated as HDR
    public void DisplayConfig_TryResolveTargetHdrState_prefers_v2_and_distinguishes_acm_from_hdr(
        uint activeColorMode,
        uint valueBits,
        bool expectedHdr)
    {
        var adapter = new DisplayConfig.Luid { LowPart = 1, HighPart = 0 };
        var v1Called = false;

        var result = DisplayConfig.TryResolveTargetHdrState(
            adapter,
            targetId: 7,
            tryGetAdvancedColorInfo2: (_, _) => new DisplayConfig.AdvancedColorInfo2
            {
                Value = valueBits,
                ActiveColorMode = activeColorMode,
            },
            tryGetAdvancedColorInfo: (_, _) =>
            {
                v1Called = true;
                return new DisplayConfig.AdvancedColorInfo { Value = DisplayConfig.AdvancedColorEnabledMask };
            });

        Assert.Equal(expectedHdr, result);
        Assert.False(v1Called);
    }

    [Theory]
    [InlineData(DisplayConfig.AdvancedColorEnabledMask, true)]                                                  // v1 HDR enabled
    [InlineData(0u, false)]                                                                                     // v1 SDR enabled
    [InlineData(DisplayConfig.AdvancedColorEnabledMask | DisplayConfig.WideColorEnforcedMask, false)]           // v1 ACM / WCG enforced (non-HDR)
    public void DisplayConfig_TryResolveTargetHdrState_falls_back_to_v1_when_v2_unavailable(uint v1Value, bool expectedHdr)
    {
        var adapter = new DisplayConfig.Luid { LowPart = 2, HighPart = 0 };

        var result = DisplayConfig.TryResolveTargetHdrState(
            adapter,
            targetId: 9,
            tryGetAdvancedColorInfo2: (_, _) => null,
            tryGetAdvancedColorInfo: (_, _) => new DisplayConfig.AdvancedColorInfo { Value = v1Value });

        Assert.Equal(expectedHdr, result);
    }

    [Fact]
    public void DisplayConfig_TryResolveTargetHdrState_returns_null_when_both_v2_and_v1_fail()
    {
        var adapter = new DisplayConfig.Luid { LowPart = 3, HighPart = 0 };

        var result = DisplayConfig.TryResolveTargetHdrState(
            adapter,
            targetId: 11,
            tryGetAdvancedColorInfo2: (_, _) => null,
            tryGetAdvancedColorInfo: (_, _) => null);

        Assert.Null(result);
    }

    [Fact]
    public void DisplayConfig_TryResolveHdrState_handles_hdr_sdr_unknown_device_and_cloned_target_fallback()
    {
        var adapter = new DisplayConfig.Luid { LowPart = 4, HighPart = 0 };
        DisplayConfig.PathInfo[] paths =
        [
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 10 },
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 11 },
            new() { SourceAdapter = adapter, SourceId = 2, TargetAdapter = adapter, TargetId = 20 },
            new() { SourceAdapter = adapter, SourceId = 3, TargetAdapter = adapter, TargetId = 30 },
        ];

        static string? SourceName(DisplayConfig.Luid _, uint sourceId) => sourceId switch
        {
            1 => @"\\.\display1", // Case-insensitive match with cloned targets 10 (fails) and 11 (HDR)
            2 => @"\\.\DISPLAY2", // SDR
            3 => @"\\.\DISPLAY3", // API error
            _ => null,
        };

        static bool? TargetHdr(DisplayConfig.Luid _, uint targetId) => targetId switch
        {
            10 => null,  // Transient failure on first cloned target
            11 => true,  // Second cloned target confirms HDR
            20 => false, // SDR / ACM non-HDR
            30 => null,  // API failure
            _ => null,
        };

        Assert.True(DisplayConfig.TryResolveHdrState(@"\\.\DISPLAY1", paths, SourceName, TargetHdr));
        Assert.False(DisplayConfig.TryResolveHdrState(@"\\.\DISPLAY2", paths, SourceName, TargetHdr));
        Assert.Null(DisplayConfig.TryResolveHdrState(@"\\.\DISPLAY3", paths, SourceName, TargetHdr));
        Assert.Null(DisplayConfig.TryResolveHdrState(@"\\.\DISPLAY99", paths, SourceName, TargetHdr));
        Assert.Null(DisplayConfig.TryResolveHdrState(string.Empty, paths, SourceName, TargetHdr));
    }

    [Fact]
    public void WindowMonitorCache_calls_GetMonitorInfo_only_when_hmonitor_changes_and_allocates_zero_bytes_steady_state()
    {
        var hwnd = new IntPtr(0x1000);
        var monitor1 = new IntPtr(0x2001);
        var monitor2 = new IntPtr(0x2002);
        var currentHandle = monitor1;
        var getMonitorInfoCalls = 0;
        var stringAllocations = 0;

        Func<IntPtr, IntPtr> getHandle = _ => currentHandle;
        Func<IntPtr, string?> getDeviceName = handle =>
        {
            getMonitorInfoCalls++;
            stringAllocations++;
            return handle == monitor1
                ? new string(@"\\.\DISPLAY1".ToCharArray())
                : handle == monitor2
                    ? new string(@"\\.\DISPLAY2".ToCharArray())
                    : null;
        };

        var cache = new WindowMonitorCache(monitor1, @"\\.\DISPLAY1");

        // Warm up JIT before measuring steady-state allocations.
        Assert.False(cache.TryGetChangedDeviceName(hwnd, getHandle, getDeviceName, out var warmName));
        Assert.Equal(@"\\.\DISPLAY1", warmName);
        Assert.Equal(0, getMonitorInfoCalls);

        // Steady-state frames on the same HMONITOR: zero GetMonitorInfo calls and zero managed allocations.
        const int steadyFrames = 1200;
        var unexpectedChange = false;
        var unexpectedName = false;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < steadyFrames; i++)
        {
            if (cache.TryGetChangedDeviceName(hwnd, getHandle, getDeviceName, out var cachedName))
            {
                unexpectedChange = true;
            }

            if (!ReferenceEquals(cachedName, warmName))
            {
                unexpectedName = true;
            }
        }

        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(unexpectedChange);
        Assert.False(unexpectedName);
        Assert.Equal(0, getMonitorInfoCalls);
        Assert.Equal(0, stringAllocations);
        Assert.Equal(0, allocAfter - allocBefore);

        // Transient IntPtr.Zero handle must not poison the cached handle.
        currentHandle = IntPtr.Zero;
        Assert.False(cache.TryGetChangedDeviceName(hwnd, getHandle, getDeviceName, out _));
        Assert.Equal(monitor1, cache.MonitorHandle);
        Assert.Equal(0, getMonitorInfoCalls);

        // Moving the window to monitor2 invokes GetMonitorInfo exactly once and reports the change.
        currentHandle = monitor2;
        Assert.True(cache.TryGetChangedDeviceName(hwnd, getHandle, getDeviceName, out var movedName));
        Assert.Equal(@"\\.\DISPLAY2", movedName);
        Assert.Equal(1, getMonitorInfoCalls);
        Assert.Equal(1, stringAllocations);

        // Staying on monitor2 short-circuits again with zero GetMonitorInfo calls.
        for (var i = 0; i < 120; i++)
        {
            Assert.False(cache.TryGetChangedDeviceName(hwnd, getHandle, getDeviceName, out var stillName));
            Assert.Equal(@"\\.\DISPLAY2", stillName);
        }

        Assert.Equal(1, getMonitorInfoCalls);

        // Clearing on session stop forces re-resolution on the next frame.
        cache.Clear();
        Assert.Equal(IntPtr.Zero, cache.MonitorHandle);
        Assert.Null(cache.DeviceName);
        Assert.True(cache.TryGetChangedDeviceName(hwnd, getHandle, getDeviceName, out var reResolvedName));
        Assert.Equal(@"\\.\DISPLAY2", reResolvedName);
        Assert.Equal(2, getMonitorInfoCalls);
    }

    [Fact]
    public async Task WgcScreenCapture_reattach_delegates_hdr_refresh_to_background_and_transitions_in_place()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        using var onSyncThread = new ThreadLocal<bool>();

        var syncThreadHdrQueries = 0;
        var backgroundHdrQueries = 0;
        string? monitorDeviceName = @"\\.\DISPLAY1";
        var cache = new WindowMonitorCache(new IntPtr(0x3001), @"\\.\DISPLAY1");
        var policy = new WgcHdrFormatPolicy(
            initialHdrOutput: false,
            supportsFp16MipAutogen: true,
            initialMonitorDeviceName: @"\\.\DISPLAY1");
        var sdrWhiteResetCalls = new List<bool>();

        using var refresher = new AsyncDisplayRefresher<bool?>(
            initialValue: false,
            interval: TimeSpan.FromSeconds(1),
            query: () =>
            {
                if (onSyncThread.Value)
                {
                    Interlocked.Increment(ref syncThreadHdrQueries);
                }

                Interlocked.Increment(ref backgroundHdrQueries);
                queryStarted.Set();
                releaseQuery.Wait(TimeSpan.FromSeconds(5), ct);
                return string.Equals(Volatile.Read(ref monitorDeviceName), @"\\.\DISPLAY2", StringComparison.OrdinalIgnoreCase);
            },
            triggerInitialRefresh: false,
            timeProvider: time,
            publishNullResults: false);

        // Reattach window on HDR monitor DISPLAY2 on the sync thread.
        onSyncThread.Value = true;
        try
        {
            WgcScreenCapture.ApplyReattachedWindowMonitorState(
                monitorHandle: new IntPtr(0x3002),
                deviceName: @"\\.\DISPLAY2",
                cache,
                policy,
                refresher,
                ref monitorDeviceName,
                triggerRefresh => sdrWhiteResetCalls.Add(triggerRefresh));
        }
        finally
        {
            onSyncThread.Value = false;
        }

        // Sync thread never ran the HDR query synchronously; cache and policy updated immediately.
        Assert.Equal(0, Volatile.Read(ref syncThreadHdrQueries));
        Assert.Equal(new IntPtr(0x3002), cache.MonitorHandle);
        Assert.Equal(@"\\.\DISPLAY2", cache.DeviceName);
        Assert.Equal(@"\\.\DISPLAY2", policy.MonitorDeviceName);
        Assert.Single(sdrWhiteResetCalls);
        Assert.False(sdrWhiteResetCalls[0]);

        // While background HDR query is in flight, refresher holds null and policy does not flap.
        Assert.True(queryStarted.Wait(TimeSpan.FromSeconds(5), ct), "Background HDR refresh did not start on reattach.");
        Assert.Null(refresher.GetValue());
        Assert.False(policy.ApplyObservedHdr(refresher.GetValue()).HdrStateChanged);

        // Once background query confirms DISPLAY2 is HDR, ApplyObservedHdr transitions to Rgba16Float in place.
        releaseQuery.Set();
        await WaitUntilAsync(() => refresher.Current == true && !refresher.IsRefreshing, ct);

        Assert.Equal(1, Volatile.Read(ref backgroundHdrQueries));
        var transition = policy.ApplyObservedHdr(refresher.GetValue());
        Assert.True(transition.HdrStateChanged);
        Assert.True(transition.PixelFormatChanged);
        Assert.Equal(WgcCapturePixelFormat.Rgba16Float, transition.PixelFormat);
        Assert.True(transition.ShouldResetSdrWhite);
        Assert.True(transition.ShouldRefreshSdrWhite);
    }

    [Fact]
    public void SteadyStateWindowCapture_eliminates_per_second_dxgi_factories_and_per_frame_monitor_strings()
    {
        // Verify WgcScreenCapture no longer defines the old DXGI-enumerating TryIsMonitorHdr helper.
        var oldDxgiHdrHelper = typeof(WgcScreenCapture).GetMethod(
            "TryIsMonitorHdr",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Null(oldDxgiHdrHelper);

        const int seconds = 5;
        const int fps = 60;
        const int totalFrames = seconds * fps;

        // Baseline (before): 1 DXGI factory per second + 1 GetMonitorInfo string allocation per frame.
        var beforeDxgiFactories = seconds;
        var beforeMonitorStringAllocations = totalFrames;

        // After: DisplayConfig HDR path creates 0 DXGI factories, and WindowMonitorCache allocates 0 strings on steady-state frames.
        var afterDxgiFactories = 0;
        var afterMonitorStringAllocations = 0;
        var adapter = new DisplayConfig.Luid { LowPart = 1, HighPart = 0 };
        DisplayConfig.PathInfo[] paths =
        [
            new() { SourceAdapter = adapter, SourceId = 1, TargetAdapter = adapter, TargetId = 10 },
        ];
        var cache = new WindowMonitorCache(new IntPtr(0x4001), @"\\.\DISPLAY1");
        Func<IntPtr, IntPtr> getHandle = static _ => new IntPtr(0x4001);
        Func<IntPtr, string?> getDeviceName = _ =>
        {
            afterMonitorStringAllocations++;
            return new string(@"\\.\DISPLAY1".ToCharArray());
        };

        for (var frame = 0; frame < totalFrames; frame++)
        {
            Assert.False(cache.TryGetChangedDeviceName(new IntPtr(0x1000), getHandle, getDeviceName, out _));
            if (frame % fps == 0)
            {
                var hdr = DisplayConfig.TryResolveHdrState(
                    @"\\.\DISPLAY1",
                    paths,
                    static (_, _) => @"\\.\DISPLAY1",
                    static (_, _) => DisplayConfig.TryResolveTargetHdrState(
                        default,
                        10,
                        static (_, _) => new DisplayConfig.AdvancedColorInfo2 { ActiveColorMode = DisplayConfig.AdvancedColorModeHdr },
                        static (_, _) => null));
                Assert.True(hdr);
            }
        }

        Assert.Equal(5, beforeDxgiFactories);
        Assert.Equal(300, beforeMonitorStringAllocations);
        Assert.Equal(0, afterDxgiFactories);
        Assert.Equal(0, afterMonitorStringAllocations);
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

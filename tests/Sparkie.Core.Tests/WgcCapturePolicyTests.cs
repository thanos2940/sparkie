using System.Collections.Concurrent;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Logging;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class WgcCapturePolicyTests
{
    [Fact]
    public void CaptureSettings_LegacyJson_DefaultsToDisplayTargetWithNoMigrationErrors()
    {
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "capture": {
                "backend": "Auto",
                "monitorId": "\\\\.\\DISPLAY1",
                "targetFps": 30,
                "sampleWidth": 160,
                "letterboxDetection": true
              }
            }
            """;

        var config = ConfigStore.Deserialize(legacyJson);
        ConfigStore.Normalize(config);

        Assert.Equal(CaptureBackendKind.Auto, config.Capture.Backend);
        Assert.Equal(CaptureTargetKind.Display, config.Capture.TargetKind);
        Assert.Equal(@"\\.\DISPLAY1", config.Capture.MonitorId);
        Assert.Equal(0, config.Capture.WindowHandle);
        Assert.Null(config.Capture.WindowProcessName);
        Assert.Null(config.Capture.WindowTitle);
        Assert.True(config.Capture.LetterboxDetection);
    }

    [Fact]
    public void CaptureSettings_WindowTarget_RoundTripsJsonAndClone()
    {
        var original = new AppConfig();
        original.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        original.Capture.TargetKind = CaptureTargetKind.Window;
        original.Capture.WindowHandle = 0x00123456;
        original.Capture.WindowProcessName = "Cyberpunk2077.exe";
        original.Capture.WindowTitle = "Cyberpunk 2077";
        original.Capture.SampleWidth = 240;

        var json = ConfigStore.Serialize(original);
        var loaded = ConfigStore.Deserialize(json);
        ConfigStore.Normalize(loaded);

        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, loaded.Capture.Backend);
        Assert.Equal(CaptureTargetKind.Window, loaded.Capture.TargetKind);
        Assert.Equal(0x00123456, loaded.Capture.WindowHandle);
        Assert.Equal("Cyberpunk2077.exe", loaded.Capture.WindowProcessName);
        Assert.Equal("Cyberpunk 2077", loaded.Capture.WindowTitle);
        Assert.Equal(240, loaded.Capture.SampleWidth);

        var cloned = loaded.Capture.Clone();
        Assert.Equal(loaded.Capture.TargetKind, cloned.TargetKind);
        Assert.Equal(loaded.Capture.WindowHandle, cloned.WindowHandle);
        Assert.Equal(loaded.Capture.WindowProcessName, cloned.WindowProcessName);
        Assert.Equal(loaded.Capture.WindowTitle, cloned.WindowTitle);
    }

    [Fact]
    public void ConfigStore_Normalize_ResetsInvalidCaptureEnumsToDefaults()
    {
        var config = new AppConfig();
        config.Capture.Backend = (CaptureBackendKind)999;
        config.Capture.TargetKind = (CaptureTargetKind)999;

        ConfigStore.Normalize(config);

        Assert.Equal(CaptureBackendKind.Auto, config.Capture.Backend);
        Assert.Equal(CaptureTargetKind.Display, config.Capture.TargetKind);
    }

    [Fact]
    public void CaptureSettings_DisplayBackend_RoundTripsJsonAndClone()
    {
        var original = new AppConfig();
        original.Capture.Backend = CaptureBackendKind.WindowsGraphicsCapture;
        original.Capture.DisplayBackend = CaptureBackendKind.DesktopDuplication;
        original.Capture.TargetKind = CaptureTargetKind.Window;

        var json = ConfigStore.Serialize(original);
        var loaded = ConfigStore.Deserialize(json);
        ConfigStore.Normalize(loaded);

        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, loaded.Capture.Backend);
        Assert.Equal(CaptureBackendKind.DesktopDuplication, loaded.Capture.DisplayBackend);
        Assert.Equal(CaptureTargetKind.Window, loaded.Capture.TargetKind);

        var cloned = loaded.Capture.Clone();
        Assert.Equal(CaptureBackendKind.DesktopDuplication, cloned.DisplayBackend);
    }

    [Fact]
    public void CaptureSettings_LegacyWindowJson_DefaultsDisplayBackendToNull()
    {
        const string legacyWindowJson = """
            {
              "schemaVersion": 1,
              "capture": {
                "backend": "WindowsGraphicsCapture",
                "targetKind": "Window",
                "windowTitle": "Cyberpunk 2077"
              }
            }
            """;

        var config = ConfigStore.Deserialize(legacyWindowJson);
        ConfigStore.Normalize(config);

        Assert.Equal(CaptureBackendKind.WindowsGraphicsCapture, config.Capture.Backend);
        Assert.Equal(CaptureTargetKind.Window, config.Capture.TargetKind);
        Assert.Null(config.Capture.DisplayBackend);
    }

    [Fact]
    public void ConfigStore_Normalize_ResetsInvalidDisplayBackendToNull_AndPreservesValidValue()
    {
        var invalid = new AppConfig();
        invalid.Capture.DisplayBackend = (CaptureBackendKind)999;

        ConfigStore.Normalize(invalid);

        Assert.Null(invalid.Capture.DisplayBackend);

        var valid = new AppConfig();
        valid.Capture.DisplayBackend = CaptureBackendKind.Gdi;

        ConfigStore.Normalize(valid);

        Assert.Equal(CaptureBackendKind.Gdi, valid.Capture.DisplayBackend);
    }

    [Fact]
    public void SyncEngine_SameSource_ComparesTargetKindAndWindowIdentity()
    {
        var display1 = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY1",
            SampleWidth = 160,
        };
        var display1Same = display1.Clone();
        display1Same.WindowHandle = 12345; // Window fields ignored in Display mode.

        var display2 = display1.Clone();
        display2.MonitorId = @"\\.\DISPLAY2";

        var windowA = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Window,
            WindowHandle = 1001,
            WindowProcessName = "Cyberpunk2077.exe",
            WindowTitle = "Cyberpunk 2077",
            SampleWidth = 160,
        };
        var windowASame = windowA.Clone();
        windowASame.MonitorId = @"\\.\DISPLAY2"; // MonitorId ignored in Window mode.

        var windowDifferentHandle = windowA.Clone();
        windowDifferentHandle.WindowHandle = 2002;

        var windowDifferentProcess = windowA.Clone();
        windowDifferentProcess.WindowProcessName = "vlc.exe";

        var windowDifferentTitle = windowA.Clone();
        windowDifferentTitle.WindowTitle = "Other Title";

        var windowDifferentBackend = windowA.Clone();
        windowDifferentBackend.Backend = CaptureBackendKind.WindowsGraphicsCapture;

        Assert.False(SyncEngine.SameSource(null, display1));
        Assert.True(SyncEngine.SameSource(display1, display1Same));
        Assert.False(SyncEngine.SameSource(display1, display2));
        Assert.False(SyncEngine.SameSource(display1, windowA));
        Assert.True(SyncEngine.SameSource(windowA, windowASame));
        Assert.False(SyncEngine.SameSource(windowA, windowDifferentHandle));
        Assert.False(SyncEngine.SameSource(windowA, windowDifferentProcess));
        Assert.False(SyncEngine.SameSource(windowA, windowDifferentTitle));
        Assert.False(SyncEngine.SameSource(windowA, windowDifferentBackend));
    }

    [Fact]
    public void CaptureSelectionPolicy_AutoMode_RotatedMonitor_SelectsWgcInsteadOfGdi()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY2",
        };
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var wgcCalls = 0;
        var gdiCalls = 0;

        using var capture = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new NotSupportedException("Rotated displays are not supported by Desktop Duplication."),
            createWgcDisplay: () =>
            {
                wgcCalls++;
                return new StubCapture("Windows Graphics Capture · Display 2 · 1080×1920 → 90×160 · HDR, SDR white 240 nits");
            },
            createWgcWindow: () => throw new InvalidOperationException("Should not create window capture for Display target."),
            createGdi: () =>
            {
                gdiCalls++;
                return new StubCapture("GDI · Display 2");
            },
            isTransientDxgiError: _ => false,
            fallbackLog: fallbackLog,
            log: log);

        Assert.Equal(1, wgcCalls);
        Assert.Equal(0, gdiCalls);
        Assert.StartsWith("Windows Graphics Capture", capture.Description, StringComparison.Ordinal);
        Assert.Contains("HDR", capture.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureSelectionPolicy_AutoMode_RotatedMonitor_FallsBackToGdiWhenWgcAlsoFails()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY2",
        };
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var wgcCalls = 0;
        var gdiCalls = 0;

        using var capture = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new NotSupportedException("Rotated displays are not supported by Desktop Duplication."),
            createWgcDisplay: () =>
            {
                wgcCalls++;
                throw new NotSupportedException("Windows Graphics Capture is not supported on this system.");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () =>
            {
                gdiCalls++;
                return new StubCapture("GDI · Display 2 · 1080×1920 → 90×160");
            },
            isTransientDxgiError: _ => false,
            fallbackLog: fallbackLog,
            log: log);

        Assert.Equal(1, wgcCalls);
        Assert.Equal(1, gdiCalls);
        Assert.StartsWith("GDI", capture.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DxgiCapturePolicy.HResultDxgiUnsupported)]
    [InlineData(DxgiCapturePolicy.HResultDxgiNotCurrentlyAvailable)]
    public void CaptureSelectionPolicy_AutoMode_TransientDxgiFailure_SelectsWgcBeforeGdiAndDeduplicatesLog(int hresult)
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY1",
        };
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var callOrder = new List<string>();
        var gdiCalls = 0;

        static bool IsTransient(Exception ex) =>
            DxgiCapturePolicy.IsTransientException(ex, static e => e is FakeDxgiException f ? f.HResultCode : null);

        using var first = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new FakeDxgiException(hresult),
            createWgcDisplay: () =>
            {
                callOrder.Add("wgc");
                return new StubCapture("Windows Graphics Capture · Display 1 · 1920×1080 → 160×90 · HDR, SDR white 240 nits");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () =>
            {
                callOrder.Add("gdi");
                gdiCalls++;
                return new StubCapture("GDI · Display 1");
            },
            isTransientDxgiError: IsTransient,
            fallbackLog: fallbackLog,
            log: log);

        using var second = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new FakeDxgiException(hresult),
            createWgcDisplay: () =>
            {
                callOrder.Add("wgc");
                return new StubCapture("Windows Graphics Capture · Display 1 · 1920×1080 → 160×90 · HDR, SDR white 240 nits");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () =>
            {
                callOrder.Add("gdi");
                gdiCalls++;
                return new StubCapture("GDI · Display 1");
            },
            isTransientDxgiError: IsTransient,
            fallbackLog: fallbackLog,
            log: log);

        Assert.IsType<AutoUpgradeCapture>(first);
        Assert.IsType<AutoUpgradeCapture>(second);
        Assert.Equal(["wgc", "wgc"], callOrder);
        Assert.Equal(0, gdiCalls);
        Assert.StartsWith("Windows Graphics Capture", first.Description, StringComparison.Ordinal);
        Assert.Contains("HDR", first.Description, StringComparison.Ordinal);

        var infoLogs = log.Entries.Where(e => e.Level == LogLevel.Info && e.Source == "Capture").ToArray();
        Assert.Single(infoLogs);
        Assert.Contains("Windows Graphics Capture", infoLogs[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("GDI", infoLogs[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureSelectionPolicy_AutoMode_NonTransientDxgiFailure_SelectsWgcBeforeGdiAndAvoidsDuplicateRetryLogs()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY1",
        };
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var wgcCalls = 0;
        var gdiCalls = 0;

        static bool IsTransient(Exception ex) =>
            DxgiCapturePolicy.IsTransientException(ex, static e => e is FakeDxgiException f ? f.HResultCode : null);

        using var capture = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new FakeDxgiException(unchecked((int)0x80004005)),
            createWgcDisplay: () =>
            {
                wgcCalls++;
                return new FrameStubCapture("Windows Graphics Capture · Display 1 · 1920×1080 → 160×90 · HDR, SDR white 240 nits");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () =>
            {
                gdiCalls++;
                return new FrameStubCapture("GDI · Display 1");
            },
            isTransientDxgiError: IsTransient,
            fallbackLog: fallbackLog,
            log: log,
            timeProvider: time);

        Assert.IsType<AutoUpgradeCapture>(capture);
        Assert.Equal(1, wgcCalls);
        Assert.Equal(0, gdiCalls);
        Assert.StartsWith("Windows Graphics Capture", capture.Description, StringComparison.Ordinal);

        // Trigger a non-transient retry after 1 s: initialNonTransientFailure=true prevents duplicate non-transient logs.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(capture.CaptureFrame(16));

        var infoLogs = log.Entries.Where(e => e.Level == LogLevel.Info && e.Source == "Capture").ToArray();
        Assert.Single(infoLogs);
        Assert.Contains("Windows Graphics Capture", infoLogs[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("GDI", infoLogs[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureSelectionPolicy_AutoMode_DxgiAndWgcBothFail_FallsBackToGdiAndLogsTransitionOnce()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY1",
        };
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var callOrder = new List<string>();

        static bool IsTransient(Exception ex) =>
            DxgiCapturePolicy.IsTransientException(ex, static e => e is FakeDxgiException f ? f.HResultCode : null);

        using var first = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new FakeDxgiException(DxgiCapturePolicy.HResultDxgiUnsupported),
            createWgcDisplay: () =>
            {
                callOrder.Add("wgc");
                throw new InvalidOperationException("WGC unavailable in restricted session.");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () =>
            {
                callOrder.Add("gdi");
                return new StubCapture("GDI · Display 1 · 1920×1080 → 160×90");
            },
            isTransientDxgiError: IsTransient,
            fallbackLog: fallbackLog,
            log: log);

        using var second = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new FakeDxgiException(DxgiCapturePolicy.HResultDxgiUnsupported),
            createWgcDisplay: () =>
            {
                callOrder.Add("wgc");
                throw new InvalidOperationException("WGC unavailable in restricted session.");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () =>
            {
                callOrder.Add("gdi");
                return new StubCapture("GDI · Display 1 · 1920×1080 → 160×90");
            },
            isTransientDxgiError: IsTransient,
            fallbackLog: fallbackLog,
            log: log);

        Assert.IsType<AutoUpgradeCapture>(first);
        Assert.Equal(["wgc", "gdi", "wgc", "gdi"], callOrder);
        Assert.StartsWith("GDI", first.Description, StringComparison.Ordinal);

        var infoLogs = log.Entries.Where(e => e.Level == LogLevel.Info && e.Source == "Capture").ToArray();
        Assert.Single(infoLogs);
        Assert.Contains("0x887A0004", infoLogs[0].Message, StringComparison.Ordinal);
        Assert.Contains("WGC unavailable in restricted session.", infoLogs[0].Message, StringComparison.Ordinal);
        Assert.Contains("GDI", infoLogs[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureSelectionPolicy_AutoMode_DxgiRecoversFromWgcFallback_DisposesWgcAndResetsLogState()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Display,
            MonitorId = @"\\.\DISPLAY1",
        };
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var wgcCapture = new FrameStubCapture("Windows Graphics Capture · Display 1 · 1920×1080 → 160×90 · HDR, SDR white 240 nits");
        var dxgiCapture = new FrameStubCapture("Desktop Duplication · Display 1 · 1920×1080 → 160×90 · HDR, SDR white 240 nits");
        var dxgiAttempts = 0;

        static bool IsTransient(Exception ex) =>
            DxgiCapturePolicy.IsTransientException(ex, static e => e is FakeDxgiException f ? f.HResultCode : null);

        using var capture = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () =>
            {
                dxgiAttempts++;
                if (dxgiAttempts == 1)
                {
                    throw new FakeDxgiException(DxgiCapturePolicy.HResultDxgiNotCurrentlyAvailable);
                }

                return dxgiCapture;
            },
            createWgcDisplay: () => wgcCapture,
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window capture"),
            createGdi: () => throw new InvalidOperationException("GDI should not be used when WGC succeeds."),
            isTransientDxgiError: IsTransient,
            fallbackLog: fallbackLog,
            log: log,
            timeProvider: time);

        Assert.StartsWith("Windows Graphics Capture", capture.Description, StringComparison.Ordinal);
        Assert.NotNull(capture.CaptureFrame(16));
        Assert.False(wgcCapture.Disposed);

        // After 1 s backoff, AutoUpgradeCapture retries DXGI, disposes WGC, and switches to DXGI.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(capture.CaptureFrame(16));
        Assert.Equal(2, dxgiAttempts);
        Assert.True(wgcCapture.Disposed);
        Assert.False(dxgiCapture.Disposed);
        Assert.Equal(dxgiCapture.Description, capture.Description);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Info && e.Message.Contains("Desktop Duplication recovered", StringComparison.Ordinal));
        Assert.True(fallbackLog.ShouldLog(settings.MonitorId, "Desktop Duplication temporarily unavailable (DXGI error 0x887A0022); using Windows Graphics Capture until it recovers."));
    }

    [Fact]
    public void CaptureSelectionPolicy_AutoMode_WindowTarget_SelectsWgcDirectly()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.Auto,
            TargetKind = CaptureTargetKind.Window,
            WindowHandle = 42,
            WindowProcessName = "Cyberpunk2077.exe",
            WindowTitle = "Cyberpunk 2077",
        };
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var dxgiCalls = 0;
        var wgcWindowCalls = 0;
        var gdiCalls = 0;

        using var capture = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () =>
            {
                dxgiCalls++;
                return new StubCapture("DXGI");
            },
            createWgcDisplay: () => throw new InvalidOperationException("Unexpected display WGC"),
            createWgcWindow: () =>
            {
                wgcWindowCalls++;
                return new StubCapture("Windows Graphics Capture · Cyberpunk 2077 — Cyberpunk2077.exe");
            },
            createGdi: () =>
            {
                gdiCalls++;
                return new StubCapture("GDI");
            },
            isTransientDxgiError: _ => false,
            fallbackLog: fallbackLog,
            log: log);

        Assert.Equal(0, dxgiCalls);
        Assert.Equal(1, wgcWindowCalls);
        Assert.Equal(0, gdiCalls);
        Assert.Contains("Cyberpunk 2077", capture.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureSelectionPolicy_ExplicitWgcDisplay_SelectsWgcDirectly()
    {
        var settings = new CaptureSettings
        {
            Backend = CaptureBackendKind.WindowsGraphicsCapture,
            TargetKind = CaptureTargetKind.Display,
        };
        var log = new RecordingLog();
        var fallbackLog = new CaptureFallbackLogState();
        var wgcDisplayCalls = 0;

        using var capture = CaptureSelectionPolicy.Create(
            settings,
            createDxgi: () => throw new InvalidOperationException("Unexpected DXGI"),
            createWgcDisplay: () =>
            {
                wgcDisplayCalls++;
                return new StubCapture("Windows Graphics Capture · Display 1");
            },
            createWgcWindow: () => throw new InvalidOperationException("Unexpected window WGC"),
            createGdi: () => throw new InvalidOperationException("Unexpected GDI"),
            isTransientDxgiError: _ => false,
            fallbackLog: fallbackLog,
            log: log);

        Assert.Equal(1, wgcDisplayCalls);
        Assert.Equal("Windows Graphics Capture · Display 1", capture.Description);
    }

    [Fact]
    public void PortableCaptureProvider_GetWindows_ReturnsEmptyList()
    {
        var provider = new PortableCaptureProvider();
        Assert.Empty(((IScreenCaptureProvider)provider).GetWindows());
    }

    [Fact]
    public async Task SyncEngine_WindowClosedAndReopened_ShowsNoticeWithoutErrorSpamAndResumes()
    {
        var link = new FakeBleLink();
        var capture = new PausableWindowCapture();
        var provider = new WindowStubProvider(capture);
        var log = new RecordingLog();

        using var lan = new GoveeLanClient(log, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(provider, new LightOutputFactory(lan, new SingleLinkBluetoothPlatform(link), log), log);

        EngineSnapshot? latestSnapshot = null;
        engine.SnapshotReady += s => Volatile.Write(ref latestSnapshot, s);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.Auto;
        config.Capture.TargetKind = CaptureTargetKind.Window;
        config.Capture.WindowHandle = 999;
        config.Capture.WindowProcessName = "Game.exe";
        config.Capture.WindowTitle = "Game";
        config.Capture.TargetFps = 60;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:99",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);

        // Wait for initial active green frames.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureError: null, CaptureNotice: null }
                && s.ScreenAverage is { G: > 200, R: < 30, B: < 30 };
        }, 5000));

        // Simulate target window closing: capture returns null with a clear notice, no exception thrown.
        capture.SetClosed("The selected window was closed — waiting for it to reopen, or choose another target in Settings.");

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureError: null }
                && s.CaptureNotice is not null
                && s.CaptureNotice.Contains("closed", StringComparison.OrdinalIgnoreCase);
        }, 5000));

        // Ensure zero warning or error logs were emitted during window close.
        Assert.DoesNotContain(log.Entries, e => e.Level is LogLevel.Warning or LogLevel.Error);

        // Simulate window reopening with blue frames: notice clears and sync resumes.
        capture.SetReopened();

        Assert.True(SpinWait.SpinUntil(() =>
        {
            var s = Volatile.Read(ref latestSnapshot);
            return s is { CaptureError: null, CaptureNotice: null }
                && s.ScreenAverage is { B: > 200, R: < 30, G: < 30 };
        }, 5000));

        await engine.StopAsync();
    }

    private sealed class StubCapture(string description) : IScreenCapture
    {
        public string Description => description;

        public ScreenFrame? CaptureFrame(int timeoutMs) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FrameStubCapture(string description) : IScreenCapture
    {
        private readonly byte[] _pixels = new byte[4 * 4 * 4];
        private long _sequence;

        public string Description => description;

        public bool Disposed { get; private set; }

        public ScreenFrame? CaptureFrame(int timeoutMs) => new(4, 4, _pixels, ++_sequence);

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeDxgiException(int hresult) : Exception($"DXGI error 0x{hresult:X8}")
    {
        public int HResultCode => hresult;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private sealed class PausableWindowCapture : IScreenCapture
    {
        private readonly byte[] _green = SolidBgra(160, 90, new Rgb(0, 255, 0));
        private readonly byte[] _blue = SolidBgra(160, 90, new Rgb(0, 0, 255));
        private volatile int _state; // 0 = green, 1 = closed, 2 = reopened blue
        private volatile string? _notice;
        private long _sequence;

        public string Description => "Windows Graphics Capture · Game — Game.exe · 1920×1080 → 160×90";

        public string? Notice => _notice;

        public void SetClosed(string notice)
        {
            _notice = notice;
            _state = 1;
        }

        public void SetReopened()
        {
            _notice = null;
            _state = 2;
        }

        public ScreenFrame? CaptureFrame(int timeoutMs)
        {
            var state = _state;
            if (state == 1)
            {
                Thread.Sleep(5);
                return null;
            }

            var pixels = state == 2 ? _blue : _green;
            return new ScreenFrame(160, 90, pixels, Interlocked.Increment(ref _sequence));
        }

        public void Dispose()
        {
        }

        private static byte[] SolidBgra(int width, int height, Rgb color)
        {
            var buffer = new byte[width * height * 4];
            for (var i = 0; i < buffer.Length; i += 4)
            {
                buffer[i] = color.B;
                buffer[i + 1] = color.G;
                buffer[i + 2] = color.R;
                buffer[i + 3] = 255;
            }

            return buffer;
        }
    }

    private sealed class WindowStubProvider(IScreenCapture capture) : IScreenCaptureProvider
    {
        public IReadOnlyList<CaptureBackendKind> SupportedBackends { get; } =
            [CaptureBackendKind.Auto, CaptureBackendKind.WindowsGraphicsCapture];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() =>
            [new MonitorDescriptor(@"\\.\DISPLAY1", "Display 1", 1920, 1080, true)];

        public IReadOnlyList<WindowDescriptor> GetWindows() =>
            [new WindowDescriptor(999, "Game", "Game.exe", 1920, 1080)];

        public IScreenCapture Create(CaptureSettings settings) => capture;
    }

    private sealed class SingleLinkBluetoothPlatform(IBleLinkFactory links) : IBluetoothPlatform
    {
        public IBleLinkFactory Links => links;

        public IBleScanner CreateScanner() => throw new NotSupportedException();

        public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
    }

    private sealed class RecordingLog : ILog
    {
        public ConcurrentQueue<(LogLevel Level, string Source, string Message)> Entries { get; } = new();

        public void Write(LogLevel level, string source, string message, Exception? error = null) =>
            Entries.Enqueue((level, source, message));
    }
}

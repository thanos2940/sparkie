using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Sparkie.Core.Ble;
using Sparkie.Core.Capture;
using Sparkie.Core.Cloud;
using Sparkie.Core.Color;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Engine;
using Sparkie.Core.Lan;
using Sparkie.Core.Layout;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;
using Sparkie.Core.Protocol;
using Sparkie.Core.Tests.Fakes;
using Xunit;

namespace Sparkie.Core.Tests;

public class ConnectivityAndLifecycleTests
{
    [Fact]
    public async Task SyncEngine_StopAsync_DoesNotStartQueuedReplacementOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstLink = new SlowDisposeBleLink(firstDisposing, firstDisposeGate.Task);
        var replacementLink = new FakeBleLink();
        var call = 0;
        var platform = new DelegateBluetoothPlatform((address, _) =>
            Interlocked.Increment(ref call) == 1 ? firstLink : replacementLink);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => firstLink.Connected, 3000));

        // Force replacement while the old output is still disposing (queues continuation to start replacement).
        config.Devices[0].BleMode = BleStreamMode.SingleColor;
        engine.UpdateConfig(config);
        await firstDisposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Stop sync BEFORE the old output finishes disposing.
        var stopTask = engine.StopAsync();
        firstDisposeGate.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Give any stray continuation a chance to run; replacement must never have connected.
        await Task.Delay(150, ct);
        Assert.Equal(0, replacementLink.Connects);
        Assert.Empty(engine.Outputs);
    }

    [Fact]
    public async Task SyncEngine_UpdateConfigDuringStopAsync_DoesNotStartNewOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstLink = new SlowDisposeBleLink(firstDisposing, firstDisposeGate.Task);
        var nextLink = new FakeBleLink();
        var linksCreated = 0;
        var platform = new DelegateBluetoothPlatform((_, _) =>
            Interlocked.Increment(ref linksCreated) == 1 ? firstLink : nextLink);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => firstLink.Connected, 3000));

        // Begin stopping sync and wait until StopAsync is awaiting slow output disposal.
        var stopTask = engine.StopAsync();
        await firstDisposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Call UpdateConfig while teardown is still in flight; it must be a safe no-op.
        config.Devices[0].BleMode = BleStreamMode.SingleColor;
        engine.UpdateConfig(config);

        Assert.Equal(1, Volatile.Read(ref linksCreated));
        Assert.Equal(0, nextLink.Connects);
        Assert.Empty(engine.Outputs);

        firstDisposeGate.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await Task.Delay(150, ct);
        Assert.Equal(1, Volatile.Read(ref linksCreated));
        Assert.Equal(0, nextLink.Connects);
        Assert.Empty(engine.Outputs);

        // A subsequent Start must still succeed and connect cleanly.
        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => nextLink.Connects == 1, 3000));
        Assert.Equal(2, Volatile.Read(ref linksCreated));
        Assert.Single(engine.Outputs);

        await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Empty(engine.Outputs);
    }

    [Fact]
    public async Task SyncEngine_ConcurrentStopAsyncAndDisposeAsync_WaitForInFlightOutputDisposal()
    {
        var ct = TestContext.Current.CancellationToken;
        var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new SlowDisposeBleLink(disposing, disposeGate.Task);
        var platform = new DelegateBluetoothPlatform((_, _) => link);

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        Assert.True(engine.StopAsync().IsCompletedSuccessfully);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => link.Connected, 3000));

        var firstStop = engine.StopAsync();
        await disposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        var secondStop = engine.StopAsync();
        var disposeTask = engine.DisposeAsync().AsTask();

        Assert.Same(firstStop, secondStop);
        Assert.Throws<InvalidOperationException>(() => engine.Start(config));

        await Task.Delay(50, ct);
        Assert.False(firstStop.IsCompleted);
        Assert.False(secondStop.IsCompleted);
        Assert.False(disposeTask.IsCompleted);

        disposeGate.TrySetResult();
        await Task.WhenAll(firstStop, secondStop, disposeTask).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(engine.IsRunning);
        Assert.Empty(engine.Outputs);
        Assert.True(engine.StopAsync().IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncEngine_OutputDisposeFault_StillDisposesAllOutputsClearsStateAndAllowsRestart(bool throwSynchronously)
    {
        var ct = TestContext.Current.CancellationToken;
        var timing = new TrackingPrecisionTiming();
        var siblingDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingDisposed = false;
        var generation = 0;
        ScriptedLightOutput? restartedOutput = null;

        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            device =>
            {
                if (Volatile.Read(ref generation) == 0)
                {
                    if (device.Id == "dev1")
                    {
                        return new ScriptedLightOutput(device, () =>
                        {
                            if (throwSynchronously)
                            {
                                throw new InvalidOperationException("Simulated sync output disposal failure.");
                            }

                            return new ValueTask(Task.FromException(new InvalidOperationException("Simulated async output disposal failure.")));
                        });
                    }

                    return new ScriptedLightOutput(device, async () =>
                    {
                        siblingDisposing.TrySetResult();
                        await siblingRelease.Task.ConfigureAwait(false);
                        Volatile.Write(ref siblingDisposed, true);
                    });
                }

                var healthy = new ScriptedLightOutput(device, () => ValueTask.CompletedTask);
                if (device.Id == "dev2")
                {
                    restartedOutput = healthy;
                }

                return healthy;
            },
            NullLog.Instance,
            timing);

        var config = new AppConfig();
        config.Lighting.Mode = LightingMode.SolidColor;
        config.Lighting.SolidColor = new Rgb(0, 200, 0);
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev1",
            Name = "Faulting Light",
            Transport = TransportKind.Lan,
            Address = "192.168.1.10",
            SegmentCount = 1,
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "dev2",
            Name = "Sibling Light",
            Transport = TransportKind.Lan,
            Address = "192.168.1.11",
            SegmentCount = 1,
        });

        engine.Start(config);
        Assert.True(engine.IsRunning);
        Assert.Equal(1, timing.Begins);
        Assert.Equal(0, timing.Disposes);

        // Set both overrides so we can verify failed teardown clears them before restart.
        engine.SetTestPattern("dev2", TestPattern.Red);
        engine.SetStaticFrame("dev2", [new Rgb(12, 34, 56)]);

        var firstStop = engine.StopAsync();
        await siblingDisposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        var concurrentDispose = engine.DisposeAsync().AsTask();
        Assert.False(firstStop.IsCompleted);
        Assert.False(concurrentDispose.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => engine.Start(config));

        siblingRelease.TrySetResult();

        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() => firstStop.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() => concurrentDispose.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(ex1.Message, ex2.Message);

        Assert.True(Volatile.Read(ref siblingDisposed));
        Assert.False(engine.IsRunning);
        Assert.Empty(engine.Outputs);
        Assert.Equal(1, timing.Disposes);

        // Engine must recover cleanly and not retain stale test pattern / static frame overrides.
        Interlocked.Exchange(ref generation, 1);
        engine.Start(config);
        Assert.True(engine.IsRunning);
        Assert.Equal(2, timing.Begins);
        Assert.NotNull(restartedOutput);

        Assert.True(
            SpinWait.SpinUntil(() => restartedOutput!.LastFrame is { Length: 1 } f && f[0].G > 0 && f[0].R == 0 && f[0].B == 0, 3000),
            "expected restarted output to receive green SolidColor frame rather than stale overrides");

        await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(engine.IsRunning);
        Assert.Equal(2, timing.Disposes);
    }

    [Fact]
    public async Task LightOutputBase_DisposeAsync_PreventsSubsequentStartAndSubmit()
    {
        var output = new CountingOutput(new DeviceConfig { Name = "Disposable" });
        output.Start();
        Assert.True(SpinWait.SpinUntil(() => output.SessionsStarted >= 1, 3000));

        await output.DisposeAsync();
        Assert.Equal(OutputState.Stopped, output.State);

        // Starting or submitting after disposal must be a safe no-op.
        output.Start();
        output.Submit([new Rgb(255, 0, 0)]);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(1, output.SessionsStarted);
        Assert.Equal(OutputState.Stopped, output.State);
    }

    [Fact]
    public async Task LightOutputBase_ConcurrentStopAsyncAndDisposeAsync_ShareSingleFlightStopTask()
    {
        var ct = TestContext.Current.CancellationToken;
        var output = new GatedLifecycleOutput(new DeviceConfig { Name = "SingleFlight" });
        output.Start();
        await output.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(OutputState.Running, output.State);

        var firstStop = output.StopAsync();
        await output.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        var secondStop = output.StopAsync();
        var firstDispose = output.DisposeAsync().AsTask();
        var secondDispose = output.DisposeAsync().AsTask();

        Assert.Same(firstStop, secondStop);
        Assert.False(firstStop.IsCompleted);
        Assert.False(firstDispose.IsCompleted);
        Assert.False(secondDispose.IsCompleted);

        // Concurrent Start while stopping must not launch an overlapping session.
        output.Start();
        await Task.Delay(50, ct);
        Assert.Equal(1, output.SessionsStarted);
        Assert.Equal(1, output.MaxConcurrentSessions);

        output.ReleaseExit.TrySetResult();
        await Task.WhenAll(firstStop, secondStop, firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(OutputState.Stopped, output.State);
        Assert.False(output.HasActiveRun);
        Assert.True(output.IsFrameSignalDisposed);
        Assert.Equal(1, output.SessionsStarted);
        Assert.Equal(1, output.MaxConcurrentSessions);
    }

    [Fact]
    public async Task LightOutputBase_StartDuringStopOrTimedOutDrain_DoesNotOverlapOrCorruptState()
    {
        var ct = TestContext.Current.CancellationToken;
        var output = new GatedLifecycleOutput(new DeviceConfig { Name = "DrainGuard" })
        {
            StopTimeout = TimeSpan.FromMilliseconds(50),
        };

        try
        {
            output.Start();
            await output.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.Equal(OutputState.Running, output.State);

            var stopTask = output.StopAsync();
            await output.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

            // Start during active stop must be ignored.
            output.Start();
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Stop timed out while the session is still draining in the background.
            Assert.Equal(OutputState.Stopped, output.State);
            Assert.True(output.HasActiveRun);
            Assert.Equal(1, output.SessionsStarted);

            // Start during timed-out background drain must also be ignored, and late SetState must not overwrite Stopped.
            output.Start();
            output.TryReportLateState(OutputState.Running, "Late status");
            await Task.Delay(50, ct);
            Assert.Equal(1, output.SessionsStarted);
            Assert.Equal(1, output.MaxConcurrentSessions);
            Assert.Equal(OutputState.Stopped, output.State);

            // Release the draining session and verify it exits cleanly without disposing _frameSignal (not disposed).
            output.ReleaseExit.TrySetResult();
            Assert.True(SpinWait.SpinUntil(() => !output.HasActiveRun, 3000));
            Assert.Equal(OutputState.Stopped, output.State);
            Assert.False(output.IsFrameSignalDisposed);

            // Once the draining session has exited, a new Start launches cleanly.
            output.ResetGatesForNextSession();
            output.Start();
            await output.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.Equal(2, output.SessionsStarted);
            Assert.Equal(1, output.MaxConcurrentSessions);
            Assert.Equal(OutputState.Running, output.State);

            output.ReleaseExit.TrySetResult();
        }
        finally
        {
            output.ReleaseExit.TrySetResult();
            await output.DisposeAsync();
        }
    }

    [Fact]
    public async Task LightOutputBase_TimedOutStopAndDispose_DefersCtsAndFrameSignalDisposalUntilSessionExits()
    {
        var ct = TestContext.Current.CancellationToken;
        var postCancelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postCancelDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? postCancelFailure = null;
        var waitForFrameObservedCancellation = false;

        GatedLifecycleOutput? output = null;
        output = new GatedLifecycleOutput(
            new DeviceConfig { Name = "PostTimeoutCleanup" },
            async sessionCt =>
            {
                await postCancelGate.Task.ConfigureAwait(false);
                try
                {
                    // Must not throw ObjectDisposedException while the session is still running after StopTimeout.
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
                    Assert.True(linked.Token.IsCancellationRequested);
                    Assert.NotNull(sessionCt.WaitHandle);

                    // WaitForFrameAsync with non-cancelled token must not throw ObjectDisposedException.
                    var got = await output!.WaitForFrameProbeAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None).ConfigureAwait(false);
                    Assert.False(got);

                    // WaitForFrameAsync with cancelled session token must observe cancellation cleanly, not ObjectDisposedException.
                    try
                    {
                        await output.WaitForFrameProbeAsync(TimeSpan.FromMilliseconds(20), sessionCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        waitForFrameObservedCancellation = true;
                    }

                    // Late SetState from an exiting session must not overwrite OutputState.Stopped.
                    output.TryReportLateState(OutputState.Running, "Late streaming");
                }
                catch (Exception ex)
                {
                    postCancelFailure = ex;
                }
                finally
                {
                    postCancelDone.TrySetResult();
                }
            })
        {
            StopTimeout = TimeSpan.FromMilliseconds(50),
        };

        output.Start();
        await output.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // DisposeAsync returns after StopTimeout while RunSessionAsync is still draining.
        await output.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(OutputState.Stopped, output.State);
        Assert.True(output.HasActiveRun);
        Assert.False(output.IsFrameSignalDisposed);

        // Exercise linked CTS creation, WaitForFrameAsync, and SetState after DisposeAsync timed out.
        postCancelGate.TrySetResult();
        await postCancelDone.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Null(postCancelFailure);
        Assert.True(waitForFrameObservedCancellation);
        Assert.Equal(OutputState.Stopped, output.State);

        // Release the session and verify both CTS and _frameSignal are disposed once the session exits.
        output.ReleaseExit.TrySetResult();
        Assert.True(SpinWait.SpinUntil(() => !output.HasActiveRun && output.IsFrameSignalDisposed, 3000));
        Assert.Throws<ObjectDisposedException>(() => _ = output.LastSessionToken.WaitHandle);
    }

    [Fact]
    public async Task SyncEngine_ReplacementOutput_WaitsForInFlightStopAsyncOnOverlappingEndpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = new System.Collections.Concurrent.ConcurrentDictionary<string, List<GatedLifecycleOutput>>();

        await using var engine = new SyncEngine(
            new PortableCaptureProvider(),
            device =>
            {
                var output = new GatedLifecycleOutput(device);
                var list = created.GetOrAdd(device.Id, static _ => []);
                lock (list)
                {
                    list.Add(output);
                }

                return output;
            },
            NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "ble-1",
            Name = "BLE Light",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:99",
            BleMode = BleStreamMode.SingleColor,
            SegmentCount = 1,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "lan-1",
            Name = "LAN Light",
            Transport = TransportKind.Lan,
            Address = "192.168.1.99",
            LanMode = LanStreamMode.Razer,
            SegmentCount = 2,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);

        var firstBle = created["ble-1"][0];
        var firstLan = created["lan-1"][0];
        await firstBle.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await firstLan.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Begin stopping both outputs before SyncEngine replaces them so DisposeAsync must join the in-flight _stopTask.
        var bleStop = firstBle.StopAsync();
        var lanStop = firstLan.StopAsync();
        await firstBle.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await firstLan.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        var updated = config.Clone();
        updated.Devices[0].BleMode = BleStreamMode.Segments;
        updated.Devices[0].SegmentCount = 2;
        updated.Devices[1].LanMode = LanStreamMode.ColorWc;
        engine.UpdateConfig(updated);

        var replacementBle = created["ble-1"][1];
        var replacementLan = created["lan-1"][1];

        await Task.Delay(100, ct);
        Assert.Equal(0, replacementBle.SessionsStarted);
        Assert.Equal(0, replacementLan.SessionsStarted);

        // Releasing BLE teardown starts only the BLE replacement; LAN replacement still waits.
        firstBle.ReleaseExit.TrySetResult();
        await bleStop.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await replacementBle.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(1, replacementBle.SessionsStarted);
        Assert.Equal(0, replacementLan.SessionsStarted);

        // Releasing LAN teardown starts the LAN replacement.
        firstLan.ReleaseExit.TrySetResult();
        await lanStop.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await replacementLan.SessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(1, replacementLan.SessionsStarted);

        replacementBle.ReleaseExit.TrySetResult();
        replacementLan.ReleaseExit.TrySetResult();
        await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }
    [Fact]
    public void LightOutputFactory_EndpointKeys_NormalizesBleMacsLanIpsAndLanDeviceIds()
    {
        var bleColon = new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:01" };
        var bleHyphenLower = new DeviceConfig { Transport = TransportKind.Ble, Address = " a4-c1-38-00-00-01 " };
        var bleBlank = new DeviceConfig { Transport = TransportKind.Ble, Address = "   " };

        Assert.Equal(["ble:A4:C1:38:00:00:01"], LightOutputFactory.EndpointKeys(bleColon));
        Assert.Equal(LightOutputFactory.EndpointKeys(bleColon), LightOutputFactory.EndpointKeys(bleHyphenLower));
        Assert.Empty(LightOutputFactory.EndpointKeys(bleBlank));

        var lanWithId = new DeviceConfig
        {
            Transport = TransportKind.Lan,
            Address = " 192.168.1.10 ",
            LanDeviceId = " aa:bb:cc:dd:ee:ff:00:11 ",
        };
        Assert.Equal(["lan-ip:192.168.1.10", "lan-id:AA:BB:CC:DD:EE:FF:00:11"], LightOutputFactory.EndpointKeys(lanWithId));

        var lanIpv6 = new DeviceConfig
        {
            Transport = TransportKind.Lan,
            Address = "FE80:0:0:0:0:0:0:1",
        };
        Assert.Equal(["lan-ip:fe80::1"], LightOutputFactory.EndpointKeys(lanIpv6));

        var lanFallback = new DeviceConfig
        {
            Transport = TransportKind.Lan,
            Address = " my-light.local ",
        };
        Assert.Equal(["lan-ip:MY-LIGHT.LOCAL"], LightOutputFactory.EndpointKeys(lanFallback));
    }

    [Fact]
    public async Task SyncEngine_UnrelatedBleAndLanLights_StartImmediatelyWhileSlowBleLightStops()
    {
        var ct = TestContext.Current.CancellationToken;
        var slowDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowLink = new SlowDisposeBleLink(slowDisposing, slowDisposeGate.Task);
        var unrelatedBleLink = new FakeBleLink();

        var platform = new DelegateBluetoothPlatform((address, _) =>
            BleAddress.Normalize(address) == "A4:C1:38:00:00:01" ? slowLink : unrelatedBleLink);

        var listenPort = LanTransportTests.FreeUdpPort();
        using var fakeLan = new FakeGoveeLanDevice(listenPort);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = listenPort,
            CommandPort = fakeLan.CommandPort,
            ScanPort = fakeLan.ScanPort,
            UseMulticast = false,
            UseBroadcast = false,
        });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "ble-slow",
            Name = "Slow BLE",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => slowLink.Connected, 3000));

        // Disable the slow BLE light so its DisposeAsync blocks indefinitely on slowDisposeGate.
        config.Devices[0].Enabled = false;
        engine.UpdateConfig(config);
        await slowDisposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Add both an unrelated BLE light and an unrelated LAN light while slowLink is still blocked in DisposeAsync.
        config.Devices.Add(new DeviceConfig
        {
            Id = "ble-fast",
            Name = "Fast BLE",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:02",
            BleMode = BleStreamMode.SingleColor,
            SegmentCount = 1,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "lan-fast",
            Name = "Fast LAN",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            LanMode = LanStreamMode.Razer,
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        var sw = Stopwatch.StartNew();
        engine.UpdateConfig(config);

        // Both unrelated lights must start and connect without waiting for slowDisposeGate.
        Assert.True(SpinWait.SpinUntil(() => unrelatedBleLink.Connects == 1, 2000), "unrelated BLE light was blocked by slow stop");
        var bleElapsed = sw.Elapsed;
        Assert.True(
            SpinWait.SpinUntil(() => engine.Outputs.Any(o => o.Device.Id == "lan-fast" && o.State == OutputState.Running), 2000),
            "unrelated LAN light was blocked by slow stop");
        var lanElapsed = sw.Elapsed;

        Assert.False(slowDisposeGate.Task.IsCompleted);
        Assert.True(bleElapsed < TimeSpan.FromMilliseconds(500), $"unrelated BLE startup took {bleElapsed.TotalMilliseconds:0.0} ms");
        Assert.True(lanElapsed < TimeSpan.FromMilliseconds(1500), $"unrelated LAN startup took {lanElapsed.TotalMilliseconds:0.0} ms");

        var stopTask = engine.StopAsync();
        slowDisposeGate.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task SyncEngine_SamePhysicalBleDevice_WaitsForPriorDisposeAcrossDifferentIdAndMacFormatting()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstDisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstLink = new SlowDisposeBleLink(firstDisposing, firstDisposeGate.Task);
        var finalLink = new FakeBleLink();
        var call = 0;

        var platform = new DelegateBluetoothPlatform((_, _) => Interlocked.Increment(ref call) switch
        {
            1 => firstLink,
            _ => finalLink,
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "ble-original",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:01",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => firstLink.Connected, 3000));

        // Replace with a different DeviceConfig.Id and lowercase hyphenated MAC for the same physical device.
        config.Devices.Clear();
        config.Devices.Add(new DeviceConfig
        {
            Id = "ble-readded",
            Name = "Strip Re-added",
            Transport = TransportKind.Ble,
            Address = "a4-c1-38-00-00-01",
            BleMode = BleStreamMode.SingleColor,
            SegmentCount = 1,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 1, Edge = EdgePreset.FullScreen }],
        });
        engine.UpdateConfig(config);
        await firstDisposing.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        await Task.Delay(150, ct);
        Assert.Equal(1, Volatile.Read(ref call));
        Assert.Equal(0, finalLink.Connects);

        // Rapidly reconfigure again before the first stop completes; superseded slot must never start, newest slot must wait.
        config.Devices[0].BleMode = BleStreamMode.SingleColorAlt;
        engine.UpdateConfig(config);

        await Task.Delay(100, ct);
        Assert.Equal(1, Volatile.Read(ref call));
        Assert.Equal(0, finalLink.Connects);

        firstDisposeGate.TrySetResult();
        Assert.True(SpinWait.SpinUntil(() => finalLink.Connects == 1, 3000));
        await Task.Delay(100, ct);
        Assert.Equal(2, Volatile.Read(ref call));
        Assert.Equal(1, finalLink.Connects);

        await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task SyncEngine_LanEndpointGating_WaitsOnSameIpOrLanDeviceId_StartsImmediatelyOnCorrectedDeadIp()
    {
        var ct = TestContext.Current.CancellationToken;
        var listenPort = LanTransportTests.FreeUdpPort();
        using var fakeLan = new FakeGoveeLanDevice(listenPort);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = listenPort,
            CommandPort = fakeLan.CommandPort,
            ScanPort = fakeLan.ScanPort,
            UseMulticast = false,
            UseBroadcast = false,
        });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, bluetooth: null, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "lan1",
            Name = "Desk LAN",
            Transport = TransportKind.Lan,
            Address = "127.0.0.1",
            LanMode = LanStreamMode.Razer,
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => engine.Outputs.Any(o => o.Device.Id == "lan1" && o.State == OutputState.Running), 3000));

        // 1. Reconfigure same IP from Razer -> ColorWc: replacement must wait for Razer teardown (3 disable packets) before sending colorwc.
        var disablesBefore = Volatile.Read(ref fakeLan.RazerDisables);
        config.Devices[0].LanMode = LanStreamMode.ColorWc;
        engine.UpdateConfig(config);

        var colorWcOutput = Assert.Single(engine.Outputs);
        Assert.Equal(OutputState.Stopped, colorWcOutput.State);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref fakeLan.RazerDisables) >= disablesBefore + 3, 3000));
        Assert.True(SpinWait.SpinUntil(() => fakeLan.Commands.Contains("colorwc"), 3000));

        var commands = fakeLan.Commands.ToArray();
        var lastRazerIdx = Array.FindLastIndex(commands, c => c == "razer");
        var firstColorWcIdx = Array.FindIndex(commands, c => c == "colorwc");
        Assert.True(lastRazerIdx >= 0 && firstColorWcIdx > lastRazerIdx, "expected Razer disable teardown to complete before ColorWc started");

        // 2. Reconfigure LAN light sharing the same LanDeviceId to a different IP: replacement must wait for prior Razer teardown.
        config.Devices[0].LanMode = LanStreamMode.Razer;
        config.Devices[0].LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId;
        engine.UpdateConfig(config);
        Assert.True(SpinWait.SpinUntil(() => engine.Outputs.Any(o => o.Device.Id == "lan1" && o.State == OutputState.Running), 3000));

        disablesBefore = Volatile.Read(ref fakeLan.RazerDisables);
        config.Devices[0].Address = "127.0.0.2";
        config.Devices[0].LanDeviceId = FakeGoveeLanDevice.DefaultDeviceId.ToLowerInvariant();
        engine.UpdateConfig(config);

        var sameIdReplacement = Assert.Single(engine.Outputs);
        Assert.Equal(OutputState.Stopped, sameIdReplacement.State);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref fakeLan.RazerDisables) >= disablesBefore + 3, 3000));
        Assert.True(SpinWait.SpinUntil(() => sameIdReplacement.State != OutputState.Stopped, 3000));

        // 3. Correct a dead IP address (no LanDeviceId) to a live IP: starts immediately without waiting for any unrelated stop.
        config.Devices.Clear();
        config.Devices.Add(new DeviceConfig
        {
            Id = "lan-dead",
            Name = "Dead IP Light",
            Transport = TransportKind.Lan,
            Address = "192.0.2.1",
            LanDeviceId = string.Empty,
            LanMode = LanStreamMode.Razer,
            SegmentCount = 2,
            RazerStartDelayMs = 0,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });
        engine.UpdateConfig(config);
        Assert.True(SpinWait.SpinUntil(() => engine.Outputs.Any(o => o.Device.Id == "lan-dead" && o.State != OutputState.Stopped), 3000));

        config.Devices[0].Address = "127.0.0.1";
        var sw = Stopwatch.StartNew();
        engine.UpdateConfig(config);
        Assert.True(SpinWait.SpinUntil(() => engine.Outputs.Any(o => o.Device.Id == "lan-dead" && o.State == OutputState.Running), 2000));
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1000), $"corrected LAN IP startup took {sw.Elapsed.TotalMilliseconds:0.0} ms");

        await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task SyncEngine_StopAsync_AwaitsAllPendingStopsAcrossMultipleEndpointsAndCancelsQueuedReplacements()
    {
        var ct = TestContext.Current.CancellationToken;
        var disposeGateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposingA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeGateB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposingB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var linkA = new SlowDisposeBleLink(disposingA, disposeGateA.Task);
        var linkB = new SlowDisposeBleLink(disposingB, disposeGateB.Task);
        var replacementA = new FakeBleLink();
        var callsA = 0;

        var platform = new DelegateBluetoothPlatform((address, _) =>
        {
            var normalized = BleAddress.Normalize(address);
            if (normalized == "A4:C1:38:00:00:11")
            {
                return Interlocked.Increment(ref callsA) == 1 ? linkA : replacementA;
            }

            return linkB;
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var engine = new SyncEngine(new PortableCaptureProvider(), new LightOutputFactory(lan, platform, NullLog.Instance), NullLog.Instance);

        var config = new AppConfig();
        config.Capture.Backend = CaptureBackendKind.TestRainbow;
        config.Devices.Add(new DeviceConfig
        {
            Id = "devA",
            Name = "Strip A",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:11",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });
        config.Devices.Add(new DeviceConfig
        {
            Id = "devB",
            Name = "Strip B",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:12",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 2,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 2, Edge = EdgePreset.FullScreen }],
        });

        engine.Start(config);
        Assert.True(SpinWait.SpinUntil(() => linkA.Connected && linkB.Connected, 3000));

        // Trigger slow stops on two independent endpoints, plus a queued replacement on devA.
        config.Devices[0].BleMode = BleStreamMode.SingleColor;
        config.Devices[1].Enabled = false;
        engine.UpdateConfig(config);
        await Task.WhenAll(disposingA.Task, disposingB.Task).WaitAsync(TimeSpan.FromSeconds(3), ct);

        var stopTask = engine.StopAsync();
        await Task.Delay(100, ct);
        Assert.False(stopTask.IsCompleted);

        // Releasing only endpoint A must not allow StopAsync to return while endpoint B is still stopping.
        disposeGateA.TrySetResult();
        await Task.Delay(100, ct);
        Assert.False(stopTask.IsCompleted);

        disposeGateB.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await Task.Delay(150, ct);
        Assert.Equal(0, replacementA.Connects);
        Assert.Empty(engine.Outputs);
    }


    [Fact]
    public async Task DeviceTestRunner_SegmentCountChange_UpdatesBufferAndSettingsWithoutReconnecting()
    {
        var link = new FakeBleLink { MaxWriteLength = 100 };
        var platform = new DelegateBluetoothPlatform((_, _) => link);
        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions { UseMulticast = false, UseBroadcast = false, ListenPort = LanTransportTests.FreeUdpPort() });
        await using var runner = new DeviceTestRunner(new LightOutputFactory(lan, platform, NullLog.Instance));

        var device = new DeviceConfig
        {
            Id = "strip1",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:02",
            BleMode = BleStreamMode.RazerExperimental,
            SegmentCount = 3,
            TurnOnWhenSyncStarts = false,
        };

        await runner.RunAsync(device, TestPattern.Red);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.Length == 7 + (3 * 3)), 3000));
        Assert.Equal(1, link.Connects);

        // Increase segment count while test is running (same ConnectionKey).
        device.SegmentCount = 6;
        await runner.RunAsync(device, TestPattern.Blue);
        Assert.True(SpinWait.SpinUntil(() => link.Frames.Any(f => f.Length == 7 + (6 * 3)), 3000));
        Assert.Equal(1, link.Connects);
        Assert.Equal(6, runner.Output!.Device.SegmentCount);

        await runner.StopAsync();
        Assert.Null(runner.Output);
    }

    [Fact]
    public async Task BleConnectGate_SerializesManyLightsWithoutThunderingHerd()
    {
        var tracker = new ConnectTracker();
        var gate = new SemaphoreSlim(1, 1);
        var stuck = new FakeBleLink { ConnectDelay = TimeSpan.FromSeconds(10), Tracker = tracker };
        var healthyLinks = Enumerable.Range(0, 4)
            .Select(_ => new FakeBleLink { ConnectDelay = TimeSpan.FromMilliseconds(40), Tracker = tracker })
            .ToArray();

        var stuckOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:10", TurnOnWhenSyncStarts = false },
            stuck,
            NullLog.Instance,
            gate)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
        };

        var healthyOutputs = healthyLinks.Select((l, i) => new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = $"A4:C1:38:00:00:1{i + 1}", TurnOnWhenSyncStarts = false },
            l,
            NullLog.Instance,
            gate)
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
        }).ToArray();

        try
        {
            stuckOutput.Start();
            foreach (var output in healthyOutputs)
            {
                output.Start();
            }

            Assert.True(SpinWait.SpinUntil(() => healthyLinks.All(l => l.Connects >= 1), 5000));
            Assert.Equal(0, stuck.Connects);
            Assert.Equal(1, tracker.MaxConcurrent);
        }
        finally
        {
            await stuckOutput.DisposeAsync();
            foreach (var output in healthyOutputs)
            {
                await output.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task BleConnectTimeout_InvalidatesCachedServices()
    {
        var ct = TestContext.Current.CancellationToken;
        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new FakeBleLink
        {
            ConnectDelay = TimeSpan.FromSeconds(10),
            OnInvalidateCachedServices = () => invalidated.TrySetResult(),
        };

        await using var output = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:21", TurnOnWhenSyncStarts = false },
            link,
            NullLog.Instance)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
        };

        output.Start();

        await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(Volatile.Read(ref link.InvalidateCachedServicesCalls) >= 1);
        Assert.Equal(0, Volatile.Read(ref link.Connects));
    }

    [Fact]
    public async Task BleConnectCallerCancellation_DoesNotInvalidateCachedServices()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new FakeBleLink
        {
            ConnectDelay = TimeSpan.FromSeconds(10),
            OnConnectStarted = () => connectStarted.TrySetResult(),
        };

        var output = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:22", TurnOnWhenSyncStarts = false },
            link,
            NullLog.Instance)
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };

        output.Start();
        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await output.DisposeAsync();

        Assert.Equal(0, Volatile.Read(ref link.InvalidateCachedServicesCalls));
        Assert.Equal(0, Volatile.Read(ref link.Connects));
    }

    [Fact]
    public async Task BleConnectGate_PrepareAsyncRunsOutsideGate_SoOfflineLightNeverBlocksHealthyLight()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new SemaphoreSlim(1, 1);
        var prepareStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = new SlowPrepareBleLink(prepareStarted);
        var healthy = new FakeBleLink();

        await using var offlineOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:51", TurnOnWhenSyncStarts = false },
            offline,
            NullLog.Instance,
            gate);
        await using var healthyOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:52", TurnOnWhenSyncStarts = false },
            healthy,
            NullLog.Instance,
            gate);

        var sawWaiting = false;
        healthyOutput.StatusChanged += (_, _) =>
        {
            if (healthyOutput.Status.StartsWith("Waiting for another", StringComparison.Ordinal))
            {
                sawWaiting = true;
            }
        };

        offlineOutput.Start();
        await prepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Offline light is waiting for an advertisement in PrepareAsync, so the connect gate must stay free.
        Assert.Equal(1, gate.CurrentCount);

        healthyOutput.Start();
        Assert.True(SpinWait.SpinUntil(() => healthy.Connects == 1, 2000), healthyOutput.Status);
        Assert.False(sawWaiting);
        Assert.Equal(0, offline.Connects);
    }

    [Fact]
    public async Task BleConnectGate_ReleasesBeforeNegotiateAsync_SoHandshakeDoesNotBlockNextLight()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new SemaphoreSlim(1, 1);
        var negotiateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNegotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var negotiating = new SlowNegotiateBleLink(negotiateStarted, releaseNegotiate.Task);
        var second = new FakeBleLink();

        await using var firstOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:61", BleEncryption = BleEncryptionMode.Auto, TurnOnWhenSyncStarts = false },
            negotiating,
            NullLog.Instance,
            gate);
        await using var secondOutput = new BleLightOutput(
            new DeviceConfig { Transport = TransportKind.Ble, Address = "A4:C1:38:00:00:62", TurnOnWhenSyncStarts = false },
            second,
            NullLog.Instance,
            gate);

        firstOutput.Start();
        await negotiateStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Once GATT ConnectAsync is done and firstOutput is reading version / negotiating, the gate is already released.
        Assert.Equal(1, gate.CurrentCount);

        secondOutput.Start();
        Assert.True(SpinWait.SpinUntil(() => second.Connects == 1, 2000), secondOutput.Status);

        releaseNegotiate.TrySetResult();
    }

    [Fact]
    public async Task BleLightOutput_PrioritizesHighThroughputForMultiSegmentLightsOnly()
    {
        var recorded = new ConcurrentDictionary<string, bool>();
        var links = new DelegateBluetoothPlatform((address, highThroughput) =>
        {
            recorded[address] = highThroughput;
            return new FakeBleLink();
        });

        var strip = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:21",
            SegmentCount = 15,
            BleMode = BleStreamMode.Segments,
            TurnOnWhenSyncStarts = false,
        };
        var bulb = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:22",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            TurnOnWhenSyncStarts = false,
        };

        await using var stripOut = new BleLightOutput(strip, links, NullLog.Instance);
        await using var bulbOut = new BleLightOutput(bulb, links, NullLog.Instance);
        stripOut.Start();
        bulbOut.Start();

        Assert.True(SpinWait.SpinUntil(() => recorded.Count == 2, 3000));
        Assert.True(recorded[strip.Address]);
        Assert.False(recorded[bulb.Address]);
    }

    [Fact]
    public async Task BleLightOutput_WriteTimeout_CancelsTokenPassedToLink()
    {
        var writeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new HangingWriteBleLink(writeCancelled);
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:31",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColor,
            TurnOnWhenSyncStarts = true,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(100),
        };
        output.Start();

        await writeCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BleLightOutput_NegotiateAsync_FailsFastOnDisconnect()
    {
        var link = new DisconnectDuringHandshakeBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:32",
            SegmentCount = 1,
            BleEncryption = BleEncryptionMode.On,
            TurnOnWhenSyncStarts = false,
        };

        var sw = Stopwatch.StartNew();
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Retrying, 2000), output.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"handshake disconnect took {sw.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public async Task BleLightOutput_ReadVersionIOException_RetriesWithoutPlaintextFallbackOrNoReplyMessage()
    {
        var link = new TransientVersionReadErrorBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:33",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColor,
            BleEncryption = BleEncryptionMode.Auto,
            TurnOnWhenSyncStarts = false,
        };

        var transitions = new ConcurrentQueue<(OutputState State, string Status)>();
        var sawRetrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.StatusChanged += (_, _) =>
        {
            var entry = (output.State, output.Status);
            transitions.Enqueue(entry);
            if (entry.State == OutputState.Retrying)
            {
                sawRetrying.TrySetResult();
            }
        };

        output.Start();
        await sawRetrying.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        var beforeRetry = transitions.ToArray();
        Assert.DoesNotContain(beforeRetry, t => t.State == OutputState.Running);
        Assert.DoesNotContain(beforeRetry, t => t.Status == BleLightOutput.NoReplyMessage);
        Assert.Equal(0, link.WritesDuringFailedAttempt);

        // On retry, ReadVersionAsync succeeds with v2 and encrypted streaming runs normally.
        var color = new Rgb(120, 45, 200);
        var expectedFrame = GoveeBle.ManualColor(color, GoveeBle.ModeManual);
        Assert.True(
            await LanTransportTests.PumpUntil(
                output,
                [color],
                () => link.Inner.Frames.Any(f => f.SequenceEqual(expectedFrame)),
                TimeSpan.FromSeconds(5)),
            $"expected encrypted recovery after version read retry (status: {output.Status})");
        Assert.Equal(OutputState.Running, output.State);
        Assert.True(link.Inner.Connects >= 2);
        Assert.DoesNotContain(transitions, t => t.Status == BleLightOutput.NoReplyMessage);
    }

    [Fact]
    public async Task BleLightOutput_ReadVersionNull_ConnectsInPlaintextMode()
    {
        var link = new FakeBleLink { Encrypted = false };
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:34",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColor,
            BleEncryption = BleEncryptionMode.Auto,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        var color = new Rgb(12, 34, 56);
        var expectedFrame = GoveeBle.ManualColor(color, GoveeBle.ModeManual);
        Assert.True(
            await LanTransportTests.PumpUntil(
                output,
                [color],
                () => link.Frames.Any(f => f.SequenceEqual(expectedFrame)),
                TimeSpan.FromSeconds(5)),
            $"expected plaintext colour frame when 2b12 is absent (status: {output.Status})");
        Assert.Equal(OutputState.Running, output.State);
        Assert.Equal(1, link.Connects);
    }

    [Fact]
    public async Task BleLightOutput_NegotiateAsync_FailsFastOnDisconnectDuringVersionRead()
    {
        var link = new DisconnectDuringVersionReadBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:35",
            SegmentCount = 1,
            BleEncryption = BleEncryptionMode.Auto,
            TurnOnWhenSyncStarts = false,
        };

        var sawRunning = false;
        var sw = Stopwatch.StartNew();
        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.StatusChanged += (_, _) =>
        {
            if (output.State == OutputState.Running)
            {
                sawRunning = true;
            }
        };
        output.Start();

        Assert.True(SpinWait.SpinUntil(() => output.State == OutputState.Retrying, 2000), output.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"version read disconnect took {sw.Elapsed.TotalSeconds:0.0} s");
        Assert.False(sawRunning);
        Assert.Equal(0, link.Writes);
        Assert.NotEqual(BleLightOutput.NoReplyMessage, output.Status);
    }

    [Fact]
    public async Task BleLightOutput_RazerExperimentalEncrypted_RespectsAttMtuWithEncryptionOverhead()
    {
        // 40-byte ATT write MTU minus 20-byte AES-GCM overhead (4 counter + 16 tag) = 20 plain bytes -> 4 colours (19 plain bytes, 39 sealed).
        var link = new FakeBleLink { Encrypted = true, AcceptTagLength = 16, MaxWriteLength = 40 };
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:41",
            SegmentCount = 12,
            BleMode = BleStreamMode.RazerExperimental,
            BleEncryption = BleEncryptionMode.On,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        Rgb red = new(255, 0, 0), blue = new(0, 0, 255);
        Rgb[] colors = [red, red, red, red, red, red, blue, blue, blue, blue, blue, blue];
        Assert.True(await LanTransportTests.PumpUntil(output, colors, () => link.Frames.Count >= 2, TimeSpan.FromSeconds(5)));

        var frames = link.Frames.ToArray();
        Assert.Equal(GoveeRazer.Enable.ToArray(), frames[0]);
        Assert.Equal(GoveeRazer.Frame([red, red, blue, blue], gradient: false), frames[1]);
    }

    [Theory]
    [InlineData(BleStreamMode.Segments)]
    [InlineData(BleStreamMode.SingleColorAlt)]
    [InlineData(BleStreamMode.RazerExperimental)]
    public async Task BleLightOutput_SendsKeepAlivePeriodically_EvenWhileStreamingColours(BleStreamMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new FakeBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:42",
            SegmentCount = mode == BleStreamMode.SingleColorAlt ? 1 : 2,
            BleMode = mode,
            BlePacketsPerSecond = 40,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance)
        {
            KeepAliveInterval = TimeSpan.FromMilliseconds(120),
        };
        output.Start();

        var keepAlive = GoveeBle.KeepAlive();
        var razerEnable = GoveeRazer.Enable.ToArray();
        var step = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        static bool IsKeepAlive(byte[] f, byte[] ka) => f.SequenceEqual(ka);
        static bool IsColorFrame(byte[] f, byte[] ka, byte[] enable) => !f.SequenceEqual(ka) && !f.SequenceEqual(enable);

        while (DateTime.UtcNow < deadline)
        {
            step++;
            var c1 = new Rgb((byte)(step * 37 % 256), (byte)(step * 73 % 256), (byte)(step * 113 % 256));
            var c2 = new Rgb((byte)(step * 53 % 256), (byte)(step * 97 % 256), (byte)(step * 131 % 256));
            output.Submit(device.SegmentCount == 1 ? [c1] : [c1, c2]);

            var snapshot = link.Frames.ToArray();
            if (snapshot.Count(f => IsKeepAlive(f, keepAlive)) >= 2
                && snapshot.Count(f => IsColorFrame(f, keepAlive, razerEnable)) >= 5)
            {
                break;
            }

            await Task.Delay(15, ct);
        }

        var frames = link.Frames.ToArray();
        var keepAliveCount = frames.Count(f => IsKeepAlive(f, keepAlive));
        var colorCount = frames.Count(f => IsColorFrame(f, keepAlive, razerEnable));
        Assert.True(keepAliveCount >= 2, $"expected >= 2 keep-alives during active {mode} streaming, got {keepAliveCount}");
        Assert.True(colorCount >= 5, $"expected >= 5 colour frames during active {mode} streaming, got {colorCount}");
    }

    [Fact]
    public void ModelCatalogAndMatcher_SupportH617CAndNonHexSkus()
    {
        var h617c = ModelCatalog.Find("H617C");
        Assert.NotNull(h617c);
        Assert.Equal(15, h617c.Segments);
        Assert.Null(h617c.LanMode);
        Assert.Equal(BleStreamMode.Segments, h617c.BleMode);

        Assert.Equal("H617C", ModelCatalog.ExtractSku("Govee_H617C_6B18"));
        Assert.Equal("H619Z", ModelCatalog.ExtractSku("Govee_H619Z_1234"));
        Assert.Equal("H70G1", ModelCatalog.ExtractSku("ihoment_H70G1_ABCD"));
        Assert.Null(ModelCatalog.ExtractSku("Hello World"));

        Assert.True(GoveeNameMatcher.LooksAutomatic("Govee_H619Z_1234", "H619Z"));
        var matched = GoveeNameMatcher.Match(
            [new GoveeName { DeviceId = "AA:BB:CC:DD:EE:FF:12:34", Sku = "H619Z", Name = "Desk Strip" }],
            [new LightIdentity(null, null, "H619Z", "Govee_H619Z_1234")]);
        Assert.Equal("Desk Strip", matched[0]);
    }

    [Fact]
    public void ConfigStore_Normalize_ResetsUndefinedSyncModeToPart()
    {
        var config = ConfigStore.Deserialize("""{"color":{"syncMode":7}}""");
        Assert.False(Enum.IsDefined(config.Color.SyncMode));
        ConfigStore.Normalize(config);
        Assert.Equal(SyncMode.Part, config.Color.SyncMode);

        var all = ConfigStore.Deserialize("""{"color":{"syncMode":"All"}}""");
        ConfigStore.Normalize(all);
        Assert.Equal(SyncMode.All, all.Color.SyncMode);
    }

    [Fact]
    public void ConfigStore_Normalize_HandlesNullsNaNInfinityAndOutOfRangeValues()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sparkie-norm-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
            {
              "capture": { "sampleWidth": -10, "targetFps": 500 },
              "color": { "saturation": -5, "gamma": 0, "brightness": 5, "smoothingMs": -1, "blackThreshold": 999, "fastChangeThreshold": -5 },
              "devices": [
                null,
                {
                  "id": "",
                  "name": null,
                  "address": null,
                  "segmentCount": 0,
                  "maxFps": 999,
                  "blePacketsPerSecond": 0,
                  "razerStartDelayMs": -50,
                  "brightness": 3.0,
                  "runs": [null],
                  "groups": [null]
                }
              ],
              "extraLanAddresses": ["", " ", "192.168.1.50"],
              "goveeNames": [null, { "name": "" }, { "name": "Lamp" }]
            }
            """);

            var config = ConfigStore.Load(path, out var problem);
            Assert.Null(problem);
            Assert.Equal(16, config.Capture.SampleWidth);
            Assert.Equal(120, config.Capture.TargetFps);
            Assert.Equal(0, config.Color.Saturation);
            Assert.Equal(0.1, config.Color.Gamma);
            Assert.Equal(1.0, config.Color.Brightness);
            Assert.Equal(0, config.Color.SmoothingMs);
            Assert.Equal(255, config.Color.BlackThreshold);
            Assert.Equal(0, config.Color.FastChangeThreshold);

            var device = Assert.Single(config.Devices);
            Assert.False(string.IsNullOrWhiteSpace(device.Id));
            Assert.Equal("Govee light", device.Name);
            Assert.Equal(string.Empty, device.Address);
            Assert.Equal(1, device.SegmentCount);
            Assert.Equal(120, device.MaxFps);
            Assert.Equal(1, device.BlePacketsPerSecond);
            Assert.Equal(0, device.RazerStartDelayMs);
            Assert.Equal(1.0, device.Brightness);
            Assert.Empty(device.Runs);
            Assert.Empty(device.Groups);
            Assert.Single(config.ExtraLanAddresses, "192.168.1.50");
            Assert.Single(config.GoveeNames);

            // Also verify NaN / Infinity sanitization directly.
            config.Color.Saturation = double.NaN;
            config.Color.Gamma = double.PositiveInfinity;
            config.Color.Brightness = double.NegativeInfinity;
            config.Color.SmoothingMs = double.NaN;
            device.Brightness = double.NaN;
            device.RedGain = double.PositiveInfinity;
            device.GreenGain = double.NegativeInfinity;
            device.BlueGain = double.NaN;

            ConfigStore.Normalize(config);
            Assert.True(double.IsFinite(config.Color.Saturation));
            Assert.True(double.IsFinite(config.Color.Gamma));
            Assert.True(double.IsFinite(config.Color.Brightness));
            Assert.True(double.IsFinite(config.Color.SmoothingMs));
            Assert.True(double.IsFinite(device.Brightness));
            Assert.True(double.IsFinite(device.RedGain));
            Assert.True(double.IsFinite(device.GreenGain));
            Assert.True(double.IsFinite(device.BlueGain));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task GoveeLanClient_CoalescesConcurrentLocateScansAndDisposesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = LanTransportTests.FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        });

        var locates = Enumerable.Range(0, 5)
            .Select(i => client.LocateAsync($"AA:BB:CC:DD:EE:FF:00:0{i}", TimeSpan.FromMilliseconds(350), ct))
            .ToArray();

        var results = await Task.WhenAll(locates);
        Assert.All(results, Assert.Null);
        Assert.Equal(1, client.ScanCount);

        client.RefreshMulticast();

        // Disposal must wake any pending LocateAsync immediately and be idempotent.
        var pending = client.LocateAsync("AA:BB:CC:DD:EE:FF:99:99", TimeSpan.FromSeconds(30), ct);
        client.Dispose();
        client.Dispose();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));
    }

    [Fact]
    public async Task GoveeCloudClient_WrapsBodyReadTimeoutAsGoveeCloudException()
    {
        using var http = new HttpClient(new BodyTimeoutHandler());
        var client = new GoveeCloudClient(http);
        await Assert.ThrowsAsync<GoveeCloudException>(() => client.GetNamesAsync("valid-key", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BleLightOutput_HighKeepAliveEchoRtt_PausesToDrainQueueAndSendsNewestFrameOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new EchoControllableBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:71",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            BlePacketsPerSecond = 40,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance)
        {
            KeepAliveInterval = TimeSpan.FromMilliseconds(550),
            EchoDrainThreshold = TimeSpan.FromMilliseconds(120),
        };

        var keepAliveSignal = link.PrepareNextKeepAliveSignal();
        output.Start();
        output.Submit([new Rgb(10, 0, 0)]);

        // Wait for the first AA 01 keep-alive probe to go out.
        await keepAliveSignal.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Simulate 260 ms of queued packets inside the OS BLE stack before the AA 01 echo returns (> 120 ms threshold).
        await Task.Delay(260, ct);
        var colorCountBeforeDrain = link.ColorFrames.Count;
        var drainStartedAt = Stopwatch.GetTimestamp();
        link.RaiseKeepAliveEcho();

        // While the ~221 ms (260 * 0.85) drain pause is active, submit intermediate stale frames followed by newest.
        Rgb stale1 = new(20, 0, 0), stale2 = new(30, 0, 0), stale3 = new(40, 0, 0), newest = new(99, 200, 50);
        output.Submit([stale1]);
        await Task.Delay(25, ct);
        output.Submit([stale2]);
        await Task.Delay(25, ct);
        output.Submit([stale3]);
        await Task.Delay(25, ct);
        output.Submit([newest]);

        // Still inside the ~221 ms drain window (~75 ms elapsed): no colour packet may have leaked out yet.
        Assert.Equal(colorCountBeforeDrain, link.ColorFrames.Count);

        // Once the drain deadline passes, the newest colour frame must go out immediately without any stale intermediate frames.
        Assert.True(
            SpinWait.SpinUntil(() => link.ColorFrames.Any(c => c.Color == newest), 2500),
            "expected newest frame after queue drain completed");

        var sentNewest = link.ColorFrames.First(c => c.Color == newest);
        var drainObserved = Stopwatch.GetElapsedTime(drainStartedAt, sentNewest.Timestamp);
        Assert.True(drainObserved >= TimeSpan.FromMilliseconds(160), $"expected >= 160 ms drain pause, got {drainObserved.TotalMilliseconds:0.0} ms");
        Assert.DoesNotContain(link.ColorFrames, c => c.Color == stale1 || c.Color == stale2 || c.Color == stale3);
    }

    [Fact]
    public async Task BleLightOutput_MissingKeepAliveEchoAfterPriorEcho_FencesWritesBrieflyAndRecoversCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new EchoControllableBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:72",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            BlePacketsPerSecond = 40,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance)
        {
            KeepAliveInterval = TimeSpan.FromMilliseconds(550),
            EchoFenceDelay = TimeSpan.FromMilliseconds(100),
            EchoFenceMaxWait = TimeSpan.FromMilliseconds(360),
        };

        var firstKeepAlive = link.PrepareNextKeepAliveSignal();
        output.Start();
        output.Submit([new Rgb(15, 15, 15)]);

        // Echo the first AA 01 immediately (< 70 ms RTT) so BleLightOutput learns this light supports AA 01 echoes.
        await firstKeepAlive.WaitAsync(TimeSpan.FromSeconds(3), ct);
        var secondKeepAlive = link.PrepareNextKeepAliveSignal();
        link.RaiseKeepAliveEcho();

        // Wait for the second AA 01 and drop its notification completely.
        await secondKeepAlive.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Wait past EchoFenceDelay (100 ms) so the hard hardware queue fence activates.
        await Task.Delay(140, ct);
        var countAtFence = link.ColorFrames.Count;
        var fencedColor = new Rgb(77, 144, 211);
        output.Submit([fencedColor]);

        // While inside [100 ms .. 360 ms], colour writes must remain paused waiting for the echo.
        await Task.Delay(100, ct);
        Assert.Equal(countAtFence, link.ColorFrames.Count);

        // Once EchoFenceMaxWait (360 ms) expires, awaitingKeepAliveEcho clears so a dropped notification never stalls sync.
        Assert.True(
            SpinWait.SpinUntil(() => link.ColorFrames.Any(c => c.Color == fencedColor), 2000),
            "expected streaming to recover cleanly after EchoFenceMaxWait");
        Assert.Equal(OutputState.Running, output.State);
        Assert.Equal(1, link.Connects);
    }

    [Fact]
    public async Task BleLightOutput_SiblingConnectingOnSharedGate_ThrottlesPacketRateUntilConnected()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new SemaphoreSlim(1, 1);
        var streamingLink = new FakeBleLink();
        var connectingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectingLink = new ControlledConnectBleLink(connectingStarted, releaseConnect.Task);

        var streamingDevice = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:73",
            SegmentCount = 4,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 40,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };
        var connectingDevice = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:74",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            TurnOnWhenSyncStarts = false,
        };

        await using var streamingOutput = new BleLightOutput(streamingDevice, streamingLink, NullLog.Instance, gate);
        await using var connectingOutput = new BleLightOutput(connectingDevice, connectingLink, NullLog.Instance, gate);

        streamingOutput.Start();
        Assert.True(SpinWait.SpinUntil(() => streamingOutput.State == OutputState.Running, 3000));

        // Sibling enters ConnectGattAsync and holds the shared connect gate (gate.CurrentCount == 0).
        connectingOutput.Start();
        await connectingStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(0, gate.CurrentCount);

        // Let any already-scheduled 25 ms slot complete before measuring the throttled window.
        await Task.Delay(60, ct);
        var beforeThrottled = streamingLink.Frames.Count;
        var step = 0;
        var throttledEnd = DateTime.UtcNow + TimeSpan.FromMilliseconds(650);
        while (DateTime.UtcNow < throttledEnd)
        {
            step++;
            var b = (byte)(step * 31 % 256);
            streamingOutput.Submit([new Rgb(b, 0, 0), new Rgb(0, b, 0), new Rgb(0, 0, b), new Rgb(b, b, 0)]);
            await Task.Delay(20, ct);
        }

        var writesWhileConnecting = streamingLink.Frames.Count - beforeThrottled;
        // At 4 pkt/s (250 ms slot), 650 ms allows at most ~4 packets (vs ~26 packets unthrottled at 40 pkt/s).
        Assert.InRange(writesWhileConnecting, 1, 5);

        // Release the sibling's GATT connect so the gate opens again, and verify full throughput resumes.
        releaseConnect.TrySetResult();
        Assert.True(SpinWait.SpinUntil(() => gate.CurrentCount == 1, 2000));

        var beforeResumed = streamingLink.Frames.Count;
        var resumedEnd = DateTime.UtcNow + TimeSpan.FromMilliseconds(450);
        while (DateTime.UtcNow < resumedEnd)
        {
            step++;
            var b = (byte)(step * 37 % 256);
            streamingOutput.Submit([new Rgb(b, 10, 0), new Rgb(0, b, 10), new Rgb(10, 0, b), new Rgb(b, b, 10)]);
            await Task.Delay(15, ct);
        }

        var writesAfterConnected = streamingLink.Frames.Count - beforeResumed;
        Assert.True(writesAfterConnected >= 8, $"expected high packet rate to resume after sibling connected, got {writesAfterConnected}");
    }

    [Fact]
    public async Task BleLightOutput_SlowWriteBackpressureAndConnectionInterval_SpaceNextSlotAfterWriteCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        var slowLink = new SlowWriteBleLink(writeDelay: TimeSpan.FromMilliseconds(50));
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:75",
            SegmentCount = 2,
            BleMode = BleStreamMode.Segments,
            BlePacketsPerSecond = 50, // 20 ms nominal slot (< 50 ms write duration!)
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, slowLink, NullLog.Instance);
        output.Start();

        var step = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline && slowLink.WriteSpans.Count < 4)
        {
            step++;
            var b = (byte)(step * 43 % 256);
            output.Submit([new Rgb(b, 0, 0), new Rgb(0, b, 0)]);
            await Task.Delay(15, ct);
        }

        var spans = slowLink.WriteSpans.ToArray();
        Assert.True(spans.Length >= 4, $"expected >= 4 slow writes, got {spans.Length}");

        // Post-write backpressure spacing (writeDuration > 20 ms -> Max(slot, writeDuration * 1.5) = ~75+ ms AFTER end of write),
        // rather than bursting with 0 ms delay because pre-booked nextSlot was already in the past.
        for (var i = 1; i < spans.Length; i++)
        {
            var postWriteGap = Stopwatch.GetElapsedTime(spans[i - 1].End, spans[i].Start);
            Assert.True(
                postWriteGap >= TimeSpan.FromMilliseconds(60),
                $"expected post-write backpressure gap >= 60 ms after slow write, got {postWriteGap.TotalMilliseconds:0.0} ms");
        }

        // Also verify negotiated ConnectionIntervalMs caps effective packet rate conservatively.
        var intervalLink = new SlowWriteBleLink(writeDelay: TimeSpan.Zero) { ConnectionIntervalMs = 80.0 };
        await using var intervalOutput = new BleLightOutput(device, intervalLink, NullLog.Instance);
        intervalOutput.Start();

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline && intervalLink.WriteSpans.Count < 5)
        {
            step++;
            var b = (byte)(step * 29 % 256);
            intervalOutput.Submit([new Rgb(b, 20, 0), new Rgb(0, 20, b)]);
            await Task.Delay(15, ct);
        }

        var intervalSpans = intervalLink.WriteSpans.ToArray();
        Assert.True(intervalSpans.Length >= 5, $"expected >= 5 interval-capped writes, got {intervalSpans.Length}");
        for (var i = 1; i < intervalSpans.Length; i++)
        {
            // 80 ms * 0.75 = 60 ms minimum slot (~16.7 pkt/s cap vs configured 50 pkt/s).
            var gap = Stopwatch.GetElapsedTime(intervalSpans[i - 1].End, intervalSpans[i].Start);
            Assert.True(gap >= TimeSpan.FromMilliseconds(50), $"expected >= 50 ms interval-capped gap, got {gap.TotalMilliseconds:0.0} ms");
        }
    }

    [Fact]
    public async Task BleLightOutput_SingleColorAlt_CapsRgb255At254AndPreservesLowerValues()
    {
        var link = new FakeBleLink();
        var device = new DeviceConfig
        {
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:76",
            SegmentCount = 1,
            BleMode = BleStreamMode.SingleColorAlt,
            BlePacketsPerSecond = 60,
            MaxFps = 60,
            TurnOnWhenSyncStarts = false,
        };

        await using var output = new BleLightOutput(device, link, NullLog.Instance);
        output.Start();

        var expectedWhite = GoveeBle.ManualColor(new Rgb(254, 254, 254), GoveeBle.ModeManualAlt);
        Assert.True(
            await LanTransportTests.PumpUntil(
                output,
                [new Rgb(255, 255, 255)],
                () => link.Frames.Any(f => f.SequenceEqual(expectedWhite)),
                TimeSpan.FromSeconds(5)),
            "expected Rgb(255, 255, 255) to be capped to 33 05 0D FE FE FE");

        var unchanged = new Rgb(254, 128, 0);
        var expectedUnchanged = GoveeBle.ManualColor(unchanged, GoveeBle.ModeManualAlt);
        Assert.True(
            await LanTransportTests.PumpUntil(
                output,
                [unchanged],
                () => link.Frames.Any(f => f.SequenceEqual(expectedUnchanged)),
                TimeSpan.FromSeconds(5)),
            "expected RGB values <= 254 to remain unchanged in 33 05 0D frame");

        var mixed = new Rgb(255, 64, 254);
        var expectedMixed = GoveeBle.ManualColor(new Rgb(254, 64, 254), GoveeBle.ModeManualAlt);
        Assert.True(
            await LanTransportTests.PumpUntil(
                output,
                [mixed],
                () => link.Frames.Any(f => f.SequenceEqual(expectedMixed)),
                TimeSpan.FromSeconds(5)),
            "expected only channels at 255 to be capped to 254 in 33 05 0D frame");
    }

    private sealed class CountingOutput(DeviceConfig device) : LightOutputBase(device, NullLog.Instance)
    {
        private int _sessionsStarted;

        public int SessionsStarted => Volatile.Read(ref _sessionsStarted);

        protected override async Task RunSessionAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _sessionsStarted);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    private sealed class GatedLifecycleOutput(DeviceConfig device, Func<CancellationToken, Task>? afterCancel = null)
        : LightOutputBase(device, NullLog.Instance)
    {
        private int _sessionsStarted;
        private int _activeSessions;
        private int _maxConcurrentSessions;

        public int SessionsStarted => Volatile.Read(ref _sessionsStarted);

        public int MaxConcurrentSessions => Volatile.Read(ref _maxConcurrentSessions);

        public CancellationToken LastSessionToken { get; private set; }

        public TaskCompletionSource SessionEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseExit { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetGatesForNextSession()
        {
            SessionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void TryReportLateState(OutputState state, string status) => SetState(state, status);

        public Task<bool> WaitForFrameProbeAsync(TimeSpan timeout, CancellationToken ct) => WaitForFrameAsync(timeout, ct);

        protected override async Task RunSessionAsync(CancellationToken ct)
        {
            LastSessionToken = ct;
            Interlocked.Increment(ref _sessionsStarted);
            var active = Interlocked.Increment(ref _activeSessions);
            UpdateMax(ref _maxConcurrentSessions, active);
            try
            {
                SetState(OutputState.Running, "Streaming");
                SessionEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    CancellationObserved.TrySetResult();
                }

                if (afterCancel is not null)
                {
                    await afterCancel(ct).ConfigureAwait(false);
                }

                await ReleaseExit.Task.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeSessions);
            }
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            while (true)
            {
                var current = Volatile.Read(ref target);
                if (candidate <= current)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref target, candidate, current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class DelegateBluetoothPlatform(Func<string, bool, IBleLink> create) : IBluetoothPlatform, IBleLinkFactory
    {
        public IBleLinkFactory Links => this;

        public IBleLink Create(string address, bool highThroughput) => create(address, highThroughput);

        public IBleScanner CreateScanner() => throw new NotSupportedException();

        public Task<string?> CheckAvailabilityAsync() => Task.FromResult<string?>(null);
    }

    private sealed class SlowDisposeBleLink(TaskCompletionSource disposing, Task releaseDispose) : IBleLink
    {
        public string Address => "A4:C1:38:00:00:01";

        public int MaxWriteLength => 20;

        public bool Connected { get; private set; }

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(CancellationToken ct)
        {
            Connected = true;
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            disposing.TrySetResult();
            await releaseDispose;
        }
    }

    private sealed class TrackingPrecisionTiming : IPrecisionTiming
    {
        private int _begins;
        private int _disposes;

        public int Begins => Volatile.Read(ref _begins);

        public int Disposes => Volatile.Read(ref _disposes);

        public IDisposable Begin()
        {
            Interlocked.Increment(ref _begins);
            return new Period(this);
        }

        private sealed class Period(TrackingPrecisionTiming owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref owner._disposes);
                }
            }
        }
    }

    private sealed class ScriptedLightOutput(DeviceConfig device, Func<ValueTask> onDispose) : ILightOutput
    {
        private volatile Rgb[]? _lastFrame;

        public DeviceConfig Device { get; private set; } = device;

        public OutputState State { get; private set; } = OutputState.Stopped;

        public string Status => State.ToString();

        public double FramesPerSecond => 0;

        public double PacketsPerSecond => 0;

        public Rgb[]? LastFrame => _lastFrame;

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start() => State = OutputState.Running;

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0) => _lastFrame = colors.ToArray();

        public void UpdateSettings(DeviceConfig device) => Device = device;

        public Task StopAsync()
        {
            State = OutputState.Stopped;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = OutputState.Stopped;
            return onDispose();
        }
    }

    private sealed class HangingWriteBleLink(TaskCompletionSource writeCancelled) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                writeCancelled.TrySetResult();
                throw;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DisconnectDuringHandshakeBleLink : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 244;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected;

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>([0x01, 0x02]);

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(30);
                Disconnected?.Invoke();
            });
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TransientVersionReadErrorBleLink : IBleLink, IBleLinkFactory
    {
        private int _readAttempts;
        private int _writesDuringFailedAttempt;

        public FakeBleLink Inner { get; } = new() { Encrypted = true, AcceptTagLength = 16, Sku = "H1270" };

        public int WritesDuringFailedAttempt => Volatile.Read(ref _writesDuringFailedAttempt);

        public string Address => Inner.Address;

        public int MaxWriteLength => Inner.MaxWriteLength;

        public event Action<byte[]>? Notification
        {
            add => Inner.Notification += value;
            remove => Inner.Notification -= value;
        }

        public event Action? Disconnected
        {
            add => Inner.Disconnected += value;
            remove => Inner.Disconnected -= value;
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Inner.Create(address, highThroughput);
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Inner.ConnectAsync(ct);

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _readAttempts) == 1)
            {
                throw new IOException("Version read failed: the light returned GATT error 0x01.");
            }

            return Inner.ReadVersionAsync(ct);
        }

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (Volatile.Read(ref _readAttempts) <= 1)
            {
                Interlocked.Increment(ref _writesDuringFailedAttempt);
            }

            return Inner.WriteAsync(data, ct);
        }

        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }

    private sealed class DisconnectDuringVersionReadBleLink : IBleLink, IBleLinkFactory
    {
        private int _writes;

        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 244;

        public int Writes => Volatile.Read(ref _writes);

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected;

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct)
        {
            var never = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                await Task.Delay(30);
                Disconnected?.Invoke();
            });
            return never.Task;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Interlocked.Increment(ref _writes);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SlowPrepareBleLink(TaskCompletionSource prepareStarted) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public int Connects;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public async Task PrepareAsync(CancellationToken ct)
        {
            prepareStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }

        public Task ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Connects);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SlowNegotiateBleLink(TaskCompletionSource negotiateStarted, Task releaseNegotiate) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task<byte[]?> ReadVersionAsync(CancellationToken ct)
        {
            negotiateStarted.TrySetResult();
            await releaseNegotiate.WaitAsync(ct);
            return null;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BodyTimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new TimeoutContent() });

        private sealed class TimeoutContent : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                throw new TaskCanceledException("Simulated HTTP client timeout during body read.");

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }

    private sealed class EchoControllableBleLink : IBleLink, IBleLinkFactory
    {
        private readonly object _gate = new();
        private TaskCompletionSource? _nextKeepAlive;

        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public int Connects;

        public ConcurrentQueue<(Rgb Color, long Timestamp)> ColorFrames { get; } = new();

        public event Action<byte[]>? Notification;

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task PrepareNextKeepAliveSignal()
        {
            lock (_gate)
            {
                _nextKeepAlive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _nextKeepAlive.Task;
            }
        }

        public void RaiseKeepAliveEcho() => Notification?.Invoke(GoveeBle.KeepAlive());

        public Task ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Connects);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var span = data.Span;
            if (span.Length >= 2 && span[0] == GoveeBle.HeadQuery && span[1] == GoveeBle.CmdKeepAlive)
            {
                TaskCompletionSource? tcs;
                lock (_gate)
                {
                    tcs = _nextKeepAlive;
                    _nextKeepAlive = null;
                }

                tcs?.TrySetResult();
            }
            else if (span.Length >= 6 && span[0] == GoveeBle.Command && span[1] == GoveeBle.CmdColor)
            {
                ColorFrames.Enqueue((new Rgb(span[3], span[4], span[5]), Stopwatch.GetTimestamp()));
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ControlledConnectBleLink(TaskCompletionSource connectingStarted, Task releaseConnect) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public async Task ConnectAsync(CancellationToken ct)
        {
            connectingStarted.TrySetResult();
            await releaseConnect.WaitAsync(ct);
        }

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SlowWriteBleLink(TimeSpan writeDelay) : IBleLink, IBleLinkFactory
    {
        public string Address { get; private set; } = string.Empty;

        public int MaxWriteLength => 20;

        public double? ConnectionIntervalMs { get; init; }

        public ConcurrentQueue<(long Start, long End)> WriteSpans { get; } = new();

        public event Action<byte[]>? Notification
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public IBleLink Create(string address, bool highThroughput)
        {
            Address = address;
            return this;
        }

        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var start = Stopwatch.GetTimestamp();
            if (writeDelay > TimeSpan.Zero)
            {
                await Task.Delay(writeDelay, ct);
            }

            var end = Stopwatch.GetTimestamp();
            WriteSpans.Enqueue((start, end));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DeviceTestRunner_RapidStartStopAndReplaceCycles_DisposesAllTimersAndOutputsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var createdLinks = new ConcurrentBag<FakeBleLink>();
        var platform = new DelegateBluetoothPlatform((_, _) =>
        {
            var link = new FakeBleLink();
            createdLinks.Add(link);
            return link;
        });

        using var lan = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            UseMulticast = false,
            UseBroadcast = false,
            ListenPort = LanTransportTests.FreeUdpPort(),
        });
        var factory = new LightOutputFactory(lan, platform, NullLog.Instance);
        await using var runner = new DeviceTestRunner(factory);

        static DeviceConfig MakeBleDevice(string id, string address, BleStreamMode mode) => new()
        {
            Id = id,
            Name = id,
            Transport = TransportKind.Ble,
            Address = address,
            BleMode = mode,
            SegmentCount = 4,
            TurnOnWhenSyncStarts = false,
            Runs = [new SegmentRun { Start = 0, Count = 4, Edge = EdgePreset.FullScreen }],
        };

        var devA = MakeBleDevice("devA", "A4:C1:38:00:00:11", BleStreamMode.Segments);
        var devB = MakeBleDevice("devB", "A4:C1:38:00:00:12", BleStreamMode.SingleColor);
        var staticFrame = new Rgb[] { new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), Rgb.White };

        // Sequential rapid start, in-place update, replace, static frame, and stop cycles.
        for (var i = 0; i < 6; i++)
        {
            await runner.RunAsync(devA, TestPattern.Rainbow).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await runner.RunAsync(devA, TestPattern.White).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await runner.RunStaticFrameAsync(devB, staticFrame).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await runner.RunStaticFrameAsync(devB, staticFrame).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Null(runner.Output);
        }

        // Concurrent overlapping start/replace/stop calls exercising the replacedTimer/replaced output paths.
        var concurrentTasks = new List<Task>();
        for (var i = 0; i < 8; i++)
        {
            var device = (i & 1) == 0 ? devA : devB;
            concurrentTasks.Add(Task.Run(() => runner.RunAsync(device, TestPattern.Rainbow), ct));
            concurrentTasks.Add(Task.Run(() => runner.RunStaticFrameAsync(device, staticFrame), ct));
        }

        await Task.WhenAll(concurrentTasks).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Null(runner.Output);
        Assert.NotEmpty(createdLinks);
    }
    [Fact]
    public async Task DeviceTestRunner_ColdStartAndHotUpdate_MaintainConsistentOrder_ForAnimatedAndStaticRuns()
    {
        var outputs = new List<RecordingLightOutput>();
        await using var runner = new DeviceTestRunner(device =>
        {
            var output = new RecordingLightOutput(device);
            outputs.Add(output);
            return output;
        });

        var device = new DeviceConfig
        {
            Id = "strip-order",
            Name = "Strip",
            Transport = TransportKind.Ble,
            Address = "A4:C1:38:00:00:09",
            BleMode = BleStreamMode.Segments,
            SegmentCount = 3,
            TurnOnWhenSyncStarts = false,
        };

        // 1. Animated cold start: populates buffer and calls Submit before Start.
        await runner.RunAsync(device, TestPattern.Red);
        var animatedOutput = Assert.Single(outputs);
        var animatedColdEvents = animatedOutput.SnapshotEvents();
        Assert.True(animatedColdEvents.Count >= 2);
        Assert.Equal("Submit", animatedColdEvents[0].Kind);
        Assert.Equal("Start", animatedColdEvents[1].Kind);
        Assert.NotNull(animatedColdEvents[0].Frame);
        Assert.Equal([new Rgb(255, 0, 0), new Rgb(255, 0, 0), new Rgb(255, 0, 0)], animatedColdEvents[0].Frame!);

        // 2. Animated hot update: calls UpdateSettings before Submit without recreating output.
        animatedOutput.ClearEvents();
        device.SegmentCount = 4;
        await runner.RunAsync(device, TestPattern.Blue);
        Assert.Single(outputs);
        var animatedHotEvents = animatedOutput.SnapshotEvents();
        var animatedUpdateIndex = animatedHotEvents.FindIndex(e => e.Kind == "UpdateSettings");
        var animatedSubmitIndex = animatedHotEvents.FindIndex(e => e.Kind == "Submit" && e.Frame is { Length: 4 });
        Assert.True(animatedUpdateIndex >= 0, "Expected UpdateSettings on hot update.");
        Assert.True(animatedSubmitIndex > animatedUpdateIndex, "Expected UpdateSettings before Submit on animated hot update.");
        Assert.Equal(4, animatedHotEvents[animatedUpdateIndex].SegmentCount);
        Assert.NotNull(animatedHotEvents[animatedSubmitIndex].Frame);
        Assert.Equal([new Rgb(0, 0, 255), new Rgb(0, 0, 255), new Rgb(0, 0, 255), new Rgb(0, 0, 255)], animatedHotEvents[animatedSubmitIndex].Frame!);
        Assert.DoesNotContain(animatedHotEvents, e => e.Kind == "Start");

        await runner.StopAsync();

        // 3. Static frame cold start: populates buffer and calls Submit before Start.
        device.SegmentCount = 3;
        Rgb[] staticInitial = [Rgb.White, Rgb.Black, Rgb.Black];
        await runner.RunStaticFrameAsync(device, staticInitial);
        Assert.Equal(2, outputs.Count);
        var staticOutput = outputs[1];
        var staticColdEvents = staticOutput.SnapshotEvents();
        Assert.True(staticColdEvents.Count >= 2);
        Assert.Equal("Submit", staticColdEvents[0].Kind);
        Assert.Equal("Start", staticColdEvents[1].Kind);
        Assert.Equal(staticInitial, staticColdEvents[0].Frame);

        // 4. Static frame hot update: calls UpdateSettings before Submit without recreating output.
        staticOutput.ClearEvents();
        device.SegmentCount = 4;
        Rgb[] staticUpdated = [Rgb.Black, Rgb.Black, Rgb.White, Rgb.Black];
        await runner.RunStaticFrameAsync(device, staticUpdated);
        Assert.Equal(2, outputs.Count);
        var staticHotEvents = staticOutput.SnapshotEvents();
        var staticUpdateIndex = staticHotEvents.FindIndex(e => e.Kind == "UpdateSettings");
        var staticSubmitIndex = staticHotEvents.FindIndex(e => e.Kind == "Submit" && e.Frame is { Length: 4 });
        Assert.True(staticUpdateIndex >= 0, "Expected UpdateSettings on static hot update.");
        Assert.True(staticSubmitIndex > staticUpdateIndex, "Expected UpdateSettings before Submit on static hot update.");
        Assert.Equal(4, staticHotEvents[staticUpdateIndex].SegmentCount);
        Assert.Equal(staticUpdated, staticHotEvents[staticSubmitIndex].Frame);
        Assert.DoesNotContain(staticHotEvents, e => e.Kind == "Start");

        await runner.StopAsync();
        Assert.Equal(1, animatedOutput.DisposeCount);
        Assert.Equal(1, staticOutput.DisposeCount);
    }


    private sealed class RecordingLightOutput(DeviceConfig device) : ILightOutput
    {
        private readonly object _gate = new();
        private readonly List<(string Kind, int SegmentCount, Rgb[]? Frame)> _events = [];
        private int _disposeCount;

        public DeviceConfig Device { get; private set; } = device;

        public OutputState State { get; private set; } = OutputState.Stopped;

        public string Status => State.ToString();

        public double FramesPerSecond => 0;

        public double PacketsPerSecond => 0;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public event EventHandler? StatusChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<string>? AddressChanged
        {
            add { }
            remove { }
        }

        public void Start()
        {
            lock (_gate)
            {
                State = OutputState.Running;
                _events.Add(("Start", Device.EffectiveSegmentCount, null));
            }
        }

        public void Submit(ReadOnlySpan<Rgb> colors, int kelvin = 0, int brightnessPercent = 0)
        {
            lock (_gate)
            {
                _events.Add(("Submit", Device.EffectiveSegmentCount, colors.ToArray()));
            }
        }

        public void UpdateSettings(DeviceConfig updated)
        {
            lock (_gate)
            {
                Device = updated;
                _events.Add(("UpdateSettings", updated.EffectiveSegmentCount, null));
            }
        }

        public Task StopAsync()
        {
            lock (_gate)
            {
                State = OutputState.Stopped;
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            lock (_gate)
            {
                State = OutputState.Stopped;
            }

            return ValueTask.CompletedTask;
        }

        public List<(string Kind, int SegmentCount, Rgb[]? Frame)> SnapshotEvents()
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }

        public void ClearEvents()
        {
            lock (_gate)
            {
                _events.Clear();
            }
        }
    }
}

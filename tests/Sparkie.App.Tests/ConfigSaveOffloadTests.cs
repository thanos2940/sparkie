using Avalonia.Headless.XUnit;
using Sparkie.App.ViewModels;
using Sparkie.Core.Config;
using Sparkie.Core.Devices;
using Sparkie.Core.Layout;
using Xunit;

namespace Sparkie.App.Tests;

public class ConfigSaveOffloadTests
{
    private static AppConfig SampleConfig(string deviceName = "Desk Strip") => new()
    {
        ExtraLanAddresses = ["192.168.1.10"],
        Devices =
        [
            new DeviceConfig
            {
                Id = "dev-1",
                Name = deviceName,
                Sku = "H6199",
                Address = "LAN",
                SegmentCount = 10,
                Runs = [new SegmentRun { Start = 0, Count = 10, Edge = EdgePreset.Top }],
            },
        ],
    };

    /// <summary>
    /// Holds <see cref="Services.AppHost.SaveGate"/> on a background thread until <paramref name="releaseGate"/> is
    /// signaled (or a safety timeout elapses so a regression fails cleanly instead of deadlocking the test host).
    /// </summary>
    private static async Task<Task> HoldSaveGateOffUiThreadAsync(
        Services.AppHost host,
        ManualResetEventSlim releaseGate)
    {
        var gateAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (host.SaveGate)
            {
                gateAcquired.SetResult();
                releaseGate.Wait(TimeSpan.FromSeconds(5));
            }
        });

        await gateAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return holder;
    }

    [AvaloniaFact]
    public async Task Config_commands_and_FlushSaveAsync_run_disk_writes_off_UI_thread_while_saveGate_is_held()
    {
        await using var ui = UiHarness.Create(SampleConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        var exportPath = Path.Combine(ui.Directory, "export-offload.json");
        var importPath = Path.Combine(ui.Directory, "import-offload.json");
        ConfigStore.Save(SampleConfig("Imported Strip"), importPath);

        ui.Main.SettingsPage.PickExportPathAsync = () => Task.FromResult<string?>(exportPath);
        ui.Main.SettingsPage.PickImportPathAsync = () => Task.FromResult<string?>(importPath);

        // 1. FlushSaveAsync
        using (var releaseGate = new ManualResetEventSlim())
        {
            var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);
            var task = ui.Main.FlushSaveAsync();
            var returnedWhileHeld = !task.IsCompleted && !holder.IsCompleted;
            releaseGate.Set();
            await holder;
            Assert.True(returnedWhileHeld, "FlushSaveAsync blocked the UI thread while SaveGate was held.");
            Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        // 2. SaveLayoutCommand
        using (var releaseGate = new ManualResetEventSlim())
        {
            var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);
            var task = layout.SaveLayoutCommand.ExecuteAsync(null);
            var returnedWhileHeld = !task.IsCompleted && !holder.IsCompleted;
            releaseGate.Set();
            await holder;
            Assert.True(returnedWhileHeld, "SaveLayoutCommand blocked the UI thread while SaveGate was held.");
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Layout saved.", layout.SaveStatus);
        }

        // 3. ExportSettingsCommand (with a pending save to exercise both FlushSaveAsync and ExportConfig offload)
        ui.ShowPage(AppPage.Settings);
        ui.Main.SettingsPage.StartSyncOnLaunch = true;
        Assert.True(ui.Main.HasPendingSave);
        using (var releaseGate = new ManualResetEventSlim())
        {
            var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);
            var task = ui.Main.SettingsPage.ExportSettingsCommand.ExecuteAsync(null);
            var returnedWhileHeld = !task.IsCompleted && !holder.IsCompleted;
            releaseGate.Set();
            await holder;
            Assert.True(returnedWhileHeld, "ExportSettingsCommand blocked the UI thread while SaveGate was held.");
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(exportPath));
            Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        }

        // 4. ImportSettingsCommand + ConfirmImportSettingsCommand
        await ui.Main.SettingsPage.ImportSettingsCommand.ExecuteAsync(null);
        Assert.True(ui.Main.SettingsPage.HasPendingImport);
        using (var releaseGate = new ManualResetEventSlim())
        {
            var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);
            var task = ui.Main.SettingsPage.ConfirmImportSettingsCommand.ExecuteAsync(null);
            var returnedWhileHeld = !task.IsCompleted && !holder.IsCompleted;
            releaseGate.Set();
            await holder;
            Assert.True(returnedWhileHeld, "ConfirmImportSettingsCommand blocked the UI thread while SaveGate was held.");
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Imported Strip", Assert.Single(ui.Main.Devices).Name);
            Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        }

        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task Serialized_FlushSaveAsync_preserves_call_order_so_older_snapshot_cannot_overwrite_newer()
    {
        await using var ui = UiHarness.Create(SampleConfig("Initial"));

        using var releaseGate = new ManualResetEventSlim();
        var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);

        // Queue an older snapshot while SaveGate is held, then mutate config and queue a newer snapshot.
        ui.Host.Config.Devices[0].Name = "Older Snapshot";
        var olderSave = ui.Main.FlushSaveAsync();

        ui.Host.Config.Devices[0].Name = "Newer Snapshot";
        var newerSave = ui.Main.FlushSaveAsync();

        Assert.False(olderSave.IsCompleted);
        Assert.False(newerSave.IsCompleted);

        releaseGate.Set();
        await holder;

        Assert.True(await olderSave.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await newerSave.WaitAsync(TimeSpan.FromSeconds(5)));

        var onDisk = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal("Newer Snapshot", Assert.Single(onDisk.Devices).Name);
    }

    [AvaloniaFact]
    public async Task Mutating_Host_Config_immediately_after_FlushSaveAsync_or_ExportSettings_does_not_throw_or_corrupt_json()
    {
        await using var ui = UiHarness.Create(SampleConfig("Snapshot Original"));
        var exportPath = Path.Combine(ui.Directory, "concurrent-export.json");
        ui.Main.SettingsPage.PickExportPathAsync = () => Task.FromResult<string?>(exportPath);

        // Hold SaveGate so both background writes definitely execute while live Config is being mutated.
        using (var releaseGate = new ManualResetEventSlim())
        {
            var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);
            var flushTask = ui.Main.FlushSaveAsync();

            // Mutate live Host.Config collections immediately after starting FlushSaveAsync.
            for (var i = 0; i < 20; i++)
            {
                ui.Host.Config.ExtraLanAddresses.Add($"10.0.0.{i}");
                ui.Host.Config.Devices.Add(new DeviceConfig
                {
                    Id = $"live-{i}",
                    Name = $"Live Added {i}",
                    Address = "127.0.0.1",
                    SegmentCount = 6,
                });
            }

            releaseGate.Set();
            await holder;
            Assert.True(await flushTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        // The saved snapshot must be valid JSON matching the pre-mutation snapshot.
        var saved = ConfigStore.Load(ui.ConfigPath, out var saveProblem);
        Assert.Null(saveProblem);
        Assert.Equal("Snapshot Original", Assert.Single(saved.Devices).Name);

        // Repeat for ExportSettingsCommand: mutate live Config right after starting export.
        var expectedDeviceCountAtExport = ui.Host.Config.Devices.Count;
        using (var releaseGate = new ManualResetEventSlim())
        {
            var holder = await HoldSaveGateOffUiThreadAsync(ui.Host, releaseGate);
            var exportTask = ui.Main.SettingsPage.ExportSettingsCommand.ExecuteAsync(null);

            ui.Host.Config.Devices.Clear();
            ui.Host.Config.ExtraLanAddresses.Clear();

            releaseGate.Set();
            await holder;
            await exportTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(ui.Main.SettingsPage.HasConfigTransferError);
        Assert.True(ConfigStore.TryLoadForImport(exportPath, out var exported, out var exportProblem), exportProblem);
        Assert.Equal(expectedDeviceCountAtExport, exported!.Devices.Count);
    }

    [AvaloniaFact]
    public async Task SaveLayoutCommand_blocked_temp_file_surfaces_error_banner_on_UI_thread_and_allows_retry()
    {
        await using var ui = UiHarness.Create(SampleConfig());
        ui.ShowPage(AppPage.Layout);
        var layout = ui.Main.LayoutPage;
        Assert.False(ui.Main.HasNotice);

        var tempBlocker = ui.ConfigPath + ".tmp";
        Directory.CreateDirectory(tempBlocker);
        try
        {
            await layout.SaveLayoutCommand.ExecuteAsync(null);
            UiHarness.Pump();

            Assert.True(ui.Main.HasNotice);
            Assert.Equal(BannerSeverity.Error, ui.Main.BannerSeverity);
            Assert.Contains("Couldn't save settings", ui.Main.Notice);
            Assert.True(ui.Main.CanRetryNotice);
            Assert.Equal(string.Empty, layout.SaveStatus);
        }
        finally
        {
            Directory.Delete(tempBlocker, recursive: true);
        }

        // Unblocked retry clears the banner and persists cleanly.
        await ui.Main.RetryNoticeCommand.ExecuteAsync(null);
        UiHarness.Pump();

        Assert.False(ui.Main.HasNotice);
        Assert.Null(ui.Main.Notice);
        Assert.Null(ui.Host.LastConfigSaveError);
        Assert.Empty(ui.BindingErrors);
    }

    [AvaloniaFact]
    public async Task StartShutdownSaveAsync_completes_off_UI_thread_without_deadlocking_bounded_wait()
    {
        await using var ui = UiHarness.Create(SampleConfig("Before Shutdown"));
        ui.Host.Config.Devices[0].Name = "Saved On Shutdown";

        var shutdownSave = ui.Main.StartShutdownSaveAsync();
        // Simulate OnShutdownRequested's synchronous bounded Wait on the UI thread.
        var completedInTime = Task.Run(async () => await shutdownSave.ConfigureAwait(false))
            .Wait(TimeSpan.FromSeconds(3));

        Assert.True(completedInTime, "Shutdown save deadlocked waiting on the UI thread.");
        var onDisk = ConfigStore.Load(ui.ConfigPath, out var problem);
        Assert.Null(problem);
        Assert.Equal("Saved On Shutdown", Assert.Single(onDisk.Devices).Name);
    }
}

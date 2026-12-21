using System.Diagnostics;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;
using Haa.Wpf.ViewModels;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Tests;

public static class ToolboxBugRegressionTests
{
    public static void Register(TestRunner runner, InterfaceDocument interfaceDoc)
    {
        // ---- Bug 1.1: Leaving Tab 2 automatically stops live monitor and ceases frame capture within 250ms ----
        runner.AddAsync("Bug1.LiveMonitor_LeavingToolboxTab_StopsMonitoringAndCeasesCaptures", async () =>
        {
            using var harness = CreateHarness(interfaceDoc);
            harness.Session.NextFrame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3]);
            harness.Vm.Connection.AdbPath = @"C:\adb.exe";
            harness.Vm.Connection.Address = "127.0.0.1:5555";

            harness.Vm.SelectedTabIndex = 2;
            Assert.True(harness.Vm.Toolbox.IsHostTabActive);
            Assert.True(harness.Vm.Toolbox.SelectTool(LiveMonitorToolViewModel.BuiltInToolId));
            var monitor = harness.Vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId);
            Assert.NotNull(monitor);

            monitor!.MonitorFps = 20;
            monitor.StartMonitoring();
            Assert.True(monitor.IsMonitoring);

            var sw = Stopwatch.StartNew();
            while (harness.Session.CaptureCallCount < 3 && sw.ElapsedMilliseconds < 3000)
                await Task.Delay(15);
            Assert.True(harness.Session.CaptureCallCount >= 3, $"Expected >= 3 captures at 20 FPS, got {harness.Session.CaptureCallCount}.");

            // Switch away from Toolbox tab (Tab 2 -> Tab 0)
            harness.Vm.SelectedTabIndex = 0;

            Assert.False(harness.Vm.Toolbox.IsHostTabActive, "Toolbox host tab should be inactive after leaving Tab 2.");
            Assert.False(monitor.IsMonitoring, "LiveMonitor must stop immediately when leaving Tab 2.");

            // Wait briefly for the cancelled loop task to wind down, then verify zero new captures over 250ms
            var stopped = await Task.WhenAny(monitor.ActiveMonitorTask, Task.Delay(200));
            Assert.True(ReferenceEquals(stopped, monitor.ActiveMonitorTask), "Monitor loop task did not terminate promptly after leaving Tab 2.");

            var countAfterStop = harness.Session.CaptureCallCount;
            await Task.Delay(250);
            Assert.Equal(
                countAfterStop,
                harness.Session.CaptureCallCount,
                $"Expected zero new frame captures within 250ms after leaving Tab 2 (before={countAfterStop}, after={harness.Session.CaptureCallCount}).");
        });

        // ---- Bug 1.2: Generation guard prevents stale monitor loop from clearing a restarted session ----
        runner.AddAsync("Bug1.LiveMonitor_RapidStartStopRestart_OldLoopNeverClearsNewSession", async () =>
        {
            var oldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var oldSession = new FakeSession
            {
                CaptureScreenHandler = async _ =>
                {
                    oldEntered.TrySetResult();
                    // Intentionally wait on gate ignoring ct to simulate an in-flight native capture finishing late
                    await releaseOld.Task.ConfigureAwait(false);
                    return null;
                }
            };
            var newSession = new FakeSession
            {
                NextFrame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3])
            };

            var sessionIndex = 0;
            var factory = new FakeRuntimeFactory(() =>
            {
                var idx = Interlocked.Increment(ref sessionIndex);
                return idx == 1 ? oldSession : newSession;
            });

            using var harness = CreateHarness(interfaceDoc, runtimeFactory: factory);
            harness.Vm.Connection.AdbPath = @"C:\adb.exe";
            harness.Vm.Connection.Address = "127.0.0.1:5555";
            harness.Vm.SelectedTabIndex = 2;
            Assert.True(harness.Vm.Toolbox.SelectTool(LiveMonitorToolViewModel.BuiltInToolId));
            var monitor = harness.Vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId);
            Assert.NotNull(monitor);

            // Start session #1 and wait until its loop is actively inside CaptureScreenAsync
            monitor!.StartMonitoring();
            var oldLoopTask = monitor.ActiveMonitorTask;
            var hitOld = await Task.WhenAny(oldEntered.Task, Task.Delay(3000));
            Assert.True(ReferenceEquals(hitOld, oldEntered.Task), "First monitor loop did not enter CaptureScreenAsync.");

            // Rapid Stop -> Start session #2 while session #1 is still unwinding
            monitor.StopMonitoring();
            monitor.StartMonitoring();
            var newLoopTask = monitor.ActiveMonitorTask;
            Assert.True(monitor.IsMonitoring, "New monitor session must be active after rapid restart.");

            // Now allow session #1 to exit and run its finally block
            releaseOld.TrySetResult();
            await oldLoopTask.WaitAsync(TimeSpan.FromSeconds(2));

            // Session #2 MUST remain active and continue streaming frames
            Assert.True(monitor.IsMonitoring, "Stale monitor loop exit must NOT clear IsMonitoring of the newer generation!");
            Assert.Equal("127.0.0.1:5555", monitor.LockedTargetSummary);

            var sw = Stopwatch.StartNew();
            while (newSession.CaptureCallCount < 2 && sw.ElapsedMilliseconds < 3000)
                await Task.Delay(15);
            Assert.True(newSession.CaptureCallCount >= 2, $"New monitor session did not keep capturing frames (count={newSession.CaptureCallCount}).");
            Assert.True(monitor.IsMonitoring, "New monitor session should still be running.");

            monitor.StopMonitoring();
            await newLoopTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(monitor.IsMonitoring);
        });

        // ---- Bug 1.3: Connection address edit or profile switch while monitoring raises target-changed notice ----
        runner.AddAsync("Bug1.LiveMonitor_ConnectionOrProfileSwitch_ShowsTargetChangedNotice", async () =>
        {
            using var harness = CreateHarness(interfaceDoc);
            harness.Session.NextFrame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3]);
            harness.Vm.Connection.AdbPath = @"C:\adb.exe";
            harness.Vm.Connection.Address = "127.0.0.1:16384";

            // Prepare a second profile with a different device address
            harness.Dialogs.NextPromptText = "副账号方案";
            harness.Vm.Settings.CreateProfileCommand.Execute(null);
            Assert.Equal(2, harness.Vm.Settings.Profiles.Count);
            harness.Vm.Connection.AdbPath = @"C:\adb.exe";
            harness.Vm.Connection.Address = "emulator-5554";

            // Switch back to first profile and start monitoring on 127.0.0.1:16384
            harness.Vm.Settings.ActiveProfile = harness.Vm.Settings.Profiles[0];
            Assert.Equal("127.0.0.1:16384", harness.Vm.Connection.Address);

            harness.Vm.SelectedTabIndex = 2;
            Assert.True(harness.Vm.Toolbox.SelectTool(LiveMonitorToolViewModel.BuiltInToolId));
            var monitor = harness.Vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId);
            Assert.NotNull(monitor);

            monitor!.StartMonitoring();
            var sw = Stopwatch.StartNew();
            while (monitor.CapturedImage is null && sw.ElapsedMilliseconds < 2000)
                await Task.Delay(15);

            Assert.True(monitor.IsMonitoring);
            Assert.False(monitor.HasTargetChangedNotice);
            Assert.Equal("127.0.0.1:16384", monitor.LockedTargetSummary);

            // Case A: Direct address edit while monitoring
            harness.Vm.Connection.Address = "127.0.0.1:16416";
            Assert.True(monitor.HasTargetChangedNotice, "Address change during monitoring must raise HasTargetChangedNotice.");
            Assert.Equal("127.0.0.1:16384", monitor.LockedTargetSummary);
            Assert.Contains("127.0.0.1:16384", monitor.TargetChangedNotice);
            Assert.Contains("127.0.0.1:16416", monitor.TargetChangedNotice);

            // Reverting address back to locked target clears the notice
            harness.Vm.Connection.Address = "127.0.0.1:16384";
            Assert.False(monitor.HasTargetChangedNotice);

            // Case B: Profile switch while monitoring
            harness.Vm.Settings.ActiveProfile = harness.Vm.Settings.Profiles[1];
            Assert.True(monitor.HasTargetChangedNotice, "Profile switch during monitoring must raise HasTargetChangedNotice.");
            Assert.Equal("127.0.0.1:16384", monitor.LockedTargetSummary);
            Assert.Contains("127.0.0.1:16384", monitor.TargetChangedNotice);
            Assert.Contains("emulator-5554", monitor.TargetChangedNotice);

            monitor.StopMonitoring();
            await monitor.ActiveMonitorTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(monitor.HasTargetChangedNotice);
            Assert.Equal("", monitor.LockedTargetSummary);
        });

        // ---- Bug 2.1: One-off override cleanup in DebugCleanup tool does NOT mutate global ConfigStore / SettingsViewModel ----
        runner.AddAsync("Bug2.DebugCleanup_TemporaryOverrideCleanup_LeavesGlobalRetentionPolicyUnchanged", async () =>
        {
            using var harness = CreateHarness(interfaceDoc);
            harness.Vm.Settings.LogRetentionDays = 7;
            harness.ConfigStore.SaveNow();
            var origDays = harness.ConfigStore.Current.Ui.LogRetentionDays;
            var origMaxImages = harness.ConfigStore.Current.Ui.MaxDebugImages;
            Assert.Equal(7, origDays);
            Assert.Equal(origDays, harness.Vm.Settings.LogRetentionDays);

            // Seed files: 5-day-old file should be deleted under override=2 days, while global default (7 days) would keep it
            var debugDir = Path.Combine(harness.TempDir, "debug");
            Directory.CreateDirectory(debugDir);
            var fiveDayOldFile = Path.Combine(debugDir, "five_days_old.png");
            var freshFile = Path.Combine(debugDir, "fresh.png");
            File.WriteAllBytes(fiveDayOldFile, new byte[128]);
            File.WriteAllBytes(freshFile, new byte[128]);
            File.SetLastWriteTimeUtc(fiveDayOldFile, DateTime.UtcNow.AddDays(-5));
            File.SetLastWriteTimeUtc(freshFile, DateTime.UtcNow.AddHours(-2));

            harness.Vm.SelectedTabIndex = 2;
            Assert.True(harness.Vm.Toolbox.SelectTool(DebugCleanupToolViewModel.BuiltInToolId));
            var cleanup = harness.Vm.Toolbox.TryGetTool<DebugCleanupToolViewModel>(DebugCleanupToolViewModel.BuiltInToolId);
            Assert.NotNull(cleanup);

            cleanup!.OverrideRetentionDays = 2;
            Assert.True(cleanup.HasUnsavedPolicyChanges);

            await cleanup.CleanDebugNowAsync();

            Assert.False(File.Exists(fiveDayOldFile), "5-day-old file should be cleaned by 2-day temporary override.");
            Assert.True(File.Exists(freshFile), "Fresh file must be preserved.");
            Assert.Equal(origDays, harness.ConfigStore.Current.Ui.LogRetentionDays, "ConfigStore.Current.Ui.LogRetentionDays must remain untouched.");
            Assert.Equal(origMaxImages, harness.ConfigStore.Current.Ui.MaxDebugImages, "ConfigStore.Current.Ui.MaxDebugImages must remain untouched.");
            Assert.Equal(origDays, harness.Vm.Settings.LogRetentionDays, "SettingsViewModel.LogRetentionDays must remain untouched.");
            Assert.False(harness.ConfigStore.HasUnsavedChanges, "Temporary override cleanup must not dirty ConfigStore.");
        });

        // ---- Bug 2.2: SaveAsDefaultPolicy syncs immediately to SettingsViewModel with PropertyChanged ----
        runner.Add("Bug2.DebugCleanup_SaveAsDefaultPolicy_NotifiesSettingsViewModelImmediately", () =>
        {
            using var harness = CreateHarness(interfaceDoc);
            var settingsChanged = new List<string>();
            harness.Vm.Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is not null)
                    settingsChanged.Add(e.PropertyName);
            };

            harness.Vm.SelectedTabIndex = 2;
            Assert.True(harness.Vm.Toolbox.SelectTool(DebugCleanupToolViewModel.BuiltInToolId));
            var cleanup = harness.Vm.Toolbox.TryGetTool<DebugCleanupToolViewModel>(DebugCleanupToolViewModel.BuiltInToolId);
            Assert.NotNull(cleanup);

            cleanup!.OverrideRetentionDays = 14;
            cleanup.OverrideMaxImages = 350;
            Assert.True(cleanup.HasUnsavedPolicyChanges);

            cleanup.SaveAsDefaultPolicy();

            Assert.True(
                settingsChanged.Contains(nameof(SettingsViewModel.LogRetentionDays)),
                "SettingsViewModel must receive PropertyChanged(LogRetentionDays) immediately on SaveAsDefaultPolicy.");
            Assert.True(
                settingsChanged.Contains(nameof(SettingsViewModel.MaxDebugImages)),
                "SettingsViewModel must receive PropertyChanged(MaxDebugImages) immediately on SaveAsDefaultPolicy.");
            Assert.Equal(14, harness.Vm.Settings.LogRetentionDays);
            Assert.Equal(350, harness.Vm.Settings.MaxDebugImages);
            Assert.Equal(14, harness.ConfigStore.Current.Ui.LogRetentionDays);
            Assert.Equal(350, harness.ConfigStore.Current.Ui.MaxDebugImages);
            Assert.False(cleanup.HasUnsavedPolicyChanges);
        });

        // ---- Bug 2.3: Reverse sync — editing SettingsViewModel.LogRetentionDays notifies DebugCleanupToolViewModel immediately ----
        runner.Add("Bug2.Settings_EditingLogRetentionDays_NotifiesDebugCleanupToolImmediately", () =>
        {
            using var harness = CreateHarness(interfaceDoc);
            harness.Vm.SelectedTabIndex = 2;
            Assert.True(harness.Vm.Toolbox.SelectTool(DebugCleanupToolViewModel.BuiltInToolId));
            var cleanup = harness.Vm.Toolbox.TryGetTool<DebugCleanupToolViewModel>(DebugCleanupToolViewModel.BuiltInToolId);
            Assert.NotNull(cleanup);

            var toolChanged = new List<string>();
            cleanup!.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is not null)
                    toolChanged.Add(e.PropertyName);
            };

            harness.Vm.Settings.LogRetentionDays = 21;
            harness.Vm.Settings.MaxDebugImages = 600;

            Assert.True(
                toolChanged.Contains(nameof(DebugCleanupToolViewModel.DefaultLogRetentionDays)),
                "DebugCleanupToolViewModel must receive PropertyChanged(DefaultLogRetentionDays) when Settings changes.");
            Assert.True(
                toolChanged.Contains(nameof(DebugCleanupToolViewModel.DefaultPolicySummary)),
                "DebugCleanupToolViewModel must receive PropertyChanged(DefaultPolicySummary) when Settings changes.");
            Assert.Equal(21, cleanup.DefaultLogRetentionDays);
            Assert.Equal(600, cleanup.DefaultMaxDebugImages);
            Assert.Equal(21, cleanup.OverrideRetentionDays);
            Assert.Equal(600, cleanup.OverrideMaxImages);
            Assert.False(cleanup.HasUnsavedPolicyChanges);
        });

        // ---- Bug 2.4: SettingsViewModel.CleanDebugNowAsync executes on background thread without blocking caller ----
        runner.AddAsync("Bug2.Settings_CleanDebugNowAsync_RunsAsynchronouslyWithoutBlockingCallerThread", async () =>
        {
            var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerThreadId = -1;

            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-async-clean-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var innerPolicy = DebugRetentionPolicyService.FromAppRoot(configStore, tempDir);
                var gatedPolicy = new GatedRetentionPolicyService(
                    innerPolicy,
                    async ct =>
                    {
                        workerThreadId = Environment.CurrentManagedThreadId;
                        cleanupEntered.TrySetResult();
                        await releaseCleanup.Task.WaitAsync(ct).ConfigureAwait(false);
                    });

                using var harness = CreateHarness(interfaceDoc, existingTempDir: tempDir, existingConfigStore: configStore, retentionPolicy: gatedPolicy);

                var callerThreadId = Environment.CurrentManagedThreadId;
                var callSw = Stopwatch.StartNew();
                var cleanTask = harness.Vm.Settings.CleanDebugNowAsync();
                callSw.Stop();

                // CleanDebugNowAsync must return control to caller immediately while background cleanup is still running
                Assert.False(cleanTask.IsCompleted, "CleanDebugNowAsync must not synchronously block until cleanup finishes.");
                Assert.True(callSw.ElapsedMilliseconds < 150, $"CleanDebugNowAsync blocked caller for {callSw.ElapsedMilliseconds}ms.");

                var entered = await Task.WhenAny(cleanupEntered.Task, Task.Delay(2000));
                Assert.True(ReferenceEquals(entered, cleanupEntered.Task), "Background cleanup task did not start.");
                Assert.True(workerThreadId != callerThreadId, $"Cleanup should run off the caller thread (caller={callerThreadId}, worker={workerThreadId}).");

                releaseCleanup.TrySetResult();
                await cleanTask.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Contains("debug", harness.Vm.Settings.FeedbackStatus);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        });

        // ---- Toolbox Search & Lazy Instantiation regression ----
        runner.Add("Toolbox.CategoriesAndSearchCombineWithoutOpeningTools", () =>
        {
            using var harness = CreateHarness(interfaceDoc);
            var host = harness.Vm.Toolbox;
            host.SetHostTabActive(true);
            Assert.True(host.Categories.SequenceEqual(new[] { "全部", "设备", "维护", "角色" }));
            Assert.False(host.IsToolOpen);
            host.SelectedCategory = "角色";
            Assert.True(host.FilteredDescriptors.Single().OpensInWindow);
            Assert.Equal("heartpick", host.FilteredDescriptors.Single().Id);
            host.SearchText = "fps";
            Assert.False(host.HasFilteredDescriptors);

            host.SelectedCategory = "设备";
            host.OpenToolCommand.Execute(host.FilteredDescriptors.Single());
            Assert.True(host.IsToolOpen);
            Assert.Equal("live_monitor", host.CurrentTool!.ToolId);
            host.BackToListCommand.Execute(null);
            Assert.False(host.IsToolOpen);
            Assert.Equal("设备", host.SelectedCategory);
            Assert.Equal("fps", host.SearchText);
        });

        runner.Add("Toolbox.WindowActivationIsIndependentOfTabAndBalancedOnDispose", () =>
        {
            var tool = new StubToolboxTool("window");
            var descriptor = new ToolDescriptor("window", "工具", "角色", "", [], ToolCapabilities.None,
                _ => tool, OpensInWindow: true);
            using var harness = CreateHarness(interfaceDoc, toolDescriptors: [descriptor]);
            var host = harness.Vm.Toolbox;
            int requests = 0, closeRequests = 0;
            host.OpenToolWindowRequested += (d, instance) =>
            {
                Assert.True(ReferenceEquals(tool, instance));
                Assert.Equal(descriptor.Id, d.Id);
                requests++;
            };
            host.CloseAllToolWindowsRequested += () =>
            {
                closeRequests++;
                host.NotifyToolWindowClosed(tool.ToolId);
            };
            host.SetHostTabActive(true);
            host.OpenToolCommand.Execute(descriptor);
            host.OpenToolCommand.Execute(descriptor);
            Assert.Equal(2, requests);
            Assert.Equal(1, tool.Activations);
            Assert.False(host.IsToolOpen);
            host.SetHostTabActive(false);
            Assert.Equal(0, tool.Deactivations);
            host.NotifyToolWindowClosed(tool.ToolId);
            Assert.Equal(1, tool.Deactivations);
            Assert.True(host.SelectTool(descriptor.Id));
            Assert.Equal(2, tool.Activations);
            host.Dispose();
            host.Dispose();
            Assert.Equal(1, closeRequests);
            Assert.Equal(2, tool.Deactivations);
            Assert.Equal(1, tool.Disposals);
        });

        runner.Add("Toolbox.LazyInstantiationAndSearchFilter_WorkAccurately", () =>
        {
            using var harness = CreateHarness(interfaceDoc);

            // Before selecting any tool or entering Tab 2, zero tool instances should be created
            Assert.True(harness.Vm.Toolbox.SelectedDescriptor is null, "SelectedDescriptor should be null before first selection.");
            Assert.True(harness.Vm.Toolbox.CurrentTool is null, "CurrentTool should be null before first selection.");
            Assert.True(harness.Vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId) is null);
            Assert.True(harness.Vm.Toolbox.TryGetTool<DebugCleanupToolViewModel>(DebugCleanupToolViewModel.BuiltInToolId) is null);

            // Search filtering accurately matches by keyword, title, and id
            Assert.Equal(ToolboxViewModel.CreateBuiltInDescriptors().Count, harness.Vm.Toolbox.FilteredDescriptors.Count);
            Assert.True(harness.Vm.Toolbox.HasFilteredDescriptors);

            harness.Vm.Toolbox.SearchText = "fps";
            Assert.Equal(1, harness.Vm.Toolbox.FilteredDescriptors.Count);
            Assert.Equal(LiveMonitorToolViewModel.BuiltInToolId, harness.Vm.Toolbox.FilteredDescriptors[0].Id);

            harness.Vm.Toolbox.SearchText = "清理";
            Assert.Equal(1, harness.Vm.Toolbox.FilteredDescriptors.Count);
            Assert.Equal(DebugCleanupToolViewModel.BuiltInToolId, harness.Vm.Toolbox.FilteredDescriptors[0].Id);

            harness.Vm.Toolbox.SearchText = "no_such_tool_keyword_xyz";
            Assert.Equal(0, harness.Vm.Toolbox.FilteredDescriptors.Count);
            Assert.False(harness.Vm.Toolbox.HasFilteredDescriptors);

            harness.Vm.Toolbox.SearchText = "";
            Assert.Equal(ToolboxViewModel.CreateBuiltInDescriptors().Count, harness.Vm.Toolbox.FilteredDescriptors.Count);

            // Still zero instances created by searching alone
            Assert.True(harness.Vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId) is null);
            Assert.True(harness.Vm.Toolbox.TryGetTool<DebugCleanupToolViewModel>(DebugCleanupToolViewModel.BuiltInToolId) is null);

            // Verify lazy factory call counts explicitly via custom descriptors
            int factoryACalls = 0;
            int factoryBCalls = 0;
            var customDescriptors = new ToolDescriptor[]
            {
                new("tool_a", "工具A", "测试", "描述A", ["alpha"], ToolCapabilities.None, _ => { factoryACalls++; return new StubToolboxTool("tool_a"); }),
                new("tool_b", "工具B", "测试", "描述B", ["beta"], ToolCapabilities.None, _ => { factoryBCalls++; return new StubToolboxTool("tool_b"); }),
            };

            using var customHarness = CreateHarness(interfaceDoc, toolDescriptors: customDescriptors);
            Assert.Equal(0, factoryACalls);
            Assert.Equal(0, factoryBCalls);

            Assert.True(customHarness.Vm.Toolbox.SelectTool("tool_b"));
            Assert.Equal(0, factoryACalls);
            Assert.Equal(1, factoryBCalls);

            // Re-selecting the same tool reuses cached instance
            Assert.True(customHarness.Vm.Toolbox.SelectTool("tool_a"));
            Assert.True(customHarness.Vm.Toolbox.SelectTool("tool_b"));
            Assert.Equal(1, factoryACalls);
            Assert.Equal(1, factoryBCalls);
        });
    }

    private sealed class TestHarness : IDisposable
    {
        public required string TempDir { get; init; }
        public required bool OwnsTempDir { get; init; }
        public required ConfigStore ConfigStore { get; init; }
        public required FakeDialogService Dialogs { get; init; }
        public required FakeEmulatorEnv Env { get; init; }
        public required FakeSession Session { get; init; }
        public required MainViewModel Vm { get; init; }

        public void Dispose()
        {
            Vm.Dispose();
            if (OwnsTempDir)
            {
                try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
            }
        }
    }

    private static TestHarness CreateHarness(
        InterfaceDocument interfaceDoc,
        FakeRuntimeFactory? runtimeFactory = null,
        IDebugRetentionPolicyService? retentionPolicy = null,
        IReadOnlyList<ToolDescriptor>? toolDescriptors = null,
        string? existingTempDir = null,
        ConfigStore? existingConfigStore = null)
    {
        var ownsTempDir = existingTempDir is null;
        var tempDir = existingTempDir ?? Path.Combine(Path.GetTempPath(), $"haa-toolbox-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = existingConfigStore ?? new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var factory = runtimeFactory ?? new FakeRuntimeFactory(session);
        var taskRunner = new TaskRunner(tempDir, factory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        var vm = new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            factory,
            taskRunner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs,
            retentionPolicy: retentionPolicy,
            toolDescriptors: toolDescriptors);

        return new TestHarness
        {
            TempDir = tempDir,
            OwnsTempDir = ownsTempDir,
            ConfigStore = configStore,
            Dialogs = dialogs,
            Env = env,
            Session = session,
            Vm = vm,
        };
    }

    private sealed class StubToolboxTool(string id) : IToolboxTool
    {
        public string ToolId { get; } = id;
        public int Activations { get; private set; }
        public int Deactivations { get; private set; }
        public int Disposals { get; private set; }
        public void OnActivated() => Activations++;
        public void OnDeactivated() => Deactivations++;
        public void Dispose() => Disposals++;
    }

    private sealed class GatedRetentionPolicyService(
        IDebugRetentionPolicyService inner,
        Func<CancellationToken, Task> beforeCleanAsync) : IDebugRetentionPolicyService
    {
        public int LogRetentionDays => inner.LogRetentionDays;
        public int MaxDebugImages => inner.MaxDebugImages;

        public event Action<DebugRetentionPolicySnapshot>? PolicyChanged
        {
            add => inner.PolicyChanged += value;
            remove => inner.PolicyChanged -= value;
        }

        public DebugRetentionPolicySnapshot GetCurrentPolicy() => inner.GetCurrentPolicy();
        public DebugRetentionPolicySnapshot UpdateDefaults(int logRetentionDays, int maxDebugImages) => inner.UpdateDefaults(logRetentionDays, maxDebugImages);
        public DebugRetentionPolicySnapshot ReloadFromConfig() => inner.ReloadFromConfig();

        public Task<DebugCleanupResult> CleanAsync(
            int? overrideRetentionDays = null,
            int? overrideMaxImages = null,
            CancellationToken ct = default)
        {
            return Task.Run(async () =>
            {
                await beforeCleanAsync(ct).ConfigureAwait(false);
                return await inner.CleanAsync(overrideRetentionDays, overrideMaxImages, ct).ConfigureAwait(false);
            }, ct);
        }

        public Task<DebugDirectoryStats> GetStatsAsync(CancellationToken ct = default) => inner.GetStatsAsync(ct);
    }
}

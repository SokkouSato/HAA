using System.Diagnostics;
using System.Xml.Linq;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;

namespace Haa.Core.Tests;

public static class RunnerTests
{
    private sealed class FakeMaaSession : IMaaSession
    {
        public string FrameworkVersion => "6.0.0-fake";
        public bool IsConnected { get; private set; }
        public bool IsAgentConnected { get; private set; }
        public string RunId { get; set; } = "";
        public MaaConnectOptions? LastConnectOptions { get; private set; }
        public List<(string Entry, string OverrideJson)> ExecutedTasks { get; } = [];
        public Func<string, CancellationToken, Task<MaaTaskRunResult>>? OnRunTask { get; set; }
        public bool StopRequested { get; private set; }
        public int CachedFrameCallCount { get; private set; }
        public List<int> CachedFrameMaxWidths { get; } = [];
        public MaaImageFrame? CachedFrameToReturn { get; set; }
        public event Action<MaaEventMessage>? TaskerEvent;
        public event Action<StageTimingRecord>? StageTimingRecorded;
        public void EmitTaskerEvent(string message, string detailsJson = "{}")
            => TaskerEvent?.Invoke(new MaaEventMessage(message, detailsJson));

        public void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw) { }

        public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default)
            => Task.FromResult(bundlePaths.Count > 0);

        public Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default)
        {
            LastConnectOptions = options;
            IsConnected = true;
            return Task.FromResult(true);
        }

        public string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000)
            => "54321";

        public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            IsAgentConnected = true;
            return Task.FromResult(true);
        }

        public void DisconnectAgent() => IsAgentConnected = false;

        public async Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default)
        {
            ExecutedTasks.Add((entry, pipelineOverrideJson));
            TaskerEvent?.Invoke(new MaaEventMessage("Tasker.Task.Starting", "{}"));
            if (OnRunTask is not null)
                return await OnRunTask(entry, ct);
            return new MaaTaskRunResult(true, MaaStatus.Succeeded);
        }

        public void PostStop() => StopRequested = true;
        public Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<MaaImageFrame?>(null);
        public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320)
        {
            var startTs = Stopwatch.GetTimestamp();
            CachedFrameCallCount++;
            CachedFrameMaxWidths.Add(maxWidth);
            var frame = CachedFrameToReturn is null
                ? null
                : (maxWidth > 0 ? CachedFrameToReturn.Downscale(maxWidth) : CachedFrameToReturn);
            var ms = Math.Max(0.0, Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
            StageTimingRecorded?.Invoke(new StageTimingRecord(RunId, "screenshot", ms, frame is not null, $"cached_frame:maxW={maxWidth}"));
            return frame;
        }
        public (int Width, int Height)? GetResolution() => (1280, 720);
        public void Dispose() { }
    }

    private sealed class FakeRuntimeFactory(FakeMaaSession session) : IMaaRuntimeFactory
    {
        public IMaaSession CreateSession() => session;
    }

    private sealed class FakeAgentLauncher : IAgentProcessLauncher
    {
        private sealed class FakeHandle : IAgentProcessHandle
        {
            public bool Killed { get; private set; }
            public bool HasExited => true;
            public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(true);
            public void KillTree() => Killed = true;
            public void Dispose() { }
        }

        public int StartCount { get; private set; }
        public string? LastRunId { get; private set; }
        public Action<string, bool>? LastOutputCallback { get; private set; }
        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine)
            => Start(pythonExe, agentScriptPath, identifier, workingDirectory, onOutputLine, runId: null);

        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine, string? runId)
        {
            StartCount++;
            LastRunId = runId;
            LastOutputCallback = onOutputLine;
            onOutputLine("16:00:00.000 | INFO  | AgentServer已启动", false);
            return new FakeHandle();
        }
    }

    private sealed class FakePostActionSystem : IPostActionSystem
    {
        public List<string> Calls { get; } = [];
        public Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default) { Calls.Add("close_emu"); return Task.CompletedTask; }
        public Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default) { Calls.Add($"run:{programPath}"); return Task.CompletedTask; }
        public Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default) { Calls.Add($"other:{profileId}"); return Task.CompletedTask; }
        public Task CloseSoftwareAsync(CancellationToken ct = default) { Calls.Add("close_sw"); return Task.CompletedTask; }
        public Task ShutdownSystemAsync(CancellationToken ct = default) { Calls.Add("shutdown"); return Task.CompletedTask; }
    }

    private sealed class EmptyEnv : IEmulatorEnvironment
    {
        public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() => [];
        public string? ReadRegistryString(bool localMachine, string subKey, string valueName) => null;
        public bool FileExists(string path) => false;
        public bool DirectoryExists(string path) => false;
        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => [];
        public Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
            => Task.FromResult(new CommandResult(1, "", ""));
    }

    public static void Register(TestRunner runner, string repoRoot)
    {
        var doc = new InterfaceLoader().Load(Path.Combine(repoRoot, "assets"), "zh_cn");

        runner.AddAsync("Runner.Preflight_ZeroTasksFailsImmediatelyWithoutLocking", async () =>
        {
            var session = new FakeMaaSession();
            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            var logs = new List<HaaLogEntry>();
            taskRunner.LogEmitted += logs.Add;

            var profile = HaaProfile.CreateDefault();
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = false });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.PreflightFailed);
            Assert.False(outcome.Succeeded);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
            Assert.True(logs.Any(l => l.Level == LogLevel.Error && l.Message.Contains("未勾选任何任务")));
        });

        runner.AddAsync("Runner.Preflight_MissingAdbFailsImmediatelyAndStaysIdle", async () =>
        {
            var session = new FakeMaaSession();
            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());

            var profile = HaaProfile.CreateDefault();
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.PreflightFailed);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.AddAsync("Runner.FullFlow_ExecutesTasksAndPostActions", async () =>
        {
            var session = new FakeMaaSession();
            var agent = new FakeAgentLauncher();
            var postSys = new FakePostActionSystem();
            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), agent, postSys);

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Connection.LdExtrasEnabled = true;
            profile.PostAction.CloseController = true;
            profile.PostAction.ExitMode = PostActionExitMode.CloseSoftware;
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });
            profile.Tasks.Add(new TaskEntryConfig { Name = "领取奖励", Entry = "Reward.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.Equal(2, session.ExecutedTasks.Count);
            Assert.Equal("Startup.Entry", session.ExecutedTasks[0].Entry);
            Assert.Equal("Reward.Entry", session.ExecutedTasks[1].Entry);
            Assert.True((session.LastConnectOptions!.ScreencapMethods & MaaAdbScreencapMethods.EmulatorExtras) != 0);
            Assert.Equal(1, agent.StartCount);
            Assert.True(postSys.Calls.Contains("close_emu"));
            Assert.True(postSys.Calls.Contains("close_sw"));
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.AddAsync("Runner.Stop_CancelsRunningTaskCleanly", async () =>
        {
            var session = new FakeMaaSession();
            var started = new TaskCompletionSource();
            session.OnRunTask = async (_, ct) =>
            {
                started.TrySetResult();
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { }
                return new MaaTaskRunResult(false, MaaStatus.Cancelled);
            };

            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var runTask = taskRunner.RunAsync(profile, doc);
            await started.Task;
            taskRunner.Stop();
            var outcome = await runTask;

            Assert.False(outcome.Succeeded);
            Assert.True(session.StopRequested);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.AddAsync("Runner.PostActionPolicy_RespectsSkipOnErrorAndMutualExclusion", async () =>
        {
            var sys = new FakePostActionSystem();
            var cfg = new PostActionConfig
            {
                CloseController = true,
                RunProgram = true,
                ProgramPath = "note.exe",
                ExitMode = PostActionExitMode.Shutdown,
                SkipOnError = true
            };

            // Failed run + SkipOnError -> executes nothing
            var skipped = await PostActionPolicy.ExecuteAsync(cfg, "dnplayer.exe", runSucceeded: false, sys);
            Assert.Equal(0, skipped.Count);
            Assert.Equal(0, sys.Calls.Count);

            // SetDoNothing clears all actions
            PostActionPolicy.SetDoNothing(cfg);
            Assert.True(PostActionPolicy.IsDoNothing(cfg));
            Assert.False(cfg.CloseController);
            Assert.False(cfg.RunProgram);
            Assert.Equal(PostActionExitMode.None, cfg.ExitMode);
        });

        runner.Add("Runner.LogCompactor_StripsAnsiAndCompactsRepeats", () =>
        {
            var c = new LogCompactor();
            var e1 = c.IngestRawLine("\x1b[32m16:00:01.000 | INFO  | 等待画面\x1b[0m");
            Assert.NotNull(e1);
            Assert.Equal(LogLevel.Info, e1!.Level);
            Assert.Equal("等待画面", e1.Message);

            var e2 = c.IngestRawLine("16:00:02.000 | INFO  | 等待画面");
            Assert.NotNull(e2);
            Assert.Contains("×2", e2!.Message);

            // Debug lines from Agent are suppressed in UI log stream
            var dbg = c.IngestRawLine("16:00:03.000 | DEBUG | 细节噪音");
            Assert.Null(dbg);
        });

        runner.Add("Runner.DebugCleanupService_RemovesExpiredAndOverCapImages", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-dbg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var now = DateTime.UtcNow;
                var oldLog = Path.Combine(dir, "old.log");
                File.WriteAllText(oldLog, "old");
                File.SetLastWriteTimeUtc(oldLog, now.AddDays(-5));

                for (int i = 0; i < 5; i++)
                {
                    var img = Path.Combine(dir, $"cap_{i}.png");
                    File.WriteAllBytes(img, [1, 2, 3]);
                    File.SetLastWriteTimeUtc(img, now.AddMinutes(-i));
                }

                var report = DebugCleanupService.Clean(dir, retentionDays: 1, maxImages: 2, nowUtc: now);
                Assert.Equal(4, report.DeletedFiles); // 1 old log + 3 over-cap images
                Assert.Equal(2, Directory.GetFiles(dir, "*.png").Length);
                Assert.False(File.Exists(oldLog));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Runner.ScheduledTaskService_TriggersOncePerMinuteAndDeduplicates", () =>
        {
            var cfg = new ScheduleConfig();
            cfg.EnsureSlotCount();
            Assert.Equal(8, cfg.Slots.Count);
            cfg.Slots[0].Enabled = true;
            cfg.Slots[0].Hour = 4;
            cfg.Slots[0].Minute = 5;

            var now = new DateTime(2026, 12, 9, 4, 5, 10);
            var svc = new ScheduledTaskService(() => cfg, () => now);
            var first = svc.EvaluateOnce();
            Assert.Equal(1, first.Count);
            Assert.Equal(0, first[0].Index);

            // Same minute -> deduped
            var second = svc.EvaluateOnce();
            Assert.Equal(0, second.Count);

            // Next day same minute -> fires again
            now = now.AddDays(1);
            var nextDay = svc.EvaluateOnce();
            Assert.Equal(1, nextDay.Count);
        });

        runner.AddAsync("Runner.Module12_HiddenDebugLogsNeverCaptureFramesAndLeaveZeroResidual", async () =>
        {
            var session = new FakeMaaSession
            {
                CachedFrameToReturn = new MaaImageFrame(1920, 1080, 3, new byte[1920 * 1080 * 3])
            };
            var agent = new FakeAgentLauncher();
            var taskRunner = new TaskRunner(
                repoRoot,
                new FakeRuntimeFactory(session),
                new EmulatorDiscovery(new EmptyEnv()),
                agent,
                new FakePostActionSystem());

            var logs = new List<HaaLogEntry>();
            taskRunner.LogEmitted += logs.Add;

            int debugCaptureDelta = -1;
            int debugEventCount = 0;
            session.OnRunTask = (_, _) =>
            {
                var before = session.CachedFrameCallCount;
                string[] debugEvents =
                [
                    "Node.Action.Starting",
                    "Node.PipelineNode.Succeeded",
                    "Node.Recognition.Succeeded",
                    "Node.NextList.Starting"
                ];
                for (int round = 0; round < 5; round++)
                {
                    foreach (var evt in debugEvents)
                    {
                        session.EmitTaskerEvent(evt, $"{{\"name\":\"CombatStep_{round}\"}}");
                        debugEventCount++;
                    }
                    agent.LastOutputCallback?.Invoke($"16:00:0{round}.000 | DEBUG | 隐藏调试跟踪 #{round}", false);
                    debugEventCount++;
                }
                debugCaptureDelta = session.CachedFrameCallCount - before;
                return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
            };

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.Equal(0, debugCaptureDelta, $"Hidden Debug events must trigger 0 frame captures, got {debugCaptureDelta}.");

            var residualDebugLogs = logs.Count(l => l.Level == LogLevel.Debug);
            var residualDebugFrames = logs.Count(l => l.Level == LogLevel.Debug && l.Thumbnail is not null);
            Assert.Equal(0, residualDebugLogs, $"Expected 0 hidden Debug log entries, got {residualDebugLogs}.");
            Assert.Equal(0, residualDebugFrames, $"Expected 0 residual Debug frames, got {residualDebugFrames}.");

            // Visible task completion still captures its bounded (<= 1280px) thumbnail normally
            Assert.Equal(1, session.CachedFrameCallCount, $"Expected exactly 1 visible task-end frame capture, got {session.CachedFrameCallCount}.");
            Assert.Equal(1280, session.CachedFrameMaxWidths[0]);
            var completionEntry = logs.FirstOrDefault(l => l.Level == LogLevel.Success && l.Message.Contains("完成任务"));
            Assert.NotNull(completionEntry);
            Assert.NotNull(completionEntry!.Thumbnail);
            Assert.Equal(1280, completionEntry.Thumbnail!.Width);
            Assert.Equal(720, completionEntry.Thumbnail.Height);

            Console.WriteLine($"    [Metric 1.2/Core] debugEvents={debugEventCount} debugFrameCaptures={debugCaptureDelta} residualDebugFrames={residualDebugFrames} visibleCaptures={session.CachedFrameCallCount} endThumb={completionEntry.Thumbnail.Width}x{completionEntry.Thumbnail.Height}");
        });

        runner.AddAsync("Runner.Module23_ScheduledTaskLoop_ContinuousExceptions_BoundedBackoffRateLimitedLogAndZeroBusyLoop", async () =>
        {
            int evalAttempts = 0;
            var errorLogs = new List<string>();
            var svc = new ScheduledTaskService(
                getSchedule: () =>
                {
                    Interlocked.Increment(ref evalAttempts);
                    throw new InvalidOperationException("Simulated continuous schedule failure");
                },
                clock: () => DateTime.UtcNow,
                pollInterval: TimeSpan.FromMilliseconds(20),
                initialErrorBackoff: TimeSpan.FromMilliseconds(30),
                maxErrorBackoff: TimeSpan.FromMilliseconds(120),
                errorLogMinInterval: TimeSpan.FromMilliseconds(160),
                onError: (msg, _) =>
                {
                    lock (errorLogs) errorLogs.Add(msg);
                });

            // Deterministic exponential backoff cap verification: 30 -> 60 -> 120 -> 120 -> 120
            Assert.Equal(30, (int)svc.ComputeErrorBackoff(1).TotalMilliseconds);
            Assert.Equal(60, (int)svc.ComputeErrorBackoff(2).TotalMilliseconds);
            Assert.Equal(120, (int)svc.ComputeErrorBackoff(3).TotalMilliseconds);
            Assert.Equal(120, (int)svc.ComputeErrorBackoff(8).TotalMilliseconds);

            var sw = Stopwatch.StartNew();
            svc.Start();
            await Task.Delay(420);
            await svc.StopAsync();
            sw.Stop();

            var count = Volatile.Read(ref evalAttempts);
            int logCount;
            lock (errorLogs) logCount = errorLogs.Count;

            // With 30+60+120+120+120=450ms backoff over ~420ms wall window, bounded to a handful of calls (zero busy-loop!)
            Assert.True(count >= 2 && count <= 10, $"Expected bounded backoff attempts in {sw.ElapsedMilliseconds}ms window, got {count}.");
            Assert.True(logCount >= 1 && logCount < count, $"Expected rate-limited error logs (1 <= logs < attempts), got logs={logCount}, attempts={count}.");

            Console.WriteLine($"    [Metric 2.3/LoopBackoff] windowMs={sw.ElapsedMilliseconds} evalCount={count} errorLogs={logCount} maxBackoffMs=120 busyLoop=false");
        });

        runner.Add("Runner.Module23_BuildWakeTaskXml_ParsesCleanlyAndEnablesWakeToRun", () =>
        {
            const string exePath = @"C:\Program Files\HAA & Co\HAA.exe";
            var xml = ScheduledTaskService.BuildWakeTaskXml(
                hour: 4,
                minute: 5,
                exePath: exePath,
                arguments: "--autorun --schedule-slot 1",
                description: "HAA 定时启动任务 1",
                startDate: new DateTime(2026, 12, 19));

            var parsed = XDocument.Parse(xml);
            var ns = ScheduledTaskService.TaskSchedulerNamespace;
            var root = parsed.Root;
            Assert.NotNull(root);
            Assert.Equal("Task", root!.Name.LocalName);
            Assert.Equal(ns, root.Name.Namespace);
            Assert.Equal("1.2", root.Attribute("version")?.Value);

            var settings = root.Element(ns + "Settings");
            Assert.NotNull(settings);
            Assert.Equal("true", settings!.Element(ns + "WakeToRun")?.Value);
            Assert.Equal("false", settings.Element(ns + "DisallowStartIfOnBatteries")?.Value);
            Assert.Equal("false", settings.Element(ns + "StopIfGoingOnBatteries")?.Value);
            Assert.Equal("IgnoreNew", settings.Element(ns + "MultipleInstancesPolicy")?.Value);

            var trigger = root.Element(ns + "Triggers")?.Element(ns + "CalendarTrigger");
            Assert.NotNull(trigger);
            Assert.Equal("2026-12-19T04:05:00", trigger!.Element(ns + "StartBoundary")?.Value);
            Assert.Equal("1", trigger.Element(ns + "ScheduleByDay")?.Element(ns + "DaysInterval")?.Value);

            var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
            Assert.NotNull(exec);
            Assert.Equal(exePath, exec!.Element(ns + "Command")?.Value);
            Assert.Equal("--autorun --schedule-slot 1", exec.Element(ns + "Arguments")?.Value);
            Assert.Equal(@"C:\Program Files\HAA & Co", exec.Element(ns + "WorkingDirectory")?.Value);

            Console.WriteLine("    [Metric 2.3/WakeXml] parsed=true wakeToRun=true startBoundary=2026-12-19T04:05:00");
        });

        runner.AddAsync("Runner.Module23_SyncWindowsWakeTasksAsync_CreatesXmlDeletesDisabledAndValidatesExitCodes", async () =>
        {
            var calls = new List<(string FileName, IReadOnlyList<string> Args, string? XmlContent, string? TempXmlPath)>();
            var fakeRunner = new FakeScheduledTaskCommandRunner((file, args) =>
            {
                string? xmlContent = null;
                string? tempPath = null;
                for (int i = 0; i < args.Count - 1; i++)
                {
                    if (args[i] == "/XML")
                    {
                        tempPath = args[i + 1];
                        Assert.True(File.Exists(tempPath), $"Temp XML must exist during schtasks /Create: {tempPath}");
                        xmlContent = File.ReadAllText(tempPath);
                    }
                }
                calls.Add((file, args.ToArray(), xmlContent, tempPath));
                return new ScheduledTaskCommandResult(0, "SUCCESS", "");
            });

            var cfg = new ScheduleConfig { WakeComputerAndLaunch = true };
            cfg.EnsureSlotCount();
            cfg.Slots[0].Enabled = true;
            cfg.Slots[0].Hour = 4;
            cfg.Slots[0].Minute = 5;
            cfg.Slots[2].Enabled = true;
            cfg.Slots[2].Hour = 18;
            cfg.Slots[2].Minute = 30;

            var createRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", fakeRunner);
            Assert.True(createRes.Ok, createRes.Message);
            Assert.Equal(2, createRes.CreatedTasks.Count);
            Assert.Equal(6, createRes.DeletedTasks.Count);
            Assert.Equal(8, calls.Count);

            var createCalls = calls.Where(c => c.Args.Contains("/Create")).ToList();
            Assert.Equal(2, createCalls.Count);
            foreach (var cc in createCalls)
            {
                Assert.NotNull(cc.XmlContent);
                var docXml = XDocument.Parse(cc.XmlContent!);
                var wakeEl = docXml.Root?.Element(ScheduledTaskService.TaskSchedulerNamespace + "Settings")
                    ?.Element(ScheduledTaskService.TaskSchedulerNamespace + "WakeToRun");
                Assert.Equal("true", wakeEl?.Value);
                Assert.False(File.Exists(cc.TempXmlPath!), "Temp XML must be cleaned up after schtasks /Create.");
            }

            // Disabling WakeComputerAndLaunch executes /Delete for all 8 slots
            calls.Clear();
            cfg.WakeComputerAndLaunch = false;
            var delRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", fakeRunner);
            Assert.True(delRes.Ok, delRes.Message);
            Assert.Equal(0, delRes.CreatedTasks.Count);
            Assert.Equal(8, delRes.DeletedTasks.Count);
            Assert.True(calls.All(c => c.Args.Contains("/Delete")));

            // Not-found on /Delete is idempotent (Ok=true), whereas Access Denied fails strictly (Ok=false)
            var notFoundRunner = new FakeScheduledTaskCommandRunner((_, _) =>
                new ScheduledTaskCommandResult(1, "", "ERROR: The system cannot find the file specified."));
            var idempotentDel = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", notFoundRunner);
            Assert.True(idempotentDel.Ok, idempotentDel.Message);

            var deniedRunner = new FakeScheduledTaskCommandRunner((_, _) =>
                new ScheduledTaskCommandResult(5, "", "ERROR: Access is denied."));
            cfg.WakeComputerAndLaunch = true;
            var deniedCreate = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", deniedRunner);
            Assert.False(deniedCreate.Ok);
            Assert.True(deniedCreate.Errors.Count >= 2);
            Assert.Contains("Access is denied", deniedCreate.Message);

            // Real async process runner check (no blocking WaitForExit)
            var okProc = await ProcessScheduledTaskCommandRunner.Instance.RunAsync(
                "cmd.exe", ["/c", "echo haa-async-ok"], TimeSpan.FromSeconds(5));
            Assert.Equal(0, okProc.ExitCode);
            Assert.Contains("haa-async-ok", okProc.StandardOutput);

            var failProc = await ProcessScheduledTaskCommandRunner.Instance.RunAsync(
                "cmd.exe", ["/c", "exit 7"], TimeSpan.FromSeconds(5));
            Assert.Equal(7, failProc.ExitCode);

            Console.WriteLine($"    [Metric 2.3/WakeSync] creates={createRes.CreatedTasks.Count} deletesOnDisable={delRes.DeletedTasks.Count} deniedErrors={deniedCreate.Errors.Count} asyncProcExitOk={okProc.ExitCode} asyncProcExitFail={failProc.ExitCode}");
        });

        runner.Add("Runner.Module23_AppLaunchOptionsAndSingleInstanceGuard_PreventsConcurrentDuplicates", () =>
        {
            var autoOpts = AppLaunchOptions.Parse(["--autorun", "--schedule-slot", "3"]);
            Assert.True(autoOpts.AutoRun);
            Assert.False(autoOpts.SmokeUi);
            Assert.Equal(2, autoOpts.ScheduleSlotIndex);

            var eqOpts = AppLaunchOptions.Parse(["--AUTORUN", "--schedule-slot=1"]);
            Assert.True(eqOpts.AutoRun);
            Assert.Equal(0, eqOpts.ScheduleSlotIndex);

            var smokeOpts = AppLaunchOptions.Parse(["--capture-ui", @"C:\tmp\shots"]);
            Assert.True(smokeOpts.SmokeUi);
            Assert.Equal(@"C:\tmp\shots", smokeOpts.CaptureUiDir);
            Assert.False(smokeOpts.AutoRun);

            var emptyOpts = AppLaunchOptions.Parse([]);
            Assert.False(emptyOpts.AutoRun);
            Assert.False(emptyOpts.SmokeUi);
            Assert.True(emptyOpts.ScheduleSlotIndex is null);

            // Verify production Host <-> Updater cross-process mutex name contract
            Assert.Equal(@"Global\HAA_INSTANCE_MUTEX", SingleInstanceGuard.DefaultMutexName);

            var uniqueMutex = $@"Global\HAA_TEST_SINGLE_INSTANCE_{Guid.NewGuid():N}";
            var activated = new ManualResetEventSlim(false);
            using (var primary = SingleInstanceGuard.TryAcquire(uniqueMutex))
            {
                Assert.True(primary.IsPrimaryInstance, "First instance must acquire single-instance Global mutex.");
                primary.StartActivationListener(() => activated.Set());

                using var duplicate = SingleInstanceGuard.TryAcquire(uniqueMutex);
                Assert.False(duplicate.IsPrimaryInstance, "Concurrent duplicate instance must be blocked.");
                Assert.True(duplicate.TrySignalPrimaryInstance(), "Duplicate instance should signal primary activation event.");
                Assert.True(activated.Wait(TimeSpan.FromSeconds(2)), "Primary instance must receive activation callback.");

                bool crossThreadPrimary = true;
                bool updaterWaitAcquiredWhileRunning = true;
                var t = new Thread(() =>
                {
                    using var dup2 = SingleInstanceGuard.TryAcquire(uniqueMutex);
                    crossThreadPrimary = dup2.IsPrimaryInstance;

                    // Mirror Haa.Updater's WaitOne check on the same Global mutex
                    using var updaterMutex = new Mutex(false, uniqueMutex);
                    updaterWaitAcquiredWhileRunning = updaterMutex.WaitOne(0, exitContext: false);
                    if (updaterWaitAcquiredWhileRunning)
                        updaterMutex.ReleaseMutex();
                });
                t.Start();
                t.Join();
                Assert.False(crossThreadPrimary, "Cross-thread concurrent duplicate instance must also be blocked.");
                Assert.False(updaterWaitAcquiredWhileRunning, "Updater mutex check must see Global mutex held while host is running.");
            }

            // After primary disposes, a fresh launch acquires cleanly
            using var relaunched = SingleInstanceGuard.TryAcquire(uniqueMutex);
            Assert.True(relaunched.IsPrimaryInstance, "Global mutex must be cleanly released when primary exits.");

            Console.WriteLine("    [Metric 2.3/SingleInstance] defaultMutex=Global\\HAA_INSTANCE_MUTEX primaryAcquired=true duplicateBlocked=true updaterContractHeld=true activationSignaled=true relaunchAcquired=true");
        });

        runner.AddAsync("Runner.Module40_StageTelemetry_CorrelatesRunIdWithoutRegressingDebugOrInstanceId", async () =>
        {
            var session = new FakeMaaSession
            {
                CachedFrameToReturn = new MaaImageFrame(1920, 1080, 3, new byte[1920 * 1080 * 3])
            };
            var agent = new FakeAgentLauncher();
            var taskRunner = new TaskRunner(
                repoRoot,
                new FakeRuntimeFactory(session),
                new EmulatorDiscovery(new EmptyEnv()),
                agent,
                new FakePostActionSystem());

            var recordedEvents = new List<StageTimingRecord>();
            var eventsLock = new object();
            taskRunner.StageTimingRecorded += rec =>
            {
                lock (eventsLock) recordedEvents.Add(rec);
            };

            var logs = new List<HaaLogEntry>();
            taskRunner.LogEmitted += logs.Add;

            int debugCaptureDelta = -1;
            session.OnRunTask = (_, _) =>
            {
                var before = session.CachedFrameCallCount;
                session.EmitTaskerEvent("Node.Recognition.Succeeded", "{\"name\":\"TelemetryProbe\"}");
                agent.LastOutputCallback?.Invoke("16:00:00.100 | DEBUG | [Telemetry] runId=probe stage=ocr durationMs=1.23 ok=true", false);
                debugCaptureDelta = session.CachedFrameCallCount - before;
                return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
            };

            // Include duplicate InstanceId to confirm 1.3 uniqueness + writeback remains intact
            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { InstanceId = "dup-1", Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });
            profile.Tasks.Add(new TaskEntryConfig { InstanceId = "dup-1", Name = "领取奖励", Entry = "Reward.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.True(!string.IsNullOrWhiteSpace(outcome.RunId), "RunId must be minted and non-empty.");
            Assert.Equal(outcome.RunId, session.RunId);
            Assert.Equal(outcome.RunId, agent.LastRunId);

            // Preserve 1.3 InstanceId uniqueness
            Assert.True(profile.Tasks[0].InstanceId != profile.Tasks[1].InstanceId, "Duplicate InstanceId must be deduplicated.");
            Assert.Equal(TaskRunState.Succeeded, outcome.TaskStates[profile.Tasks[0].InstanceId]);
            Assert.Equal(TaskRunState.Succeeded, outcome.TaskStates[profile.Tasks[1].InstanceId]);

            // Preserve 1.2 zero hidden Debug capture / residual frames
            Assert.Equal(0, debugCaptureDelta, $"Hidden Debug events must trigger 0 captures, got {debugCaptureDelta}.");
            Assert.Equal(0, logs.Count(l => l.Level == LogLevel.Debug));
            Assert.Equal(0, logs.Count(l => l.Level == LogLevel.Debug && l.Thumbnail is not null));

            // Verify telemetry records on both outcome and event stream
            Assert.NotNull(outcome.StageTimings);
            var timings = outcome.StageTimings!;
            List<StageTimingRecord> eventsSnapshot;
            lock (eventsLock) eventsSnapshot = recordedEvents.ToList();

            Assert.Equal(timings.Count, eventsSnapshot.Count);
            Assert.True(timings.All(t => t.RunId == outcome.RunId), "All stage timings must correlate to outcome.RunId.");
            Assert.True(timings.All(t => t.DurationMs >= 0.0), "All stage timings must have non-negative durationMs.");
            Assert.True(timings.Any(t => t.Stage == "startup" && t.Ok), "Missing startup stage timing.");
            Assert.True(timings.Any(t => t.Stage == "screenshot" && t.Ok), "Missing screenshot stage timing.");
            Assert.True(timings.Any(t => t.Stage == "summary" && t.Ok), "Missing summary stage timing.");
            Assert.True(timings.Any(t => t.Stage == "stop" && t.Ok), "Missing stop stage timing.");

            foreach (var rec in timings)
            {
                var line = rec.ToTelemetryLine();
                Assert.Contains($"[Telemetry] runId={outcome.RunId} stage={rec.Stage} durationMs=", line);
            }

            // Second run must mint a distinct runId
            var outcome2 = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome2.Succeeded, outcome2.Summary);
            Assert.True(!string.IsNullOrWhiteSpace(outcome2.RunId));
            Assert.True(outcome2.RunId != outcome.RunId, "Each run must mint a unique runId.");

            // Direct NativeMaaSession telemetry check (constructor/TryGetCachedFrame/Dispose, zero duplicate stop)
            var nativeDir = Path.Combine(repoRoot, "runtime", "maafw");
            if (Directory.Exists(nativeDir))
            {
                MaaNative.RegisterNativeSearchPaths(nativeDir);
                var nativeEvents = new List<StageTimingRecord>();
                using (var native = new NativeMaaSession())
                {
                    native.RunId = "native-test-1";
                    native.StageTimingRecorded += nativeEvents.Add;
                    Assert.True(native.TryGetCachedFrame() is null);
                    native.Dispose();
                    native.Dispose(); // idempotent: must not emit duplicate stop record
                }
                Assert.Equal(1, nativeEvents.Count(e => e.Stage == "stop" && e.Detail == "dispose"));
                Assert.True(nativeEvents.All(e => e.RunId == "native-test-1" && e.DurationMs >= 0.0));
            }

            var startupMs = timings.First(t => t.Stage == "startup").DurationMs;
            var shotMs = timings.First(t => t.Stage == "screenshot").DurationMs;
            var stopMs = timings.First(t => t.Stage == "stop").DurationMs;
            Console.WriteLine($"    [Metric 4.0/Telemetry] runId={outcome.RunId} stages={timings.Count} startupMs={startupMs:0.00} screenshotMs={shotMs:0.00} stopMs={stopMs:0.00} debugCaptures={debugCaptureDelta} uniqueRunId=true");
        });

        runner.Add("Runner.P1_2_SingleInstanceGuard_ForwardsScheduleTriggerPayloadOverIpcAndKeepsActivationCompat", () =>
        {
            var uniqueMutex = $@"Global\HAA_TEST_P12_IPC_{Guid.NewGuid():N}";
            var receivedPayloads = new List<ScheduleTriggerPayload>();
            var payloadLock = new object();
            var firstPayloadArrived = new ManualResetEventSlim(false);
            var secondPayloadArrived = new ManualResetEventSlim(false);
            int activationCount = 0;
            var activated = new ManualResetEventSlim(false);

            using (var primary = SingleInstanceGuard.TryAcquire(uniqueMutex))
            {
                Assert.True(primary.IsPrimaryInstance);
                primary.StartActivationListener(
                    onActivationRequested: () =>
                    {
                        Interlocked.Increment(ref activationCount);
                        activated.Set();
                    },
                    onScheduleTriggerReceived: payload =>
                    {
                        int count;
                        lock (payloadLock)
                        {
                            receivedPayloads.Add(payload);
                            count = receivedPayloads.Count;
                        }
                        if (count == 1) firstPayloadArrived.Set();
                        else if (count >= 2) secondPayloadArrived.Set();
                    });

                using var secondary = SingleInstanceGuard.TryAcquire(uniqueMutex);
                Assert.False(secondary.IsPrimaryInstance);

                var ts1 = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                var p1 = new ScheduleTriggerPayload(AutoRun: true, ScheduleSlotIndex: 2, TriggeredAtLocal: ts1);
                Assert.True(secondary.TrySignalPrimaryInstance(p1), "Secondary --autorun must forward IPC payload to primary.");
                Assert.True(firstPayloadArrived.Wait(TimeSpan.FromSeconds(3)), "Primary did not receive first IPC payload.");

                var ts2 = new DateTime(2026, 12, 20, 4, 6, 8, DateTimeKind.Local);
                var p2 = new ScheduleTriggerPayload(AutoRun: true, ScheduleSlotIndex: 4, TriggeredAtLocal: ts2);
                Assert.True(secondary.TrySignalPrimaryInstance(p2), "Rapid second IPC payload must also succeed.");
                Assert.True(secondPayloadArrived.Wait(TimeSpan.FromSeconds(3)), "Primary did not receive second IPC payload.");

                // Schedule IPC forwarding must NOT spuriously fire interactive activation callback
                Assert.Equal(0, Volatile.Read(ref activationCount));

                // Interactive activation event remains 100% backward compatible
                Assert.True(secondary.TrySignalPrimaryInstance());
                Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
                Assert.Equal(1, Volatile.Read(ref activationCount));

                lock (payloadLock)
                {
                    Assert.Equal(2, receivedPayloads.Count);
                    Assert.True(receivedPayloads[0].AutoRun);
                    Assert.Equal(2, receivedPayloads[0].ScheduleSlotIndex);
                    Assert.Equal(ts1, receivedPayloads[0].TriggeredAtLocal);
                    Assert.True(receivedPayloads[1].AutoRun);
                    Assert.Equal(4, receivedPayloads[1].ScheduleSlotIndex);
                    Assert.Equal(ts2, receivedPayloads[1].TriggeredAtLocal);
                }
            }

            Console.WriteLine("    [Metric P1-2/Core-IPC] forwardedPayloads=2 activationCompat=true");
        });

        runner.Add("Runner.P1_2_ScheduledTaskService_LateWakeCatchUp_GraceWindowMidnightWrapDedupAndDisabledGuards", () =>
        {
            // 1. Cross-minute late wake: 04:04:55 -> 04:06:05 triggers 04:05 enabled slot exactly ONCE; subsequent eval & IPC deduped
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = true;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                var now = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);

                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                var lateFired = svc.EvaluateOnce();
                Assert.Equal(1, lateFired.Count);
                Assert.Equal(0, lateFired[0].Index);

                // Subsequent eval & warm IPC with same (date, slot, HH:mm) -> 0 duplicates
                now = new DateTime(2026, 12, 20, 4, 6, 20, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                var dupIpc = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 6, 25, DateTimeKind.Local)));
                Assert.False(dupIpc.ShouldRun);
                Assert.Equal("duplicate", dupIpc.SkipReason);
                Assert.Equal("2026-12-20|0|04:05", dupIpc.DedupKey);
            }

            // 2. Grace window boundary: inclusive 15m00s fires once; beyond 15m01s fires 0 times
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = true;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                // Beyond window (04:04:55 -> 04:20:01) -> 0 fires
                var nowBeyond = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svcBeyond = new ScheduledTaskService(() => cfg, () => nowBeyond);
                Assert.Equal(0, svcBeyond.EvaluateOnce().Count);
                nowBeyond = new DateTime(2026, 12, 20, 4, 20, 1, DateTimeKind.Local);
                Assert.Equal(0, svcBeyond.EvaluateOnce().Count);

                // Exact inclusive boundary (04:04:55 -> 04:20:00) -> 1 fire
                var nowExact = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svcExact = new ScheduledTaskService(() => cfg, () => nowExact);
                Assert.Equal(0, svcExact.EvaluateOnce().Count);
                nowExact = new DateTime(2026, 12, 20, 4, 20, 0, DateTimeKind.Local);
                Assert.Equal(1, svcExact.EvaluateOnce().Count);
            }

            // 3. Midnight wraparound (23:58:50 -> 00:02:10) triggers 23:59 slot once and retains yesterday's key against double-fire
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[1].Enabled = true;
                cfg.Slots[1].Hour = 23;
                cfg.Slots[1].Minute = 59;

                var now = new DateTime(2026, 12, 19, 23, 58, 50, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 0, 2, 10, DateTimeKind.Local);
                var midnightHit = svc.EvaluateOnce();
                Assert.Equal(1, midnightHit.Count);
                Assert.Equal(1, midnightHit[0].Index);

                // Next poll & IPC after midnight must still dedup against 2026-12-19|1|23:59
                now = new DateTime(2026, 12, 20, 0, 2, 25, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);
                var dupMidnightIpc = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 1, new DateTime(2026, 12, 20, 0, 2, 30, DateTimeKind.Local)));
                Assert.False(dupMidnightIpc.ShouldRun);
                Assert.Equal("duplicate", dupMidnightIpc.SkipReason);
                Assert.Equal("2026-12-19|1|23:59", dupMidnightIpc.DedupKey);
            }

            // 4. Unified dedup: external cold/IPC claim BEFORE EvaluateOnce prevents both exact-minute and late-wake duplicates
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = true;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                var now = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                var claim = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 5, 5, DateTimeKind.Local)));
                Assert.True(claim.ShouldRun);
                Assert.Equal("2026-12-20|0|04:05", claim.DedupKey);

                // Regular eval at 04:05:20 -> 0
                now = new DateTime(2026, 12, 20, 4, 5, 20, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                // Late-wake eval at 04:06:05 -> 0
                now = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                // Second external IPC trigger -> 0
                var dup2 = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 6, 10, DateTimeKind.Local)));
                Assert.False(dup2.ShouldRun);
                Assert.Equal("duplicate", dup2.SkipReason);
            }

            // 5. Disabled-slot & all-slots-disabled guards -> 0 fires everywhere
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = false;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                var now = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                var disabledSlotDecision = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local)));
                Assert.False(disabledSlotDecision.ShouldRun);
                Assert.Equal("slot_disabled", disabledSlotDecision.SkipReason);

                var allDisabledBareDecision = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, null, new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local)));
                Assert.False(allDisabledBareDecision.ShouldRun);
                Assert.Equal("schedule_disabled", allDisabledBareDecision.SkipReason);
            }

            Console.WriteLine("    [Metric P1-2/Core-LateWake] lateWakeHit=1 beyondWindow=0 midnightWrapHit=1 unifiedDup=0 disabledSlot=0 allDisabled=0");
        });
    }

    private sealed class FakeScheduledTaskCommandRunner(Func<string, IReadOnlyList<string>, ScheduledTaskCommandResult> handler)
        : IScheduledTaskCommandRunner
    {
        public Task<ScheduledTaskCommandResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken ct = default)
            => Task.FromResult(handler(fileName, arguments));
    }
}

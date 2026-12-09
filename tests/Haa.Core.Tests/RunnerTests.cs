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
        public MaaConnectOptions? LastConnectOptions { get; private set; }
        public List<(string Entry, string OverrideJson)> ExecutedTasks { get; } = [];
        public Func<string, CancellationToken, Task<MaaTaskRunResult>>? OnRunTask { get; set; }
        public bool StopRequested { get; private set; }
        public event Action<MaaEventMessage>? TaskerEvent;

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
        public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320) => null;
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
        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine)
        {
            StartCount++;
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
    }
}

using System.Diagnostics;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;

namespace Haa.Core.Runner;

public enum TaskRunState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Stopped,
    Skipped
}

public enum RunnerPhase
{
    Idle,
    Preflight,
    Connecting,
    Running,
    Stopping
}

public sealed record TaskRunOutcome(
    bool Succeeded,
    bool PreflightFailed,
    string Summary,
    IReadOnlyDictionary<string, TaskRunState> TaskStates,
    IReadOnlyList<string> ExecutedPostActions,
    string RunId = "",
    IReadOnlyList<StageTimingRecord>? StageTimings = null);

public interface IAgentProcessHandle : IDisposable
{
    bool HasExited { get; }
    Task<bool> WaitForExitAsync(TimeSpan timeout);
    void KillTree();
}

public interface IAgentProcessLauncher
{
    IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine);

    IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine,
        string? runId)
        => Start(pythonExe, agentScriptPath, identifier, workingDirectory, onOutputLine);
}

public sealed class DefaultAgentProcessLauncher : IAgentProcessLauncher
{
    private sealed class ProcessHandle(Process process) : IAgentProcessHandle
    {
        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch { return true; }
            }
        }

        public async Task<bool> WaitForExitAsync(TimeSpan timeout)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await process.WaitForExitAsync(cts.Token);
                return true;
            }
            catch
            {
                return HasExited;
            }
        }

        public void KillTree()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
        }

        public void Dispose()
        {
            KillTree();
            try { process.Dispose(); } catch { }
        }
    }

    public IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine)
        => Start(pythonExe, agentScriptPath, identifier, workingDirectory, onOutputLine, runId: null);

    public IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine,
        string? runId)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(agentScriptPath);
        psi.ArgumentList.Add(identifier);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        if (!string.IsNullOrWhiteSpace(runId))
            psi.Environment["HAA_RUN_ID"] = runId;
        if (File.Exists(Path.Combine(workingDirectory, "MaaAgentServer.dll")) ||
            File.Exists(Path.Combine(workingDirectory, "MaaFramework.dll")))
        {
            psi.Environment["MAAFW_BINARY_PATH"] = workingDirectory;
        }

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 Python Agent：{pythonExe}");

        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data, false); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data, true); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        return new ProcessHandle(proc);
    }
}

/// <summary>
/// Orchestrates Link Start preflight, MaaResource loading, Python Agent lifecycle, ADB connection
/// (bounded timeout, zero lock deadlocks), sequential task execution, and post-actions.
/// </summary>
public sealed class TaskRunner : IDisposable
{
    private readonly string _appRoot;
    private readonly IMaaRuntimeFactory _runtimeFactory;
    private readonly EmulatorDiscovery _discovery;
    private readonly IAgentProcessLauncher _agentLauncher;
    private readonly IPostActionSystem _postActionSystem;
    private readonly Func<string, string, bool> _launchEmulatorFunc;
    private readonly LogCompactor _logCompactor = new();

    private readonly object _stateLock = new();
    private CancellationTokenSource? _runCts;
    private IMaaSession? _activeSession;
    private IAgentProcessHandle? _activeAgentProc;
    private RunnerPhase _phase = RunnerPhase.Idle;
    private long _lastThumbnailTickMs;

    public RunnerPhase Phase
    {
        get { lock (_stateLock) return _phase; }
    }

    public bool IsBusy => Phase != RunnerPhase.Idle;

    public event Action<RunnerPhase>? PhaseChanged;
    public event Action<HaaLogEntry>? LogEmitted;
    public event Action<string, TaskRunState>? TaskStateChanged;
    public event Action<StageTimingRecord>? StageTimingRecorded;

    public static string CreateRunId() => Guid.NewGuid().ToString("N")[..12];

    public TaskRunner(
        string appRoot,
        IMaaRuntimeFactory runtimeFactory,
        EmulatorDiscovery? discovery = null,
        IAgentProcessLauncher? agentLauncher = null,
        IPostActionSystem? postActionSystem = null,
        Func<string, string, bool>? launchEmulatorFunc = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _runtimeFactory = runtimeFactory;
        _discovery = discovery ?? new EmulatorDiscovery();
        _agentLauncher = agentLauncher ?? new DefaultAgentProcessLauncher();
        _postActionSystem = postActionSystem ?? new DefaultPostActionSystem();
        _launchEmulatorFunc = launchEmulatorFunc ?? DefaultLaunchEmulator;
    }

    public async Task<TaskRunOutcome> RunAsync(
        HaaProfile profile,
        InterfaceDocument interfaceDoc,
        CancellationToken externalCt = default)
    {
        var runId = CreateRunId();
        CancellationTokenSource runCts;
        lock (_stateLock)
        {
            if (_phase != RunnerPhase.Idle)
            {
                return new TaskRunOutcome(false, true, "已有任务正在运行中。", new Dictionary<string, TaskRunState>(), [], RunId: runId, StageTimings: []);
            }
            _phase = RunnerPhase.Preflight;
            runCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            if (profile.Runtime.LimitRunDuration)
            {
                var limitMin = Math.Clamp(profile.Runtime.MaxRunDurationMinutes, 1, 720);
                runCts.CancelAfter(TimeSpan.FromMinutes(limitMin));
            }
            _runCts = runCts;
            _lastThumbnailTickMs = 0;
        }

        _logCompactor.Reset();
        PhaseChanged?.Invoke(RunnerPhase.Preflight);

        var stageTimings = new List<StageTimingRecord>();
        var timingsLock = new object();
        var runStartTs = Stopwatch.GetTimestamp();
        var startupRecorded = false;
        var executedTaskCount = 0;

        void RecordStage(StageTimingRecord record)
        {
            lock (timingsLock)
                stageTimings.Add(record);
            Trace.WriteLine(record.ToTelemetryLine());
            try
            {
                StageTimingRecorded?.Invoke(record);
            }
            catch
            {
                // Never let telemetry subscribers disrupt execution.
            }
        }

        void OnSessionStageTiming(StageTimingRecord record)
        {
            var normalized = string.IsNullOrEmpty(record.RunId) ? record with { RunId = runId } : record;
            RecordStage(normalized);
        }

        StageTimingRecord[] SnapshotTimings()
        {
            lock (timingsLock)
                return stageTimings.ToArray();
        }

        var states = new Dictionary<string, TaskRunState>(StringComparer.Ordinal);
        var seenRunIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in profile.Tasks)
        {
            if (string.IsNullOrWhiteSpace(t.InstanceId) || !seenRunIds.Add(t.InstanceId))
            {
                string nextId;
                do { nextId = TaskEntryConfig.CreateInstanceId(); }
                while (!seenRunIds.Add(nextId));
                t.InstanceId = nextId;
            }
            var templateMissing = t.IsTemplateMissing ||
                LegacyConfigMigrator.FindTaskSpec(interfaceDoc, t.TaskTypeId, t.Entry, t.DisplayName) is null;
            states[t.InstanceId] = (t.Enabled && !templateMissing) ? TaskRunState.Pending : TaskRunState.Skipped;
        }

        IAgentProcessHandle? agentProc = null;
        IMaaSession? session = null;
        TaskRunOutcome? outcome = null;

        try
        {
            outcome = await ExecuteRunBodyAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Emit(LogLevel.Warning, "任务已停止。");
            outcome = new TaskRunOutcome(false, false, "任务已停止。", states, []);
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Error, $"执行异常：{ex.Message}");
            outcome = new TaskRunOutcome(false, false, ex.Message, states, []);
        }
        finally
        {
            if (!startupRecorded)
            {
                var startupDetail = outcome?.PreflightFailed == true ? "preflight_failed" : "aborted";
                RecordStage(new StageTimingRecord(runId, "startup", GetElapsedMs(runStartTs), false, startupDetail));
                startupRecorded = true;
            }

            // Non-blocking teardown off the UI thread. Native controller destruction can wait for an in-flight
            // device connection (several seconds), so Stop() only waits a bounded moment and lets cleanup finish
            // in the background instead of leaving the UI stuck in "stopping".
            var stopStartTs = Stopwatch.GetTimestamp();
            var teardown = Task.Run(async () =>
            {
                try
                {
                    if (session is not null)
                    {
                        try { session.DisconnectAgent(); } catch { }
                    }
                    if (agentProc is not null)
                    {
                        var exited = await agentProc.WaitForExitAsync(TimeSpan.FromMilliseconds(1200)).ConfigureAwait(false);
                        if (!exited)
                            agentProc.KillTree();
                        agentProc.Dispose();
                    }
                    if (session is not null)
                    {
                        session.TaskerEvent -= OnTaskerEvent;
                        session.Dispose();
                    }
                }
                catch
                {
                    // Best-effort cleanup only.
                }
            });
            await Task.WhenAny(teardown, Task.Delay(TimeSpan.FromMilliseconds(2500))).ConfigureAwait(false);
            if (session is not null)
                session.StageTimingRecorded -= OnSessionStageTiming;

            var stopDetail = session is null && agentProc is null
                ? "no_session"
                : teardown.IsCompleted ? "clean" : "timeout";
            RecordStage(new StageTimingRecord(runId, "stop", GetElapsedMs(stopStartTs), teardown.IsCompleted, stopDetail));

            RecordStage(new StageTimingRecord(
                runId,
                "summary",
                GetElapsedMs(runStartTs),
                outcome?.Succeeded == true,
                $"tasks={executedTaskCount};preflightFailed={(outcome?.PreflightFailed == true ? "true" : "false")}"));

            lock (_stateLock)
            {
                _activeAgentProc = null;
                _activeSession = null;
                _runCts?.Dispose();
                _runCts = null;
                _phase = RunnerPhase.Idle;
            }
            PhaseChanged?.Invoke(RunnerPhase.Idle);
        }

        return (outcome ?? new TaskRunOutcome(false, false, "任务已停止。", states, [])) with
        {
            RunId = runId,
            StageTimings = SnapshotTimings()
        };

        async Task<TaskRunOutcome> ExecuteRunBodyAsync()
        {
            var ct = runCts.Token;

            // ---- Preflight 1: Enabled tasks ----
            var enabledTasks = profile.Tasks.Where(t => t.Enabled).ToList();
            if (enabledTasks.Count == 0)
            {
                Emit(LogLevel.Error, "未勾选任何任务，请至少勾选 1 项任务后再启动。");
                return new TaskRunOutcome(false, true, "未勾选任何任务。", states, []);
            }

            // ---- Preflight 2: Compile & validate all enabled task options (skip missing templates without mutating Enabled) ----
            var compiledTasks = new List<(TaskEntryConfig Task, string RunEntry, string OverrideJson)>();
            var skippedMissingTemplates = 0;
            foreach (var t in enabledTasks)
            {
                var taskTypeKey = !string.IsNullOrWhiteSpace(t.EffectiveTaskTypeId)
                    ? t.EffectiveTaskTypeId
                    : t.DisplayName;
                var taskSpec = LegacyConfigMigrator.FindTaskSpec(interfaceDoc, t.TaskTypeId, t.Entry, t.DisplayName);
                var displayLabel = string.IsNullOrWhiteSpace(t.DisplayName) ? (taskSpec?.Name ?? taskTypeKey) : t.DisplayName;

                if (t.IsTemplateMissing || taskSpec is null)
                {
                    states[t.InstanceId] = TaskRunState.Skipped;
                    TaskStateChanged?.Invoke(t.InstanceId, TaskRunState.Skipped);
                    Emit(LogLevel.Warning, $"任务「{displayLabel}」（{taskTypeKey}）任务模板缺失，已跳过执行并保留配置。");
                    skippedMissingTemplates++;
                    continue;
                }

                var runEntry = taskSpec.Entry;
                var compiled = OptionCompiler.CompileTaskOverride(interfaceDoc, runEntry, t.Options);
                if (compiled.ValidationErrors.Count > 0)
                {
                    foreach (var err in compiled.ValidationErrors)
                        Emit(LogLevel.Error, $"任务「{displayLabel}」参数校验失败：{err}");
                    return new TaskRunOutcome(false, true, compiled.ValidationErrors[0], states, []);
                }
                compiledTasks.Add((t, runEntry, OptionCompiler.ToPipelineJson(compiled.PipelineOverride)));
            }

            if (compiledTasks.Count == 0)
            {
                var msg = skippedMissingTemplates > 0
                    ? "已勾选任务的模板均缺失，已跳过执行并保留配置。"
                    : "未找到可执行的任务。";
                Emit(LogLevel.Warning, msg);
                return new TaskRunOutcome(false, true, msg, states, []);
            }

            // ---- Preflight 3: Resolve ADB & Address (with optional emulator auto-launch) ----
            var (adbOk, adbPath, address, emuPath) = await ResolveConnectionEndpointAsync(profile.Connection, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                Emit(LogLevel.Warning, "任务已由用户手动停止。");
                return new TaskRunOutcome(false, false, "任务已停止。", states, []);
            }
            if (!adbOk)
            {
                var msg = "未找到可用的 ADB 路径或设备地址，请在「启动游戏」设置面板中检测设备或手动填写 ADB 路径与地址。";
                Emit(LogLevel.Error, msg);
                return new TaskRunOutcome(false, true, msg, states, []);
            }

            // ---- Preflight 4: Resolve resource bundle paths ----
            var resSpec = interfaceDoc.Resources.FirstOrDefault(r =>
                              string.Equals(r.Name, profile.Resource, StringComparison.OrdinalIgnoreCase))
                          ?? interfaceDoc.Resources.FirstOrDefault();
            if (resSpec is null)
            {
                Emit(LogLevel.Error, "interface.json 未定义任何资源包。");
                return new TaskRunOutcome(false, true, "缺少资源包定义。", states, []);
            }

            var bundlePaths = resSpec.Paths
                .Select(p => Path.Combine(interfaceDoc.AssetsDirectory, p.Replace('/', Path.DirectorySeparatorChar)))
                .ToList();
            foreach (var bp in bundlePaths)
            {
                if (!Directory.Exists(bp))
                {
                    Emit(LogLevel.Error, $"缺少资源目录：{bp}");
                    return new TaskRunOutcome(false, true, $"缺少资源目录：{bp}", states, []);
                }
            }

            // ---- Connecting Phase ----
            SetPhase(RunnerPhase.Connecting);
            session = _runtimeFactory.CreateSession();
            session.RunId = runId;
            session.StageTimingRecorded += OnSessionStageTiming;
            lock (_stateLock)
                _activeSession = session;

            session.TaskerEvent += OnTaskerEvent;
            session.ConfigureGlobal(
                Path.Combine(_appRoot, "debug"),
                profile.Runtime.SaveOnError,
                profile.Runtime.DrawDebug);
            session.ConfigureInference(profile.Runtime.InferenceBackend);

            if (!string.IsNullOrWhiteSpace(profile.Runtime.PreRunScript))
            {
                Emit(LogLevel.Info, $"执行开始前脚本：{profile.Runtime.PreRunScript}");
                await RunShellCommandLineAsync(profile.Runtime.PreRunScript, ct).ConfigureAwait(false);
            }

            Emit(LogLevel.Info, $"加载资源包：{resSpec.Label}");
            if (!await session.LoadResourcesAsync(bundlePaths, ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested)
                {
                    Emit(LogLevel.Warning, "任务已由用户手动停止。");
                    return new TaskRunOutcome(false, false, "任务已停止。", states, []);
                }
                Emit(LogLevel.Error, "MaaResource 加载失败，请检查 assets/resource 目录完整性。");
                return new TaskRunOutcome(false, false, "资源加载失败。", states, []);
            }

            // ---- Launch & bind Python Agent (if interface defines one) ----
            string? lastAgentError = null;
            if (interfaceDoc.Agent is not null)
            {
                var (pyExe, agentScript) = ResolveAgentPaths(interfaceDoc.Agent);
                if (string.IsNullOrEmpty(pyExe) || string.IsNullOrEmpty(agentScript))
                {
                    Emit(LogLevel.Error, $"未找到 Python 运行时或 Agent 脚本（期望 python: {pyExe}, script: {agentScript}）。");
                    return new TaskRunOutcome(false, true, "缺少 Python Agent 运行环境。", states, []);
                }

                var agentTimeoutSec = Math.Clamp(profile.Runtime.AgentTimeoutSeconds, 5, 120);
                var identifier = session.PrepareAgentClient(useTcp: true, timeoutMs: agentTimeoutSec * 1000);
                Emit(LogLevel.Info, $"启动 Python Agent（端口 {identifier}）");

                agentProc = _agentLauncher.Start(
                    pyExe,
                    agentScript,
                    identifier,
                    _appRoot,
                    (line, _) =>
                    {
                        var entry = _logCompactor.IngestRawLine(line, "Agent", LogLevel.Info);
                        if (entry is not null)
                        {
                            if (entry.Level == LogLevel.Error && !string.IsNullOrWhiteSpace(entry.Message))
                                Volatile.Write(ref lastAgentError, entry.Message);
                            var thumb = TrySnapStepThumbnail(
                                entry.Level,
                                force: entry.Level is LogLevel.Error or LogLevel.Warning or LogLevel.Success);
                            LogEmitted?.Invoke(thumb is not null ? entry with { Thumbnail = thumb } : entry);
                        }
                    },
                    runId);

                lock (_stateLock)
                    _activeAgentProc = agentProc;

                var connected = await session.ConnectAgentAsync(TimeSpan.FromSeconds(agentTimeoutSec), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    Emit(LogLevel.Warning, "任务已由用户手动停止。");
                    return new TaskRunOutcome(false, false, "任务已停止。", states, []);
                }
                if (!connected)
                {
                    Emit(LogLevel.Error, "Python Agent 握手超时，请检查 debug/backend_*.log。");
                    return new TaskRunOutcome(false, false, "Agent 握手失败。", states, []);
                }
                Emit(LogLevel.Success, "Python Agent 已连接");
            }

            // ---- Connect ADB Controller (explicit timeout, zero lock) ----
            if (EmulatorDiscovery.IsTcpAddress(address))
            {
                Emit(LogLevel.Info, $"连接 ADB：{address}");
                await _discovery.EnsureTcpConnectedAsync(adbPath, address, ct).ConfigureAwait(false);
            }

            var conn = profile.Connection;
            var input = NativeMaaSession.ResolveInputMethodMask(conn);

            string? ldDir = null;
            int? ldPid = null;
            if (conn.LdExtrasEnabled)
            {
                var ldHint = !string.IsNullOrWhiteSpace(conn.LdInstallDir) ? conn.LdInstallDir : emuPath;
                (ldDir, ldPid) = await _discovery.ResolveLdPlayerPidAsync(adbPath, ldHint, conn.LdIndex, ct).ConfigureAwait(false);
                if (ldPid is > 0 && !string.IsNullOrWhiteSpace(ldDir))
                    Emit(LogLevel.Info, $"启用雷电截图增强（PID={ldPid}）");
                else
                    Emit(LogLevel.Warning, "已开启雷电增强但未解析到运行中的雷电进程，将回退标准截图模式。");
            }

            string? mumuDir = null;
            int mumuIdx = Math.Max(0, conn.MumuIndex);
            if (conn.MumuExtrasEnabled)
            {
                mumuDir = _discovery.ResolveMuMuInstallDir(conn.MumuInstallDir, adbPath, emuPath);
                if (mumuIdx == 0)
                    mumuIdx = EmulatorDiscovery.InferMuMuIndexFromAddress(address, mumuIdx);
                if (!string.IsNullOrWhiteSpace(mumuDir))
                    Emit(LogLevel.Info, $"启用 MuMu 12 增强模式（实例 #{mumuIdx}）");
                else
                    Emit(LogLevel.Warning, "已开启 MuMu 12 增强但未找到 MuMu 安装目录，将回退标准模式。");
            }

            string? modAvdDir = conn.ModAvdExtrasEnabled && !string.IsNullOrWhiteSpace(conn.ModAvdInstallDir)
                ? conn.ModAvdInstallDir.Trim()
                : null;

            var extrasConfigured =
                (conn.LdExtrasEnabled && ldPid is > 0 && !string.IsNullOrWhiteSpace(ldDir)) ||
                (conn.MumuExtrasEnabled && !string.IsNullOrWhiteSpace(mumuDir)) ||
                conn.AvdExtrasEnabled ||
                (conn.ModAvdExtrasEnabled && !string.IsNullOrWhiteSpace(modAvdDir)) ||
                conn.AndrowsExtrasEnabled;

            var screencap = NativeMaaSession.ResolveScreencapMethodMask(conn, extrasConfigured);
            var extraConfigJson = NativeMaaSession.BuildAdbExtraConfigJson(
                ldExtrasEnabled: conn.LdExtrasEnabled,
                ldInstallDir: ldDir,
                ldPid: ldPid,
                ldIndex: conn.LdIndex,
                mumuExtrasEnabled: conn.MumuExtrasEnabled,
                mumuInstallDir: mumuDir,
                mumuIndex: mumuIdx,
                avdExtrasEnabled: conn.AvdExtrasEnabled,
                modAvdExtrasEnabled: conn.ModAvdExtrasEnabled,
                modAvdInstallDir: modAvdDir,
                androwsExtrasEnabled: conn.AndrowsExtrasEnabled);

            var ctrlSpec = interfaceDoc.Controllers.FirstOrDefault();
            var timeoutSec = Math.Clamp(conn.ConnectTimeoutSeconds, 3, 120);
            Emit(LogLevel.Info, $"连接设备：{address}");

            var connectOpts = new MaaConnectOptions(
                AdbPath: adbPath,
                Address: address,
                ScreencapMethods: screencap,
                InputMethods: input,
                ConfigJson: extraConfigJson,
                AgentBinaryPath: ResolveMaaAgentBinaryDir(),
                DisplayShortSide: ctrlSpec?.DisplayShortSide ?? 720,
                DisplayRaw: ctrlSpec?.DisplayRaw ?? false,
                Timeout: TimeSpan.FromSeconds(timeoutSec));

            var connectOk = await session.ConnectControllerAsync(connectOpts, ct).ConfigureAwait(false);

            if (!connectOk && !ct.IsCancellationRequested && conn.RestartAdbServerOnFail)
            {
                Emit(LogLevel.Warning, "首次连接失败，正在重启 ADB Server 重试...");
                await _discovery.RestartAdbServerAsync(adbPath, ct).ConfigureAwait(false);
                if (EmulatorDiscovery.IsTcpAddress(address))
                    await _discovery.EnsureTcpConnectedAsync(adbPath, address, ct).ConfigureAwait(false);
                connectOk = await session.ConnectControllerAsync(connectOpts, ct).ConfigureAwait(false);
            }

            if (!connectOk && !ct.IsCancellationRequested && conn.LaunchEmulatorOnConnectFail && !string.IsNullOrWhiteSpace(emuPath))
            {
                Emit(LogLevel.Warning, $"ADB 连接失败，正在尝试启动模拟器：{Path.GetFileName(emuPath)}");
                if (_launchEmulatorFunc(emuPath, conn.EmulatorArgs ?? ""))
                {
                    var waitSec = Math.Clamp(conn.EmulatorLaunchWaitSeconds, 5, 180);
                    Emit(LogLevel.Info, $"等待模拟器启动（{waitSec} 秒）...");
                    await Task.Delay(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false);
                    if (EmulatorDiscovery.IsTcpAddress(address))
                        await _discovery.EnsureTcpConnectedAsync(adbPath, address, ct).ConfigureAwait(false);
                    connectOk = await session.ConnectControllerAsync(connectOpts, ct).ConfigureAwait(false);
                }
            }

            if (ct.IsCancellationRequested)
            {
                Emit(LogLevel.Warning, "任务已由用户手动停止。");
                return new TaskRunOutcome(false, false, "任务已停止。", states, []);
            }
            if (!connectOk)
            {
                Emit(LogLevel.Error, $"设备连接失败：{address}（请确认模拟器已开启 ADB 调试）。");
                return new TaskRunOutcome(false, false, $"设备连接失败：{address}", states, []);
            }

            Emit(LogLevel.Success, $"设备已连接：{address}");
            RecordStage(new StageTimingRecord(runId, "startup", GetElapsedMs(runStartTs), true, "ready"));
            startupRecorded = true;

            // ---- Running Tasks Sequentially ----
            SetPhase(RunnerPhase.Running);
            var allSucceeded = true;

            foreach (var (task, runEntry, overrideJson) in compiledTasks)
            {
                var instanceId = task.InstanceId;
                var displayLabel = string.IsNullOrWhiteSpace(task.DisplayName) ? runEntry : task.DisplayName;
                if (ct.IsCancellationRequested)
                {
                    states[instanceId] = TaskRunState.Stopped;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Stopped);
                    allSucceeded = false;
                    break;
                }

                if (task.IsTemplateMissing ||
                    LegacyConfigMigrator.FindTaskSpec(interfaceDoc, task.TaskTypeId, task.Entry, task.DisplayName) is null)
                {
                    var templateId = !string.IsNullOrWhiteSpace(task.EffectiveTaskTypeId) ? task.EffectiveTaskTypeId : runEntry;
                    states[instanceId] = TaskRunState.Skipped;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Skipped);
                    Emit(LogLevel.Warning, $"任务「{displayLabel}」（{templateId}）任务模板缺失，已跳过执行并保留配置。");
                    continue;
                }

                states[instanceId] = TaskRunState.Running;
                TaskStateChanged?.Invoke(instanceId, TaskRunState.Running);
                EmitSection($"开始任务：{displayLabel}");

                executedTaskCount++;
                var taskSw = Stopwatch.StartNew();
                var res = await session.RunTaskAsync(runEntry, overrideJson, ct).ConfigureAwait(false);
                taskSw.Stop();
                var duration = FormatDuration(taskSw.Elapsed);
                var endLevel = (ct.IsCancellationRequested || res.Status == MaaStatus.Cancelled)
                    ? LogLevel.Warning
                    : res.Succeeded ? LogLevel.Success : LogLevel.Error;
                var endThumb = TrySnapStepThumbnail(endLevel, force: true);

                if (ct.IsCancellationRequested || res.Status == MaaStatus.Cancelled)
                {
                    states[instanceId] = TaskRunState.Stopped;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Stopped);
                    Emit(LogLevel.Warning, $"任务已停止：{displayLabel}", duration, endThumb);
                    allSucceeded = false;
                    break;
                }
                else if (res.Succeeded)
                {
                    states[instanceId] = TaskRunState.Succeeded;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Succeeded);
                    Emit(LogLevel.Success, $"完成任务：{displayLabel}", duration, endThumb);
                }
                else
                {
                    states[instanceId] = TaskRunState.Failed;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Failed);
                    Emit(LogLevel.Error, $"任务失败：{displayLabel}（{res.Status}）", duration, endThumb);
                    allSucceeded = false;
                }
            }

            var postActions = await PostActionPolicy.ExecuteAsync(
                profile.PostAction,
                emuPath,
                runSucceeded: allSucceeded && !ct.IsCancellationRequested,
                _postActionSystem,
                CancellationToken.None).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(profile.Runtime.PostRunScript) &&
                (!ct.IsCancellationRequested || profile.Runtime.RunScriptsOnManualStop))
            {
                Emit(LogLevel.Info, $"执行结束后脚本：{profile.Runtime.PostRunScript}");
                await RunShellCommandLineAsync(profile.Runtime.PostRunScript, CancellationToken.None).ConfigureAwait(false);
            }

            var specificError = Volatile.Read(ref lastAgentError);
            var logSummary = ct.IsCancellationRequested
                ? "任务已由用户手动停止。"
                : allSucceeded ? "全部任务执行完成。" : "部分任务执行失败。";
            var outcomeSummary = !ct.IsCancellationRequested && !allSucceeded && !string.IsNullOrWhiteSpace(specificError)
                ? specificError
                : logSummary;
            Emit(allSucceeded && !ct.IsCancellationRequested ? LogLevel.Success : LogLevel.Warning, logSummary);

            return new TaskRunOutcome(allSucceeded && !ct.IsCancellationRequested, false, outcomeSummary, states, postActions);
        }
    }

    public void Stop()
    {
        IMaaSession? session;
        IAgentProcessHandle? agentProc;
        CancellationTokenSource? cts;
        bool alreadyStopping;
        lock (_stateLock)
        {
            if (_phase == RunnerPhase.Idle) return;
            alreadyStopping = _phase == RunnerPhase.Stopping;
            _phase = RunnerPhase.Stopping;
            session = _activeSession;
            agentProc = _activeAgentProc;
            cts = _runCts;
        }

        PhaseChanged?.Invoke(RunnerPhase.Stopping);
        Emit(LogLevel.Warning, alreadyStopping ? "正在强制停止任务..." : "正在停止任务...");
        try { cts?.Cancel(); } catch { }
        try { session?.PostStop(); } catch { }

        if (alreadyStopping)
        {
            try { session?.DisconnectAgent(); } catch { }
            try { agentProc?.KillTree(); } catch { }
        }
    }

    private async Task<(bool Ok, string AdbPath, string Address, string EmulatorPath)> ResolveConnectionEndpointAsync(
        ConnectionConfig conn,
        CancellationToken ct)
    {
        var adbPath = conn.AdbPath?.Trim() ?? "";
        var address = conn.Address?.Trim() ?? "";
        var emuPath = conn.EmulatorPath?.Trim() ?? "";

        if (!string.IsNullOrWhiteSpace(adbPath) && !string.IsNullOrWhiteSpace(address))
            return (true, adbPath, address, emuPath);

        // Attempt fast auto-discovery without mutating user's saved non-empty fields.
        var devices = await _discovery.DiscoverAsync(adbPath, ct);
        var online = devices.FirstOrDefault(d => d.IsOnline);
        if (online is not null)
        {
            return (
                true,
                string.IsNullOrWhiteSpace(adbPath) ? online.AdbPath : adbPath,
                string.IsNullOrWhiteSpace(address) ? online.Address : address,
                string.IsNullOrWhiteSpace(emuPath) ? online.EmulatorPath : emuPath);
        }

        // If user configured an emulator executable, launch it and wait with countdown.
        if (!string.IsNullOrWhiteSpace(emuPath) && File.Exists(emuPath))
        {
            var waitSec = Math.Clamp(conn.EmulatorLaunchWaitSeconds, 5, 120);
            Emit(LogLevel.Info, $"未检测到在线模拟器，正在启动：{emuPath}（等待 {waitSec}s）...");
            if (_launchEmulatorFunc(emuPath, conn.EmulatorArgs ?? ""))
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(waitSec);
                while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    var retry = await _discovery.DiscoverAsync(adbPath, ct);
                    var hit = retry.FirstOrDefault(d => d.IsOnline);
                    if (hit is not null)
                    {
                        return (
                            true,
                            string.IsNullOrWhiteSpace(adbPath) ? hit.AdbPath : adbPath,
                            string.IsNullOrWhiteSpace(address) ? hit.Address : address,
                            emuPath);
                    }
                }
            }
        }

        return (false, adbPath, address, emuPath);
    }

    private (string PythonExe, string AgentScript) ResolveAgentPaths(InterfaceAgentConfig agent)
    {
        var pythonCandidates = new[]
        {
            Path.Combine(_appRoot, "runtime", "python", "python.exe"),
            Path.Combine(_appRoot, ".venv", "Scripts", "python.exe"),
        };
        var pyExe = pythonCandidates.FirstOrDefault(File.Exists) ?? "";

        var argPath = agent.ChildArgs.FirstOrDefault() ?? "agent/main.py";
        var normalized = argPath.TrimStart('.', '/', '\\').Replace('/', Path.DirectorySeparatorChar);
        var scriptCandidates = new[]
        {
            Path.Combine(_appRoot, normalized),
            Path.Combine(_appRoot, "src", normalized),
            Path.Combine(_appRoot, "agent", "main.py"),
            Path.Combine(_appRoot, "src", "agent", "main.py"),
        };
        var script = scriptCandidates.FirstOrDefault(File.Exists) ?? "";
        return (pyExe, script);
    }

    private string ResolveMaaAgentBinaryDir()
    {
        var candidates = new[]
        {
            Path.Combine(_appRoot, "MaaAgentBinary"),
            Path.Combine(_appRoot, "runtime", "python", "Lib", "site-packages", "MaaAgentBinary"),
            Path.Combine(_appRoot, ".venv", "Lib", "site-packages", "MaaAgentBinary"),
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? "";
    }

    private void OnTaskerEvent(MaaEventMessage ev)
    {
        // LogLevel.Debug step events are never rendered in the UI log stream (even in detailed mode).
        // Never capture screenshots or emit hidden Debug frame entries here so Debug logs trigger
        // zero frame grabs and leave zero residual debug frames.
        _ = ev;
    }

    private MaaImageFrame? TrySnapStepThumbnail(LogLevel level, bool force, long minIntervalMs = 500)
    {
        if (level == LogLevel.Debug)
            return null;

        IMaaSession? session;
        lock (_stateLock)
        {
            if (_phase != RunnerPhase.Running && _phase != RunnerPhase.Stopping)
                return null;
            session = _activeSession;
        }
        if (session is null || !session.IsConnected)
            return null;

        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastThumbnailTickMs);
        if (!force && prev != 0 && now - prev < minIntervalMs)
            return null;

        if (Interlocked.CompareExchange(ref _lastThumbnailTickMs, now, prev) != prev && !force)
            return null;

        if (force)
            Interlocked.Exchange(ref _lastThumbnailTickMs, now);

        // Cap cached step frames to 1280px max width so preview encoding stays lightweight.
        return session.TryGetCachedFrame(maxWidth: 1280);
    }

    private static double GetElapsedMs(long startTimestamp)
        => Math.Max(0.0, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    private static string FormatDuration(TimeSpan elapsed)
    {
        var h = (int)elapsed.TotalHours;
        return $"用时 {h}h {elapsed.Minutes}m {elapsed.Seconds}s";
    }

    private void SetPhase(RunnerPhase phase)
    {
        lock (_stateLock) _phase = phase;
        PhaseChanged?.Invoke(phase);
    }

    private void EmitSection(string header)
    {
        LogEmitted?.Invoke(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", header, IsSectionDivider: true));
    }

    private void Emit(LogLevel level, string message, string? durationText = null, MaaImageFrame? thumbnail = null)
    {
        var safeThumbnail = level == LogLevel.Debug ? null : thumbnail;
        LogEmitted?.Invoke(new HaaLogEntry(DateTime.Now, level, "HAA", message, DurationText: durationText, Thumbnail: safeThumbnail));
    }

    private static bool DefaultLaunchEmulator(string exePath, string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task RunShellCommandLineAsync(string commandLine, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C {commandLine.Trim()}",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Script failure is logged non-fatally and never crashes the runner.
        }
    }

    public void Dispose()
    {
        Stop();
    }
}

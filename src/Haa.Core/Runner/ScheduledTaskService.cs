using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Haa.Core.Config;

namespace Haa.Core.Runner;

public sealed record ScheduledTaskCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false);

public interface IScheduledTaskCommandRunner
{
    Task<ScheduledTaskCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default);
}

public sealed record WakeTaskSyncResult(
    bool Ok,
    string Message,
    IReadOnlyList<string> CreatedTasks,
    IReadOnlyList<string> DeletedTasks,
    IReadOnlyList<string> Errors);

public sealed class ProcessScheduledTaskCommandRunner : IScheduledTaskCommandRunner
{
    public static ProcessScheduledTaskCommandRunner Instance { get; } = new();

    public async Task<ScheduledTaskCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动进程：{fileName}");

        using var timeoutCts = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(timeout)
            : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }

            return new ScheduledTaskCommandResult(
                ExitCode: -1,
                StandardOutput: "",
                StandardError: $"命令执行超时（>{Math.Max(1, (int)timeout.TotalMilliseconds)}ms）",
                TimedOut: true);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new ScheduledTaskCommandResult(proc.ExitCode, stdout, stderr, TimedOut: false);
    }
}

public sealed record ExternalTriggerDecision(
    bool ShouldRun,
    int? ResolvedSlotIndex,
    ScheduleSlotConfig? Slot,
    string? DedupKey,
    string SkipReason);

/// <summary>
/// Evaluates the 8 daily scheduled slots from ScheduleConfig with per-minute &amp; late-wake catch-up
/// deduplication, bounded exception backoff + rate-limited error reporting, and true Windows Task Scheduler
/// wake-task registration (`&lt;WakeToRun&gt;true&lt;/WakeToRun&gt;`).
/// </summary>
public sealed class ScheduledTaskService : IDisposable
{
    public static readonly XNamespace TaskSchedulerNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    public static readonly TimeSpan DefaultLateWakeGraceWindow = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultInitialErrorBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultMaxErrorBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultErrorLogMinInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<ScheduleConfig> _getSchedule;
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _initialErrorBackoff;
    private readonly TimeSpan _maxErrorBackoff;
    private readonly TimeSpan _errorLogMinInterval;
    private readonly TimeSpan _lateWakeGraceWindow;
    private readonly Action<string, Exception>? _onError;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _firedLock = new();
    private readonly HashSet<string> _firedKeys = new(StringComparer.Ordinal);
    private DateTime? _lastEvaluatedLocal;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event Action<int, ScheduleSlotConfig>? SlotTriggered;
    public event Action<string, Exception>? LoopError;

    public ScheduledTaskService(
        Func<ScheduleConfig> getSchedule,
        Func<DateTime>? clock = null,
        TimeSpan? pollInterval = null,
        TimeSpan? initialErrorBackoff = null,
        TimeSpan? maxErrorBackoff = null,
        TimeSpan? errorLogMinInterval = null,
        Action<string, Exception>? onError = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? lateWakeGraceWindow = null)
    {
        _getSchedule = getSchedule ?? throw new ArgumentNullException(nameof(getSchedule));
        _clock = clock ?? (() => DateTime.Now);
        _pollInterval = pollInterval is { Ticks: > 0 } p ? p : DefaultPollInterval;
        _initialErrorBackoff = initialErrorBackoff is { Ticks: > 0 } ib ? ib : DefaultInitialErrorBackoff;
        var maxBackoff = maxErrorBackoff is { Ticks: > 0 } mb ? mb : DefaultMaxErrorBackoff;
        _maxErrorBackoff = maxBackoff >= _initialErrorBackoff ? maxBackoff : _initialErrorBackoff;
        _errorLogMinInterval = errorLogMinInterval is { Ticks: >= 0 } lm ? lm : DefaultErrorLogMinInterval;
        _lateWakeGraceWindow = lateWakeGraceWindow is { Ticks: >= 0 } gw ? gw : DefaultLateWakeGraceWindow;
        _onError = onError;
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, ct));
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), token);
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        int consecutiveFailures = 0;
        DateTime? lastErrorLogAt = null;
        int suppressedErrorCount = 0;

        while (!token.IsCancellationRequested)
        {
            TimeSpan nextDelay;
            try
            {
                EvaluateOnce();
                consecutiveFailures = 0;
                suppressedErrorCount = 0;
                nextDelay = _pollInterval;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                nextDelay = ComputeErrorBackoff(consecutiveFailures);
                ReportLoopErrorRateLimited(ex, consecutiveFailures, nextDelay, ref lastErrorLogAt, ref suppressedErrorCount);
            }

            try
            {
                await _delayAsync(nextDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public TimeSpan ComputeErrorBackoff(int consecutiveFailures)
    {
        var exponent = Math.Clamp(consecutiveFailures - 1, 0, 16);
        var multiplier = 1L << exponent;
        var rawMs = _initialErrorBackoff.TotalMilliseconds * multiplier;
        var clampedMs = Math.Min(rawMs, _maxErrorBackoff.TotalMilliseconds);
        if (double.IsNaN(clampedMs) || double.IsInfinity(clampedMs) || clampedMs <= 0)
            clampedMs = _maxErrorBackoff.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(clampedMs);
    }

    private void ReportLoopErrorRateLimited(
        Exception ex,
        int consecutiveFailures,
        TimeSpan nextBackoff,
        ref DateTime? lastErrorLogAt,
        ref int suppressedErrorCount)
    {
        DateTime now;
        try { now = _clock(); }
        catch { now = DateTime.UtcNow; }

        if (lastErrorLogAt is null || (now - lastErrorLogAt.Value) >= _errorLogMinInterval)
        {
            var suppressedSuffix = suppressedErrorCount > 0 ? $"（已抑制 {suppressedErrorCount} 次重复异常）" : "";
            var message = $"定时调度轮询异常（连续第 {consecutiveFailures} 次，{nextBackoff.TotalSeconds:0.###}s 后重试）{suppressedSuffix}：{ex.Message}";
            lastErrorLogAt = now;
            suppressedErrorCount = 0;

            try { _onError?.Invoke(message, ex); } catch { }
            try { LoopError?.Invoke(message, ex); } catch { }
            Trace.WriteLine($"[HAA][Scheduler] {message}");
        }
        else
        {
            suppressedErrorCount++;
        }
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    public async Task StopAsync()
    {
        var loop = _loopTask;
        Stop();
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>
    /// Builds the unified canonical deduplication key `(scheduledDate, slotIndex, hour, minute)`
    /// shared across cold-start `--autorun`, warm IPC forwarded triggers, and regular/late-wake evaluations.
    /// </summary>
    public static string BuildDedupKey(DateOnly scheduledDate, int slotIndex, int hour, int minute)
        => $"{scheduledDate:yyyy-MM-dd}|{slotIndex}|{Math.Clamp(hour, 0, 23):D2}:{Math.Clamp(minute, 0, 59):D2}";

    private void PruneOldFiredKeysLocked(DateTime referenceLocal)
    {
        var todayPrefix = referenceLocal.ToString("yyyy-MM-dd");
        var yesterdayPrefix = referenceLocal.Date.AddDays(-1).ToString("yyyy-MM-dd");
        _firedKeys.RemoveWhere(k =>
            !k.StartsWith(todayPrefix, StringComparison.Ordinal) &&
            !k.StartsWith(yesterdayPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Validates and atomically claims an external `--autorun` trigger (cold start or warm secondary IPC)
    /// against the unified `(scheduledDate, slotIndex, hour, minute)` deduplication set and slot enablement rules.
    /// </summary>
    public ExternalTriggerDecision TryClaimExternalTrigger(
        ScheduleTriggerPayload payload,
        ScheduleConfig? schedule = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.AutoRun)
            return new ExternalTriggerDecision(false, null, null, null, "not_autorun");

        var cfg = schedule ?? _getSchedule();
        cfg.EnsureSlotCount();
        var triggerTime = payload.TriggeredAtLocal == default ? _clock() : payload.TriggeredAtLocal;

        lock (_firedLock)
        {
            PruneOldFiredKeysLocked(triggerTime);

            if (payload.ScheduleSlotIndex is int idx)
            {
                if (idx < 0 || idx >= cfg.Slots.Count)
                    return new ExternalTriggerDecision(false, null, null, null, "invalid_slot");

                var slot = cfg.Slots[idx];
                if (!slot.Enabled)
                    return new ExternalTriggerDecision(false, idx, slot, null, "slot_disabled");

                var h = Math.Clamp(slot.Hour, 0, 23);
                var m = Math.Clamp(slot.Minute, 0, 59);
                var scheduledDate = ResolveScheduledDateForExternalTrigger(triggerTime, h, m, _lateWakeGraceWindow);
                var key = BuildDedupKey(scheduledDate, idx, h, m);

                if (!_firedKeys.Add(key))
                    return new ExternalTriggerDecision(false, idx, slot, key, "duplicate");

                return new ExternalTriggerDecision(true, idx, slot, key, "");
            }

            // Bare `--autorun` without `--schedule-slot`: require at least one enabled schedule slot.
            bool anyEnabled = false;
            var matchingSlots = new List<(int Index, ScheduleSlotConfig Slot, string Key)>();
            for (int i = 0; i < cfg.Slots.Count; i++)
            {
                var slot = cfg.Slots[i];
                if (!slot.Enabled) continue;
                anyEnabled = true;

                var h = Math.Clamp(slot.Hour, 0, 23);
                var m = Math.Clamp(slot.Minute, 0, 59);
                if (TryMatchSlotWithinWindow(triggerTime, h, m, _lateWakeGraceWindow, out var matchedDate))
                {
                    matchingSlots.Add((i, slot, BuildDedupKey(matchedDate, i, h, m)));
                }
            }

            if (!anyEnabled)
                return new ExternalTriggerDecision(false, null, null, null, "schedule_disabled");

            if (matchingSlots.Count > 0)
            {
                int? firstClaimedIdx = null;
                ScheduleSlotConfig? firstClaimedSlot = null;
                string? firstClaimedKey = null;

                foreach (var (i, slot, key) in matchingSlots)
                {
                    if (_firedKeys.Add(key) && firstClaimedIdx is null)
                    {
                        firstClaimedIdx = i;
                        firstClaimedSlot = slot;
                        firstClaimedKey = key;
                    }
                }

                if (firstClaimedIdx is null)
                    return new ExternalTriggerDecision(false, matchingSlots[0].Index, matchingSlots[0].Slot, matchingSlots[0].Key, "duplicate");

                return new ExternalTriggerDecision(true, firstClaimedIdx, firstClaimedSlot, firstClaimedKey, "");
            }

            var fallbackKey = BuildDedupKey(DateOnly.FromDateTime(triggerTime), -1, triggerTime.Hour, triggerTime.Minute);
            if (!_firedKeys.Add(fallbackKey))
                return new ExternalTriggerDecision(false, null, null, fallbackKey, "duplicate");

            return new ExternalTriggerDecision(true, null, null, fallbackKey, "");
        }
    }

    /// <summary>
    /// Marks the specified slot (or all enabled slots matching the current clock minute)
    /// as already handled so an `--autorun` launch does not double-trigger when the in-process loop starts.
    /// </summary>
    public void MarkSlotFiredForCurrentMinute(ScheduleConfig? schedule = null, int? slotIndex = null)
    {
        var cfg = schedule ?? _getSchedule();
        cfg.EnsureSlotCount();
        var now = _clock();

        lock (_firedLock)
        {
            PruneOldFiredKeysLocked(now);

            if (slotIndex is int idx && idx >= 0 && idx < cfg.Slots.Count)
            {
                var slot = cfg.Slots[idx];
                var h = Math.Clamp(slot.Hour, 0, 23);
                var m = Math.Clamp(slot.Minute, 0, 59);
                var scheduledDate = ResolveScheduledDateForExternalTrigger(now, h, m, _lateWakeGraceWindow);
                _firedKeys.Add(BuildDedupKey(scheduledDate, idx, h, m));
                return;
            }

            for (int i = 0; i < cfg.Slots.Count; i++)
            {
                var slot = cfg.Slots[i];
                if (!slot.Enabled) continue;
                var h = Math.Clamp(slot.Hour, 0, 23);
                var m = Math.Clamp(slot.Minute, 0, 59);
                if (TryMatchSlotWithinWindow(now, h, m, _lateWakeGraceWindow, out var matchedDate))
                    _firedKeys.Add(BuildDedupKey(matchedDate, i, h, m));
            }
        }
    }

    /// <summary>
    /// Checks all enabled slots against the current clock minute and late-wake catch-up window
    /// (when clock advances past a scheduled minute within <see cref="_lateWakeGraceWindow"/>)
    /// and returns any newly triggered slots.
    /// </summary>
    public IReadOnlyList<(int Index, ScheduleSlotConfig Slot)> EvaluateOnce()
    {
        var cfg = _getSchedule();
        cfg.EnsureSlotCount();
        var now = _clock();

        var triggered = new List<(int, ScheduleSlotConfig)>();
        lock (_firedLock)
        {
            PruneOldFiredKeysLocked(now);
            var prev = _lastEvaluatedLocal;
            var canLateCatchUp = prev.HasValue && now > prev.Value && _lateWakeGraceWindow > TimeSpan.Zero;

            for (int i = 0; i < cfg.Slots.Count; i++)
            {
                var slot = cfg.Slots[i];
                if (!slot.Enabled) continue;

                var h = Math.Clamp(slot.Hour, 0, 23);
                var m = Math.Clamp(slot.Minute, 0, 59);

                DateOnly? matchedDate = null;

                // 1. Exact current-minute match
                if (now.Hour == h && now.Minute == m)
                {
                    matchedDate = DateOnly.FromDateTime(now);
                }
                // 2. Late-wake catch-up window (handles sleep/resume or timer stall across minute boundaries, including midnight wraparound)
                else if (canLateCatchUp)
                {
                    var prevLocal = prev!.Value;
                    var todayScheduled = now.Date.AddHours(h).AddMinutes(m);
                    var yesterdayScheduled = todayScheduled.AddDays(-1);

                    if (IsLateWakeEligible(todayScheduled, prevLocal, now, _lateWakeGraceWindow))
                    {
                        matchedDate = DateOnly.FromDateTime(todayScheduled);
                    }
                    else if (IsLateWakeEligible(yesterdayScheduled, prevLocal, now, _lateWakeGraceWindow))
                    {
                        matchedDate = DateOnly.FromDateTime(yesterdayScheduled);
                    }
                }

                if (matchedDate is null) continue;

                var key = BuildDedupKey(matchedDate.Value, i, h, m);
                if (_firedKeys.Add(key))
                    triggered.Add((i, slot));
            }

            _lastEvaluatedLocal = now;
        }

        foreach (var (index, slot) in triggered)
            SlotTriggered?.Invoke(index, slot);

        return triggered;
    }

    private static bool IsLateWakeEligible(
        DateTime scheduledAt,
        DateTime prevEvaluated,
        DateTime now,
        TimeSpan graceWindow)
    {
        if (scheduledAt <= prevEvaluated || scheduledAt > now)
            return false;

        var lateness = now - scheduledAt;
        return lateness >= TimeSpan.Zero && lateness <= graceWindow;
    }

    private static DateOnly ResolveScheduledDateForExternalTrigger(
        DateTime triggerTime,
        int hour,
        int minute,
        TimeSpan graceWindow)
    {
        var todayScheduled = triggerTime.Date.AddHours(hour).AddMinutes(minute);
        var yesterdayScheduled = todayScheduled.AddDays(-1);
        if (triggerTime >= yesterdayScheduled && (triggerTime - yesterdayScheduled) <= graceWindow)
            return DateOnly.FromDateTime(yesterdayScheduled);
        return DateOnly.FromDateTime(todayScheduled);
    }

    private static bool TryMatchSlotWithinWindow(
        DateTime triggerTime,
        int hour,
        int minute,
        TimeSpan graceWindow,
        out DateOnly matchedDate)
    {
        if (triggerTime.Hour == hour && triggerTime.Minute == minute)
        {
            matchedDate = DateOnly.FromDateTime(triggerTime);
            return true;
        }

        var todayScheduled = triggerTime.Date.AddHours(hour).AddMinutes(minute);
        if (triggerTime >= todayScheduled && (triggerTime - todayScheduled) <= graceWindow)
        {
            matchedDate = DateOnly.FromDateTime(todayScheduled);
            return true;
        }

        var yesterdayScheduled = todayScheduled.AddDays(-1);
        if (triggerTime >= yesterdayScheduled && (triggerTime - yesterdayScheduled) <= graceWindow)
        {
            matchedDate = DateOnly.FromDateTime(yesterdayScheduled);
            return true;
        }

        matchedDate = default;
        return false;
    }

    /// <summary>
    /// Generates a valid Windows Task Scheduler v1.2 XML definition with `&lt;WakeToRun&gt;true&lt;/WakeToRun&gt;`
    /// under `&lt;Settings&gt;` for true hardware/OS wake-from-sleep support.
    /// </summary>
    public static string BuildWakeTaskXml(
        int hour,
        int minute,
        string exePath,
        string arguments = "--autorun",
        string? description = null,
        DateTime? startDate = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            throw new ArgumentException("Executable path must not be empty.", nameof(exePath));

        var trimmedExe = exePath.Trim();
        var h = Math.Clamp(hour, 0, 23);
        var m = Math.Clamp(minute, 0, 59);
        var baseDate = (startDate ?? new DateTime(2026, 1, 1)).Date;
        var startBoundary = $"{baseDate:yyyy-MM-dd}T{h:D2}:{m:D2}:00";
        var desc = string.IsNullOrWhiteSpace(description) ? "HAA Daily Scheduled Auto-Run Task" : description.Trim();
        var workingDir = Path.GetDirectoryName(trimmedExe);

        var ns = TaskSchedulerNamespace;
        var execElement = new XElement(ns + "Exec",
            new XElement(ns + "Command", trimmedExe));

        if (!string.IsNullOrWhiteSpace(arguments))
            execElement.Add(new XElement(ns + "Arguments", arguments.Trim()));

        if (!string.IsNullOrWhiteSpace(workingDir))
            execElement.Add(new XElement(ns + "WorkingDirectory", workingDir));

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task",
                new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Description", desc)),
                new XElement(ns + "Triggers",
                    new XElement(ns + "CalendarTrigger",
                        new XElement(ns + "StartBoundary", startBoundary),
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "ScheduleByDay",
                            new XElement(ns + "DaysInterval", "1")))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "LeastPrivilege"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "true"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "true"),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", "7")),
                new XElement(ns + "Actions",
                    new XAttribute("Context", "Author"),
                    execElement)));

        using var writer = new Utf16StringWriter();
        doc.Save(writer);
        return writer.ToString();
    }

    /// <summary>
    /// Asynchronously synchronizes Windows Task Scheduler tasks (`HAA_Schedule_1`..`HAA_Schedule_8`)
    /// using `/Create /F /TN ... /XML &lt;tempXml&gt;` (with `&lt;WakeToRun&gt;true&lt;/WakeToRun&gt;`) for enabled slots
    /// and `/Delete /TN ... /F` for disabled slots or when `WakeComputerAndLaunch` is disabled.
    /// Validates exit codes and stderr/stdout strictly.
    /// </summary>
    public static async Task<WakeTaskSyncResult> SyncWindowsWakeTasksAsync(
        ScheduleConfig schedule,
        string exePath,
        IScheduledTaskCommandRunner? commandRunner = null,
        CancellationToken ct = default,
        TimeSpan? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        schedule.EnsureSlotCount();

        var runner = commandRunner ?? ProcessScheduledTaskCommandRunner.Instance;
        var timeout = commandTimeout is { Ticks: > 0 } t ? t : DefaultCommandTimeout;
        var createdTasks = new List<string>();
        var deletedTasks = new List<string>();
        var errors = new List<string>();

        if (schedule.WakeComputerAndLaunch && string.IsNullOrWhiteSpace(exePath))
        {
            const string msg = "同步系统计划任务失败：无法确定当前程序路径。";
            return new WakeTaskSyncResult(false, msg, createdTasks, deletedTasks, [msg]);
        }

        for (int i = 0; i < schedule.Slots.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var taskName = $"HAA_Schedule_{i + 1}";
            var slot = schedule.Slots[i];

            if (!schedule.WakeComputerAndLaunch || !slot.Enabled)
            {
                try
                {
                    var res = await runner.RunAsync(
                        "schtasks.exe",
                        ["/Delete", "/TN", taskName, "/F"],
                        timeout,
                        ct).ConfigureAwait(false);

                    if (res.ExitCode == 0)
                    {
                        deletedTasks.Add(taskName);
                    }
                    else if (!IsTaskNotFoundResult(res))
                    {
                        errors.Add($"删除计划任务 {taskName} 失败 (exit={res.ExitCode})：{FormatCommandError(res)}");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"删除计划任务 {taskName} 异常：{ex.Message}");
                }
            }
            else
            {
                var tempXmlPath = Path.Combine(Path.GetTempPath(), $"haa_wake_{taskName}_{Guid.NewGuid():N}.xml");
                try
                {
                    var xml = BuildWakeTaskXml(
                        slot.Hour,
                        slot.Minute,
                        exePath,
                        arguments: $"--autorun --schedule-slot {i + 1}",
                        description: $"HAA 定时启动任务 {i + 1}（{Math.Clamp(slot.Hour, 0, 23):D2}:{Math.Clamp(slot.Minute, 0, 59):D2}）");

                    await File.WriteAllTextAsync(tempXmlPath, xml, Encoding.Unicode, ct).ConfigureAwait(false);

                    var res = await runner.RunAsync(
                        "schtasks.exe",
                        ["/Create", "/F", "/TN", taskName, "/XML", tempXmlPath],
                        timeout,
                        ct).ConfigureAwait(false);

                    if (res.ExitCode == 0)
                    {
                        createdTasks.Add(taskName);
                    }
                    else
                    {
                        errors.Add($"注册唤醒计划任务 {taskName} 失败 (exit={res.ExitCode})：{FormatCommandError(res)}");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"注册唤醒计划任务 {taskName} 异常：{ex.Message}");
                }
                finally
                {
                    TryDeleteTempFile(tempXmlPath);
                }
            }
        }

        if (errors.Count > 0)
        {
            return new WakeTaskSyncResult(
                Ok: false,
                Message: $"同步系统计划任务失败（{errors.Count} 项错误）：{errors[0]}",
                CreatedTasks: createdTasks,
                DeletedTasks: deletedTasks,
                Errors: errors);
        }

        var summary = schedule.WakeComputerAndLaunch
            ? $"已同步系统唤醒计划任务（注册 {createdTasks.Count} 项，清理 {deletedTasks.Count} 项）。"
            : $"已清理系统唤醒计划任务（清理 {deletedTasks.Count} 项）。";
        return new WakeTaskSyncResult(true, summary, createdTasks, deletedTasks, errors);
    }

    private static bool IsTaskNotFoundResult(ScheduledTaskCommandResult result)
    {
        if (result.TimedOut) return false;
        var combined = $"{result.StandardError}\n{result.StandardOutput}";
        return combined.Contains("找不到", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("0x80070002", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatCommandError(ScheduledTaskCommandResult result)
    {
        var err = (result.StandardError ?? "").Trim();
        var std = (result.StandardOutput ?? "").Trim();
        if (!string.IsNullOrEmpty(err) && !string.IsNullOrEmpty(std))
            return $"{err} | {std}";
        if (!string.IsNullOrEmpty(err)) return err;
        if (!string.IsNullOrEmpty(std)) return std;
        return result.TimedOut ? "命令超时" : "未知错误";
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private sealed class Utf16StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.Unicode;
    }

    public void Dispose() => Stop();
}

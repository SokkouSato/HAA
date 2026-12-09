using System.Diagnostics;
using Haa.Core.Config;

namespace Haa.Core.Runner;

/// <summary>
/// Evaluates the 8 daily scheduled slots from ScheduleConfig with per-minute deduplication
/// and optional Windows Task Scheduler wake-task sync.
/// </summary>
public sealed class ScheduledTaskService : IDisposable
{
    private readonly Func<ScheduleConfig> _getSchedule;
    private readonly Func<DateTime> _clock;
    private readonly HashSet<string> _firedKeys = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event Action<int, ScheduleSlotConfig>? SlotTriggered;

    public ScheduledTaskService(Func<ScheduleConfig> getSchedule, Func<DateTime>? clock = null)
    {
        _getSchedule = getSchedule;
        _clock = clock ?? (() => DateTime.Now);
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    EvaluateOnce();
                    await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }
            }
        }, token);
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Checks all enabled slots against the current clock minute and returns any newly triggered slots.
    /// </summary>
    public IReadOnlyList<(int Index, ScheduleSlotConfig Slot)> EvaluateOnce()
    {
        var cfg = _getSchedule();
        cfg.EnsureSlotCount();
        var now = _clock();
        var dateKey = now.ToString("yyyy-MM-dd");

        // Prune previous-day keys so memory never grows
        _firedKeys.RemoveWhere(k => !k.StartsWith(dateKey, StringComparison.Ordinal));

        var triggered = new List<(int, ScheduleSlotConfig)>();
        for (int i = 0; i < cfg.Slots.Count; i++)
        {
            var slot = cfg.Slots[i];
            if (!slot.Enabled) continue;
            var h = Math.Clamp(slot.Hour, 0, 23);
            var m = Math.Clamp(slot.Minute, 0, 59);
            if (now.Hour != h || now.Minute != m) continue;

            var key = $"{dateKey}|{i}|{h:D2}:{m:D2}";
            if (_firedKeys.Add(key))
            {
                triggered.Add((i, slot));
                SlotTriggered?.Invoke(i, slot);
            }
        }
        return triggered;
    }

    /// <summary>
    /// Best-effort sync of Windows Task Scheduler tasks (`HAA_Schedule_1`..`HAA_Schedule_8`)
    /// when `WakeComputerAndLaunch` is toggled. Never throws on non-elevated accounts.
    /// </summary>
    public static (bool Ok, string Message) SyncWindowsWakeTasks(ScheduleConfig schedule, string exePath)
    {
        schedule.EnsureSlotCount();
        try
        {
            for (int i = 0; i < schedule.Slots.Count; i++)
            {
                var taskName = $"HAA_Schedule_{i + 1}";
                var slot = schedule.Slots[i];
                if (!schedule.WakeComputerAndLaunch || !slot.Enabled || string.IsNullOrWhiteSpace(exePath))
                {
                    RunSchTasks($"/Delete /TN \"{taskName}\" /F");
                }
                else
                {
                    var time = $"{Math.Clamp(slot.Hour, 0, 23):D2}:{Math.Clamp(slot.Minute, 0, 59):D2}";
                    var cmd = $"\"{exePath}\" --autorun";
                    RunSchTasks($"/Create /F /SC DAILY /TN \"{taskName}\" /TR \"{cmd}\" /ST {time}");
                }
            }
            return (true, schedule.WakeComputerAndLaunch ? "已同步系统计划任务。" : "已清理系统计划任务。");
        }
        catch (Exception ex)
        {
            return (false, $"同步系统计划任务失败：{ex.Message}");
        }
    }

    private static void RunSchTasks(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi);
        proc?.WaitForExit(3000);
    }

    public void Dispose() => Stop();
}

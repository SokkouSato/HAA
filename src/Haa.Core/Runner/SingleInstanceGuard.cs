namespace Haa.Core.Runner;

/// <summary>
/// Parsed startup CLI flags for HAA (including scheduled-wake `--autorun` and `--schedule-slot`).
/// </summary>
public sealed record AppLaunchOptions(
    bool AutoRun = false,
    bool SmokeUi = false,
    string? CaptureUiDir = null,
    int? ScheduleSlotIndex = null)
{
    public static AppLaunchOptions Default { get; } = new();

    public static AppLaunchOptions Parse(IEnumerable<string>? args)
    {
        if (args is null)
            return Default;

        var list = args as IList<string> ?? args.ToList();
        bool autoRun = false;
        bool smokeUi = false;
        string? captureUiDir = null;
        int? scheduleSlotIndex = null;

        for (int i = 0; i < list.Count; i++)
        {
            var arg = (list[i] ?? "").Trim();
            if (arg.Length == 0) continue;

            if (arg.Equals("--autorun", StringComparison.OrdinalIgnoreCase))
            {
                autoRun = true;
            }
            else if (arg.Equals("--smoke-ui", StringComparison.OrdinalIgnoreCase))
            {
                smokeUi = true;
            }
            else if (arg.Equals("--capture-ui", StringComparison.OrdinalIgnoreCase) && i + 1 < list.Count)
            {
                var next = list[++i];
                if (!string.IsNullOrWhiteSpace(next))
                {
                    captureUiDir = next;
                    smokeUi = true;
                }
            }
            else if (arg.Equals("--schedule-slot", StringComparison.OrdinalIgnoreCase) && i + 1 < list.Count)
            {
                if (TryParseSlotNumber(list[++i], out var slotIdx))
                    scheduleSlotIndex = slotIdx;
            }
            else if (arg.StartsWith("--schedule-slot=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg["--schedule-slot=".Length..];
                if (TryParseSlotNumber(value, out var slotIdx))
                    scheduleSlotIndex = slotIdx;
            }
        }

        return new AppLaunchOptions(autoRun, smokeUi, captureUiDir, scheduleSlotIndex);
    }

    private static bool TryParseSlotNumber(string? raw, out int zeroBasedIndex)
    {
        zeroBasedIndex = -1;
        if (int.TryParse((raw ?? "").Trim(), out var oneBased) && oneBased is >= 1 and <= 8)
        {
            zeroBasedIndex = oneBased - 1;
            return true;
        }
        return false;
    }
}

/// <summary>
/// Cross-process single-instance guard backed by a named OS mutex plus an optional
/// named activation event so interactive duplicate launches can bring the primary window forward
/// while unattended `--autorun` launches exit cleanly without blocking.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Global\HAA_INSTANCE_MUTEX";

    private readonly string _mutexName;
    private readonly string _activationEventName;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationWaitHandle;
    private int _disposed;

    public bool IsPrimaryInstance { get; }

    private SingleInstanceGuard(string mutexName, Mutex? mutex, bool ownsMutex)
    {
        _mutexName = mutexName;
        _activationEventName = $"{mutexName}_ACTIVATE";
        _mutex = mutex;
        _ownsMutex = ownsMutex;
        IsPrimaryInstance = ownsMutex;
    }

    public static SingleInstanceGuard TryAcquire(string? mutexName = null)
    {
        var effectiveName = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName.Trim();
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: true, name: effectiveName, out var createdNew);
            if (createdNew)
                return new SingleInstanceGuard(effectiveName, mutex, ownsMutex: true);

            mutex.Dispose();
            return new SingleInstanceGuard(effectiveName, mutex: null, ownsMutex: false);
        }
        catch (UnauthorizedAccessException)
        {
            // Mutex already exists with a different privilege/ACL -> another instance is running.
            mutex?.Dispose();
            return new SingleInstanceGuard(effectiveName, mutex: null, ownsMutex: false);
        }
    }

    /// <summary>
    /// Starts listening for activation signals from secondary interactive launches.
    /// </summary>
    public void StartActivationListener(Action onActivationRequested)
    {
        if (!IsPrimaryInstance || Volatile.Read(ref _disposed) != 0 || _activationEvent is not null)
            return;

        try
        {
            _activationEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: _activationEventName);
            _activationWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _activationEvent,
                (_, timedOut) =>
                {
                    if (!timedOut && Volatile.Read(ref _disposed) == 0)
                    {
                        try { onActivationRequested(); } catch { }
                    }
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch
        {
            _activationEvent?.Dispose();
            _activationEvent = null;
        }
    }

    /// <summary>
    /// Signals the existing primary instance to bring its window to the foreground.
    /// </summary>
    public bool TrySignalPrimaryInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(_activationEventName, out var existing))
            {
                using (existing)
                    return existing.Set();
            }
        }
        catch
        {
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var waitHandle = _activationWaitHandle;
        _activationWaitHandle = null;
        try { waitHandle?.Unregister(null); } catch { }

        var actEvent = _activationEvent;
        _activationEvent = null;
        try { actEvent?.Dispose(); } catch { }

        var mutex = _mutex;
        _mutex = null;
        if (mutex is not null)
        {
            if (_ownsMutex)
            {
                _ownsMutex = false;
                try { mutex.ReleaseMutex(); } catch { }
            }
            try { mutex.Dispose(); } catch { }
        }
    }
}

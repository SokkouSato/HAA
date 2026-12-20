using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Haa.Core.Runner;

/// <summary>
/// Cross-process IPC payload forwarded from a secondary scheduled `--autorun` launch
/// to the already-running primary HAA instance.
/// </summary>
public sealed record ScheduleTriggerPayload(
    bool AutoRun,
    int? ScheduleSlotIndex,
    DateTime TriggeredAtLocal);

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
    private readonly string _pipeName;
    private readonly object _pipeLock = new();
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationWaitHandle;
    private CancellationTokenSource? _pipeCts;
    private Task? _pipeLoopTask;
    private NamedPipeServerStream? _activePipeServer;
    private int _disposed;

    public bool IsPrimaryInstance { get; }

    private SingleInstanceGuard(string mutexName, Mutex? mutex, bool ownsMutex)
    {
        _mutexName = mutexName;
        _activationEventName = $"{mutexName}_ACTIVATE";
        _pipeName = DerivePipeName(mutexName);
        _mutex = mutex;
        _ownsMutex = ownsMutex;
        IsPrimaryInstance = ownsMutex;
    }

    private static string DerivePipeName(string mutexName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(mutexName));
        return $"HAA_IPC_{Convert.ToHexString(hash.AsSpan(0, 8))}";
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
        => StartActivationListener(onActivationRequested, onScheduleTriggerReceived: null);

    /// <summary>
    /// Starts listening for activation signals and optional cross-process schedule trigger
    /// IPC payloads forwarded by secondary `--autorun` launches.
    /// </summary>
    public void StartActivationListener(
        Action onActivationRequested,
        Action<ScheduleTriggerPayload>? onScheduleTriggerReceived)
    {
        if (!IsPrimaryInstance || Volatile.Read(ref _disposed) != 0)
            return;

        if (_activationEvent is null)
        {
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

        if (onScheduleTriggerReceived is not null)
        {
            StartScheduleTriggerPipeListener(onScheduleTriggerReceived);
        }
    }

    private void StartScheduleTriggerPipeListener(Action<ScheduleTriggerPayload> onScheduleTriggerReceived)
    {
        lock (_pipeLock)
        {
            if (_pipeCts is not null || Volatile.Read(ref _disposed) != 0)
                return;

            NamedPipeServerStream? initialServer = null;
            CancellationTokenSource? cts = null;
            try
            {
                // Create the first listening pipe server synchronously before returning
                // so immediate secondary launches never race server creation.
                initialServer = CreatePipeServerStream(_pipeName);
                cts = new CancellationTokenSource();
                _activePipeServer = initialServer;
                _pipeCts = cts;
                var token = cts.Token;
                _pipeLoopTask = Task.Run(() => RunPipeListenerLoopAsync(initialServer, onScheduleTriggerReceived, token));
            }
            catch
            {
                TryDisposePipe(initialServer);
                cts?.Dispose();
                _activePipeServer = null;
                _pipeCts = null;
            }
        }
    }

    private static NamedPipeServerStream CreatePipeServerStream(string pipeName)
        => new(
            pipeName,
            PipeDirection.In,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

    private async Task RunPipeListenerLoopAsync(
        NamedPipeServerStream? initialServer,
        Action<ScheduleTriggerPayload> onScheduleTriggerReceived,
        CancellationToken token)
    {
        NamedPipeServerStream? current = initialServer;
        while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            if (current is null)
            {
                try
                {
                    current = CreatePipeServerStream(_pipeName);
                    lock (_pipeLock)
                        _activePipeServer = current;
                }
                catch
                {
                    break;
                }
            }

            try
            {
                await current.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                TryDisposePipe(current);
                current = null;
                continue;
            }

            var connected = current;
            current = null;

            // Pre-create next listening server immediately so rapid back-to-back IPC clients never race.
            if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    current = CreatePipeServerStream(_pipeName);
                    lock (_pipeLock)
                        _activePipeServer = current;
                }
                catch
                {
                    current = null;
                }
            }

            try
            {
                using (connected)
                {
                    using var reader = new StreamReader(
                        connected,
                        Encoding.UTF8,
                        detectEncodingFromByteOrderMarks: false,
                        bufferSize: 1024,
                        leaveOpen: true);
                    var json = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var payload = JsonSerializer.Deserialize<ScheduleTriggerPayload>(json);
                        if (payload is not null && Volatile.Read(ref _disposed) == 0)
                        {
                            try { onScheduleTriggerReceived(payload); } catch { }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed or prematurely closed client payloads cleanly.
            }
        }

        TryDisposePipe(current);
    }

    private static void TryDisposePipe(NamedPipeServerStream? pipe)
    {
        if (pipe is null) return;
        try { pipe.Dispose(); } catch { }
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

    /// <summary>
    /// Forwards a structured schedule trigger payload to the existing primary instance over
    /// the per-mutex named pipe (falling back to the activation event for non-AutoRun payloads).
    /// </summary>
    public bool TrySignalPrimaryInstance(ScheduleTriggerPayload payload, int timeoutMs = 1500)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var effectiveTimeout = Math.Clamp(timeoutMs, 100, 15000);
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(effectiveTimeout);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return !payload.AutoRun && TrySignalPrimaryInstance();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancellationTokenSource? pipeCts;
        NamedPipeServerStream? activePipe;
        lock (_pipeLock)
        {
            pipeCts = _pipeCts;
            _pipeCts = null;
            activePipe = _activePipeServer;
            _activePipeServer = null;
        }
        try { pipeCts?.Cancel(); } catch { }
        TryDisposePipe(activePipe);
        try { pipeCts?.Dispose(); } catch { }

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

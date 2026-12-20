using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Haa.Core.Interface;

namespace Haa.Core.Config;

/// <summary>
/// Configuration options for <see cref="ConfigStore"/> debouncing, bounded retry backoff,
/// rate-limited error notification, and shutdown drain timeout.
/// </summary>
public sealed class ConfigStoreOptions
{
    public TimeSpan DebounceDelay { get; init; } = ConfigStore.DefaultDebounceDelay;
    public int MaxRetryAttempts { get; init; } = ConfigStore.DefaultMaxRetryAttempts;
    public TimeSpan InitialRetryDelay { get; init; } = ConfigStore.DefaultInitialRetryDelay;
    public TimeSpan MaxRetryDelay { get; init; } = ConfigStore.DefaultMaxRetryDelay;
    public TimeSpan ErrorNotificationInterval { get; init; } = ConfigStore.DefaultErrorNotificationInterval;
    public TimeSpan DisposeFlushTimeout { get; init; } = ConfigStore.DefaultDisposeFlushTimeout;
}

/// <summary>
/// Event payload for rate-limited configuration persistence failure notifications.
/// </summary>
public sealed record ConfigSaveErrorEventArgs(
    long TargetRevision,
    int Attempt,
    int MaxRetryAttempts,
    TimeSpan? NextRetryDelay,
    Exception Exception,
    bool RetriesExhausted,
    int SuppressedCount);

/// <summary>
/// Single-source-of-truth config manager for config/haa.json with a single-writer persistence queue,
/// monotonically increasing revision tracking, debounced atomic writes (tmp -> File.Replace -> .bak),
/// bounded exponential backoff retry, rate-limited error notifications, and automatic fallback to .bak.
/// </summary>
public sealed class ConfigStore : IDisposable, IAsyncDisposable
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(200);
    public const int DefaultMaxRetryAttempts = 5;
    public static readonly TimeSpan DefaultInitialRetryDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultErrorNotificationInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultDisposeFlushTimeout = TimeSpan.FromSeconds(5);

    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly struct FlushResult(bool succeeded, Exception? error)
    {
        public static readonly FlushResult Success = new(true, null);
        public static FlushResult Fail(Exception error) => new(false, error);

        public bool Succeeded { get; } = succeeded;
        public Exception? Error { get; } = error;
    }

    private sealed class FlushWaiter(long targetRevision, long registeredAtAttemptSequence, bool failFastOnError)
    {
        public long TargetRevision { get; } = targetRevision;
        public long RegisteredAtAttemptSequence { get; } = registeredAtAttemptSequence;
        public bool FailFastOnError { get; } = failFastOnError;
        public TaskCompletionSource<FlushResult> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct ConfigSnapshot(long Revision, byte[] Utf8Json);

    private readonly string _appRoot;
    private readonly string _configPath;
    private readonly string _backupPath;
    private readonly TimeSpan _debounceDelay;
    private readonly int _maxRetryAttempts;
    private readonly TimeSpan _initialRetryDelay;
    private readonly TimeSpan _maxRetryDelay;
    private readonly TimeSpan _errorNotificationInterval;
    private readonly TimeSpan _disposeFlushTimeout;

    private readonly object _sync = new();
    private readonly List<FlushWaiter> _waiters = [];
    private readonly Task _writerTask;

    private TaskCompletionSource<bool> _wakeSignal = CreateWakeSignal();
    private long _latestRevision;
    private long _flushedRevision;
    private ConfigSnapshot? _pendingSnapshot;
    private long _attemptSequence;
    private bool _hasScheduledAttempt;
    private long _scheduledBaseTimestamp;
    private TimeSpan _scheduledDelay;
    private bool _immediateRequested;
    private bool _writeInProgress;
    private int _retryAttempt;
    private bool _retriesExhausted;
    private int _consecutiveFailures;
    private Exception? _lastSaveError;
    private bool _hasNotifiedErrorSinceSuccess;
    private long _lastErrorNotificationTimestamp;
    private int _suppressedErrorCount;
    private bool _disposing;
    private bool _shutdownAttempted;
    private bool _disposed;

    public HaaConfig Current { get; private set; }
    public string ConfigPath => _configPath;
    public string BackupPath => _backupPath;
    public bool LoadedFromBackup { get; private set; }
    public bool MigratedFromLegacy { get; private set; }

    /// <summary>Monotonically increasing revision number representing the latest pending configuration state.</summary>
    public long LatestRevision
    {
        get { lock (_sync) return _latestRevision; }
    }

    /// <summary>Highest configuration revision confirmed persisted to disk.</summary>
    public long FlushedRevision
    {
        get { lock (_sync) return _flushedRevision; }
    }

    /// <summary>True when there are modifications not yet confirmed persisted to disk.</summary>
    public bool HasUnsavedChanges
    {
        get { lock (_sync) return _flushedRevision < _latestRevision; }
    }

    /// <summary>Number of consecutive write failures since the last successful persistence.</summary>
    public int ConsecutiveSaveFailures
    {
        get { lock (_sync) return _consecutiveFailures; }
    }

    /// <summary>Most recent persistence error, cleared upon successful write.</summary>
    public Exception? LastSaveError
    {
        get { lock (_sync) return _lastSaveError; }
    }

    public event Action<HaaConfig>? Saved;

    /// <summary>
    /// Rate-limited notification fired when persisting configuration to disk fails.
    /// Invoked on a background ThreadPool thread; never blocks the UI thread.
    /// </summary>
    public event Action<ConfigSaveErrorEventArgs>? SaveFailed;

    public ConfigStore(string appRoot, InterfaceDocument? interfaceDoc = null, TimeSpan? debounceDelay = null)
        : this(appRoot, interfaceDoc, new ConfigStoreOptions
        {
            DebounceDelay = debounceDelay ?? DefaultDebounceDelay
        })
    {
    }

    public ConfigStore(string appRoot, InterfaceDocument? interfaceDoc, ConfigStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _appRoot = Path.GetFullPath(appRoot);
        var configDir = Path.Combine(_appRoot, "config");
        _configPath = Path.Combine(configDir, "haa.json");
        _backupPath = Path.Combine(configDir, "haa.json.bak");

        _debounceDelay = options.DebounceDelay < TimeSpan.Zero ? TimeSpan.Zero : options.DebounceDelay;
        _maxRetryAttempts = Math.Max(0, options.MaxRetryAttempts);
        _initialRetryDelay = options.InitialRetryDelay < TimeSpan.Zero ? TimeSpan.Zero : options.InitialRetryDelay;
        _maxRetryDelay = options.MaxRetryDelay < _initialRetryDelay ? _initialRetryDelay : options.MaxRetryDelay;
        _errorNotificationInterval = options.ErrorNotificationInterval < TimeSpan.Zero
            ? TimeSpan.Zero
            : options.ErrorNotificationInterval;
        _disposeFlushTimeout = options.DisposeFlushTimeout <= TimeSpan.Zero
            ? DefaultDisposeFlushTimeout
            : options.DisposeFlushTimeout;

        Current = LoadCore(interfaceDoc);
        _writerTask = Task.Run(WriterLoopAsync);
    }

    private static TaskCompletionSource<bool> CreateWakeSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalWriterLocked() => _wakeSignal.TrySetResult(true);

    private HaaConfig LoadCore(InterfaceDocument? interfaceDoc)
    {
        if (File.Exists(_configPath) && TryReadConfig(_configPath, out var primary) && primary is not null)
        {
            NormalizeConfig(primary, interfaceDoc);
            return primary;
        }

        if (File.Exists(_backupPath) && TryReadConfig(_backupPath, out var backup) && backup is not null)
        {
            LoadedFromBackup = true;
            NormalizeConfig(backup, interfaceDoc);
            return backup;
        }

        var migrated = LegacyConfigMigrator.TryMigrate(_appRoot, interfaceDoc);
        if (migrated is not null)
        {
            MigratedFromLegacy = true;
            NormalizeConfig(migrated, interfaceDoc);
            var migratedBytes = JsonSerializer.SerializeToUtf8Bytes(migrated, SerializerOptions);
            WriteAtomicToDisk(migratedBytes);
            _latestRevision = 1;
            _flushedRevision = 1;
            return migrated;
        }

        var fresh = new HaaConfig();
        fresh.Profiles.Add(HaaProfile.CreateDefault());
        NormalizeConfig(fresh, interfaceDoc);
        return fresh;
    }

    private static void NormalizeConfig(HaaConfig config, InterfaceDocument? interfaceDoc)
    {
        config.Ui ??= new UiPreferences();
        config.Update ??= new UpdatePreferences();
        config.Profiles ??= [];
        if (config.Profiles.Count == 0)
            config.Profiles.Add(HaaProfile.CreateDefault());

        foreach (var p in config.Profiles)
        {
            p.Connection ??= new ConnectionConfig();
            p.PostAction ??= new PostActionConfig();
            p.Runtime ??= new RuntimeConfig();
            p.Tasks ??= [];
            LegacyConfigMigrator.EnsureProfileTasksMatchInterface(p, interfaceDoc);
        }

        _ = config.GetActiveProfile();
    }

    private static bool TryReadConfig(string path, out HaaConfig? config)
    {
        try
        {
            var json = File.ReadAllText(path);
            config = JsonSerializer.Deserialize<HaaConfig>(json, SerializerOptions);
            return config is not null;
        }
        catch (Exception)
        {
            config = null;
            return false;
        }
    }

    private byte[] SerializeSnapshotBytesLocked() =>
        JsonSerializer.SerializeToUtf8Bytes(Current, SerializerOptions);

    /// <summary>
    /// Captures an immutable UTF-8 JSON snapshot on the caller/owner thread, increments the
    /// monotonic configuration revision, and schedules a debounced atomic write on the
    /// single-writer queue (default 200ms). Runs zero disk I/O on the caller thread.
    /// </summary>
    public void ScheduleSave()
    {
        lock (_sync)
        {
            if (_disposed) return;

            var snapshotBytes = SerializeSnapshotBytesLocked();
            _latestRevision++;
            _pendingSnapshot = new ConfigSnapshot(_latestRevision, snapshotBytes);
            _retriesExhausted = false;

            if (_consecutiveFailures == 0)
            {
                _hasScheduledAttempt = true;
                _scheduledBaseTimestamp = Stopwatch.GetTimestamp();
                _scheduledDelay = _debounceDelay;
            }
            else if (!_hasScheduledAttempt && !_writeInProgress)
            {
                _retryAttempt = 0;
                _hasScheduledAttempt = true;
                _scheduledBaseTimestamp = Stopwatch.GetTimestamp();
                _scheduledDelay = _debounceDelay;
            }

            SignalWriterLocked();
        }
    }

    /// <summary>
    /// Captures the current configuration as a new revision, bypasses debounce, and blocks until
    /// the single-writer queue persists that revision to disk (throws on write failure while
    /// preserving dirty state and scheduling bounded retry).
    /// </summary>
    public void SaveImmediate() => SaveNow();

    /// <summary>
    /// Explicit synchronous save through the single-writer queue.
    /// </summary>
    public void SaveNow()
    {
        FlushWaiter waiter;
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ConfigStore));

            var snapshotBytes = SerializeSnapshotBytesLocked();
            _latestRevision++;
            _pendingSnapshot = new ConfigSnapshot(_latestRevision, snapshotBytes);
            _retriesExhausted = false;
            _retryAttempt = 0;
            _immediateRequested = true;
            waiter = new FlushWaiter(_latestRevision, _attemptSequence, failFastOnError: true);
            _waiters.Add(waiter);
            SignalWriterLocked();
        }

        try
        {
            var result = waiter.Tcs.Task.GetAwaiter().GetResult();
            if (!result.Succeeded && result.Error is not null)
                ExceptionDispatchInfo.Capture(result.Error).Throw();
        }
        finally
        {
            lock (_sync)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>
    /// Synchronously flushes pending unsaved revisions through the single-writer queue.
    /// No-op if already clean or disposed.
    /// </summary>
    public void FlushIfDirty()
    {
        FlushWaiter? waiter;
        lock (_sync)
        {
            if (_disposed || _flushedRevision >= _latestRevision)
                return;

            _pendingSnapshot = new ConfigSnapshot(_latestRevision, SerializeSnapshotBytesLocked());
            _retriesExhausted = false;
            _retryAttempt = 0;
            _immediateRequested = true;
            waiter = new FlushWaiter(_latestRevision, _attemptSequence, failFastOnError: true);
            _waiters.Add(waiter);
            SignalWriterLocked();
        }

        try
        {
            var result = waiter.Tcs.Task.GetAwaiter().GetResult();
            if (!result.Succeeded && result.Error is not null)
                ExceptionDispatchInfo.Capture(result.Error).Throw();
        }
        finally
        {
            lock (_sync)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>
    /// Immediately triggers and awaits disk persistence for any pending unsaved revisions.
    /// Throws on write failure while retaining unsaved state and scheduling bounded retry.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        FlushWaiter? waiter;
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ConfigStore));

            if (_flushedRevision >= _latestRevision)
                return;

            _pendingSnapshot = new ConfigSnapshot(_latestRevision, SerializeSnapshotBytesLocked());
            _retriesExhausted = false;
            _retryAttempt = 0;
            _immediateRequested = true;
            waiter = new FlushWaiter(_latestRevision, _attemptSequence, failFastOnError: true);
            _waiters.Add(waiter);
            SignalWriterLocked();
        }

        try
        {
            var result = await waiter.Tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded && result.Error is not null)
                ExceptionDispatchInfo.Capture(result.Error).Throw();
        }
        finally
        {
            lock (_sync)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>
    /// Waits for pending debounced writes or scheduled backoff retries to persist the current
    /// revision to disk without disturbing retry timing. Returns true once persisted, or false
    /// if retries are exhausted, the store is disposed without persisting, or the timeout elapses.
    /// </summary>
    public async Task<bool> WaitForFlushAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        FlushWaiter? waiter;
        lock (_sync)
        {
            if (_flushedRevision >= _latestRevision)
                return true;

            if (_disposed && _writerTask.IsCompleted)
                return false;

            if (_retriesExhausted && !_immediateRequested && !_hasScheduledAttempt && !_writeInProgress)
                return false;

            waiter = new FlushWaiter(_latestRevision, _attemptSequence, failFastOnError: false);
            _waiters.Add(waiter);
        }

        try
        {
            var waitTask = waiter.Tcs.Task;
            if (timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delayTask = Task.Delay(timeout.Value, cts.Token);
                var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
                if (completed == waitTask)
                {
                    cts.Cancel();
                    var result = await waitTask.ConfigureAwait(false);
                    return result.Succeeded;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            var finalResult = await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return finalResult.Succeeded;
        }
        finally
        {
            lock (_sync)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    private async Task WriterLoopAsync()
    {
        while (true)
        {
            TimeSpan? waitDelay = null;
            Task? wakeTask = null;
            bool shouldWriteNow = false;
            bool shouldExit = false;
            bool isShutdownFlush = false;
            long attemptSeq = 0;
            ConfigSnapshot? snapshot = null;

            lock (_sync)
            {
                var hasUnsaved = _flushedRevision < _latestRevision;

                if (_disposing)
                {
                    if (hasUnsaved && !_shutdownAttempted && _pendingSnapshot is { } shutdownSnapshot)
                    {
                        _shutdownAttempted = true;
                        _hasScheduledAttempt = false;
                        _immediateRequested = false;
                        _writeInProgress = true;
                        attemptSeq = ++_attemptSequence;
                        shouldWriteNow = true;
                        isShutdownFlush = true;
                        snapshot = shutdownSnapshot;
                    }
                    else
                    {
                        shouldExit = true;
                    }
                }
                else if (!hasUnsaved)
                {
                    _hasScheduledAttempt = false;
                    _immediateRequested = false;
                    _wakeSignal = CreateWakeSignal();
                    wakeTask = _wakeSignal.Task;
                    waitDelay = Timeout.InfiniteTimeSpan;
                }
                else if (_immediateRequested && _pendingSnapshot is { } immediateSnapshot)
                {
                    _immediateRequested = false;
                    _hasScheduledAttempt = false;
                    _writeInProgress = true;
                    attemptSeq = ++_attemptSequence;
                    shouldWriteNow = true;
                    snapshot = immediateSnapshot;
                }
                else if (_hasScheduledAttempt && _pendingSnapshot is { } scheduledSnapshot)
                {
                    var remaining = _scheduledDelay - Stopwatch.GetElapsedTime(_scheduledBaseTimestamp);
                    if (remaining <= TimeSpan.Zero)
                    {
                        _hasScheduledAttempt = false;
                        _writeInProgress = true;
                        attemptSeq = ++_attemptSequence;
                        shouldWriteNow = true;
                        snapshot = scheduledSnapshot;
                    }
                    else
                    {
                        _wakeSignal = CreateWakeSignal();
                        wakeTask = _wakeSignal.Task;
                        waitDelay = remaining;
                    }
                }
                else
                {
                    // Pending unsaved changes after retry exhaustion: park until next explicit trigger or Dispose.
                    _wakeSignal = CreateWakeSignal();
                    wakeTask = _wakeSignal.Task;
                    waitDelay = Timeout.InfiniteTimeSpan;
                }
            }

            if (shouldExit)
                break;

            if (!shouldWriteNow)
            {
                if (waitDelay == Timeout.InfiniteTimeSpan)
                {
                    await wakeTask!.ConfigureAwait(false);
                }
                else
                {
                    using var delayCts = new CancellationTokenSource();
                    var delayTask = Task.Delay(waitDelay!.Value, delayCts.Token);
                    var completed = await Task.WhenAny(wakeTask!, delayTask).ConfigureAwait(false);
                    if (completed == wakeTask)
                        delayCts.Cancel();
                }

                continue;
            }

            ExecuteWriteAttempt(snapshot!.Value, attemptSeq, isShutdownFlush);
        }

        CompleteRemainingWaitersOnExit();
    }

    private void ExecuteWriteAttempt(ConfigSnapshot snapshot, long attemptSeq, bool isShutdownFlush)
    {
        var targetRevision = snapshot.Revision;
        try
        {
            WriteAtomicToDisk(snapshot.Utf8Json);

            List<FlushWaiter>? completedWaiters = null;
            lock (_sync)
            {
                _writeInProgress = false;
                if (targetRevision > _flushedRevision)
                    _flushedRevision = targetRevision;

                if (_pendingSnapshot is { } pending && pending.Revision <= _flushedRevision)
                    _pendingSnapshot = null;

                _consecutiveFailures = 0;
                _retryAttempt = 0;
                _retriesExhausted = false;
                _lastSaveError = null;
                _hasNotifiedErrorSinceSuccess = false;
                _suppressedErrorCount = 0;

                if (_waiters.Count > 0)
                {
                    for (var i = _waiters.Count - 1; i >= 0; i--)
                    {
                        if (_waiters[i].TargetRevision <= _flushedRevision)
                        {
                            completedWaiters ??= [];
                            completedWaiters.Add(_waiters[i]);
                            _waiters.RemoveAt(i);
                        }
                    }
                }

                if (!_disposing && _flushedRevision < _latestRevision && !_immediateRequested && !_hasScheduledAttempt)
                {
                    _hasScheduledAttempt = true;
                    _scheduledBaseTimestamp = Stopwatch.GetTimestamp();
                    _scheduledDelay = _debounceDelay;
                }
            }

            InvokeSavedSafely(snapshot.Utf8Json);

            if (completedWaiters is not null)
            {
                foreach (var waiter in completedWaiters)
                    waiter.Tcs.TrySetResult(FlushResult.Success);
            }
        }
        catch (Exception ex)
        {
            List<FlushWaiter>? failedWaiters = null;
            ConfigSaveErrorEventArgs? errorEventArgs = null;

            lock (_sync)
            {
                _writeInProgress = false;
                _consecutiveFailures++;
                _lastSaveError = ex;

                TimeSpan? nextRetryDelay = null;
                bool retriesExhausted;
                int attemptNumber;

                if (isShutdownFlush)
                {
                    attemptNumber = _consecutiveFailures;
                    retriesExhausted = true;
                    _retriesExhausted = true;
                    _hasScheduledAttempt = false;
                }
                else if (_latestRevision > targetRevision && !_immediateRequested)
                {
                    // A newer revision arrived while this write was failing; start a fresh bounded cycle.
                    attemptNumber = _retryAttempt + 1;
                    _retryAttempt = 0;
                    retriesExhausted = false;
                    _retriesExhausted = false;
                    nextRetryDelay = _debounceDelay;
                    _hasScheduledAttempt = true;
                    _scheduledBaseTimestamp = Stopwatch.GetTimestamp();
                    _scheduledDelay = _debounceDelay;
                }
                else
                {
                    attemptNumber = _retryAttempt + 1;
                    if (_retryAttempt < _maxRetryAttempts)
                    {
                        _retryAttempt++;
                        nextRetryDelay = ComputeBackoffDelay(_retryAttempt);
                        retriesExhausted = false;
                        _retriesExhausted = false;
                        if (!_immediateRequested)
                        {
                            _hasScheduledAttempt = true;
                            _scheduledBaseTimestamp = Stopwatch.GetTimestamp();
                            _scheduledDelay = nextRetryDelay.Value;
                        }
                    }
                    else
                    {
                        retriesExhausted = true;
                        _retriesExhausted = true;
                        _hasScheduledAttempt = false;
                    }
                }

                var nowTs = Stopwatch.GetTimestamp();
                var shouldNotify = !_hasNotifiedErrorSinceSuccess
                    || _errorNotificationInterval <= TimeSpan.Zero
                    || Stopwatch.GetElapsedTime(_lastErrorNotificationTimestamp, nowTs) >= _errorNotificationInterval;

                if (shouldNotify)
                {
                    var suppressed = _suppressedErrorCount;
                    _suppressedErrorCount = 0;
                    _hasNotifiedErrorSinceSuccess = true;
                    _lastErrorNotificationTimestamp = nowTs;
                    errorEventArgs = new ConfigSaveErrorEventArgs(
                        targetRevision,
                        attemptNumber,
                        _maxRetryAttempts,
                        nextRetryDelay,
                        ex,
                        retriesExhausted,
                        suppressed);
                }
                else
                {
                    _suppressedErrorCount++;
                }

                if (_waiters.Count > 0)
                {
                    var noMoreRetries = retriesExhausted && !_immediateRequested && !_hasScheduledAttempt;
                    for (var i = _waiters.Count - 1; i >= 0; i--)
                    {
                        var waiter = _waiters[i];
                        var failThisWaiter =
                            (waiter.FailFastOnError && waiter.RegisteredAtAttemptSequence < attemptSeq)
                            || (!waiter.FailFastOnError && noMoreRetries);

                        if (failThisWaiter)
                        {
                            failedWaiters ??= [];
                            failedWaiters.Add(waiter);
                            _waiters.RemoveAt(i);
                        }
                    }
                }
            }

            if (errorEventArgs is not null)
                InvokeSaveFailedSafely(errorEventArgs);

            if (failedWaiters is not null)
            {
                var failure = FlushResult.Fail(ex);
                foreach (var waiter in failedWaiters)
                    waiter.Tcs.TrySetResult(failure);
            }
        }
    }

    private void CompleteRemainingWaitersOnExit()
    {
        List<FlushWaiter> remaining;
        Exception? lastError;
        long flushed;

        lock (_sync)
        {
            remaining = new List<FlushWaiter>(_waiters);
            _waiters.Clear();
            lastError = _lastSaveError;
            flushed = _flushedRevision;
        }

        foreach (var waiter in remaining)
        {
            if (flushed >= waiter.TargetRevision)
                waiter.Tcs.TrySetResult(FlushResult.Success);
            else
                waiter.Tcs.TrySetResult(FlushResult.Fail(lastError ?? new ObjectDisposedException(nameof(ConfigStore))));
        }
    }

    private TimeSpan ComputeBackoffDelay(int retryNumber)
    {
        if (_initialRetryDelay <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var shift = Math.Min(retryNumber - 1, 30);
        var multiplier = 1L << shift;
        var maxTicks = _maxRetryDelay.Ticks;
        var initialTicks = _initialRetryDelay.Ticks;

        var delayTicks = initialTicks > maxTicks / multiplier
            ? maxTicks
            : Math.Min(initialTicks * multiplier, maxTicks);

        return TimeSpan.FromTicks(delayTicks);
    }

    private void WriteAtomicToDisk(byte[] bytes)
    {
        var dir = Path.GetDirectoryName(_configPath)!;
        Directory.CreateDirectory(dir);
        var tmpPath = $"{_configPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(_configPath))
            {
                File.Replace(tmpPath, _configPath, _backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, _configPath, overwrite: true);
            }
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp file cleanup.
        }
    }

    private void InvokeSavedSafely(byte[] snapshotBytes)
    {
        var handler = Saved;
        if (handler is null)
            return;

        try
        {
            var snapshot = JsonSerializer.Deserialize<HaaConfig>(snapshotBytes, SerializerOptions);
            if (snapshot is not null)
                handler(snapshot);
        }
        catch
        {
            // Never allow event subscriber exceptions to terminate the single-writer loop.
        }
    }

    private void InvokeSaveFailedSafely(ConfigSaveErrorEventArgs args)
    {
        try
        {
            SaveFailed?.Invoke(args);
        }
        catch
        {
            // Never allow event subscriber exceptions to terminate the single-writer loop.
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _disposing = true;
            SignalWriterLocked();
        }

        try
        {
            _writerTask.Wait(_disposeFlushTimeout);
        }
        catch
        {
            // Bounded drain on exit must never deadlock or throw unhandled exceptions.
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _disposing = true;
            SignalWriterLocked();
        }

        try
        {
            await _writerTask.WaitAsync(_disposeFlushTimeout).ConfigureAwait(false);
        }
        catch
        {
            // Bounded drain on exit must never deadlock or throw unhandled exceptions.
        }
    }
}

using Haa.Core.Config;

namespace Haa.Core.Runner;

/// <summary>
/// Immutable snapshot of the effective debug/log retention policy.
/// </summary>
public sealed record DebugRetentionPolicySnapshot(int LogRetentionDays, int MaxDebugImages);

/// <summary>
/// Result payload returned by <see cref="IDebugRetentionPolicyService.CleanAsync"/>.
/// </summary>
public sealed record DebugCleanupResult(
    int DeletedFiles,
    long FreedBytes,
    int EffectiveRetentionDays,
    int EffectiveMaxImages,
    bool UsedOverride);

/// <summary>
/// Aggregated file count and byte usage statistics for debug/log directories.
/// </summary>
public sealed record DebugDirectoryStats(
    int TotalFiles,
    int ImageCount,
    int LogCount,
    long TotalBytes,
    long ImageBytes,
    long LogBytes);

/// <summary>
/// Single policy authority for debug screenshot and log retention, supporting persistent default updates
/// and non-mutating one-off cleanup overrides.
/// </summary>
public interface IDebugRetentionPolicyService
{
    int LogRetentionDays { get; }
    int MaxDebugImages { get; }

    event Action<DebugRetentionPolicySnapshot>? PolicyChanged;

    DebugRetentionPolicySnapshot GetCurrentPolicy();
    DebugRetentionPolicySnapshot UpdateDefaults(int logRetentionDays, int maxDebugImages);
    DebugRetentionPolicySnapshot ReloadFromConfig();

    Task<DebugCleanupResult> CleanAsync(
        int? overrideRetentionDays = null,
        int? overrideMaxImages = null,
        CancellationToken ct = default);

    Task<DebugDirectoryStats> GetStatsAsync(CancellationToken ct = default);
}

/// <summary>
/// Default <see cref="IDebugRetentionPolicyService"/> backed by <see cref="ConfigStore"/>
/// and delegating file deletion to <see cref="DebugCleanupService"/>.
/// </summary>
public sealed class DebugRetentionPolicyService : IDebugRetentionPolicyService
{
    public const int MinLogRetentionDays = 1;
    public const int MaxLogRetentionDays = 30;
    public const int MinMaxDebugImages = 10;
    public const int MaxMaxDebugImages = 2000;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp"
    };

    private static readonly HashSet<string> LogExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log", ".txt", ".zip"
    };

    private readonly ConfigStore _configStore;
    private readonly IReadOnlyList<string> _targetDirectories;
    private readonly object _sync = new();
    private DebugRetentionPolicySnapshot _lastSnapshot;

    public string DebugDir { get; }
    public string LogsDir { get; }

    public int LogRetentionDays => ClampLogRetentionDays(_configStore.Current.Ui.LogRetentionDays);
    public int MaxDebugImages => ClampMaxDebugImages(_configStore.Current.Ui.MaxDebugImages);

    public event Action<DebugRetentionPolicySnapshot>? PolicyChanged;

    public DebugRetentionPolicyService(ConfigStore configStore, string debugDir, string logsDir)
    {
        ArgumentNullException.ThrowIfNull(configStore);

        _configStore = configStore;
        DebugDir = string.IsNullOrWhiteSpace(debugDir) ? string.Empty : Path.GetFullPath(debugDir);
        LogsDir = string.IsNullOrWhiteSpace(logsDir) ? string.Empty : Path.GetFullPath(logsDir);
        _targetDirectories = BuildDeduplicatedDirectories(DebugDir, LogsDir);
        _lastSnapshot = ReadNormalizedFromConfig();
    }

    public static DebugRetentionPolicyService FromAppRoot(ConfigStore configStore, string appRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appRoot);
        var fullRoot = Path.GetFullPath(appRoot);
        return new DebugRetentionPolicyService(
            configStore,
            Path.Combine(fullRoot, "debug"),
            Path.Combine(fullRoot, "logs"));
    }

    public static int ClampLogRetentionDays(int days) =>
        Math.Clamp(days, MinLogRetentionDays, MaxLogRetentionDays);

    public static int ClampMaxDebugImages(int maxImages) =>
        Math.Clamp(maxImages, MinMaxDebugImages, MaxMaxDebugImages);

    public DebugRetentionPolicySnapshot GetCurrentPolicy() => ReadNormalizedFromConfig();

    public DebugRetentionPolicySnapshot UpdateDefaults(int logRetentionDays, int maxDebugImages)
    {
        var nextDays = ClampLogRetentionDays(logRetentionDays);
        var nextImages = ClampMaxDebugImages(maxDebugImages);
        var nextSnapshot = new DebugRetentionPolicySnapshot(nextDays, nextImages);

        var shouldSave = false;
        var shouldNotify = false;

        lock (_sync)
        {
            var ui = _configStore.Current.Ui;
            if (ui.LogRetentionDays != nextDays || ui.MaxDebugImages != nextImages)
            {
                ui.LogRetentionDays = nextDays;
                ui.MaxDebugImages = nextImages;
                shouldSave = true;
            }

            if (nextSnapshot != _lastSnapshot)
            {
                _lastSnapshot = nextSnapshot;
                shouldNotify = true;
            }
        }

        if (shouldSave)
            _configStore.ScheduleSave();

        if (shouldNotify)
            PolicyChanged?.Invoke(nextSnapshot);

        return nextSnapshot;
    }

    public DebugRetentionPolicySnapshot ReloadFromConfig()
    {
        var current = ReadNormalizedFromConfig();
        var shouldNotify = false;

        lock (_sync)
        {
            if (current != _lastSnapshot)
            {
                _lastSnapshot = current;
                shouldNotify = true;
            }
        }

        if (shouldNotify)
            PolicyChanged?.Invoke(current);

        return current;
    }

    public Task<DebugCleanupResult> CleanAsync(
        int? overrideRetentionDays = null,
        int? overrideMaxImages = null,
        CancellationToken ct = default)
    {
        var usedOverride = overrideRetentionDays.HasValue || overrideMaxImages.HasValue;
        var policy = GetCurrentPolicy();
        var effectiveDays = overrideRetentionDays.HasValue
            ? ClampLogRetentionDays(overrideRetentionDays.Value)
            : policy.LogRetentionDays;
        var effectiveImages = overrideMaxImages.HasValue
            ? ClampMaxDebugImages(overrideMaxImages.Value)
            : policy.MaxDebugImages;

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var deletedFiles = 0;
            var freedBytes = 0L;
            var nowUtc = DateTime.UtcNow;

            foreach (var dir in _targetDirectories)
            {
                ct.ThrowIfCancellationRequested();
                var report = DebugCleanupService.Clean(dir, effectiveDays, effectiveImages, nowUtc);
                deletedFiles += report.DeletedFiles;
                freedBytes += report.FreedBytes;
            }

            return new DebugCleanupResult(
                deletedFiles,
                freedBytes,
                effectiveDays,
                effectiveImages,
                usedOverride);
        }, ct);
    }

    public Task<DebugDirectoryStats> GetStatsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var imageCount = 0;
            var logCount = 0;
            var imageBytes = 0L;
            var logBytes = 0L;

            foreach (var dir in _targetDirectories)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir))
                    continue;

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var path in files)
                {
                    ct.ThrowIfCancellationRequested();
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(path);
                        if (!info.Exists)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    var ext = info.Extension;
                    if (ImageExtensions.Contains(ext))
                    {
                        imageCount++;
                        imageBytes += info.Length;
                    }
                    else if (LogExtensions.Contains(ext))
                    {
                        logCount++;
                        logBytes += info.Length;
                    }
                }
            }

            return new DebugDirectoryStats(
                TotalFiles: imageCount + logCount,
                ImageCount: imageCount,
                LogCount: logCount,
                TotalBytes: imageBytes + logBytes,
                ImageBytes: imageBytes,
                LogBytes: logBytes);
        }, ct);
    }

    private DebugRetentionPolicySnapshot ReadNormalizedFromConfig()
    {
        var ui = _configStore.Current.Ui;
        return new DebugRetentionPolicySnapshot(
            ClampLogRetentionDays(ui.LogRetentionDays),
            ClampMaxDebugImages(ui.MaxDebugImages));
    }

    private static List<string> BuildDeduplicatedDirectories(string debugDir, string logsDir)
    {
        var candidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(debugDir))
            candidates.Add(debugDir);
        if (!string.IsNullOrWhiteSpace(logsDir))
            candidates.Add(logsDir);

        var distinct = new List<string>(candidates.Count);
        foreach (var candidate in candidates.OrderBy(p => p.Length))
        {
            if (distinct.Any(existing => IsSameOrSubdirectory(existing, candidate)))
                continue;
            distinct.Add(candidate);
        }

        return distinct;
    }

    private static bool IsSameOrSubdirectory(string parentDir, string candidateDir)
    {
        if (string.Equals(parentDir, candidateDir, StringComparison.OrdinalIgnoreCase))
            return true;

        var parentWithSep = Path.EndsInDirectorySeparator(parentDir)
            ? parentDir
            : parentDir + Path.DirectorySeparatorChar;

        return candidateDir.StartsWith(parentWithSep, StringComparison.OrdinalIgnoreCase);
    }
}

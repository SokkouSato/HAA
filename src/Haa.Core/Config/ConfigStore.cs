using System.Text.Json;
using Haa.Core.Interface;

namespace Haa.Core.Config;

/// <summary>
/// Single-source-of-truth config manager for config/haa.json with 200ms debounced atomic writes
/// (tmp -> File.Replace -> .bak) and automatic fallback to .bak on primary corruption.
/// </summary>
public sealed class ConfigStore : IDisposable
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly string _appRoot;
    private readonly string _configPath;
    private readonly string _backupPath;
    private readonly TimeSpan _debounceDelay;
    private readonly object _sync = new();
    private Timer? _debounceTimer;
    private bool _dirty;
    private bool _disposed;

    public HaaConfig Current { get; private set; }
    public string ConfigPath => _configPath;
    public string BackupPath => _backupPath;
    public bool LoadedFromBackup { get; private set; }
    public bool MigratedFromLegacy { get; private set; }

    public event Action<HaaConfig>? Saved;

    public ConfigStore(string appRoot, InterfaceDocument? interfaceDoc = null, TimeSpan? debounceDelay = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        var configDir = Path.Combine(_appRoot, "config");
        _configPath = Path.Combine(configDir, "haa.json");
        _backupPath = Path.Combine(configDir, "haa.json.bak");
        _debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(200);
        Current = LoadCore(interfaceDoc);
    }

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
            WriteAtomic(migrated);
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

    /// <summary>
    /// Marks configuration dirty and schedules a debounced atomic write (default 200ms).
    /// Runs entirely on ThreadPool with zero UI thread callbacks.
    /// </summary>
    public void ScheduleSave()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _dirty = true;
            if (_debounceTimer is null)
                _debounceTimer = new Timer(_ => SafeTimerFlush(), null, _debounceDelay, Timeout.InfiniteTimeSpan);
            else
                _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void SafeTimerFlush()
    {
        try
        {
            FlushIfDirty();
        }
        catch when (_disposed)
        {
            // Ignore late timer ticks racing with Dispose/teardown.
        }
    }

    public void SaveImmediate()
    {
        HaaConfig snapshot;
        lock (_sync)
        {
            _debounceTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _dirty = false;
            snapshot = Current;
        }

        WriteAtomic(snapshot, allowWhenDisposed: true);
        Saved?.Invoke(snapshot);
    }

    public void FlushIfDirty()
    {
        HaaConfig? snapshot = null;
        lock (_sync)
        {
            if (_disposed || !_dirty) return;
            _dirty = false;
            snapshot = Current;
        }

        if (!WriteAtomic(snapshot, allowWhenDisposed: false))
            return;
        Saved?.Invoke(snapshot);
    }

    private bool WriteAtomic(HaaConfig config, bool allowWhenDisposed = true)
    {
        var dir = Path.GetDirectoryName(_configPath)!;
        var tmpPath = _configPath + ".tmp";
        var json = JsonSerializer.Serialize(config, SerializerOptions);

        lock (_sync)
        {
            if (!allowWhenDisposed && _disposed)
                return false;
            Directory.CreateDirectory(dir);
            File.WriteAllText(tmpPath, json);
            if (File.Exists(_configPath))
            {
                File.Replace(tmpPath, _configPath, _backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmpPath, _configPath, overwrite: true);
            }
            return true;
        }
    }

    public void Dispose()
    {
        HaaConfig? pendingSnapshot = null;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            if (_dirty)
            {
                _dirty = false;
                pendingSnapshot = Current;
            }
        }

        if (pendingSnapshot is not null)
        {
            WriteAtomic(pendingSnapshot, allowWhenDisposed: true);
            Saved?.Invoke(pendingSnapshot);
        }
    }
}

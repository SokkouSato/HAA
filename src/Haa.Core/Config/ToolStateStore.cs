using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Haa.Core.Config;

/// <summary>
/// Per-tool JSON state persistence contract with strict toolId validation and corruption-safe reads.
/// </summary>
public interface IToolStateStore
{
    string GetToolStatePath(string toolId);
    T Load<T>(string toolId, Func<T> defaultFactory);
    void Save<T>(string toolId, T state);
    bool Delete(string toolId);
}

/// <summary>
/// Stores each tool's state as an isolated JSON file under config/tools/{toolId}.json
/// with per-tool locking, atomic .tmp -> .bak replacement, and automatic fallback to .bak.
/// </summary>
public sealed partial class JsonToolStateStore : IToolStateStore
{
    private readonly string _toolsConfigDir;
    private readonly string _toolsConfigDirWithSeparator;
    private readonly ConcurrentDictionary<string, object> _toolLocks = new(StringComparer.Ordinal);

    public string ToolsConfigDir => _toolsConfigDir;

    public JsonToolStateStore(string toolsConfigDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolsConfigDir);

        _toolsConfigDir = Path.GetFullPath(toolsConfigDir);
        _toolsConfigDirWithSeparator = Path.EndsInDirectorySeparator(_toolsConfigDir)
            ? _toolsConfigDir
            : _toolsConfigDir + Path.DirectorySeparatorChar;
    }

    public string GetToolStatePath(string toolId)
    {
        if (string.IsNullOrEmpty(toolId) || !ToolIdPattern().IsMatch(toolId))
        {
            throw new ArgumentException(
                $"Invalid toolId '{toolId}'. Must match ^[a-z0-9_-]{{1,64}}$.",
                nameof(toolId));
        }

        var fullPath = Path.GetFullPath(Path.Combine(_toolsConfigDir, $"{toolId}.json"));
        if (!fullPath.StartsWith(_toolsConfigDirWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Resolved path for toolId '{toolId}' escapes the tools config directory.",
                nameof(toolId));
        }

        return fullPath;
    }

    public T Load<T>(string toolId, Func<T> defaultFactory)
    {
        ArgumentNullException.ThrowIfNull(defaultFactory);
        var path = GetToolStatePath(toolId);
        var backupPath = path + ".bak";

        lock (GetLock(toolId))
        {
            if (File.Exists(path) && TryReadJson<T>(path, out var primary))
                return primary;

            if (File.Exists(backupPath) && TryReadJson<T>(backupPath, out var backup))
                return backup;
        }

        return defaultFactory();
    }

    public void Save<T>(string toolId, T state)
    {
        var path = GetToolStatePath(toolId);
        var backupPath = path + ".bak";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, ConfigStore.SerializerOptions);

        lock (GetLock(toolId))
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";

            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(path))
                {
                    File.Replace(tmpPath, path, backupPath, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmpPath, path, overwrite: true);
                }
            }
            catch
            {
                TryDeleteFile(tmpPath);
                throw;
            }
        }
    }

    public bool Delete(string toolId)
    {
        var path = GetToolStatePath(toolId);
        var backupPath = path + ".bak";
        var deletedAny = false;

        lock (GetLock(toolId))
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                deletedAny = true;
            }

            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
                deletedAny = true;
            }
        }

        return deletedAny;
    }

    private object GetLock(string toolId) =>
        _toolLocks.GetOrAdd(toolId, static _ => new object());

    private static bool TryReadJson<T>(string path, [MaybeNullWhen(false)] out T value)
    {
        try
        {
            var json = File.ReadAllText(path);
            var deserialized = JsonSerializer.Deserialize<T>(json, ConfigStore.SerializerOptions);
            if (deserialized is null)
            {
                value = default;
                return false;
            }

            value = deserialized;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            value = default;
            return false;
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

    [GeneratedRegex(@"\A[a-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ToolIdPattern();
}

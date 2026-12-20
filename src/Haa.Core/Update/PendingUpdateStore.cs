using System.Text;
using System.Text.Json;

namespace Haa.Core.Update;

/// <summary>
/// Manages atomic config/update-pending.json and update/pending-update-{failure,success}.txt result markers.
/// </summary>
public sealed class PendingUpdateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDirectory;
    public string PendingFilePath { get; }
    public string SuccessMarkerPath { get; }
    public string FailureMarkerPath { get; }

    public PendingUpdateStore(string rootDirectory)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        PendingFilePath = Path.Combine(_rootDirectory, "config", "update-pending.json");
        var updateDir = Path.Combine(_rootDirectory, "update");
        SuccessMarkerPath = Path.Combine(updateDir, "pending-update-success.txt");
        FailureMarkerPath = Path.Combine(updateDir, "pending-update-failure.txt");
    }

    public static string NormalizePackageType(string? packageType) =>
        string.IsNullOrWhiteSpace(packageType) ? "full" : packageType.Trim().ToLowerInvariant();

    /// <summary>
    /// Deterministic single-slot precedence: full (3) > ota (2) > resource (1).
    /// A full update explicitly overwrites any pending resource update, whereas a resource
    /// update never clobbers an already-staged full (or ota) update.
    /// </summary>
    public static int GetPackageTypePriority(string? packageType) =>
        NormalizePackageType(packageType) switch
        {
            "full" => 3,
            "ota" => 2,
            "resource" => 1,
            _ => 0,
        };

    public PendingUpdateRecord? Read()
    {
        if (!File.Exists(PendingFilePath))
            return null;

        try
        {
            var record = JsonSerializer.Deserialize<PendingUpdateRecord>(File.ReadAllText(PendingFilePath), JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.PackagePath))
                return null;
            record.PackageType = NormalizePackageType(record.PackageType);
            return record;
        }
        catch
        {
            return null;
        }
    }

    public PendingUpdateRegistrationResult TryRegister(string targetVersion, string packagePath, string packageType)
    {
        var fullPath = Path.GetFullPath(packagePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"更新包不存在：{fullPath}", fullPath);

        var normalizedType = NormalizePackageType(packageType);
        var existing = Read();
        var hasValidExisting = existing is not null && File.Exists(existing.PackagePath);

        if (hasValidExisting && GetPackageTypePriority(normalizedType) < GetPackageTypePriority(existing!.PackageType))
        {
            return new PendingUpdateRegistrationResult(
                Registered: false,
                ActiveRecord: existing,
                ReplacedRecord: null,
                Reason: $"已存在更高优先级的待安装更新（{existing.PackageType.ToUpperInvariant()} {existing.TargetVersion}），保留原更新槽位。");
        }

        var record = new PendingUpdateRecord
        {
            TargetVersion = targetVersion,
            PackagePath = fullPath,
            PackageType = normalizedType,
            CreatedAt = DateTimeOffset.Now
        };

        var dir = Path.GetDirectoryName(PendingFilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = PendingFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(tmp, PendingFilePath, overwrite: true);

        var reason = hasValidExisting && !string.Equals(existing!.PackageType, normalizedType, StringComparison.OrdinalIgnoreCase)
            ? $"已用 {normalizedType.ToUpperInvariant()} 更新覆盖原有 {existing.PackageType.ToUpperInvariant()} 待安装更新。"
            : "";

        return new PendingUpdateRegistrationResult(
            Registered: true,
            ActiveRecord: record,
            ReplacedRecord: hasValidExisting ? existing : null,
            Reason: reason);
    }

    public PendingUpdateRecord Register(string targetVersion, string packagePath, string packageType) =>
        TryRegister(targetVersion, packagePath, packageType).ActiveRecord;

    public void Clear()
    {
        try
        {
            if (File.Exists(PendingFilePath))
                File.Delete(PendingFilePath);
        }
        catch { }
    }

    public void WriteFailureMarker(string message, bool clearSuccessMarker = true)
    {
        try
        {
            if (clearSuccessMarker && File.Exists(SuccessMarkerPath))
                File.Delete(SuccessMarkerPath);
        }
        catch { }

        Directory.CreateDirectory(Path.GetDirectoryName(FailureMarkerPath)!);
        var tmp = FailureMarkerPath + ".tmp";
        File.WriteAllText(tmp, message, new UTF8Encoding(false));
        File.Move(tmp, FailureMarkerPath, overwrite: true);
    }

    public string ConsumeResult()
    {
        try
        {
            if (File.Exists(FailureMarkerPath))
            {
                var msg = File.ReadAllText(FailureMarkerPath).Trim();
                File.Delete(FailureMarkerPath);
                return "上次更新失败：" + msg;
            }

            if (File.Exists(SuccessMarkerPath))
            {
                var msg = File.ReadAllText(SuccessMarkerPath).Trim();
                File.Delete(SuccessMarkerPath);
                return "更新完成：" + msg;
            }

            return "";
        }
        catch (Exception ex)
        {
            return "无法读取上次更新结果：" + ex.Message;
        }
    }
}

/// <summary>
/// Manages first-boot confirmation and deterministic rollback for resource updates
/// via config/resource-update-unconfirmed.json and preserved update/resource-rollback-* backups.
/// </summary>
public sealed class ResourceRollbackStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDirectory;
    public string UnconfirmedFilePath { get; }

    public ResourceRollbackStore(string rootDirectory)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar);
        UnconfirmedFilePath = Path.Combine(_rootDirectory, "config", "resource-update-unconfirmed.json");
    }

    public bool HasUnconfirmedUpdate => File.Exists(UnconfirmedFilePath);

    public UnconfirmedResourceUpdateRecord? ReadUnconfirmed()
    {
        if (!File.Exists(UnconfirmedFilePath))
            return null;

        try
        {
            var record = JsonSerializer.Deserialize<UnconfirmedResourceUpdateRecord>(
                File.ReadAllText(UnconfirmedFilePath),
                JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.BackupDir))
                return null;
            return record;
        }
        catch
        {
            return null;
        }
    }

    public void WriteUnconfirmed(UnconfirmedResourceUpdateRecord record)
    {
        var dir = Path.GetDirectoryName(UnconfirmedFilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = UnconfirmedFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, UnconfirmedFilePath, overwrite: true);
    }

    public bool ConfirmAndCleanup()
    {
        if (!File.Exists(UnconfirmedFilePath))
            return false;

        var record = ReadUnconfirmed();
        if (record is not null && record.InProgress)
            return false;

        try { File.Delete(UnconfirmedFilePath); } catch { }

        if (record is not null)
        {
            var backupDir = TryResolveBackupDirectory(record.BackupDir);
            if (backupDir is not null)
                TryDeleteDirectory(backupDir);
        }

        CleanupAllRollbackDirectories();
        return true;
    }

    public ResourceRollbackResult? TryRollbackIfInterrupted(PendingUpdateStore? pendingStore = null)
    {
        var record = ReadUnconfirmed();
        if (record is null || !record.InProgress)
            return null;

        var effectivePendingStore = pendingStore ?? new PendingUpdateStore(_rootDirectory);
        var result = RollbackUnconfirmed("上次资源更新应用中断，未完成写入", effectivePendingStore);
        if (result.RolledBack)
        {
            var pending = effectivePendingStore.Read();
            if (pending is not null &&
                string.Equals(pending.PackageType, "resource", StringComparison.OrdinalIgnoreCase))
            {
                effectivePendingStore.Clear();
            }
        }
        return result;
    }

    public ResourceRollbackResult RollbackUnconfirmed(string reason, PendingUpdateStore? pendingStore = null)
    {
        var record = ReadUnconfirmed();
        if (record is null)
        {
            try { if (File.Exists(UnconfirmedFilePath)) File.Delete(UnconfirmedFilePath); } catch { }
            return new ResourceRollbackResult(false, "", "", "无有效的未确认资源更新记录，无法执行自动回滚。");
        }

        var backupDir = TryResolveBackupDirectory(record.BackupDir);
        if (backupDir is null || !Directory.Exists(backupDir))
        {
            try { if (File.Exists(UnconfirmedFilePath)) File.Delete(UnconfirmedFilePath); } catch { }
            return new ResourceRollbackResult(false, record.TargetVersion, record.PreviousVersion,
                $"未找到有效的资源回滚备份目录（{record.BackupDir}），无法自动回滚。");
        }

        var assetsRoot = Path.Combine(_rootDirectory, "assets");
        Directory.CreateDirectory(assetsRoot);

        // 1. Delete newly created files added by the failed resource update.
        if (record.CreatedPaths is not null)
        {
            for (var i = record.CreatedPaths.Count - 1; i >= 0; i--)
            {
                var rel = NormalizeRelativePath(record.CreatedPaths[i]);
                if (!rel.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || rel.Length <= "assets/".Length)
                    continue;
                var target = ResolveUnder(assetsRoot, rel["assets/".Length..]);
                if (File.Exists(target))
                    File.Delete(target);
            }
        }

        // 2. Restore all backed-up assets/ files (both replaced and deleted retired managed files).
        var backupAssetsRoot = Path.Combine(backupDir, "assets");
        if (Directory.Exists(backupAssetsRoot))
        {
            foreach (var backupFile in Directory.EnumerateFiles(backupAssetsRoot, "*", SearchOption.AllDirectories))
            {
                var relUnderAssets = Path.GetRelativePath(backupAssetsRoot, backupFile).Replace('\\', '/');
                var target = ResolveUnder(assetsRoot, relUnderAssets);
                var parentDir = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(parentDir);

                var tempPath = Path.Combine(parentDir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.haa-tmp");
                try
                {
                    File.Copy(backupFile, tempPath, overwrite: true);
                    File.Move(tempPath, target, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
        }

        // 3. Restore root filelist.txt byte-for-byte (or delete if it did not exist prior to the update).
        var filelistPath = Path.Combine(_rootDirectory, "filelist.txt");
        var backupFilelistPath = Path.Combine(backupDir, "filelist.txt");
        if (record.HadFilelist)
        {
            if (File.Exists(backupFilelistPath))
            {
                var tempList = Path.Combine(_rootDirectory, $".filelist.txt.{Guid.NewGuid():N}.haa-tmp");
                try
                {
                    File.Copy(backupFilelistPath, tempList, overwrite: true);
                    File.Move(tempList, filelistPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempList)) File.Delete(tempList); } catch { }
                }
            }
        }
        else if (File.Exists(filelistPath))
        {
            File.Delete(filelistPath);
        }

        // 3.5 Clean up any stray *.haa-tmp staging leftovers from a sudden crash before pruning empty dirs.
        CleanupStrayTempFiles(assetsRoot);

        // 4. Remove newly created empty directories deepest-first (strictly inside assets/).
        if (record.CreatedDirs is not null)
        {
            var resolvedDirs = new List<string>();
            foreach (var rawDir in record.CreatedDirs)
            {
                var candidate = TryResolveCreatedAssetDirectory(assetsRoot, rawDir);
                if (candidate is not null)
                    resolvedDirs.Add(candidate);
            }

            foreach (var dir in resolvedDirs.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(d => d.Length))
            {
                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, recursive: false);
                }
                catch { }
            }
        }

        // 5. Clear unconfirmed marker and remove rollback backup directory.
        try { if (File.Exists(UnconfirmedFilePath)) File.Delete(UnconfirmedFilePath); } catch { }
        TryDeleteDirectory(backupDir);

        var prevHint = string.IsNullOrWhiteSpace(record.PreviousVersion) ? "上一可用版本" : record.PreviousVersion;
        var targetHint = string.IsNullOrWhiteSpace(record.TargetVersion) ? "新资源版本" : record.TargetVersion;
        var notice = record.InProgress
            ? $"资源更新 {targetHint} 应用中途异常中断（{reason}），已自动回滚至 {prevHint}。"
            : $"资源更新 {targetHint} 首次启动校验失败（{reason}），已自动回滚至 {prevHint}。";

        try
        {
            (pendingStore ?? new PendingUpdateStore(_rootDirectory)).WriteFailureMarker(notice, clearSuccessMarker: true);
        }
        catch { }

        return new ResourceRollbackResult(true, record.TargetVersion, record.PreviousVersion, notice);
    }

    private string? TryResolveBackupDirectory(string rawBackupDir)
    {
        if (string.IsNullOrWhiteSpace(rawBackupDir))
            return null;

        try
        {
            var updateRoot = Path.GetFullPath(Path.Combine(_rootDirectory, "update")).TrimEnd(Path.DirectorySeparatorChar);
            var updatePrefix = updateRoot + Path.DirectorySeparatorChar;
            var candidate = Path.IsPathRooted(rawBackupDir)
                ? Path.GetFullPath(rawBackupDir).TrimEnd(Path.DirectorySeparatorChar)
                : Path.GetFullPath(Path.Combine(_rootDirectory, rawBackupDir.Replace('/', Path.DirectorySeparatorChar))).TrimEnd(Path.DirectorySeparatorChar);

            if (!candidate.StartsWith(updatePrefix, StringComparison.OrdinalIgnoreCase))
                return null;

            if (Directory.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                return null;

            return candidate;
        }
        catch
        {
            return null;
        }
    }

    private string? TryResolveCreatedAssetDirectory(string assetsRoot, string rawDir)
    {
        if (string.IsNullOrWhiteSpace(rawDir))
            return null;

        try
        {
            var assetsPrefix = Path.GetFullPath(assetsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string candidate;
            if (Path.IsPathRooted(rawDir))
            {
                candidate = Path.GetFullPath(rawDir).TrimEnd(Path.DirectorySeparatorChar);
            }
            else
            {
                var norm = NormalizeRelativePath(rawDir);
                if (!norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || norm.Length <= "assets/".Length)
                    return null;
                candidate = ResolveUnder(assetsRoot, norm["assets/".Length..]).TrimEnd(Path.DirectorySeparatorChar);
            }

            if (!candidate.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase))
                return null;
            return candidate;
        }
        catch
        {
            return null;
        }
    }

    private void CleanupStrayTempFiles(string assetsRoot)
    {
        try
        {
            if (Directory.Exists(assetsRoot))
            {
                foreach (var tmp in Directory.EnumerateFiles(assetsRoot, "*.haa-tmp", SearchOption.AllDirectories))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }

            foreach (var tmp in Directory.EnumerateFiles(_rootDirectory, ".filelist.txt.*.haa-tmp", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
        catch { }
    }

    private void CleanupAllRollbackDirectories()
    {
        try
        {
            var updateDir = Path.Combine(_rootDirectory, "update");
            if (!Directory.Exists(updateDir))
                return;
            foreach (var dir in Directory.GetDirectories(updateDir, "resource-rollback-*"))
                TryDeleteDirectory(dir);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private static string NormalizeRelativePath(string raw) =>
        (raw ?? "").Trim().Replace('\\', '/').TrimEnd('/');

    private static string ResolveUnder(string baseDirectory, string relative)
    {
        var norm = NormalizeRelativePath(relative);
        if (string.IsNullOrWhiteSpace(norm) || norm.StartsWith('/') || norm.Contains(':') || Path.IsPathRooted(norm)
            || norm.Split('/').Any(seg => seg is "" or "." or ".."))
            throw new InvalidDataException($"非法回滚路径：{relative}");

        var fullBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var target = Path.GetFullPath(Path.Combine(fullBase, norm.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = fullBase + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"回滚路径越界：{relative}");
        return target;
    }
}

/// <summary>
/// Persists a deferred uncovered resource hotfix hint at config/resource-hotfix-hint.json
/// when a higher-precedence software update (full/ota) occupies the single pending update slot.
/// </summary>
public sealed class ResourceHotfixHintStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDirectory;
    public string HintFilePath { get; }

    public ResourceHotfixHintStore(string rootDirectory)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar);
        HintFilePath = Path.Combine(_rootDirectory, "config", "resource-hotfix-hint.json");
    }

    public DeferredResourceHotfixHint? Load()
    {
        if (!File.Exists(HintFilePath))
            return null;

        try
        {
            var hint = JsonSerializer.Deserialize<DeferredResourceHotfixHint>(
                File.ReadAllText(HintFilePath),
                JsonOptions);
            if (hint is null || string.IsNullOrWhiteSpace(hint.ResourceVersion))
                return null;
            return hint;
        }
        catch
        {
            return null;
        }
    }

    public DeferredResourceHotfixHint? LoadIfStillApplicable(string currentResourceVersion)
    {
        var hint = Load();
        if (hint is null)
            return null;

        if (!string.IsNullOrWhiteSpace(currentResourceVersion) &&
            UpdateService.CompareVersions(currentResourceVersion, hint.ResourceVersion) >= 0)
        {
            Clear();
            return null;
        }

        return hint;
    }

    public void Save(DeferredResourceHotfixHint hint)
    {
        if (hint is null) throw new ArgumentNullException(nameof(hint));
        if (string.IsNullOrWhiteSpace(hint.ResourceVersion))
            throw new ArgumentException("资源热修版本不能为空。", nameof(hint));

        var dir = Path.GetDirectoryName(HintFilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = HintFilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(hint, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, HintFilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public DeferredResourceHotfixHint Save(string resourceVersion, string targetSoftwareVersion, string releaseNotesSummary = "")
    {
        var hint = new DeferredResourceHotfixHint(
            (resourceVersion ?? "").Trim(),
            (targetSoftwareVersion ?? "").Trim(),
            DateTimeOffset.UtcNow,
            (releaseNotesSummary ?? "").Trim());
        Save(hint);
        return hint;
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(HintFilePath))
                File.Delete(HintFilePath);
        }
        catch { }
    }
}

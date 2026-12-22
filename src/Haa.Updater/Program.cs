using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Haa.Updater;

internal sealed record UpdateOptions(
    int ParentProcessId,
    string RootDirectory,
    string PackagePath,
    string SuccessFile,
    string FailureFile,
    string RelaunchExecutable,
    string PackageType)
{
    public static UpdateOptions Parse(string[] args)
    {
        string[] values;
        if (args.Length == 7 && !args[0].StartsWith('-')) values = args;
        else
        {
            if (args.Length == 0 || args.Length % 2 != 0) throw new ArgumentException("参数必须为七个位置值或名称/值对");
            var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < args.Length; index += 2) named[args[index].TrimStart('-')] = args[index + 1];
            try
            {
                values = [named["ParentProcessId"], named["RootDirectory"], named["PackagePath"], named["SuccessFile"],
                    named["FailureFile"], named["RelaunchExecutable"], named["PackageType"]];
            }
            catch (KeyNotFoundException) { throw new ArgumentException("缺少必需的更新参数"); }
        }
        var root = Path.GetFullPath(values[1]).TrimEnd(Path.DirectorySeparatorChar);
        var fileSystemRoot = Path.GetPathRoot(root)?.TrimEnd(Path.DirectorySeparatorChar);
        if (root.Equals(fileSystemRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("拒绝更新文件系统根目录");
        return new UpdateOptions(
            int.Parse(values[0]), root, Path.GetFullPath(values[2]), Path.GetFullPath(values[3]),
            Path.GetFullPath(values[4]), Path.GetFullPath(values[5]), values[6].ToLowerInvariant());
    }
}

internal sealed record UpdatePlan(HashSet<string> Remove, HashSet<string> Move, string WorkDirectory);

internal static class Program
{
    private const string CapabilitiesJson =
        """{"schema":1,"version":"0.3.0","packageTypes":["full","ota","resource"],"transactionalResource":true,"managedAssetSnapshot":true,"firstBootRollback":true}""";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonDocumentOptions StrictJsonDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };
    private static readonly string[] LegacyOverlayOcrServers = ["resource_en", "resource_jp", "resource_tw"];
    private static readonly HashSet<string> ControlFiles = new(StringComparer.OrdinalIgnoreCase) { "changes.json", "removelist.txt" };
    private static readonly string[] AlwaysPreservedPrefixes =
    [
        "config/", "debug/", "log/", "logs/", "update/", ".u/",
        "MAH-UI/config/", "MAH-UI/debug/", "MAH-UI/log/", "MAH-UI/logs/", "MAH-UI/update/", "MAH-UI/.u/",
        "MAH-GUI-Preview/config/", "MAH-GUI-Preview/debug/", "MAH-GUI-Preview/log/", "MAH-GUI-Preview/logs/",
        "MAH-GUI-Preview/update/", "MAH-GUI-Preview/.u/",
    ];
    private static readonly List<string> CreatedFiles = [];
    private static readonly List<string> CreatedDirectories = [];
    private static readonly List<string> ReplacedFiles = [];
    private static readonly List<string> DeletedManagedFiles = [];
    private static bool _modified;
    private static bool _isResourceTransaction;
    private static bool _hadFilelist;
    private static bool _filelistModified;
    private static bool _unconfirmedMarkerWritten;
    private static string? _backupDirectory;
    private static string _resourceTargetVersion = "";
    private static string _resourcePreviousVersion = "";

    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        if (args.Length == 1 && args[0].Equals("--capabilities", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(CapabilitiesJson);
            return 0;
        }

        CreatedFiles.Clear();
        CreatedDirectories.Clear();
        ReplacedFiles.Clear();
        DeletedManagedFiles.Clear();
        _modified = false;
        _isResourceTransaction = false;
        _hadFilelist = false;
        _filelistModified = false;
        _unconfirmedMarkerWritten = false;
        _backupDirectory = null;
        _resourceTargetVersion = "";
        _resourcePreviousVersion = "";

        UpdateOptions options;
        try { options = UpdateOptions.Parse(args); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }

        Mutex? mutex = null;
        var mutexHeld = false;
        try
        {
            if (!Directory.Exists(options.RootDirectory)) throw new DirectoryNotFoundException("安装目录不存在");
            if (!File.Exists(options.PackagePath)) throw new FileNotFoundException("更新包不存在", options.PackagePath);
            if (!File.Exists(Path.Combine(options.RootDirectory, "HAA.exe"))) throw new FileNotFoundException("安装目录缺少 HAA.exe");
            WaitForParent(options.ParentProcessId);
            AssertNoReparsePoints(options.RootDirectory);

            mutex = new Mutex(false, @"Global\HAA_INSTANCE_MUTEX");
            try { mutexHeld = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { mutexHeld = true; }
            if (!mutexHeld) throw new IOException("另一个 HAA 实例仍占用安装目录");
            CleanupOtherRunners(options.RootDirectory);
            if (File.Exists(options.SuccessFile)) File.Delete(options.SuccessFile);
            if (File.Exists(options.FailureFile)) File.Delete(options.FailureFile);

            var plan = ReadPlan(options);
            if (options.PackageType == "resource")
                ApplyResource(plan, options.RootDirectory);
            else
                Apply(plan, options.RootDirectory);
            ClearPending(options.RootDirectory);
            WriteResult(options.SuccessFile, $"已安装 {options.PackageType.ToUpperInvariant()} 更新包 {Path.GetFileName(options.PackagePath)}");
            // Cleanup is best-effort after the new files and pending state are
            // committed. An AV/permissions cleanup failure must never roll back a
            // valid installation or leave contradictory success/failure markers.
            try { DeleteManagedDownload(options); } catch (Exception ex) { Console.Error.WriteLine("清理已安装更新包失败：" + ex.Message); }
            RemoveWork(options.RootDirectory);
            RemoveBackups(options.RootDirectory);
            if (options.PackageType == "resource")
            {
                // Keep the current resource rollback backup alive until first-boot confirmation succeeds;
                // prune only older abandoned rollback snapshots.
                RemoveDirectories(options.RootDirectory, "resource-rollback-*", exclude: _backupDirectory);
            }
            else
            {
                ClearUnconfirmedResourceMarker(options.RootDirectory);
                RemoveDirectories(options.RootDirectory, "resource-rollback-*");
            }
            ReleaseInstanceMutex(ref mutex, ref mutexHeld);
            Relaunch(options);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            var failureMessage = ex.Message;
            try { ClearPending(options.RootDirectory); }
            catch (Exception cleanupError) { failureMessage += "\r\npending 清理失败：" + cleanupError.Message; }
            if (_modified)
            {
                try
                {
                    if (_isResourceTransaction)
                        RestoreResourceBackup(options.RootDirectory);
                    else
                        RestoreBackup(options.RootDirectory);
                    if (_backupDirectory is not null) TryDeleteDirectory(_backupDirectory);
                }
                catch (Exception rollbackError)
                {
                    failureMessage += "\r\n回滚失败：" + rollbackError.Message + "\r\n备份保留在：" + _backupDirectory;
                }
            }
            else
            {
                if (_unconfirmedMarkerWritten)
                {
                    ClearUnconfirmedResourceMarker(options.RootDirectory);
                    _unconfirmedMarkerWritten = false;
                }
                if (_backupDirectory is not null)
                    TryDeleteDirectory(_backupDirectory);
            }
            RemoveWork(options.RootDirectory);
            try { WriteResult(options.FailureFile, failureMessage); }
            catch (Exception resultError) { Console.Error.WriteLine(resultError); }
            ReleaseInstanceMutex(ref mutex, ref mutexHeld);
            Relaunch(options);
            return 2;
        }
        finally
        {
            if (mutexHeld) mutex?.ReleaseMutex();
            mutex?.Dispose();
        }
    }

    private static void ReleaseInstanceMutex(ref Mutex? mutex, ref bool held)
    {
        if (held)
        {
            mutex?.ReleaseMutex();
            held = false;
        }
        // Releasing ownership alone leaves the named kernel object alive. Keeping
        // this final handle would make the relaunched host believe it is instance 2.
        mutex?.Dispose();
        mutex = null;
    }

    private static void AssertNoReparsePoints(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("安装目录不得是重解析点：" + root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("安装目录包含重解析点，拒绝更新：" + entry);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
    }

    private static void WaitForParent(int processId)
    {
        if (processId <= 0) return;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            if (!process.WaitForExit(60000)) throw new TimeoutException("等待 HAA 主程序退出超时，未修改安装文件");
        }
        catch (ArgumentException) { }
    }

    private static UpdatePlan ReadPlan(UpdateOptions options)
    {
        var work = Path.Combine(options.RootDirectory, "update", "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var archive = ZipFile.OpenRead(options.PackagePath))
        {
            var fileEntries = archive.Entries.Where(entry => !entry.FullName.Replace('\\', '/').EndsWith('/')).ToArray();
            var prefixedCount = fileEntries.Count(entry => entry.FullName.Replace('\\', '/').StartsWith("HAA/", StringComparison.OrdinalIgnoreCase));
            if (prefixedCount > 0 && prefixedCount != fileEntries.Length)
                throw new InvalidDataException("更新包不得混用 HAA/ 前缀与安装根相对路径");
            var stripPrefix = fileEntries.Length > 0 && prefixedCount == fileEntries.Length;
            foreach (var entry in archive.Entries)
            {
                var raw = entry.FullName.Replace('\\', '/');
                if (raw.EndsWith('/')) continue;
                if (stripPrefix) raw = raw["HAA/".Length..];
                ValidateRelative(raw);
                if (!names.Add(raw)) throw new InvalidDataException($"更新包路径重复：{raw}");
                var target = ResolveUnder(work, raw);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target);
            }
        }

        var managedFiles = ReadManagedFiles(options.RootDirectory);
        var remove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var move = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.PackageType == "full")
        {
            foreach (var required in new[] { "HAA.exe", "filelist.txt" })
                if (!names.Contains(required)) throw new InvalidDataException($"完整更新包缺少 {required}");
            var hasFilelist = File.Exists(Path.Combine(options.RootDirectory, "filelist.txt"));
            var assetsRoot = Path.Combine(options.RootDirectory, "assets");
            if (hasFilelist)
            {
                foreach (var name in names)
                {
                    if (name.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) && name.Length > "assets/".Length)
                        AssertNoUnmanagedAssetConflict(name, work, assetsRoot, managedFiles);
                }
            }
            foreach (var file in Directory.EnumerateFiles(options.RootDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Relative(options.RootDirectory, file);
                if (!IsPreservedExisting(relative, managedFiles, options.RootDirectory)) remove.Add(relative);
            }
            foreach (var name in names) AddIncoming(name, move, managedFiles, options.RootDirectory);
        }
        else if (options.PackageType == "ota")
        {
            var removeFile = Path.Combine(work, "removelist.txt");
            var changesFile = Path.Combine(work, "changes.json");
            if (File.Exists(removeFile))
            {
                foreach (var line in File.ReadLines(removeFile))
                    if (!string.IsNullOrWhiteSpace(line)) remove.Add(line.Trim().Replace('\\', '/').TrimStart('/'));
            }
            if (File.Exists(changesFile))
            {
                using var changes = JsonDocument.Parse(File.ReadAllText(changesFile));
                if (changes.RootElement.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.Array)
                    foreach (var item in deleted.EnumerateArray())
                        if (item.GetString() is { } name && name.Length > 0) remove.Add(name.Replace('\\', '/').TrimStart('/'));
            }
            if (!File.Exists(removeFile) && !File.Exists(changesFile)) throw new InvalidDataException("OTA 包缺少删除清单");
            foreach (var name in names) AddIncoming(name, move, managedFiles, options.RootDirectory);
        }
        else if (options.PackageType == "resource")
        {
            if (names.Count == 0) throw new InvalidDataException("资源更新包为空");
            var assetsRoot = Path.Combine(options.RootDirectory, "assets");
            foreach (var name in names)
            {
                ValidateRelative(name);
                if (!name.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || name.Length <= "assets/".Length)
                    throw new InvalidDataException($"资源更新包仅允许更新 assets/ 目录下的文件：{name}");
                if (IsAlwaysPreserved(name))
                    throw new InvalidDataException($"更新包试图覆盖受保护数据：{name}");
                // Double-check resolved destination remains strictly inside <root>/assets/
                AssertNoUnmanagedAssetConflict(name, work, assetsRoot, managedFiles);
                move.Add(name);
            }

            // Explicit managed-assets snapshot semantics:
            // Retire ONLY entries that were tracked under assets/ in root filelist.txt and are absent from the new resource ZIP.
            // Untracked user files in assets/ and everything in config/ or data/ are NEVER deleted.
            foreach (var managed in managedFiles)
            {
                if (!managed.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || managed.Length <= "assets/".Length)
                    continue;
                if (names.Contains(managed))
                    continue;
                if (IsAlwaysPreserved(managed))
                    continue;
                if (!TryValidateSafeAssetEntry(assetsRoot, managed))
                    continue;
                remove.Add(managed);
            }

            // Strict pre-apply staging validation of assets/interface.json (and optional task_capabilities.json)
            // BEFORE any file in live assets/ is mutated.
            var expectedVersion = TryReadExpectedPendingResourceVersion(options);
            ValidateStagedResourcePackage(work, options.RootDirectory, remove, expectedVersion, out var parsedVersion);
            _resourceTargetVersion = parsedVersion;
        }
        else throw new InvalidDataException("未知更新包类型：" + options.PackageType);

        foreach (var relative in remove)
        {
            ValidateRelative(relative);
            if (IsPreservedExisting(relative, managedFiles, options.RootDirectory))
                throw new InvalidDataException($"更新包试图删除受保护数据：{relative}");
            if (!File.Exists(Path.Combine(work, relative))) move.Remove(relative);
        }
        return new UpdatePlan(remove, move, work);
    }

    private static void AssertNoUnmanagedAssetConflict(
        string name,
        string workDirectory,
        string assetsRoot,
        HashSet<string> managedFiles)
    {
        var destination = ResolveUnder(assetsRoot, name["assets/".Length..]);
        if (!managedFiles.Contains(name) && File.Exists(destination))
        {
            using var existing = File.OpenRead(destination);
            using var incoming = File.OpenRead(ResolveUnder(workDirectory, name));
            if (existing.Length != incoming.Length ||
                !System.Security.Cryptography.SHA256.HashData(existing).AsSpan()
                    .SequenceEqual(System.Security.Cryptography.SHA256.HashData(incoming)))
                throw new InvalidDataException($"本地自有文件与更新内容冲突，请先备份并移走 {name}");
        }
    }

    private static void AddIncoming(string name, HashSet<string> move, HashSet<string> managedFiles, string root)
    {
        if (ControlFiles.Contains(name)) return;
        ValidateRelative(name);
        if (IsAlwaysPreserved(name)) throw new InvalidDataException($"更新包试图覆盖受保护数据：{name}");
        if (IsPreservedIncoming(name, managedFiles, root)) return;
        move.Add(name);
    }

    private static void Apply(UpdatePlan plan, string root)
    {
        var affected = plan.Remove.Concat(plan.Move).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        CreatedFiles.AddRange(plan.Move.Where(relative => !File.Exists(Path.Combine(root, relative))));
        _modified = affected.Length > 0;
        var backup = Path.Combine(root, "update", "backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        _backupDirectory = backup;
        foreach (var relative in affected)
        {
            var source = ResolveUnder(root, relative);
            if (!File.Exists(source)) continue;
            var target = ResolveUnder(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
        }
        var assetsRoot = Path.Combine(root, "assets");
        var assetsPrefix = Path.GetFullPath(assetsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var relative in plan.Remove)
        {
            var target = ResolveUnder(root, relative);
            if (!File.Exists(target)) continue;
            File.Delete(target);
            if (target.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase))
                TryPruneEmptyAssetParents(assetsRoot, Path.GetDirectoryName(target));
        }
        foreach (var relative in plan.Move)
        {
            var input = ResolveUnder(plan.WorkDirectory, relative);
            if (!File.Exists(input)) continue;
            var target = ResolveUnder(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(input, target, true);
        }
        CleanupLegacyServerOcrDirs(plan, root);
    }

    private static void CleanupLegacyServerOcrDirs(UpdatePlan plan, string root)
    {
        var assetsRoot = Path.Combine(root, "assets");
        var unifiedBaseDet = Path.Combine(assetsRoot, "resource", "base", "model", "ocr", "det.onnx");
        if (!File.Exists(unifiedBaseDet))
            return;

        var hasIncomingOverlayOcr = plan.Move.Any(rel =>
        {
            var norm = rel.Replace('\\', '/');
            return LegacyOverlayOcrServers.Any(srv =>
                norm.StartsWith($"assets/resource/{srv}/model/ocr/", StringComparison.OrdinalIgnoreCase));
        });
        if (hasIncomingOverlayOcr)
            return;

        foreach (var srv in LegacyOverlayOcrServers)
        {
            var legacyOcrDir = ResolveUnder(assetsRoot, $"resource/{srv}/model/ocr");
            if (!Directory.Exists(legacyOcrDir))
                continue;
            if ((File.GetAttributes(legacyOcrDir) & FileAttributes.ReparsePoint) != 0)
            {
                Console.Error.WriteLine("跳过重解析点清理：" + legacyOcrDir);
                continue;
            }
            if (_backupDirectory is not null)
            {
                foreach (var leftover in Directory.EnumerateFiles(legacyOcrDir, "*", SearchOption.AllDirectories))
                {
                    if ((File.GetAttributes(leftover) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    var relFromRoot = Relative(root, leftover);
                    var backupTarget = ResolveUnder(_backupDirectory, relFromRoot);
                    if (!File.Exists(backupTarget))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backupTarget)!);
                        File.Copy(leftover, backupTarget, overwrite: true);
                    }
                }
            }
            _modified = true;
            TryDeleteDirectory(legacyOcrDir);
            TryPruneEmptyAssetParents(assetsRoot, Path.GetDirectoryName(legacyOcrDir));
        }
    }

    private static void ApplyResource(UpdatePlan plan, string root)
    {
        _isResourceTransaction = true;
        var assetsRoot = Path.Combine(root, "assets");
        var orderedMove = plan.Move
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToArray();
        var orderedRemove = plan.Remove
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToArray();
        if (orderedMove.Length == 0) return;

        _resourcePreviousVersion = TryPeekInterfaceVersion(Path.Combine(assetsRoot, "interface.json"));

        var rollbackId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
        var backup = Path.Combine(root, "update", "resource-rollback-" + rollbackId);
        _backupDirectory = backup;
        Directory.CreateDirectory(backup);

        // 1. Back up root filelist.txt (if present) and all existing affected assets/ files
        //    (both files to be replaced AND retired managed files to be deleted) BEFORE mutating any file.
        var filelistPath = Path.Combine(root, "filelist.txt");
        _hadFilelist = File.Exists(filelistPath);
        if (_hadFilelist)
        {
            File.Copy(filelistPath, Path.Combine(backup, "filelist.txt"), overwrite: true);
        }

        foreach (var relative in orderedMove.Concat(orderedRemove).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var source = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            if (!File.Exists(source)) continue;
            var target = ResolveUnder(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
        }

        // 1.5 Compute planned mutations and persist crash-safe inProgress=true marker
        //     AFTER backup completes and BEFORE mutating ANY file in assets/ or filelist.txt.
        //     If the updater crashes or loses power mid-apply, next startup immediately rolls back from backup.
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var plannedCreatedFiles = new List<string>();
        var plannedReplacedFiles = new List<string>();
        var plannedCreatedDirs = new List<string>();
        var plannedCreatedDirSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in orderedMove)
        {
            var input = ResolveUnder(plan.WorkDirectory, relative);
            if (!File.Exists(input)) continue;

            var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            if (File.Exists(target))
                plannedReplacedFiles.Add(relative);
            else
                plannedCreatedFiles.Add(relative);

            var parentDir = Path.GetFullPath(Path.GetDirectoryName(target)!).TrimEnd(Path.DirectorySeparatorChar);
            var missing = new Stack<string>();
            var current = parentDir;
            while (!string.IsNullOrEmpty(current) &&
                   !current.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
                   !Directory.Exists(current))
            {
                missing.Push(current);
                current = Path.GetDirectoryName(current)?.TrimEnd(Path.DirectorySeparatorChar) ?? "";
            }
            while (missing.Count > 0)
            {
                var dirRel = Relative(root, missing.Pop());
                if (plannedCreatedDirSet.Add(dirRel))
                    plannedCreatedDirs.Add(dirRel);
            }
        }

        var plannedDeletedFiles = new List<string>();
        foreach (var relative in orderedRemove)
        {
            var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            if (File.Exists(target))
                plannedDeletedFiles.Add(relative);
        }

        WriteUnconfirmedResourceMarker(
            root,
            backup,
            inProgress: true,
            plannedCreatedFiles,
            plannedCreatedDirs,
            plannedReplacedFiles,
            plannedDeletedFiles);

        // 2. Replace/create each new/updated asset file atomically via same-directory temp file + Move(overwrite: true).
        //    Any failure leaves the failing target unmutated while prior mutated/created files roll back cleanly.
        foreach (var relative in orderedMove)
        {
            var input = ResolveUnder(plan.WorkDirectory, relative);
            if (!File.Exists(input)) continue;

            var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            var parentDir = Path.GetDirectoryName(target)!;
            EnsureDirectoryTracked(root, parentDir);

            var existed = File.Exists(target);
            var tempPath = Path.Combine(parentDir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.haa-tmp");
            try
            {
                File.Copy(input, tempPath, overwrite: true);
                File.Move(tempPath, target, overwrite: true);
                _modified = true;
                if (existed)
                    ReplacedFiles.Add(relative);
                else
                    CreatedFiles.Add(relative);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch { }
            }
        }

        // 3. Remove ONLY retired managed assets/ files (previously listed under assets/ in filelist.txt
        //    and absent from the new resource snapshot). Untracked user files remain untouched.
        foreach (var relative in orderedRemove)
        {
            var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            if (!File.Exists(target)) continue;

            File.Delete(target);
            _modified = true;
            DeletedManagedFiles.Add(relative);
            TryPruneEmptyAssetParents(assetsRoot, Path.GetDirectoryName(target));
        }

        // 4. Atomically update root filelist.txt (preserving all non-assets/ lines verbatim and
        //    replacing assets/ lines with the sorted relative assets/ paths from the new resource ZIP).
        UpdateFilelistAtomicallyForResource(root, backup, orderedMove);

        // 5. Mark unconfirmed confirmation marker as completed (inProgress: false) so the host can confirm
        //    on first successful InterfaceLoader.Load() or automatically roll back from the preserved backup.
        var actualCreatedDirs = CreatedDirectories.Select(d => Relative(root, d)).ToList();
        WriteUnconfirmedResourceMarker(
            root,
            backup,
            inProgress: false,
            CreatedFiles,
            actualCreatedDirs,
            ReplacedFiles,
            DeletedManagedFiles);
    }

    private static void UpdateFilelistAtomicallyForResource(string root, string backupDir, string[] orderedNewAssets)
    {
        var filelistPath = Path.Combine(root, "filelist.txt");
        var preservedLines = new List<string>();
        if (_hadFilelist)
        {
            var backupFilelist = Path.Combine(backupDir, "filelist.txt");
            foreach (var rawLine in File.ReadLines(backupFilelist))
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
                {
                    var normalized = trimmed.Replace('\\', '/');
                    if (normalized.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                preservedLines.Add(rawLine);
            }
        }

        var outputLines = new List<string>(preservedLines.Count + orderedNewAssets.Length);
        outputLines.AddRange(preservedLines);
        outputLines.AddRange(orderedNewAssets);
        var content = outputLines.Count == 0 ? "" : string.Join("\n", outputLines) + "\n";

        var tempPath = Path.Combine(root, $".filelist.txt.{Guid.NewGuid():N}.haa-tmp");
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, filelistPath, overwrite: true);
            _filelistModified = true;
            _modified = true;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
        }
    }

    private static void WriteUnconfirmedResourceMarker(
        string root,
        string backupDir,
        bool inProgress,
        IReadOnlyList<string> createdPaths,
        IReadOnlyList<string> createdDirs,
        IReadOnlyList<string> replacedPaths,
        IReadOnlyList<string> deletedPaths)
    {
        var markerPath = Path.Combine(root, "config", "resource-update-unconfirmed.json");
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
        var tempPath = markerPath + $".{Guid.NewGuid():N}.haa-tmp";
        try
        {
            using (var ms = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteBoolean("inProgress", inProgress);
                    writer.WriteString("backupDir", backupDir);
                    writer.WriteString("targetVersion", _resourceTargetVersion);
                    writer.WriteString("previousVersion", _resourcePreviousVersion);

                    writer.WritePropertyName("createdPaths");
                    writer.WriteStartArray();
                    foreach (var p in createdPaths) writer.WriteStringValue(p);
                    writer.WriteEndArray();

                    writer.WritePropertyName("createdDirs");
                    writer.WriteStartArray();
                    foreach (var d in createdDirs) writer.WriteStringValue(d);
                    writer.WriteEndArray();

                    writer.WritePropertyName("replacedPaths");
                    writer.WriteStartArray();
                    foreach (var p in replacedPaths) writer.WriteStringValue(p);
                    writer.WriteEndArray();

                    writer.WritePropertyName("deletedPaths");
                    writer.WriteStartArray();
                    foreach (var p in deletedPaths) writer.WriteStringValue(p);
                    writer.WriteEndArray();

                    writer.WriteBoolean("hadFilelist", _hadFilelist);
                    writer.WriteString("appliedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
                    writer.WriteEndObject();
                }

                File.WriteAllBytes(tempPath, ms.ToArray());
            }

            File.Move(tempPath, markerPath, overwrite: true);
            _unconfirmedMarkerWritten = true;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
        }
    }

    private static void TryPruneEmptyAssetParents(string assetsRoot, string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory)) return;
        var fullAssets = Path.GetFullPath(assetsRoot).TrimEnd(Path.DirectorySeparatorChar);
        var prefix = fullAssets + Path.DirectorySeparatorChar;
        var current = Path.GetFullPath(startDirectory).TrimEnd(Path.DirectorySeparatorChar);
        while (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                    break;
                Directory.Delete(current, recursive: false);
            }
            catch
            {
                break;
            }
            current = Path.GetDirectoryName(current)?.TrimEnd(Path.DirectorySeparatorChar) ?? "";
        }
    }

    private static void EnsureDirectoryTracked(string root, string directory)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        if (Directory.Exists(fullDir)) return;

        var missing = new Stack<string>();
        var current = fullDir;
        while (!string.IsNullOrEmpty(current) &&
               !current.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
               !Directory.Exists(current))
        {
            missing.Push(current);
            current = Path.GetDirectoryName(current)?.TrimEnd(Path.DirectorySeparatorChar) ?? "";
        }

        Directory.CreateDirectory(fullDir);
        while (missing.Count > 0)
        {
            var created = missing.Pop();
            if (!CreatedDirectories.Contains(created, StringComparer.OrdinalIgnoreCase))
                CreatedDirectories.Add(created);
        }
        if (CreatedDirectories.Count > 0)
            _modified = true;
    }

    private static void RestoreResourceBackup(string root)
    {
        if (_filelistModified)
        {
            var filelistPath = Path.Combine(root, "filelist.txt");
            var backupFilelist = _backupDirectory is null ? null : Path.Combine(_backupDirectory, "filelist.txt");
            if (_hadFilelist && backupFilelist is not null && File.Exists(backupFilelist))
            {
                var tempList = Path.Combine(root, $".filelist.txt.{Guid.NewGuid():N}.haa-tmp");
                try
                {
                    File.Copy(backupFilelist, tempList, overwrite: true);
                    File.Move(tempList, filelistPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempList)) File.Delete(tempList); } catch { }
                }
            }
            else if (!_hadFilelist && File.Exists(filelistPath))
            {
                File.Delete(filelistPath);
            }
        }

        var assetsRoot = Path.Combine(root, "assets");
        for (var i = CreatedFiles.Count - 1; i >= 0; i--)
        {
            var relative = CreatedFiles[i];
            var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            if (File.Exists(target)) File.Delete(target);
        }

        if (_backupDirectory is not null && Directory.Exists(_backupDirectory))
        {
            for (var i = ReplacedFiles.Count - 1; i >= 0; i--)
            {
                var relative = ReplacedFiles[i];
                var backupFile = ResolveUnder(_backupDirectory, relative);
                if (!File.Exists(backupFile)) continue;
                var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(backupFile, target, true);
            }

            for (var i = DeletedManagedFiles.Count - 1; i >= 0; i--)
            {
                var relative = DeletedManagedFiles[i];
                var backupFile = ResolveUnder(_backupDirectory, relative);
                if (!File.Exists(backupFile)) continue;
                var target = ResolveUnder(assetsRoot, relative["assets/".Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(backupFile, target, true);
            }
        }

        // Remove newly created empty directories deepest-first.
        foreach (var dir in CreatedDirectories.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch { }
        }

        // Only clear the unconfirmed marker AFTER rollback completes cleanly;
        // if rollback fails, keeping the inProgress=true marker allows startup recovery on next boot.
        if (_unconfirmedMarkerWritten)
        {
            ClearUnconfirmedResourceMarker(root);
            _unconfirmedMarkerWritten = false;
        }
    }

    private static bool TryValidateSafeAssetEntry(string assetsRoot, string relative)
    {
        try
        {
            ValidateRelative(relative);
            if (!relative.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || relative.Length <= "assets/".Length)
                return false;
            _ = ResolveUnder(assetsRoot, relative["assets/".Length..]);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryReadExpectedPendingResourceVersion(UpdateOptions options)
    {
        try
        {
            var pendingPath = Path.Combine(options.RootDirectory, "config", "update-pending.json");
            if (!File.Exists(pendingPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(pendingPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            string? pkgType = null;
            string? pkgPath = null;
            string? targetVer = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("packageType", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    pkgType = prop.Value.GetString();
                else if (prop.Name.Equals("packagePath", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    pkgPath = prop.Value.GetString();
                else if (prop.Name.Equals("targetVersion", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    targetVer = prop.Value.GetString();
            }

            if (string.IsNullOrWhiteSpace(targetVer)) return null;
            if (!string.IsNullOrWhiteSpace(pkgType) && !pkgType.Trim().Equals("resource", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!string.IsNullOrWhiteSpace(pkgPath) &&
                !Path.GetFullPath(pkgPath).Equals(Path.GetFullPath(options.PackagePath), StringComparison.OrdinalIgnoreCase))
                return null;

            return targetVer.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string TryPeekInterfaceVersion(string interfaceJsonPath)
    {
        try
        {
            if (!File.Exists(interfaceJsonPath)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(interfaceJsonPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("version", out var verEl) &&
                verEl.ValueKind == JsonValueKind.String)
            {
                return verEl.GetString()?.Trim() ?? "";
            }
        }
        catch { }
        return "";
    }

    private static void ValidateStagedResourcePackage(
        string workDirectory,
        string rootDirectory,
        HashSet<string> retiredManagedAssets,
        string? expectedVersion,
        out string parsedVersion)
    {
        var stagedAssetsRoot = Path.Combine(workDirectory, "assets");
        var liveAssetsRoot = Path.Combine(rootDirectory, "assets");
        var interfacePath = Path.Combine(stagedAssetsRoot, "interface.json");
        if (!File.Exists(interfacePath))
            throw new InvalidDataException("资源更新包缺少必需的 assets/interface.json");

        var interfaceText = ReadFileStrictUtf8(interfacePath, "assets/interface.json");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(interfaceText, StrictJsonDocumentOptions);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"资源更新包 assets/interface.json JSON 解析失败：{ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("资源更新包 assets/interface.json 根节点必须为 JSON 对象");

            var root = doc.RootElement;
            if (!root.EnumerateObject().MoveNext())
                throw new InvalidDataException("资源更新包 assets/interface.json 不得为空对象");

            if (!root.TryGetProperty("version", out var verEl) ||
                verEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(verEl.GetString()))
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少有效的非空 version 字段");
            }

            parsedVersion = verEl.GetString()!.Trim();
            if (!string.IsNullOrWhiteSpace(expectedVersion) &&
                !string.Equals(
                    parsedVersion.TrimStart('v', 'V'),
                    expectedVersion.Trim().TrimStart('v', 'V'),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"资源更新包 assets/interface.json 版本（{parsedVersion}）与目标版本（{expectedVersion.Trim()}）不一致");
            }

            if (!root.TryGetProperty("task", out var taskEl) ||
                taskEl.ValueKind != JsonValueKind.Array ||
                taskEl.GetArrayLength() == 0)
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少非空 task 数组");
            }

            foreach (var taskItem in taskEl.EnumerateArray())
            {
                if (taskItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 task 元素必须为 JSON 对象");
                var hasEntry = taskItem.TryGetProperty("entry", out var entryEl) &&
                               entryEl.ValueKind == JsonValueKind.String &&
                               !string.IsNullOrWhiteSpace(entryEl.GetString());
                if (!hasEntry)
                    throw new InvalidDataException("资源更新包的任务缺少有效的 entry 字段");
            }

            if (!root.TryGetProperty("resource", out var resEl) ||
                resEl.ValueKind != JsonValueKind.Array ||
                resEl.GetArrayLength() == 0)
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少非空 resource 数组");
            }

            foreach (var resItem in resEl.EnumerateArray())
            {
                if (resItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 resource 元素必须为 JSON 对象");
                if (!resItem.TryGetProperty("path", out var pathArr) ||
                    pathArr.ValueKind != JsonValueKind.Array ||
                    pathArr.GetArrayLength() == 0)
                {
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 resource 元素缺少非空 path 数组");
                }

                foreach (var pathEl in pathArr.EnumerateArray())
                {
                    if (pathEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pathEl.GetString()))
                        throw new InvalidDataException("资源更新包 assets/interface.json 的 resource[].path 包含无效路径");

                    var normPath = NormalizeInterfaceResourcePath(pathEl.GetString()!);
                    var stagedTarget = ResolveUnder(stagedAssetsRoot, normPath);
                    var existsInStaged = File.Exists(stagedTarget) ||
                                         (Directory.Exists(stagedTarget) &&
                                          Directory.EnumerateFiles(stagedTarget, "*", SearchOption.AllDirectories).Any());

                    var existsInSurvivingMerged = existsInStaged;
                    if (!existsInSurvivingMerged && Directory.Exists(liveAssetsRoot))
                    {
                        var liveTarget = ResolveUnder(liveAssetsRoot, normPath);
                        if (File.Exists(liveTarget))
                        {
                            var relLive = "assets/" + normPath;
                            existsInSurvivingMerged = !retiredManagedAssets.Contains(relLive);
                        }
                        else if (Directory.Exists(liveTarget))
                        {
                            existsInSurvivingMerged = Directory
                                .EnumerateFiles(liveTarget, "*", SearchOption.AllDirectories)
                                .Any(f => !retiredManagedAssets.Contains(Relative(rootDirectory, f)));
                        }
                    }

                    if (!existsInSurvivingMerged)
                    {
                        throw new InvalidDataException(
                            $"资源更新包缺少 assets/interface.json 声明的资源路径：assets/{normPath}");
                    }
                }
            }
        }

        Haa.Core.Update.ResourceEntryValidator.ValidateDirectory(stagedAssetsRoot);
        var capPath = Path.Combine(stagedAssetsRoot, "data", "task_capabilities.json");
        if (File.Exists(capPath))
        {
            var capText = ReadFileStrictUtf8(capPath, "assets/data/task_capabilities.json");
            JsonDocument capDoc;
            try
            {
                capDoc = JsonDocument.Parse(capText, StrictJsonDocumentOptions);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"资源更新包 assets/data/task_capabilities.json JSON 解析失败：{ex.Message}", ex);
            }

            using (capDoc)
            {
                if (capDoc.RootElement.ValueKind != JsonValueKind.Object ||
                    !capDoc.RootElement.TryGetProperty("tasks", out var tasksEl) ||
                    tasksEl.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("资源更新包 assets/data/task_capabilities.json 必须为包含 tasks 对象的有效 JSON 对象");
                }
            }
        }
    }

    private static string ReadFileStrictUtf8(string filePath, string displayName)
    {
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"资源更新包 {displayName} UTF-8 解码失败：{ex.Message}", ex);
        }
    }

    private static string NormalizeInterfaceResourcePath(string rawPath)
    {
        var norm = rawPath.Trim().Replace('\\', '/');
        if (norm.StartsWith("{PROJECT_DIR}/", StringComparison.OrdinalIgnoreCase))
            norm = norm["{PROJECT_DIR}/".Length..];
        while (norm.StartsWith("./", StringComparison.Ordinal))
            norm = norm[2..];
        norm = norm.TrimEnd('/');
        ValidateRelative(norm);
        return norm;
    }

    private static void ClearUnconfirmedResourceMarker(string root)
    {
        try
        {
            var marker = Path.Combine(root, "config", "resource-update-unconfirmed.json");
            if (File.Exists(marker)) File.Delete(marker);
        }
        catch { }
    }

    private static void RestoreBackup(string root)
    {
        foreach (var relative in CreatedFiles)
        {
            var target = Path.Combine(root, relative);
            if (File.Exists(target)) File.Delete(target);
        }
        if (_backupDirectory is null || !Directory.Exists(_backupDirectory)) return;
        foreach (var source in Directory.EnumerateFiles(_backupDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Relative(_backupDirectory, source);
            var target = ResolveUnder(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
        }
    }

    private static HashSet<string> ReadManagedFiles(string root)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(root, "filelist.txt");
        if (!File.Exists(path)) return result;
        foreach (var line in File.ReadLines(path))
        {
            var name = line.Trim().Replace('\\', '/');
            if (name.Length > 0) result.Add(name);
        }
        return result;
    }

    private static bool IsPreservedExisting(string relative, HashSet<string> managedFiles, string root) =>
        IsAlwaysPreserved(relative) || IsData(relative) && !managedFiles.Contains(relative);

    private static bool IsPreservedIncoming(string relative, HashSet<string> managedFiles, string root) =>
        IsData(relative) && File.Exists(Path.Combine(root, relative)) && !managedFiles.Contains(relative);

    private static bool IsAlwaysPreserved(string relative)
    {
        var normalized = relative.Replace('\\', '/');
        if (normalized.Equals("HAA.Updater.exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (normalized.Equals("data/state.json", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/data/state.json", StringComparison.OrdinalIgnoreCase)) return true;
        // Only the application's known runtime-state roots are protected. A
        // managed dependency may legitimately contain a directory named config,
        // debug or update (for example _pytest/config/__init__.py).
        return AlwaysPreservedPrefixes.Any(prefix =>
            normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsData(string relative) => relative.Replace('\\', '/').Split('/').Contains("data", StringComparer.OrdinalIgnoreCase);

    private static string ResolveUnder(string baseDirectory, string relative)
    {
        ValidateRelative(relative);
        var target = Path.GetFullPath(Path.Combine(baseDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"更新路径逃逸：{relative}");
        return target;
    }

    private static void ValidateRelative(string relative)
    {
        var name = relative.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('/') || name.Contains(':') || Path.IsPathRooted(name)
            || name.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException($"更新包路径不安全：{relative}");
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static void WriteResult(string path, string message)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, message, new UTF8Encoding(false));
    }

    private static void ClearPending(string root)
    {
        var pending = Path.Combine(root, "config", "update-pending.json");
        if (File.Exists(pending)) File.Delete(pending);
    }

    private static void DeleteManagedDownload(UpdateOptions options)
    {
        var managed = Path.Combine(options.RootDirectory, "update", "packages") + Path.DirectorySeparatorChar;
        if (options.PackagePath.StartsWith(managed, StringComparison.OrdinalIgnoreCase) && File.Exists(options.PackagePath))
            File.Delete(options.PackagePath);
    }

    private static void RemoveWork(string root) => RemoveDirectories(root, "work-*");

    private static void RemoveBackups(string root) => RemoveDirectories(root, "backup-*");

    private static void CleanupOtherRunners(string root) =>
        RemoveDirectories(root, "runner-*", AppContext.BaseDirectory);

    private static void RemoveDirectories(string root, string pattern, string? exclude = null)
    {
        try
        {
            var update = Path.Combine(root, "update");
            if (!Directory.Exists(update)) return;
            var excluded = exclude is null ? null : Path.GetFullPath(exclude).TrimEnd(Path.DirectorySeparatorChar);
            foreach (var directory in Directory.GetDirectories(update, pattern))
            {
                var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
                if (excluded is not null && full.Equals(excluded, StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteDirectory(full);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"清理 {pattern} 失败：" + ex.Message); }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                Console.Error.WriteLine("跳过重解析点清理：" + path);
                return;
            }
            Directory.Delete(path, true);
        }
        catch (Exception ex) { Console.Error.WriteLine("清理目录失败：" + path + "：" + ex.Message); }
    }

    private static void Relaunch(UpdateOptions options)
    {
        try
        {
            if (!File.Exists(options.RelaunchExecutable)) return;
            WaitForParent(options.ParentProcessId);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = options.RelaunchExecutable,
                WorkingDirectory = options.RootDirectory,
                UseShellExecute = false,
            });
        }
        catch (Exception ex) { Console.Error.WriteLine("重启 HAA 失败：" + ex.Message); }
    }
}

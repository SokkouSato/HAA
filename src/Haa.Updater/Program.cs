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
    private static readonly HashSet<string> ControlFiles = new(StringComparer.OrdinalIgnoreCase) { "changes.json", "removelist.txt" };
    private static readonly string[] AlwaysPreservedPrefixes =
    [
        "config/", "debug/", "log/", "logs/", "update/", ".u/",
        "MAH-UI/config/", "MAH-UI/debug/", "MAH-UI/log/", "MAH-UI/logs/", "MAH-UI/update/", "MAH-UI/.u/",
        "MAH-GUI-Preview/config/", "MAH-GUI-Preview/debug/", "MAH-GUI-Preview/log/", "MAH-GUI-Preview/logs/",
        "MAH-GUI-Preview/update/", "MAH-GUI-Preview/.u/",
    ];
    private static readonly List<string> CreatedFiles = [];
    private static bool _modified;
    private static string? _backupDirectory;

    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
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
            Apply(plan, options.RootDirectory);
            ClearPending(options.RootDirectory);
            WriteResult(options.SuccessFile, $"已安装 {options.PackageType.ToUpperInvariant()} 更新包 {Path.GetFileName(options.PackagePath)}");
            // Cleanup is best-effort after the new files and pending state are
            // committed. An AV/permissions cleanup failure must never roll back a
            // valid installation or leave contradictory success/failure markers.
            try { DeleteManagedDownload(options); } catch (Exception ex) { Console.Error.WriteLine("清理已安装更新包失败：" + ex.Message); }
            RemoveWork(options.RootDirectory);
            RemoveBackups(options.RootDirectory);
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
                    RestoreBackup(options.RootDirectory);
                    if (_backupDirectory is not null) TryDeleteDirectory(_backupDirectory);
                }
                catch (Exception rollbackError)
                {
                    failureMessage += "\r\n回滚失败：" + rollbackError.Message + "\r\n备份保留在：" + _backupDirectory;
                }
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
            foreach (var required in new[] { "HAA.exe", "HAA.dll", "HAA.runtimeconfig.json", "filelist.txt" })
                if (!names.Contains(required)) throw new InvalidDataException($"完整更新包缺少 {required}");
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
        foreach (var relative in plan.Remove)
        {
            var target = ResolveUnder(root, relative);
            if (File.Exists(target)) File.Delete(target);
        }
        foreach (var relative in plan.Move)
        {
            var input = ResolveUnder(plan.WorkDirectory, relative);
            if (!File.Exists(input)) continue;
            var target = ResolveUnder(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(input, target, true);
        }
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

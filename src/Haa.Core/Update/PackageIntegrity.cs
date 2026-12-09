namespace Haa.Core.Update;

public static class PackageIntegrity
{
    public static PackageIntegrityResult Check(string rootDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var manifestPath = Path.Combine(fullRoot, "filelist.txt");
        var isPortable = File.Exists(Path.Combine(fullRoot, "runtime", "python", "python.exe"))
                      || File.Exists(Path.Combine(fullRoot, "updater", "HAA.Updater.exe"));

        if (!File.Exists(manifestPath))
        {
            return isPortable
                ? new PackageIntegrityResult(true, ["filelist.txt"], manifestPath)
                : new PackageIntegrityResult(false, [], manifestPath);
        }

        var missing = new List<string>();
        foreach (var rawLine in File.ReadLines(manifestPath))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            var normalized = trimmed.Replace('\\', '/');
            if (Path.IsPathRooted(trimmed) ||
                normalized.StartsWith('/') ||
                normalized.Contains(':') ||
                normalized.Split('/').Any(seg => seg is "" or "." or ".."))
            {
                missing.Add("非法清单项：" + trimmed);
                continue;
            }

            var target = Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(target))
                missing.Add(trimmed);
        }

        return new PackageIntegrityResult(true, missing, manifestPath);
    }

    public static Task<PackageIntegrityResult> CheckAsync(string rootDirectory, CancellationToken ct = default)
        => Task.Run(() => Check(rootDirectory), ct);
}

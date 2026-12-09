using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Haa.Core.Update;

/// <summary>
/// Manifest checking, secure package download + SHA-256 verification, ZIP structural validation,
/// and reparse-point-safe runner staging for HAA.Updater.exe (supports both NativeAOT single-file and .NET runtime).
/// </summary>
public sealed class UpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDirectory;
    private readonly string _currentVersion;
    private readonly HttpClient _http;
    private readonly PendingUpdateStore _pendingStore;

    public PendingUpdateStore PendingStore => _pendingStore;
    public PendingUpdateRecord? Pending => _pendingStore.Read();

    public UpdateService(string rootDirectory, string currentVersion, HttpClient? httpClient = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _currentVersion = currentVersion;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _pendingStore = new PendingUpdateStore(_rootDirectory);
    }

    public static int CompareVersions(string left, string right)
    {
        var lv = ParseVersion(left);
        var rv = ParseVersion(right);
        return lv.CompareTo(rv);
    }

    public static Version ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return new Version(0, 0, 0, 0);

        var clean = value.Trim().TrimStart('v', 'V').Split(['-', '+'], 2)[0];
        if (Version.TryParse(clean, out var parsed))
            return new Version(
                Math.Max(0, parsed.Major),
                Math.Max(0, parsed.Minor),
                Math.Max(0, parsed.Build),
                Math.Max(0, parsed.Revision));

        return new Version(0, 0, 0, 0);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string feedUrl,
        string channel = "stable",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(feedUrl))
            return new UpdateCheckResult(false, _currentVersion, _currentVersion, channel, null, "", "未配置更新源地址。");

        var manifestJson = await FetchStringAsync(feedUrl, ct);
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestJson, JsonOptions)
            ?? throw new InvalidDataException("更新清单格式无效。");

        if (!string.Equals(manifest.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"更新源通道（{manifest.Channel}）与当前所选通道（{channel}）不一致。");
        }

        if (CompareVersions(manifest.Version, _currentVersion) <= 0)
        {
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"当前已是最新版本（{_currentVersion}）。");
        }

        // Prefer matching OTA delta from currentVersion; fall back to full package.
        var ota = manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "ota", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(a.From) &&
            CompareVersions(a.From, _currentVersion) == 0);

        var selected = ota ?? manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "full", StringComparison.OrdinalIgnoreCase));

        if (selected is null)
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes, "清单中缺少可用更新包。");

        return new UpdateCheckResult(
            HasUpdate: true,
            CurrentVersion: _currentVersion,
            LatestVersion: manifest.Version,
            Channel: manifest.Channel,
            SelectedAsset: selected,
            Notes: manifest.Notes,
            Message: $"发现新版本 {manifest.Version}（{(selected.Type.Equals("ota", StringComparison.OrdinalIgnoreCase) ? "增量 OTA" : "完整包")}）。");
    }

    public async Task<PendingUpdateRecord> DownloadAndStageAsync(
        string feedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var resolvedUri = ResolveAssetUri(feedUrl, asset.Url);
        if (resolvedUri.Scheme is not ("https" or "file"))
            throw new InvalidOperationException($"仅允许 https 或 file 协议下载更新包：{resolvedUri.Scheme}");

        var packagesDir = Path.Combine(_rootDirectory, "update", "packages");
        Directory.CreateDirectory(packagesDir);

        var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(asset.Name) ? resolvedUri.LocalPath : asset.Name);
        if (string.IsNullOrWhiteSpace(safeFileName))
            safeFileName = $"haa-{targetVersion}.zip";

        var finalPath = Path.Combine(packagesDir, safeFileName);
        var downloadPath = finalPath + ".download";

        if (resolvedUri.IsFile)
        {
            await CopyFileWithProgressAsync(resolvedUri.LocalPath, downloadPath, progress, ct);
        }
        else
        {
            using var resp = await _http.GetAsync(resolvedUri, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? asset.Size;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(downloadPath);
            var buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                copied += read;
                if (total > 0)
                    progress?.Report(Math.Clamp((double)copied / total, 0, 1));
            }
        }

        // Verify size & SHA-256
        var fileInfo = new FileInfo(downloadPath);
        if (asset.Size > 0 && fileInfo.Length != asset.Size)
        {
            File.Delete(downloadPath);
            throw new InvalidDataException($"更新包大小校验失败：期望 {asset.Size} 字节，实际 {fileInfo.Length} 字节。");
        }

        if (!string.IsNullOrWhiteSpace(asset.Sha256))
        {
            var actualHash = ComputeSha256Hex(downloadPath);
            if (!string.Equals(actualHash, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(downloadPath);
                throw new InvalidDataException($"更新包 SHA-256 校验失败：期望 {asset.Sha256}，实际 {actualHash}。");
            }
        }

        ValidatePackage(downloadPath, asset.Type);
        File.Move(downloadPath, finalPath, overwrite: true);
        progress?.Report(1.0);

        return _pendingStore.Register(targetVersion, finalPath, asset.Type);
    }

    public static void ValidatePackage(string zipPath, string packageType)
    {
        var type = string.IsNullOrWhiteSpace(packageType) ? "full" : packageType.Trim().ToLowerInvariant();
        using var zip = ZipFile.OpenRead(zipPath);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasPrefixed = false;
        bool hasUnprefixed = false;

        foreach (var entry in zip.Entries)
        {
            var raw = entry.FullName;
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains(':') || raw.StartsWith('\\') || raw.StartsWith('/'))
                throw new InvalidDataException($"更新包包含非法路径：{raw}");

            var norm = raw.Replace('\\', '/');
            var isDir = norm.EndsWith('/');
            var trimmed = norm.TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed))
                continue;

            var segs = trimmed.Split('/');
            if (segs.Any(s => s is "" or "." or ".."))
                throw new InvalidDataException($"更新包包含越界路径段：{raw}");

            if (!isDir && !seen.Add(trimmed))
                throw new InvalidDataException($"更新包包含重复条目：{raw}");

            if (segs[0].Equals("HAA", StringComparison.OrdinalIgnoreCase))
            {
                hasPrefixed = true;
                if (!isDir && segs.Length > 1)
                    files.Add(string.Join('/', segs[1..]));
            }
            else if (!isDir)
            {
                hasUnprefixed = true;
                files.Add(trimmed);
            }
        }

        if (hasPrefixed && hasUnprefixed)
            throw new InvalidDataException("更新包混用了 HAA/ 前缀与根相对路径。");

        if (type == "full")
        {
            foreach (var required in new[] { "HAA.exe", "filelist.txt" })
            {
                if (!files.Contains(required))
                    throw new InvalidDataException($"完整更新包缺少必需文件：{required}");
            }
        }
        else if (type == "ota")
        {
            if (!files.Contains("removelist.txt") && !files.Contains("changes.json"))
                throw new InvalidDataException("OTA 更新包缺少 removelist.txt 或 changes.json。");
        }
    }

    public bool LaunchPendingUpdate(bool dryRunNoStart = false)
    {
        var pending = _pendingStore.Read();
        if (pending is null || !File.Exists(pending.PackagePath))
            return false;

        var updaterDir = Path.Combine(_rootDirectory, "updater");
        if (!Directory.Exists(updaterDir))
            throw new DirectoryNotFoundException($"缺少更新器目录：{updaterDir}");

        EnsureNoReparsePoints(updaterDir);

        var runnerDir = Path.Combine(_rootDirectory, "update", $"runner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(runnerDir);

        foreach (var file in Directory.EnumerateFiles(updaterDir, "*", SearchOption.TopDirectoryOnly))
        {
            EnsureNoReparsePoints(file);
            File.Copy(file, Path.Combine(runnerDir, Path.GetFileName(file)), overwrite: true);
        }

        var runnerExe = Path.Combine(runnerDir, "HAA.Updater.exe");
        if (!File.Exists(runnerExe))
            throw new FileNotFoundException($"更新器缺少 HAA.Updater.exe：{runnerExe}", runnerExe);

        if (dryRunNoStart)
            return true;

        var psi = new ProcessStartInfo
        {
            FileName = runnerExe,
            WorkingDirectory = runnerDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--ParentProcessId");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("--RootDirectory");
        psi.ArgumentList.Add(_rootDirectory);
        psi.ArgumentList.Add("--PackagePath");
        psi.ArgumentList.Add(pending.PackagePath);
        psi.ArgumentList.Add("--SuccessFile");
        psi.ArgumentList.Add(_pendingStore.SuccessMarkerPath);
        psi.ArgumentList.Add("--FailureFile");
        psi.ArgumentList.Add(_pendingStore.FailureMarkerPath);
        psi.ArgumentList.Add("--RelaunchExecutable");
        psi.ArgumentList.Add(Path.Combine(_rootDirectory, "HAA.exe"));
        psi.ArgumentList.Add("--PackageType");
        psi.ArgumentList.Add(pending.PackageType);

        Process.Start(psi);
        return true;
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"拒绝使用符号链接或目录联接：{path}");
    }

    private async Task<string> FetchStringAsync(string feedUrl, CancellationToken ct)
    {
        if (File.Exists(feedUrl))
            return await File.ReadAllTextAsync(feedUrl, ct);

        var uri = new Uri(feedUrl);
        if (uri.IsFile)
            return await File.ReadAllTextAsync(uri.LocalPath, ct);
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"更新源仅支持 https 或本地文件：{uri.Scheme}");

        return await _http.GetStringAsync(uri, ct);
    }

    private static Uri ResolveAssetUri(string feedUrl, string assetUrl)
    {
        if (Uri.TryCreate(assetUrl, UriKind.Absolute, out var abs))
            return abs;

        if (File.Exists(feedUrl))
        {
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(feedUrl))!;
            return new Uri(Path.GetFullPath(Path.Combine(baseDir, assetUrl)));
        }

        var baseUri = new Uri(feedUrl);
        return new Uri(baseUri, assetUrl);
    }

    private static async Task CopyFileWithProgressAsync(string srcPath, string dstPath, IProgress<double>? progress, CancellationToken ct)
    {
        var total = new FileInfo(srcPath).Length;
        await using var src = File.OpenRead(srcPath);
        await using var dst = File.Create(dstPath);
        var buf = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read), ct);
            copied += read;
            if (total > 0)
                progress?.Report(Math.Clamp((double)copied / total, 0, 1));
        }
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}

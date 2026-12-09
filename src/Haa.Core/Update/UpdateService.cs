using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haa.Core.Config;

namespace Haa.Core.Update;

/// <summary>
/// Supports both GitHub Releases API (default: SokkouSato/HAA) and custom JSON manifests,
/// separating Software updates (HAA.Updater.exe staging) from in-place Resource updates (assets/).
/// </summary>
public sealed class UpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex ResourceAssetVersionRegex = new(
        @"resource[-_]?v?(\d+(?:\.\d+){1,3}(?:[-+][A-Za-z0-9.\-]+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _rootDirectory;
    private readonly string _currentVersion;
    private readonly HttpClient? _injectedHttp;
    private readonly PendingUpdateStore _pendingStore;

    public PendingUpdateStore PendingStore => _pendingStore;
    public PendingUpdateRecord? Pending => _pendingStore.Read();

    public UpdateService(string rootDirectory, string currentVersion, HttpClient? httpClient = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _currentVersion = currentVersion;
        _injectedHttp = httpClient;
        _pendingStore = new PendingUpdateStore(_rootDirectory);
    }

    public static int CompareVersions(string left, string right)
    {
        var (lv, lPre) = ParseSemVer(left);
        var (rv, rPre) = ParseSemVer(right);
        var coreCmp = lv.CompareTo(rv);
        if (coreCmp != 0)
            return coreCmp;

        // Release without prerelease suffix > any prerelease with the same numeric core (e.g. 2.1.0 > 2.1.0-beta.1 > 2.1.0-canary.1)
        if (string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre))
            return 0;
        if (string.IsNullOrEmpty(lPre))
            return 1;
        if (string.IsNullOrEmpty(rPre))
            return -1;

        var lParts = lPre.Split('.', '-', '_');
        var rParts = rPre.Split('.', '-', '_');
        var len = Math.Max(lParts.Length, rParts.Length);
        for (int i = 0; i < len; i++)
        {
            if (i >= lParts.Length) return -1;
            if (i >= rParts.Length) return 1;

            var lp = lParts[i];
            var rp = rParts[i];
            var lIsNum = int.TryParse(lp, out var lNum);
            var rIsNum = int.TryParse(rp, out var rNum);
            if (lIsNum && rIsNum)
            {
                var nCmp = lNum.CompareTo(rNum);
                if (nCmp != 0) return nCmp;
                continue;
            }

            if (i == 0)
            {
                var lRank = PrereleaseStageRank(lp);
                var rRank = PrereleaseStageRank(rp);
                if (lRank != rRank)
                    return lRank.CompareTo(rRank);
            }

            var sCmp = string.Compare(lp, rp, StringComparison.OrdinalIgnoreCase);
            if (sCmp != 0) return sCmp;
        }
        return 0;
    }

    private static int PrereleaseStageRank(string token) =>
        token.Trim().ToLowerInvariant() switch
        {
            "canary" or "nightly" or "dev" => 1,
            "alpha" or "preview" => 2,
            "beta" => 3,
            "rc" => 4,
            _ => 5,
        };

    private static (Version Core, string Prerelease) ParseSemVer(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (new Version(0, 0, 0, 0), "");

        var clean = value.Trim();
        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0)
            clean = clean[..plusIdx];

        var m = Regex.Match(clean, @"(\d+(?:\.\d+){1,3})(?:[-_.]?([A-Za-z][A-Za-z0-9.\-_]*))?");
        if (m.Success && Version.TryParse(m.Groups[1].Value, out var parsed))
        {
            var ver = new Version(
                Math.Max(0, parsed.Major),
                Math.Max(0, parsed.Minor),
                Math.Max(0, parsed.Build),
                Math.Max(0, parsed.Revision));
            var pre = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "";
            return (ver, pre);
        }

        return (new Version(0, 0, 0, 0), "");
    }

    public static Version ParseVersion(string? value) => ParseSemVer(value).Core;

    public static string NormalizeChannel(string? channel)
    {
        var c = (channel ?? "").Trim().ToLowerInvariant();
        return c switch
        {
            "canary" => "canary",
            "beta" => "beta",
            _ => "stable",
        };
    }

    public static string InferChannelFromTag(string? tagOrVersion, bool isPrerelease)
    {
        var t = (tagOrVersion ?? "").Trim().ToLowerInvariant();
        if (t.Contains("canary", StringComparison.Ordinal) || t.Contains("nightly", StringComparison.Ordinal))
            return "canary";
        if (isPrerelease || t.Contains("beta", StringComparison.Ordinal) || t.Contains("alpha", StringComparison.Ordinal) || t.Contains("-rc", StringComparison.Ordinal))
            return "beta";
        return "stable";
    }

    public static bool IsChannelCompatible(string requestedChannel, string releaseChannel)
    {
        var req = NormalizeChannel(requestedChannel);
        var rel = NormalizeChannel(releaseChannel);
        return req switch
        {
            "canary" => true, // Canary accepts canary, beta, and stable (whichever has highest version)
            "beta" => rel is "beta" or "stable",
            _ => rel == "stable",
        };
    }

    private HttpClient CreateHttpClient(string? httpProxy, out bool shouldDispose)
    {
        if (_injectedHttp is not null)
        {
            shouldDispose = false;
            return _injectedHttp;
        }

        shouldDispose = true;
        var handler = new HttpClientHandler();
        var proxyText = (httpProxy ?? "").Trim();
        if (!string.IsNullOrEmpty(proxyText))
        {
            var proxyUri = proxyText.Contains("://", StringComparison.Ordinal)
                ? proxyText
                : $"http://{proxyText}";
            if (Uri.TryCreate(proxyUri, UriKind.Absolute, out var uri))
            {
                handler.Proxy = new WebProxy(uri);
                handler.UseProxy = true;
            }
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"HAA/{_currentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string feedUrl,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(feedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : feedUrl.Trim();

        var normalizedChannel = NormalizeChannel(channel);
        var rawJson = await FetchStringAsync(effectiveFeed, httpProxy, ct);
        var manifest = await ParseSoftwareManifestAsync(rawJson, normalizedChannel, httpProxy, ct);

        if (manifest is null)
            return new UpdateCheckResult(false, _currentVersion, _currentVersion, normalizedChannel, null, "", "未找到匹配当前通道的软件发布版本。");

        if (!IsChannelCompatible(normalizedChannel, manifest.Channel))
        {
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"更新源通道（{manifest.Channel}）与当前所选通道（{normalizedChannel}）不一致。");
        }

        if (CompareVersions(manifest.Version, _currentVersion) <= 0)
        {
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"软件已是最新版本（v{_currentVersion.TrimStart('v', 'V')}）。");
        }

        // Prefer matching OTA delta from currentVersion; fall back to full package.
        var ota = manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "ota", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(a.From) &&
            CompareVersions(a.From, _currentVersion) == 0);

        var selected = ota ?? manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "full", StringComparison.OrdinalIgnoreCase));

        if (selected is null)
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes, "发布清单中缺少可用软件更新包。");

        return new UpdateCheckResult(
            HasUpdate: true,
            CurrentVersion: _currentVersion,
            LatestVersion: manifest.Version,
            Channel: manifest.Channel,
            SelectedAsset: selected,
            Notes: manifest.Notes,
            Message: $"发现软件新版本 v{manifest.Version.TrimStart('v', 'V')}（{(selected.Type.Equals("ota", StringComparison.OrdinalIgnoreCase) ? "增量 OTA" : "完整包")}）。");
    }

    public async Task<UpdateCheckResult> CheckForResourceUpdateAsync(
        string resourceFeedUrl,
        string currentResourceVersion,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(resourceFeedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : resourceFeedUrl.Trim();

        var normalizedChannel = NormalizeChannel(channel);
        var rawJson = await FetchStringAsync(effectiveFeed, httpProxy, ct);
        var manifest = await ParseResourceManifestAsync(rawJson, normalizedChannel, httpProxy, ct);

        if (manifest is null)
            return new UpdateCheckResult(false, currentResourceVersion, currentResourceVersion, normalizedChannel, null, "", "当前发布源暂无独立资源更新包。");

        if (CompareVersions(manifest.Version, currentResourceVersion) <= 0)
        {
            return new UpdateCheckResult(false, currentResourceVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"资源已是最新版本（{currentResourceVersion}）。");
        }

        var selected = manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "resource", StringComparison.OrdinalIgnoreCase))
            ?? manifest.Assets.FirstOrDefault();

        if (selected is null)
            return new UpdateCheckResult(false, currentResourceVersion, manifest.Version, manifest.Channel, null, manifest.Notes, "资源清单缺少可用资源包。");

        return new UpdateCheckResult(
            HasUpdate: true,
            CurrentVersion: currentResourceVersion,
            LatestVersion: manifest.Version,
            Channel: manifest.Channel,
            SelectedAsset: selected,
            Notes: manifest.Notes,
            Message: $"发现资源新版本 {manifest.Version}。");
    }

    private async Task<UpdateManifest?> ParseSoftwareManifestAsync(string rawJson, string channel, string? httpProxy, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Array ||
            (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tag_name", out _)))
        {
            var releases = ExtractGitHubReleases(doc.RootElement, channel);
            foreach (var rel in releases)
            {
                var checksums = await TryFetchChecksumsAsync(rel.ChecksumUrl, httpProxy, ct);
                var assets = new List<UpdateAsset>();
                foreach (var a in rel.Assets)
                {
                    if (!a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    if (a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase)) continue;

                    var isOta = a.Name.Contains("ota", StringComparison.OrdinalIgnoreCase);
                    checksums.TryGetValue(a.Name, out var sha);
                    assets.Add(new UpdateAsset
                    {
                        Name = a.Name,
                        Url = a.Url,
                        Size = a.Size,
                        Sha256 = sha ?? "",
                        Type = isOta ? "ota" : "full",
                    });
                }

                if (assets.Count == 0) continue;
                var ver = rel.TagName.Trim().TrimStart('v', 'V');
                return new UpdateManifest
                {
                    Version = ver,
                    Channel = InferChannelFromTag(rel.TagName, rel.Prerelease),
                    Notes = rel.Body,
                    Assets = assets,
                };
            }
            return null;
        }

        return JsonSerializer.Deserialize<UpdateManifest>(rawJson, JsonOptions);
    }

    private async Task<UpdateManifest?> ParseResourceManifestAsync(string rawJson, string channel, string? httpProxy, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Array ||
            (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tag_name", out _)))
        {
            var releases = ExtractGitHubReleases(doc.RootElement, channel);
            foreach (var rel in releases)
            {
                var resAssets = rel.Assets
                    .Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (resAssets.Count == 0) continue;

                var checksums = await TryFetchChecksumsAsync(rel.ChecksumUrl, httpProxy, ct);
                var chosen = resAssets[0];
                checksums.TryGetValue(chosen.Name, out var sha);

                var m = ResourceAssetVersionRegex.Match(chosen.Name);
                var resVer = m.Success
                    ? "v" + m.Groups[1].Value.TrimStart('v', 'V')
                    : rel.TagName.Trim();

                return new UpdateManifest
                {
                    Version = resVer,
                    Channel = InferChannelFromTag(rel.TagName, rel.Prerelease),
                    Notes = rel.Body,
                    Assets =
                    [
                        new UpdateAsset
                        {
                            Name = chosen.Name,
                            Url = chosen.Url,
                            Size = chosen.Size,
                            Sha256 = sha ?? "",
                            Type = "resource",
                        }
                    ]
                };
            }
            return null;
        }

        return JsonSerializer.Deserialize<UpdateManifest>(rawJson, JsonOptions);
    }

    private sealed record GitHubAssetItem(string Name, string Url, long Size);
    private sealed record GitHubReleaseItem(string TagName, bool Prerelease, string Body, List<GitHubAssetItem> Assets, string? ChecksumUrl);

    private static List<GitHubReleaseItem> ExtractGitHubReleases(JsonElement root, string channel)
    {
        var reqChannel = NormalizeChannel(channel);
        var list = new List<GitHubReleaseItem>();

        IEnumerable<JsonElement> items = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray()
            : [root];

        foreach (var el in items)
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (el.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var prerelease = el.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            var tag = el.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var relChannel = InferChannelFromTag(tag, prerelease);
            if (!IsChannelCompatible(reqChannel, relChannel)) continue;

            var body = el.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            var assets = new List<GitHubAssetItem>();
            string? checksumUrl = null;

            if (el.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0L;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumUrl = url;
                    }
                    else
                    {
                        assets.Add(new GitHubAssetItem(name, url, size));
                    }
                }
            }

            list.Add(new GitHubReleaseItem(tag, prerelease, body, assets, checksumUrl));
        }

        // Sort compatible releases descending by SemVer so out-of-order hotfixes never shadow newer versions
        list.Sort((a, b) => CompareVersions(b.TagName, a.TagName));
        return list;
    }

    private async Task<Dictionary<string, string>> TryFetchChecksumsAsync(string? url, string? httpProxy, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(url)) return map;
        try
        {
            var text = await FetchStringAsync(url, httpProxy, ct);
            foreach (var rawLine in text.Split('\n'))
            {
                var parts = rawLine.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
                {
                    var fileName = Path.GetFileName(parts[1].TrimStart('*'));
                    if (!string.IsNullOrEmpty(fileName))
                        map[fileName] = parts[0].ToLowerInvariant();
                }
            }
        }
        catch
        {
            // Optional checksum manifest; never fail check if unreachable.
        }
        return map;
    }

    public async Task<PendingUpdateRecord> DownloadAndStageAsync(
        string feedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(feedUrl) ? UpdatePreferences.DefaultGitHubFeedUrl : feedUrl.Trim();
        var (finalPath, _) = await DownloadAndVerifyZipAsync(effectiveFeed, asset, targetVersion, progress, httpProxy, ct);
        return _pendingStore.Register(targetVersion, finalPath, asset.Type);
    }

    /// <summary>
    /// Downloads, verifies, and applies a resource update ZIP directly into assets/ in-place
    /// without touching config/, data/, or requiring a software restart.
    /// </summary>
    public async Task<string> DownloadAndApplyResourceAsync(
        string resourceFeedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(resourceFeedUrl) ? UpdatePreferences.DefaultGitHubFeedUrl : resourceFeedUrl.Trim();
        var (zipPath, _) = await DownloadAndVerifyZipAsync(effectiveFeed, asset, targetVersion, progress, httpProxy, ct);

        var assetsRoot = Path.GetFullPath(Path.Combine(_rootDirectory, "assets"));
        Directory.CreateDirectory(assetsRoot);

        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            var norm = entry.FullName.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrWhiteSpace(norm) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;

            var rel = norm;
            if (rel.StartsWith("HAA/assets/", StringComparison.OrdinalIgnoreCase))
                rel = rel["HAA/assets/".Length..];
            else if (rel.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                rel = rel["assets/".Length..];

            var destPath = Path.GetFullPath(Path.Combine(assetsRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!destPath.StartsWith(assetsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(destPath, assetsRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"资源包路径越界：{entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            var tmpDest = destPath + ".tmp";
            entry.ExtractToFile(tmpDest, overwrite: true);
            File.Move(tmpDest, destPath, overwrite: true);
        }

        return targetVersion;
    }

    private async Task<(string FinalPath, long Bytes)> DownloadAndVerifyZipAsync(
        string feedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress,
        string? httpProxy,
        CancellationToken ct)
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

        // 本地缓存：同名更新包存在且 SHA-256 一致时直接复用，不再重复下载
        if (File.Exists(finalPath) && !string.IsNullOrWhiteSpace(asset.Sha256))
        {
            try
            {
                if (string.Equals(ComputeSha256Hex(finalPath), asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    ValidatePackage(finalPath, asset.Type);
                    progress?.Report(1.0);
                    return (finalPath, new FileInfo(finalPath).Length);
                }
            }
            catch { /* 缓存无效则重新下载 */ }
        }

        if (resolvedUri.IsFile)
        {
            await CopyFileWithProgressAsync(resolvedUri.LocalPath, downloadPath, progress, ct);
        }
        else
        {
            var http = CreateHttpClient(httpProxy, out var disposeClient);
            try
            {
                using var resp = await http.GetAsync(resolvedUri, HttpCompletionOption.ResponseHeadersRead, ct);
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
            finally
            {
                if (disposeClient) http.Dispose();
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
        return (finalPath, fileInfo.Length);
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
        else if (type == "resource")
        {
            if (files.Count == 0)
                throw new InvalidDataException("资源更新包为空。");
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

    private async Task<string> FetchStringAsync(string feedUrl, string? httpProxy, CancellationToken ct)
    {
        if (File.Exists(feedUrl))
            return await File.ReadAllTextAsync(feedUrl, ct);

        var uri = new Uri(feedUrl);
        if (uri.IsFile)
            return await File.ReadAllTextAsync(uri.LocalPath, ct);
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"更新源仅支持 https 或本地文件：{uri.Scheme}");

        var http = CreateHttpClient(httpProxy, out var disposeClient);
        try
        {
            return await http.GetStringAsync(uri, ct);
        }
        finally
        {
            if (disposeClient) http.Dispose();
        }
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

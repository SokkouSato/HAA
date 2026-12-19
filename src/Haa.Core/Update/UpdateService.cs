using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haa.Core.Config;

namespace Haa.Core.Update;

/// <summary>
/// Supports both GitHub Releases API (default: SokkouSato/HAA) and custom JSON manifests,
/// staging both Software updates and transactional Resource updates via HAA.Updater.exe.
/// </summary>
public sealed class UpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions StrictJsonDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };

    private static readonly Regex ResourceAssetVersionRegex = new(
        @"resource[-_]?v?(\d+(?:\.\d+){1,3}(?:[-+][A-Za-z0-9.\-]+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _rootDirectory;
    private readonly string _currentVersion;
    private readonly HttpClient? _injectedHttp;
    private readonly PendingUpdateStore _pendingStore;
    private readonly ResourceRollbackStore _rollbackStore;
    private readonly Func<string, UpdaterCapabilities>? _updaterCapabilityProbe;

    public PendingUpdateStore PendingStore => _pendingStore;
    public ResourceRollbackStore RollbackStore => _rollbackStore;
    public PendingUpdateRecord? Pending => _pendingStore.Read();

    public UpdateService(
        string rootDirectory,
        string currentVersion,
        HttpClient? httpClient = null,
        Func<string, UpdaterCapabilities>? updaterCapabilityProbe = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _currentVersion = currentVersion;
        _injectedHttp = httpClient;
        _pendingStore = new PendingUpdateStore(_rootDirectory);
        _rollbackStore = new ResourceRollbackStore(_rootDirectory);
        _updaterCapabilityProbe = updaterCapabilityProbe;
    }

    public UpdaterCapabilities GetUpdaterCapabilities()
    {
        var updaterExe = Path.Combine(_rootDirectory, "updater", "HAA.Updater.exe");
        if (_updaterCapabilityProbe is not null)
            return _updaterCapabilityProbe(updaterExe);
        return ProbeUpdaterCapabilities(updaterExe);
    }

    public bool SupportsTransactionalResourceUpdater() =>
        GetUpdaterCapabilities().SupportsTransactionalResource;

    public static UpdaterCapabilities ProbeUpdaterCapabilities(string updaterExePath, int timeoutMs = 3000)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(updaterExePath) || !File.Exists(updaterExePath))
                return UpdaterCapabilities.Unavailable;

            EnsureNoReparsePoints(updaterExePath);
            var updaterDir = Path.GetDirectoryName(updaterExePath);
            if (!string.IsNullOrWhiteSpace(updaterDir) && Directory.Exists(updaterDir))
                EnsureNoReparsePoints(updaterDir);

            var psi = new ProcessStartInfo
            {
                FileName = updaterExePath,
                WorkingDirectory = updaterDir ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("--capabilities");

            using var proc = Process.Start(psi);
            if (proc is null)
                return UpdaterCapabilities.Unavailable;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var effectiveTimeoutMs = Math.Max(50, timeoutMs);
            if (!proc.WaitForExit(effectiveTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return UpdaterCapabilities.Unavailable;
            }

            if (proc.ExitCode != 0)
                return UpdaterCapabilities.Unavailable;

            var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            _ = stderrTask.GetAwaiter().GetResult();
            return ParseUpdaterCapabilitiesJson(stdout);
        }
        catch
        {
            return UpdaterCapabilities.Unavailable;
        }
    }

    public static UpdaterCapabilities ParseUpdaterCapabilitiesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return UpdaterCapabilities.Unavailable;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return UpdaterCapabilities.Unavailable;

            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString() ?? ""
                : "";
            var types = new List<string>();
            if (root.TryGetProperty("packageTypes", out var typesEl) && typesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in typesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString()?.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(val))
                            types.Add(val);
                    }
                }
            }

            var transactional = root.TryGetProperty("transactionalResource", out var trEl) &&
                                trEl.ValueKind == JsonValueKind.True;
            var supportsResource = transactional &&
                                   root.TryGetProperty("managedAssetSnapshot", out var snapshot) && snapshot.ValueKind == JsonValueKind.True &&
                                   root.TryGetProperty("firstBootRollback", out var rollback) && rollback.ValueKind == JsonValueKind.True &&
                                   types.Any(t => string.Equals(t, "resource", StringComparison.OrdinalIgnoreCase));

            return new UpdaterCapabilities(true, version, types, supportsResource);
        }
        catch
        {
            return UpdaterCapabilities.Unavailable;
        }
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

    public async Task<CombinedUpdateCheckResult> CheckForUpdatesAsync(
        string softwareFeedUrl,
        string? resourceFeedUrl,
        string currentResourceVersion,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveSoftFeed = string.IsNullOrWhiteSpace(softwareFeedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : softwareFeedUrl.Trim();
        var effectiveResFeed = string.IsNullOrWhiteSpace(resourceFeedUrl)
            ? effectiveSoftFeed
            : resourceFeedUrl.Trim();

        var roundCache = new CheckRoundCache();
        var softTask = CheckForUpdateCoreAsync(effectiveSoftFeed, channel, roundCache, ct, httpProxy);
        var resTask = CheckForResourceUpdateCoreAsync(effectiveResFeed, currentResourceVersion, channel, roundCache, ct, httpProxy);
        await Task.WhenAll(softTask, resTask);

        var soft = softTask.Result;
        var res = resTask.Result;
        var covered = IsResourceCoveredBySoftwareFullPackage(soft, res, out var skipReason);
        var savedBytes = covered ? Math.Max(0L, res.SelectedAsset?.Size ?? 0L) : 0L;

        return new CombinedUpdateCheckResult(soft, res, covered, savedBytes, skipReason);
    }

    public static bool IsResourceCoveredBySoftwareFullPackage(UpdateCheckResult software, UpdateCheckResult resource)
        => IsResourceCoveredBySoftwareFullPackage(software, resource, out _);

    public static bool IsResourceCoveredBySoftwareFullPackage(
        UpdateCheckResult software,
        UpdateCheckResult resource,
        out string skipReason)
    {
        skipReason = "";
        if (!software.HasUpdate || software.SelectedAsset is null || !resource.HasUpdate || resource.SelectedAsset is null)
            return false;

        // Only full software packages bundle the complete assets/ tree; OTA delta packages do not guarantee full resource coverage.
        if (!string.Equals(software.SelectedAsset.Type, "full", StringComparison.OrdinalIgnoreCase))
            return false;

        var coveredResVer = software.SelectedAsset.ResourceVersion?.Trim() ?? "";
        if (!string.IsNullOrEmpty(coveredResVer))
        {
            if (CompareVersions(coveredResVer, resource.LatestVersion) >= 0)
            {
                skipReason = $"软件完整包 v{software.LatestVersion.TrimStart('v', 'V')} 已覆盖资源版本 {coveredResVer}（目标 {resource.LatestVersion}），跳过独立资源包下载。";
                return true;
            }
            return false;
        }

        // Same GitHub release tag fallback when the full package and resource package originate from the exact same release.
        if (!string.IsNullOrWhiteSpace(software.SelectedAsset.SourceReleaseTag) &&
            !string.IsNullOrWhiteSpace(resource.SelectedAsset.SourceReleaseTag) &&
            string.Equals(software.SelectedAsset.SourceReleaseTag.Trim(), resource.SelectedAsset.SourceReleaseTag.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            skipReason = $"软件完整包 v{software.LatestVersion.TrimStart('v', 'V')} 与资源更新 {resource.LatestVersion} 来自同一发布（{software.SelectedAsset.SourceReleaseTag}），跳过独立资源包下载。";
            return true;
        }

        return false;
    }

    public Task<UpdateCheckResult> CheckForUpdateAsync(
        string feedUrl,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(feedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : feedUrl.Trim();
        return CheckForUpdateCoreAsync(effectiveFeed, channel, roundCache: null, ct, httpProxy);
    }

    private async Task<UpdateCheckResult> CheckForUpdateCoreAsync(
        string effectiveFeed,
        string channel,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        string? httpProxy)
    {
        var normalizedChannel = NormalizeChannel(channel);
        var rawJson = await FetchStringWithRoundCacheAsync(effectiveFeed, httpProxy, roundCache, ct);
        var manifest = await ParseSoftwareManifestAsync(rawJson, normalizedChannel, httpProxy, roundCache, ct);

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

    public Task<UpdateCheckResult> CheckForResourceUpdateAsync(
        string resourceFeedUrl,
        string currentResourceVersion,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(resourceFeedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : resourceFeedUrl.Trim();
        return CheckForResourceUpdateCoreAsync(effectiveFeed, currentResourceVersion, channel, roundCache: null, ct, httpProxy);
    }

    private async Task<UpdateCheckResult> CheckForResourceUpdateCoreAsync(
        string effectiveFeed,
        string currentResourceVersion,
        string channel,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        string? httpProxy)
    {
        var normalizedChannel = NormalizeChannel(channel);
        var rawJson = await FetchStringWithRoundCacheAsync(effectiveFeed, httpProxy, roundCache, ct);
        var manifest = await ParseResourceManifestAsync(rawJson, normalizedChannel, httpProxy, roundCache, ct);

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

    private static string ExtractResourceVersionFromAssetName(string assetName, string fallbackTag)
    {
        var m = ResourceAssetVersionRegex.Match(assetName);
        return m.Success
            ? "v" + m.Groups[1].Value.TrimStart('v', 'V')
            : fallbackTag.Trim();
    }

    private async Task<UpdateManifest?> ParseSoftwareManifestAsync(
        string rawJson,
        string channel,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Array ||
            (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tag_name", out _)))
        {
            var releases = ExtractGitHubReleases(doc.RootElement, channel);
            foreach (var rel in releases)
            {
                var softItems = rel.Assets
                    .Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                !a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (softItems.Count == 0) continue;

                var resItemInRelease = rel.Assets.FirstOrDefault(a =>
                    a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase));
                var coveredResVer = resItemInRelease is not null
                    ? ExtractResourceVersionFromAssetName(resItemInRelease.Name, rel.TagName)
                    : "";

                var checksumResult = await FetchChecksumsAsync(rel.ChecksumUrl, httpProxy, roundCache, ct);
                var assets = new List<UpdateAsset>(softItems.Count);
                foreach (var a in softItems)
                {
                    var isOta = a.Name.Contains("ota", StringComparison.OrdinalIgnoreCase);
                    checksumResult.Checksums.TryGetValue(a.Name, out var sha);
                    assets.Add(new UpdateAsset
                    {
                        Name = a.Name,
                        Url = a.Url,
                        Size = a.Size,
                        Sha256 = sha ?? "",
                        Type = isOta ? "ota" : "full",
                        ResourceVersion = isOta ? "" : coveredResVer,
                        ChecksumManifestMissing = checksumResult.ManifestMissing,
                        ChecksumManifestError = checksumResult.Error,
                        SourceReleaseTag = rel.TagName.Trim(),
                    });
                }

                var ver = rel.TagName.Trim().TrimStart('v', 'V');
                return new UpdateManifest
                {
                    Version = ver,
                    Channel = InferChannelFromTag(rel.TagName, rel.Prerelease),
                    Notes = rel.Body,
                    ResourceVersion = coveredResVer,
                    Assets = assets,
                };
            }
            return null;
        }

        var custom = JsonSerializer.Deserialize<UpdateManifest>(rawJson, JsonOptions);
        if (custom is not null && !string.IsNullOrWhiteSpace(custom.ResourceVersion))
        {
            foreach (var asset in custom.Assets)
            {
                if (string.Equals(asset.Type, "full", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(asset.ResourceVersion))
                {
                    asset.ResourceVersion = custom.ResourceVersion.Trim();
                }
            }
        }
        return custom;
    }

    private async Task<UpdateManifest?> ParseResourceManifestAsync(
        string rawJson,
        string channel,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct)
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

                var checksumResult = await FetchChecksumsAsync(rel.ChecksumUrl, httpProxy, roundCache, ct);
                var chosen = resAssets[0];
                checksumResult.Checksums.TryGetValue(chosen.Name, out var sha);
                var resVer = ExtractResourceVersionFromAssetName(chosen.Name, rel.TagName);

                return new UpdateManifest
                {
                    Version = resVer,
                    Channel = InferChannelFromTag(rel.TagName, rel.Prerelease),
                    Notes = rel.Body,
                    ResourceVersion = resVer,
                    Assets =
                    [
                        new UpdateAsset
                        {
                            Name = chosen.Name,
                            Url = chosen.Url,
                            Size = chosen.Size,
                            Sha256 = sha ?? "",
                            Type = "resource",
                            ResourceVersion = resVer,
                            ChecksumManifestMissing = checksumResult.ManifestMissing,
                            ChecksumManifestError = checksumResult.Error,
                            SourceReleaseTag = rel.TagName.Trim(),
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
    private sealed record ChecksumManifestResult(Dictionary<string, string> Checksums, bool ManifestMissing, string Error);

    private sealed class CheckRoundCache
    {
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _rawFetches = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Lazy<Task<ChecksumManifestResult>>> _checksumFetches = new(StringComparer.OrdinalIgnoreCase);

        public Task<string> GetOrFetchRawAsync(string url, Func<string, Task<string>> factory)
        {
            var key = NormalizeCacheKey(url);
            var lazy = _rawFetches.GetOrAdd(
                key,
                _ => new Lazy<Task<string>>(() => factory(url), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        public Task<ChecksumManifestResult> GetOrFetchChecksumsAsync(string url, Func<string, Task<ChecksumManifestResult>> factory)
        {
            var key = NormalizeCacheKey(url);
            var lazy = _checksumFetches.GetOrAdd(
                key,
                _ => new Lazy<Task<ChecksumManifestResult>>(() => factory(url), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        private static string NormalizeCacheKey(string url)
        {
            var trimmed = url.Trim();
            if (File.Exists(trimmed))
                return Path.GetFullPath(trimmed);
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return uri.AbsoluteUri;
            return trimmed;
        }
    }

    private Task<string> FetchStringWithRoundCacheAsync(
        string feedUrl,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct)
    {
        if (roundCache is null)
            return FetchStringAsync(feedUrl, httpProxy, ct);
        return roundCache.GetOrFetchRawAsync(feedUrl, url => FetchStringAsync(url, httpProxy, ct));
    }

    private Task<ChecksumManifestResult> FetchChecksumsAsync(
        string? url,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult(new ChecksumManifestResult(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                ManifestMissing: true,
                Error: "发布中缺少 SHA256SUMS.txt 校验清单。"));
        }

        if (roundCache is null)
            return FetchChecksumsUncachedAsync(url, httpProxy, ct);

        return roundCache.GetOrFetchChecksumsAsync(url, u => FetchChecksumsUncachedAsync(u, httpProxy, ct));
    }

    private async Task<ChecksumManifestResult> FetchChecksumsUncachedAsync(string url, string? httpProxy, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
            return new ChecksumManifestResult(map, ManifestMissing: false, Error: "");
        }
        catch (Exception ex)
        {
            // Keep check discovery non-fatal, but record missing checksum manifest so DownloadAndVerifyZipAsync MUST reject auto-apply.
            return new ChecksumManifestResult(map, ManifestMissing: true, Error: $"无法获取校验清单：{ex.Message}");
        }
    }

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

    public static string ValidateExpectedSha256(UpdateAsset asset)
    {
        var name = string.IsNullOrWhiteSpace(asset.Name) ? "(unknown)" : asset.Name.Trim();
        var expected = (asset.Sha256 ?? "").Trim();
        if (string.IsNullOrEmpty(expected))
        {
            if (asset.ChecksumManifestMissing)
            {
                var detail = string.IsNullOrWhiteSpace(asset.ChecksumManifestError)
                    ? "发布源缺少 SHA256SUMS 校验清单。"
                    : asset.ChecksumManifestError;
                throw new UpdateVerificationException(
                    UpdateVerificationErrorCode.MissingChecksumManifest,
                    name,
                    $"拒绝应用更新包 {name}：{detail}（为保障完整性，自动更新不允许跳过 SHA-256 校验）。");
            }

            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.MissingAssetDigest,
                name,
                $"拒绝应用更新包 {name}：校验清单中缺少该更新包的 SHA-256 摘要（为保障完整性，自动更新不允许跳过校验）。");
        }

        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
        {
            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.InvalidDigestFormat,
                name,
                $"拒绝应用更新包 {name}：SHA-256 摘要格式无效（{expected}）。",
                expectedSha256: expected);
        }

        return expected.ToLowerInvariant();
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
    /// Fail-closed entry point for transactional resource updates:
    /// - When the installed HAA.Updater.exe advertises transactional "resource" support, downloads,
    ///   verifies, validates assets/interface.json, and stages the package into PendingUpdateStore.
    /// - When Updater capability is missing, timed out, errored, or unsupported, fails closed BEFORE
    ///   downloading or mutating any file on disk (zero unsafe in-place fallback).
    /// </summary>
    public async Task<ResourceUpdateResult> DownloadAndPrepareResourceUpdateAsync(
        string resourceFeedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var capabilities = GetUpdaterCapabilities();
        if (!capabilities.Available || !capabilities.SupportsTransactionalResource)
        {
            var detail = !capabilities.Available
                ? "未检测到可用更新器或更新器能力探测失败/超时"
                : $"当前更新器版本（{(string.IsNullOrWhiteSpace(capabilities.Version) ? "未知" : capabilities.Version)}）不支持事务性资源更新";
            throw new InvalidOperationException(
                $"{detail}，已阻止本次资源更新（未修改任何本地文件）；请先升级软件版本或稍后重试。");
        }

        var effectiveFeed = string.IsNullOrWhiteSpace(resourceFeedUrl) ? UpdatePreferences.DefaultGitHubFeedUrl : resourceFeedUrl.Trim();
        var resourceAsset = string.Equals(asset.Type, "resource", StringComparison.OrdinalIgnoreCase)
            ? asset
            : new UpdateAsset
            {
                Name = asset.Name,
                Url = asset.Url,
                Sha256 = asset.Sha256,
                Size = asset.Size,
                Type = "resource",
                From = asset.From,
                ResourceVersion = asset.ResourceVersion,
                ChecksumManifestMissing = asset.ChecksumManifestMissing,
                ChecksumManifestError = asset.ChecksumManifestError,
                SourceReleaseTag = asset.SourceReleaseTag,
            };

        var (zipPath, _) = await DownloadAndVerifyZipAsync(effectiveFeed, resourceAsset, targetVersion, progress, httpProxy, ct);
        var registration = _pendingStore.TryRegister(targetVersion, zipPath, "resource");
        if (registration.Registered)
        {
            return new ResourceUpdateResult(
                ResourceUpdateApplyMode.StagedForRestart,
                targetVersion,
                registration.ActiveRecord,
                $"资源更新 {targetVersion} 已就绪，重启生效（点击「立即安装」或下次启动时自动应用）。");
        }

        return new ResourceUpdateResult(
            ResourceUpdateApplyMode.SkippedHigherPrecedencePending,
            registration.ActiveRecord.TargetVersion,
            registration.ActiveRecord,
            $"已存在待安装的 {registration.ActiveRecord.PackageType.ToUpperInvariant()} 更新（{registration.ActiveRecord.TargetVersion}），保留高优先级更新队列，重启生效。");
    }

    private async Task<(string FinalPath, long Bytes)> DownloadAndVerifyZipAsync(
        string feedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress,
        string? httpProxy,
        CancellationToken ct)
    {
        // Strict checksum constraint: official/auto-update MUST reject missing or malformed SHA-256 before downloading/staging/applying.
        var expectedSha256 = ValidateExpectedSha256(asset);
        var expectedResourceVersion = string.Equals(asset.Type, "resource", StringComparison.OrdinalIgnoreCase)
            ? targetVersion
            : null;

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
        if (File.Exists(finalPath))
        {
            try
            {
                if (string.Equals(ComputeSha256Hex(finalPath), expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    ValidatePackage(finalPath, asset.Type, expectedResourceVersion);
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

        // Verify size & SHA-256 unconditionally (NEVER silently skip)
        var fileInfo = new FileInfo(downloadPath);
        if (asset.Size > 0 && fileInfo.Length != asset.Size)
        {
            File.Delete(downloadPath);
            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.SizeMismatch,
                safeFileName,
                $"更新包大小校验失败：期望 {asset.Size} 字节，实际 {fileInfo.Length} 字节。");
        }

        var actualHash = ComputeSha256Hex(downloadPath);
        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(downloadPath);
            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.DigestMismatch,
                safeFileName,
                $"更新包 SHA-256 校验失败：期望 {expectedSha256}，实际 {actualHash}。",
                expectedSha256: expectedSha256,
                actualSha256: actualHash);
        }

        try
        {
            ValidatePackage(downloadPath, asset.Type, expectedResourceVersion);
        }
        catch
        {
            try { if (File.Exists(downloadPath)) File.Delete(downloadPath); } catch { }
            throw;
        }

        File.Move(downloadPath, finalPath, overwrite: true);
        progress?.Report(1.0);
        return (finalPath, fileInfo.Length);
    }

    public static void ValidatePackage(string zipPath, string packageType, string? expectedVersion = null)
    {
        var type = string.IsNullOrWhiteSpace(packageType) ? "full" : packageType.Trim().ToLowerInvariant();
        using var zip = ZipFile.OpenRead(zipPath);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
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
                {
                    var stripped = string.Join('/', segs[1..]);
                    files.Add(stripped);
                    entriesByPath[stripped] = entry;
                }
            }
            else if (!isDir)
            {
                hasUnprefixed = true;
                files.Add(trimmed);
                entriesByPath[trimmed] = entry;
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
            foreach (var file in files)
            {
                if (!file.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || file.Length <= "assets/".Length)
                    throw new InvalidDataException($"资源更新包仅允许更新 assets/ 目录下的文件：{file}");
                if (file.EndsWith("/data/state.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"资源更新包不得覆盖受保护状态文件：{file}");
            }

            ValidateResourceArchivePayload(files, entriesByPath, expectedVersion);
        }
    }

    private static void ValidateResourceArchivePayload(
        HashSet<string> files,
        Dictionary<string, ZipArchiveEntry> entriesByPath,
        string? expectedVersion)
    {
        if (!entriesByPath.TryGetValue("assets/interface.json", out var interfaceEntry))
            throw new InvalidDataException("资源更新包缺少必需的 assets/interface.json。");

        var interfaceJsonText = ReadEntryStrictUtf8(interfaceEntry, "assets/interface.json");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(interfaceJsonText, StrictJsonDocumentOptions);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"资源更新包 assets/interface.json JSON 解析失败：{ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("资源更新包 assets/interface.json 根节点必须为 JSON 对象。");

            var root = doc.RootElement;
            if (!root.EnumerateObject().MoveNext())
                throw new InvalidDataException("资源更新包 assets/interface.json 不得为空对象。");

            if (!root.TryGetProperty("version", out var verEl) ||
                verEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(verEl.GetString()))
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少有效的非空 version 字段。");
            }

            var actualVersion = verEl.GetString()!.Trim();
            if (!string.IsNullOrWhiteSpace(expectedVersion) &&
                !AreResourceVersionsEquivalent(actualVersion, expectedVersion))
            {
                throw new InvalidDataException(
                    $"资源更新包 assets/interface.json 版本（{actualVersion}）与目标版本（{expectedVersion.Trim()}）不一致。");
            }

            if (!root.TryGetProperty("task", out var taskEl) ||
                taskEl.ValueKind != JsonValueKind.Array ||
                taskEl.GetArrayLength() == 0)
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少非空 task 数组。");
            }

            foreach (var taskItem in taskEl.EnumerateArray())
            {
                if (taskItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 task 元素必须为 JSON 对象。");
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
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少非空 resource 数组。");
            }

            foreach (var resItem in resEl.EnumerateArray())
            {
                if (resItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 resource 元素必须为 JSON 对象。");
                if (!resItem.TryGetProperty("path", out var pathArr) ||
                    pathArr.ValueKind != JsonValueKind.Array ||
                    pathArr.GetArrayLength() == 0)
                {
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 resource 元素缺少非空 path 数组。");
                }

                foreach (var pathEl in pathArr.EnumerateArray())
                {
                    if (pathEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pathEl.GetString()))
                        throw new InvalidDataException("资源更新包 assets/interface.json 的 resource[].path 包含无效路径。");

                    var normPath = NormalizeInterfaceResourcePath(pathEl.GetString()!);
                    var assetRel = "assets/" + normPath;
                    var dirPrefix = assetRel + "/";
                    var existsInZip = files.Contains(assetRel) ||
                                      files.Any(f => f.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));
                    if (!existsInZip)
                    {
                        throw new InvalidDataException(
                            $"资源更新包缺少 assets/interface.json 声明的资源路径：{assetRel}");
                    }
                }
            }
        }

        using (var pipelineDoc = JsonDocument.Parse(interfaceJsonText, StrictJsonDocumentOptions))
            ResourceEntryValidator.Validate(pipelineDoc.RootElement,
                entriesByPath.Keys.Where(p => p.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p["assets/".Length..]), p => entriesByPath["assets/" + p].Open());

        if (entriesByPath.TryGetValue("assets/data/task_capabilities.json", out var capEntry))
        {
            var capText = ReadEntryStrictUtf8(capEntry, "assets/data/task_capabilities.json");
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
                    throw new InvalidDataException("资源更新包 assets/data/task_capabilities.json 必须为包含 tasks 对象的有效 JSON 对象。");
                }
            }
        }
    }

    private static string ReadEntryStrictUtf8(ZipArchiveEntry entry, string displayName)
    {
        try
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"资源更新包 {displayName} UTF-8 解码失败：{ex.Message}", ex);
        }
    }

    private static bool AreResourceVersionsEquivalent(string actual, string expected) =>
        string.Equals(
            actual.Trim().TrimStart('v', 'V'),
            expected.Trim().TrimStart('v', 'V'),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizeInterfaceResourcePath(string rawPath)
    {
        var norm = rawPath.Trim().Replace('\\', '/');
        if (norm.StartsWith("{PROJECT_DIR}/", StringComparison.OrdinalIgnoreCase))
            norm = norm["{PROJECT_DIR}/".Length..];
        while (norm.StartsWith("./", StringComparison.Ordinal))
            norm = norm[2..];
        norm = norm.TrimEnd('/');

        if (string.IsNullOrWhiteSpace(norm) ||
            norm.StartsWith('/') ||
            norm.Contains(':') ||
            Path.IsPathRooted(norm) ||
            norm.Split('/').Any(seg => seg is "" or "." or ".."))
        {
            throw new InvalidDataException($"资源更新包 interface.json 包含不安全的 resource.path：{rawPath}");
        }

        return norm;
    }

    public bool LaunchPendingUpdate(bool dryRunNoStart = false)
    {
        var pending = _pendingStore.Read();
        if (pending is null || !File.Exists(pending.PackagePath))
            return false;

        if (!dryRunNoStart &&
            string.Equals(pending.PackageType, "resource", StringComparison.OrdinalIgnoreCase) &&
            !SupportsTransactionalResourceUpdater())
        {
            throw new NotSupportedException("当前安装的 HAA.Updater.exe 不支持 resource 事务更新，请先升级软件本体。");
        }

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

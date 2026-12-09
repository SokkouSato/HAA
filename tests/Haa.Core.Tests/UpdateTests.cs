using System.IO.Compression;
using System.Text.Json;
using Haa.Core.Update;

namespace Haa.Core.Tests;

public static class UpdateTests
{
    public static void Register(TestRunner runner)
    {
        runner.AddAsync("Update.CheckAndDownload_PrefersOtaVerifiesSha256AndStagesUpdater", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-upd-test-{Guid.NewGuid():N}");
            var feedDir = Path.Combine(root, "feed");
            var appDir = Path.Combine(root, "app");
            Directory.CreateDirectory(feedDir);
            Directory.CreateDirectory(Path.Combine(appDir, "updater"));
            File.WriteAllText(Path.Combine(appDir, "updater", "HAA.Updater.exe"), "fake-aot-binary");

            try
            {
                // Build valid OTA zip
                var otaZip = Path.Combine(feedDir, "haa-ota-2.1.0.zip");
                using (var z = ZipFile.Open(otaZip, ZipArchiveMode.Create))
                {
                    using var w = new StreamWriter(z.CreateEntry("removelist.txt").Open());
                    w.WriteLine("old.txt");
                }
                var otaHash = UpdateService.ComputeSha256Hex(otaZip);
                var otaSize = new FileInfo(otaZip).Length;

                var manifestPath = Path.Combine(feedDir, "manifest.json");
                var manifest = new UpdateManifest
                {
                    Version = "2.1.0",
                    Channel = "stable",
                    Notes = "Bug fixes",
                    Assets =
                    [
                        new UpdateAsset { Name = "haa-full-2.1.0.zip", Url = "haa-full-2.1.0.zip", Type = "full" },
                        new UpdateAsset { Name = "haa-ota-2.1.0.zip", Url = "haa-ota-2.1.0.zip", Type = "ota", From = "2.0.0", Sha256 = otaHash, Size = otaSize }
                    ]
                };
                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));

                var svc = new UpdateService(appDir, "2.0.0");
                var check = await svc.CheckForUpdateAsync(manifestPath, "stable");
                Assert.True(check.HasUpdate);
                Assert.Equal("ota", check.SelectedAsset!.Type);

                var pending = await svc.DownloadAndStageAsync(manifestPath, check.SelectedAsset, check.LatestVersion);
                Assert.Equal("2.1.0", pending.TargetVersion);
                Assert.True(File.Exists(pending.PackagePath));
                Assert.NotNull(svc.Pending);

                // Dry-run runner staging (works for single-file NativeAOT HAA.Updater.exe!)
                Assert.True(svc.LaunchPendingUpdate(dryRunNoStart: true));
                var runners = Directory.GetDirectories(Path.Combine(appDir, "update"), "runner-*");
                Assert.Equal(1, runners.Length);
                Assert.True(File.Exists(Path.Combine(runners[0], "HAA.Updater.exe")));

                // Result marker consumption: failure overrides success
                File.WriteAllText(svc.PendingStore.SuccessMarkerPath, "ok");
                File.WriteAllText(svc.PendingStore.FailureMarkerPath, "disk full");
                Assert.Contains("上次更新失败：disk full", svc.PendingStore.ConsumeResult());
                Assert.Contains("更新完成：ok", svc.PendingStore.ConsumeResult());
                Assert.Equal("", svc.PendingStore.ConsumeResult());
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.Add("Update.ValidatePackage_RejectsPathTraversalAndMixedPrefix", () =>
        {
            var zipPath = Path.Combine(Path.GetTempPath(), $"haa-bad-{Guid.NewGuid():N}.zip");
            try
            {
                using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    z.CreateEntry("HAA/HAA.exe");
                    z.CreateEntry("root.txt");
                }
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(zipPath, "full"));
            }
            finally
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
        });

        runner.Add("Update.PackageIntegrity_DetectsMissingAndIllegalEntries", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-int-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "HAA.exe"), "ok");
                File.WriteAllText(Path.Combine(dir, "filelist.txt"), "HAA.exe\nmissing.dll\n../escape.txt\n");
                var res = PackageIntegrity.Check(dir);
                Assert.True(res.IsApplicable);
                Assert.False(res.IsValid);
                Assert.Equal(2, res.MissingFiles.Count);
                Assert.Contains("missing.dll", res.BuildMessage());
                Assert.Contains("非法清单项", res.BuildMessage());
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Announcement.ParsesSectionsNewTagAndVersionKey", () =>
        {
            const string md = """
                              ### 更新说明 (NEW)
                              - 新增功能 A

                              ### 常见问题
                              1. 排查步骤
                              """;
            var doc1 = AnnouncementLoader.Parse(md, "2.0.0");
            var doc2 = AnnouncementLoader.Parse(md, "2.0.1");
            Assert.Equal(3, doc1.Sections.Count); // 全部公告 + 2 sections
            Assert.Equal("全部公告", doc1.Sections[0].Title);
            Assert.True(doc1.Sections[0].IsNew);
            Assert.Equal("更新说明", doc1.Sections[1].Title);
            Assert.True(doc1.Sections[1].IsNew);
            Assert.Equal("常见问题", doc1.Sections[2].Title);
            Assert.False(doc1.Sections[2].IsNew);
            Assert.True(doc1.AnnouncementKey != doc2.AnnouncementKey, "Version bump must change announcement key");
        });

        runner.AddAsync("Update.GitHubReleases_SeparatesSoftwareAndResourceAndAppliesResourceInPlace", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-gh-upd-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var resZipPath = Path.Combine(dir, "HAA-resource-v1.0.2.zip");
                using (var z = ZipFile.Open(resZipPath, ZipArchiveMode.Create))
                {
                    var e = z.CreateEntry("assets/interface.json");
                    using var sw = new StreamWriter(e.Open());
                    sw.Write("{\"version\":\"v1.0.2\"}");
                }
                var resSha = UpdateService.ComputeSha256Hex(resZipPath);
                var sumsPath = Path.Combine(dir, "SHA256SUMS.txt");
                File.WriteAllText(sumsPath, $"{resSha}  HAA-resource-v1.0.2.zip\n");

                var ghReleasesJson = Path.Combine(dir, "releases.json");
                var payload = $$"""
                [
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Release notes",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "https://example.invalid/HAA-2.1.0-win-x64.zip", "size": 100 },
                      { "name": "HAA-resource-v1.0.2.zip", "browser_download_url": "{{new Uri(resZipPath).AbsoluteUri}}", "size": {{new FileInfo(resZipPath).Length}} },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{new Uri(sumsPath).AbsoluteUri}}", "size": {{new FileInfo(sumsPath).Length}} }
                    ]
                  }
                ]
                """;
                File.WriteAllText(ghReleasesJson, payload);

                var svc = new UpdateService(dir, "2.0.0");
                var soft = await svc.CheckForUpdateAsync(ghReleasesJson, "stable");
                Assert.True(soft.HasUpdate);
                Assert.Equal("2.1.0", soft.LatestVersion);
                Assert.Equal("HAA-2.1.0-win-x64.zip", soft.SelectedAsset?.Name);

                var res = await svc.CheckForResourceUpdateAsync(ghReleasesJson, "v1.0.1", "stable");
                Assert.True(res.HasUpdate);
                Assert.Equal("v1.0.2", res.LatestVersion);
                Assert.Equal(resSha, res.SelectedAsset?.Sha256);

                var applied = await svc.DownloadAndApplyResourceAsync(ghReleasesJson, res.SelectedAsset!, res.LatestVersion);
                Assert.Equal("v1.0.2", applied);
                Assert.Contains("v1.0.2", File.ReadAllText(Path.Combine(dir, "assets", "interface.json")));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.AddAsync("Update.CanaryChannelAndSemVerHierarchy", async () =>
        {
            Assert.True(UpdateService.CompareVersions("2.1.0-canary.1", "2.0.0") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0-canary.2", "2.1.0-canary.1") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0-canary.10", "2.1.0-canary.2") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0-beta.1", "2.1.0-canary.9") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0", "2.1.0-beta.2") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0", "2.1.0-canary.1") > 0);

            var dir = Path.Combine(Path.GetTempPath(), $"haa-canary-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var ghReleasesJson = Path.Combine(dir, "releases.json");
                File.WriteAllText(ghReleasesJson, """
                [
                  {
                    "tag_name": "v2.1.0-canary.1",
                    "draft": false,
                    "prerelease": true,
                    "body": "Canary build",
                    "assets": [
                      { "name": "HAA-2.1.0-canary.1-win-x64.zip", "browser_download_url": "https://example.invalid/canary.zip", "size": 100 }
                    ]
                  },
                  {
                    "tag_name": "v2.0.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Stable build",
                    "assets": [
                      { "name": "HAA-2.0.0-win-x64.zip", "browser_download_url": "https://example.invalid/stable.zip", "size": 100 }
                    ]
                  }
                ]
                """);

                var svcFromStable = new UpdateService(dir, "2.0.0");
                var stableRes = await svcFromStable.CheckForUpdateAsync(ghReleasesJson, "stable");
                Assert.False(stableRes.HasUpdate, "Stable channel must ignore canary prerelease");

                var betaRes = await svcFromStable.CheckForUpdateAsync(ghReleasesJson, "beta");
                Assert.False(betaRes.HasUpdate, "Beta channel must ignore canary prerelease");

                var canaryRes = await svcFromStable.CheckForUpdateAsync(ghReleasesJson, "canary");
                Assert.True(canaryRes.HasUpdate, "Canary channel must detect newer canary release");
                Assert.Equal("2.1.0-canary.1", canaryRes.LatestVersion);
                Assert.Equal("canary", canaryRes.Channel);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });
    }
}

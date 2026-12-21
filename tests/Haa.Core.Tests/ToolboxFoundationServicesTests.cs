using Haa.Core.Config;
using Haa.Core.Formation;
using Haa.Core.Runner;

namespace Haa.Core.Tests;

public static class ToolboxFoundationServicesTests
{
    private sealed record SampleToolState(string Mode, int Count);

    public static void Register(TestRunner runner) => Run(runner.Add, runner.AddAsync);

    public static void Run(Action<string, Action> run, Action<string, Func<Task>> runAsync)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(runAsync);

        run("ToolStateStore.ValidToolId_AtomicSaveLoadAndDelete", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var store = new JsonToolStateStore(dir);
                const string toolId = "farm_planner-01";

                var missing = store.Load(toolId, () => new SampleToolState("default", 0));
                Assert.Equal("default", missing.Mode);
                Assert.Equal(0, missing.Count);

                var path = store.GetToolStatePath(toolId);
                var bakPath = path + ".bak";

                store.Save(toolId, new SampleToolState("first", 1));
                Assert.True(File.Exists(path));
                Assert.False(File.Exists(bakPath));
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length);

                var first = store.Load(toolId, () => new SampleToolState("fallback", -1));
                Assert.Equal("first", first.Mode);
                Assert.Equal(1, first.Count);

                store.Save(toolId, new SampleToolState("second", 2));
                Assert.True(File.Exists(path));
                Assert.True(File.Exists(bakPath));
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length);

                var second = store.Load(toolId, () => new SampleToolState("fallback", -1));
                Assert.Equal("second", second.Mode);
                Assert.Equal(2, second.Count);

                Assert.True(store.Delete(toolId));
                Assert.False(File.Exists(path));
                Assert.False(File.Exists(bakPath));
                Assert.False(store.Delete(toolId));
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        run("ToolStateStore.InvalidToolId_ThrowsArgumentException", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var store = new JsonToolStateStore(dir);
                string[] invalidIds =
                [
                    "",
                    "   ",
                    "../a",
                    "..\\a",
                    "a/b",
                    "a\\b",
                    "A",
                    "MyTool",
                    "tool.json",
                    "tool name",
                    "tool\n",
                    new string('a', 65),
                ];

                foreach (var bad in invalidIds)
                {
                    Assert.Throws<ArgumentException>(() => store.GetToolStatePath(bad), $"GetToolStatePath should reject '{bad}'.");
                    Assert.Throws<ArgumentException>(() => store.Load(bad, () => new SampleToolState("d", 0)), $"Load should reject '{bad}'.");
                    Assert.Throws<ArgumentException>(() => store.Save(bad, new SampleToolState("d", 0)), $"Save should reject '{bad}'.");
                    Assert.Throws<ArgumentException>(() => store.Delete(bad), $"Delete should reject '{bad}'.");
                }

                // Boundary valid IDs
                Assert.True(store.GetToolStatePath("a").EndsWith("a.json", StringComparison.Ordinal));
                var maxId = new string('z', 64);
                Assert.True(store.GetToolStatePath(maxId).EndsWith($"{maxId}.json", StringComparison.Ordinal));
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        run("ToolStateStore.PrimaryCorrupt_FallsBackToBackup_AndBothCorruptReturnsDefault", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var store = new JsonToolStateStore(dir);
                const string toolId = "drop-calc";
                var path = store.GetToolStatePath(toolId);
                var bakPath = path + ".bak";

                store.Save(toolId, new SampleToolState("v1", 10));
                store.Save(toolId, new SampleToolState("v2", 20));

                // Corrupt primary -> must fall back to .bak (v1)
                File.WriteAllText(path, "{corrupt json!!");
                var recovered = store.Load(toolId, () => new SampleToolState("default", 99));
                Assert.Equal("v1", recovered.Mode);
                Assert.Equal(10, recovered.Count);

                // Literal null in primary -> must also fall back to .bak (v1)
                File.WriteAllText(path, "null");
                var recoveredFromNull = store.Load(toolId, () => new SampleToolState("default", 99));
                Assert.Equal("v1", recoveredFromNull.Mode);
                Assert.Equal(10, recoveredFromNull.Count);

                // Corrupt backup as well -> must safely return defaultFactory()
                File.WriteAllText(bakPath, "not-json-at-all");
                var defaulted = store.Load(toolId, () => new SampleToolState("default", 99));
                Assert.Equal("default", defaulted.Mode);
                Assert.Equal(99, defaulted.Count);
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runAsync("DebugRetentionPolicyService.ClampsAndUpdatesDefaults_AndOverrideCleanDoesNotMutate", async () =>
        {
            var dir = CreateTempDir();
            try
            {
                var debugDir = Path.Combine(dir, "debug");
                var logsDir = Path.Combine(dir, "logs");
                Directory.CreateDirectory(debugDir);
                Directory.CreateDirectory(logsDir);

                using var configStore = new ConfigStore(dir, debounceDelay: TimeSpan.FromSeconds(10));
                var service = new DebugRetentionPolicyService(configStore, debugDir, logsDir);

                var events = new List<DebugRetentionPolicySnapshot>();
                service.PolicyChanged += events.Add;

                // Lower-bound clamp
                var lowSnap = service.UpdateDefaults(-5, 1);
                Assert.Equal(1, lowSnap.LogRetentionDays);
                Assert.Equal(10, lowSnap.MaxDebugImages);
                Assert.Equal(1, configStore.Current.Ui.LogRetentionDays);
                Assert.Equal(10, configStore.Current.Ui.MaxDebugImages);
                Assert.Equal(1, events.Count);

                var revAfterLow = configStore.LatestRevision;
                // Same clamped value -> no redundant save or event
                var lowAgain = service.UpdateDefaults(0, 5);
                Assert.Equal(lowSnap, lowAgain);
                Assert.Equal(revAfterLow, configStore.LatestRevision);
                Assert.Equal(1, events.Count);

                // Upper-bound clamp
                var highSnap = service.UpdateDefaults(999, 9999);
                Assert.Equal(30, highSnap.LogRetentionDays);
                Assert.Equal(2000, highSnap.MaxDebugImages);
                Assert.Equal(30, configStore.Current.Ui.LogRetentionDays);
                Assert.Equal(2000, configStore.Current.Ui.MaxDebugImages);
                Assert.Equal(2, events.Count);

                // Set baseline defaults (7 days, 200 images) and flush
                service.UpdateDefaults(7, 200);
                configStore.SaveNow();
                Assert.Equal(3, events.Count);

                // ReloadFromConfig picks up external config mutation
                configStore.Current.Ui.LogRetentionDays = 14;
                var reloaded = service.ReloadFromConfig();
                Assert.Equal(14, reloaded.LogRetentionDays);
                Assert.Equal(200, reloaded.MaxDebugImages);
                Assert.Equal(4, events.Count);

                // Restore baseline (7 days, 200 images) and lock revision snapshot
                service.UpdateDefaults(7, 200);
                configStore.SaveNow();
                events.Clear();
                var revBeforeClean = configStore.LatestRevision;

                // Seed old (3 days) and recent files
                var oldImg = Path.Combine(debugDir, "old.png");
                var newImg = Path.Combine(debugDir, "new.png");
                var oldLog = Path.Combine(logsDir, "old.log");
                var newLog = Path.Combine(logsDir, "new.log");
                File.WriteAllBytes(oldImg, new byte[64]);
                File.WriteAllBytes(newImg, new byte[128]);
                File.WriteAllBytes(oldLog, new byte[32]);
                File.WriteAllBytes(newLog, new byte[48]);
                File.SetLastWriteTimeUtc(oldImg, DateTime.UtcNow.AddDays(-3));
                File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-3));
                File.SetLastWriteTimeUtc(newImg, DateTime.UtcNow);
                File.SetLastWriteTimeUtc(newLog, DateTime.UtcNow);

                var statsBefore = await service.GetStatsAsync();
                Assert.Equal(4, statsBefore.TotalFiles);
                Assert.Equal(2, statsBefore.ImageCount);
                Assert.Equal(2, statsBefore.LogCount);
                Assert.Equal(272L, statsBefore.TotalBytes);

                // One-off override cleanup MUST NOT mutate config, schedule save, or emit PolicyChanged
                var cleanResult = await service.CleanAsync(overrideRetentionDays: 1);
                Assert.True(cleanResult.UsedOverride);
                Assert.Equal(1, cleanResult.EffectiveRetentionDays);
                Assert.Equal(200, cleanResult.EffectiveMaxImages);
                Assert.Equal(2, cleanResult.DeletedFiles);
                Assert.Equal(96L, cleanResult.FreedBytes);
                Assert.False(File.Exists(oldImg));
                Assert.False(File.Exists(oldLog));
                Assert.True(File.Exists(newImg));
                Assert.True(File.Exists(newLog));

                Assert.Equal(7, configStore.Current.Ui.LogRetentionDays);
                Assert.Equal(200, configStore.Current.Ui.MaxDebugImages);
                Assert.Equal(revBeforeClean, configStore.LatestRevision);
                Assert.Equal(0, events.Count);
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        run("CharacterCatalogService.ConcurrentFirstLoad_AndInvalidate", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var loadCount = 0;
                var service = new CharacterCatalogService(dir, root =>
                {
                    Interlocked.Increment(ref loadCount);
                    Thread.Sleep(25);
                    return FormationCatalog.Load(root, useIconIndex: false);
                });

                Assert.False(service.IsLoaded);

                const int threadCount = 16;
                var results = new FormationCatalog[threadCount];
                using var barrier = new Barrier(threadCount);
                var threads = new Thread[threadCount];

                for (var i = 0; i < threadCount; i++)
                {
                    var idx = i;
                    threads[i] = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        results[idx] = service.GetCatalog();
                    });
                    threads[i].Start();
                }

                foreach (var t in threads)
                    t.Join();

                Assert.Equal(1, loadCount);
                Assert.True(service.IsLoaded);
                var firstInstance = results[0];
                Assert.NotNull(firstInstance);
                for (var i = 1; i < threadCount; i++)
                    Assert.True(ReferenceEquals(firstInstance, results[i]), "All concurrent callers must receive the same cached catalog instance.");

                // Invalidate clears cache and raises event; next GetCatalog reloads once
                var invalidatedCount = 0;
                service.CatalogInvalidated += () => invalidatedCount++;
                service.Invalidate();

                Assert.Equal(1, invalidatedCount);
                Assert.False(service.IsLoaded);

                var reloaded = service.GetCatalog();
                Assert.Equal(2, loadCount);
                Assert.True(service.IsLoaded);
                Assert.False(ReferenceEquals(firstInstance, reloaded), "Reload after Invalidate must create a new catalog instance.");
            }
            finally
            {
                CleanupDir(dir);
            }
        });
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"haa-foundation-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}

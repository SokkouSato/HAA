using System.Diagnostics;
using System.Text.Json;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Primitives;
using Haa.Core.Runner;

namespace Haa.Core.Tests;

public static class ConfigTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        var doc = new InterfaceLoader().Load(Path.Combine(repoRoot, "assets"), "zh_cn");

        runner.AddAsync("Config.Store_AtomicBackupAndCorruptionFallback", async () =>
        {
            var dir = CreateTempDir();
            try
            {
                using (var store = new ConfigStore(dir, doc, TimeSpan.FromMilliseconds(40)))
                {
                    var p = store.Current.GetActiveProfile();
                    p.Connection.AdbPath = @"C:\emu\adb.exe";
                    p.Connection.Address = "127.0.0.1:16384";
                    store.SaveImmediate(); // first write -> creates haa.json

                    p.Connection.Address = "127.0.0.1:5555";
                    store.ScheduleSave();  // debounced second write -> creates haa.json.bak
                    await Task.Delay(120);
                }

                Assert.True(File.Exists(Path.Combine(dir, "config", "haa.json")));
                Assert.True(File.Exists(Path.Combine(dir, "config", "haa.json.bak")));

                // Verify second value saved
                using (var reloaded = new ConfigStore(dir, doc))
                {
                    Assert.False(reloaded.LoadedFromBackup);
                    Assert.Equal("127.0.0.1:5555", reloaded.Current.GetActiveProfile().Connection.Address);
                }

                // Corrupt primary haa.json -> must fall back cleanly to haa.json.bak
                File.WriteAllText(Path.Combine(dir, "config", "haa.json"), "{corrupt json!!");
                using (var recovered = new ConfigStore(dir, doc))
                {
                    Assert.True(recovered.LoadedFromBackup);
                    Assert.Equal("127.0.0.1:16384", recovered.Current.GetActiveProfile().Connection.Address);
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.Add("Config.LegacyMigrator_ImportsOldMfwAndUiSettings", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var cfgDir = Path.Combine(dir, "config");
                var legacyDir = Path.Combine(cfgDir, "configs");
                Directory.CreateDirectory(legacyDir);

                File.WriteAllText(Path.Combine(cfgDir, "ui-settings.json"), """
                    {"theme": "Dark", "language": "en_us", "autoInstallUpdates": false, "updateChannel": "beta"}
                    """);
                File.WriteAllText(Path.Combine(cfgDir, "multi_config.json"), """
                    {"current": "c_test123"}
                    """);
                File.WriteAllText(Path.Combine(legacyDir, "c_test123.json"), """
                    {
                      "adb": { "adb_path": "D:\\LDPlayer\\adb.exe", "address": "emulator-5554" },
                      "resource": "Official_JP",
                      "tasks": [
                        { "name": "启动游戏", "enabled": true },
                        { "name": "领取奖励", "enabled": true },
                        { "name": "地城作战", "enabled": false }
                      ]
                    }
                    """);

                using var store = new ConfigStore(dir, doc);
                Assert.True(store.MigratedFromLegacy);
                Assert.Equal("Dark", store.Current.Ui.Theme);
                Assert.Equal("en_us", store.Current.Ui.Language);
                Assert.False(store.Current.Update.AutoInstall);
                Assert.Equal("beta", store.Current.Update.Channel);

                var profile = store.Current.GetActiveProfile();
                Assert.Equal(@"D:\LDPlayer\adb.exe", profile.Connection.AdbPath);
                Assert.Equal("emulator-5554", profile.Connection.Address);
                Assert.Equal("Official_JP", profile.Resource);
                Assert.True(profile.Tasks.First(t => t.Name == "启动游戏").Enabled);
                Assert.True(profile.Tasks.First(t => t.Name == "领取奖励").Enabled);
                Assert.False(profile.Tasks.First(t => t.Name == "地城作战").Enabled);
                Assert.True(File.Exists(store.ConfigPath), "Migrated haa.json should be persisted immediately.");
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.AddAsync("Config.Store_WriteLockRetainsDirtyState_RateLimitsErrors_PreservesBackup_AndRecoversOnFlush", async () =>
        {
            var dir = CreateTempDir();
            try
            {
                var options = new ConfigStoreOptions
                {
                    DebounceDelay = TimeSpan.FromMilliseconds(25),
                    InitialRetryDelay = TimeSpan.FromMilliseconds(40),
                    MaxRetryDelay = TimeSpan.FromMilliseconds(100),
                    MaxRetryAttempts = 3,
                    ErrorNotificationInterval = TimeSpan.FromSeconds(5),
                    DisposeFlushTimeout = TimeSpan.FromSeconds(3)
                };

                var errorEvents = new List<ConfigSaveErrorEventArgs>();
                using var store = new ConfigStore(dir, doc, options);
                store.SaveFailed += e =>
                {
                    lock (errorEvents)
                        errorEvents.Add(e);
                };

                var p = store.Current.GetActiveProfile();
                p.Connection.Address = "127.0.0.1:1001";
                store.SaveImmediate(); // rev 1 -> creates haa.json

                p.Connection.Address = "127.0.0.1:1002";
                store.SaveImmediate(); // rev 2 -> rotates rev 1 into haa.json.bak

                Assert.Equal(2L, store.LatestRevision);
                Assert.Equal(2L, store.FlushedRevision);
                Assert.False(store.HasUnsavedChanges);
                Assert.True(File.Exists(store.BackupPath), "Backup file must exist before lock injection.");

                var originalBackupJson = File.ReadAllText(store.BackupPath);
                var originalBackupParsed = JsonSerializer.Deserialize<HaaConfig>(originalBackupJson, ConfigStore.SerializerOptions);
                Assert.NotNull(originalBackupParsed);
                Assert.Equal("127.0.0.1:1001", originalBackupParsed!.GetActiveProfile().Connection.Address);

                // Inject exclusive lock on haa.json -> triggers IOException during atomic replace
                using (var locker = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var sw = Stopwatch.StartNew();
                    p.Connection.Address = "127.0.0.1:1003-locked";
                    store.ScheduleSave(); // rev 3

                    Assert.Equal(3L, store.LatestRevision);
                    Assert.Equal(2L, store.FlushedRevision);
                    Assert.True(store.HasUnsavedChanges);

                    // Wait for all bounded retries (initial + 3 retries: 40ms + 80ms + 100ms = 220ms nominal) to exhaust
                    var flushedWhileLocked = await store.WaitForFlushAsync(TimeSpan.FromSeconds(5));
                    sw.Stop();

                    Assert.False(flushedWhileLocked, "Flush must fail while primary config file is exclusively locked.");
                    Assert.True(store.HasUnsavedChanges, "Dirty state must remain true after write failure.");
                    Assert.Equal(3L, store.LatestRevision);
                    Assert.Equal(2L, store.FlushedRevision, "FlushedRevision must not falsely advance on failed write.");
                    Assert.Equal(4, store.ConsecutiveSaveFailures, "Expected 1 initial attempt + 3 bounded retries.");
                    Assert.True(store.LastSaveError is IOException, $"Expected IOException, got {store.LastSaveError?.GetType().Name}.");
                    Assert.True(sw.ElapsedMilliseconds >= 180, $"Expected bounded backoff >= 180ms, measured {sw.ElapsedMilliseconds}ms.");

                    lock (errorEvents)
                    {
                        Assert.Equal(1, errorEvents.Count, "SaveFailed must be rate-limited within ErrorNotificationInterval.");
                        Assert.Equal(3L, errorEvents[0].TargetRevision);
                        Assert.Equal(1, errorEvents[0].Attempt);
                        Assert.Equal(3, errorEvents[0].MaxRetryAttempts);
                        Assert.Equal(TimeSpan.FromMilliseconds(40), errorEvents[0].NextRetryDelay);
                        Assert.False(errorEvents[0].RetriesExhausted);
                        Assert.True(errorEvents[0].Exception is IOException);
                    }

                    // Existing .bak must remain 100% intact, readable, and valid JSON
                    Assert.True(File.Exists(store.BackupPath));
                    var backupAfterLockJson = File.ReadAllText(store.BackupPath);
                    Assert.Equal(originalBackupJson, backupAfterLockJson, "Backup file content must not be modified on failed replace.");
                    var backupAfterLockParsed = JsonSerializer.Deserialize<HaaConfig>(backupAfterLockJson, ConfigStore.SerializerOptions);
                    Assert.NotNull(backupAfterLockParsed);
                    Assert.Equal("127.0.0.1:1001", backupAfterLockParsed!.GetActiveProfile().Connection.Address);

                    // Verify retries truly stopped (bounded)
                    await Task.Delay(150);
                    Assert.Equal(4, store.ConsecutiveSaveFailures, "Retry loop must stay parked after retry cap is reached.");
                    Assert.Equal(0, Directory.GetFiles(Path.GetDirectoryName(store.ConfigPath)!, "*.tmp").Length, "Failed attempts must clean up temporary files.");
                }

                // Lock released -> update again and flush cleanly
                p.Connection.Address = "127.0.0.1:1004-recovered";
                store.ScheduleSave(); // rev 4
                await store.FlushAsync();

                Assert.False(store.HasUnsavedChanges);
                Assert.Equal(4L, store.LatestRevision);
                Assert.Equal(4L, store.FlushedRevision);
                Assert.Equal(0, store.ConsecutiveSaveFailures);
                Assert.Null(store.LastSaveError);

                using (var reloaded = new ConfigStore(dir, doc))
                {
                    Assert.False(reloaded.LoadedFromBackup);
                    Assert.Equal("127.0.0.1:1004-recovered", reloaded.Current.GetActiveProfile().Connection.Address);
                }

                var updatedBackup = JsonSerializer.Deserialize<HaaConfig>(File.ReadAllText(store.BackupPath), ConfigStore.SerializerOptions);
                Assert.NotNull(updatedBackup);
                Assert.Equal("127.0.0.1:1002", updatedBackup!.GetActiveProfile().Connection.Address);
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.AddAsync("Config.Store_BoundedExponentialBackoff_MeasuresExactDelays_AndAutoRecoversOnLockRelease", async () =>
        {
            var dir = CreateTempDir();
            try
            {
                // Part A: Measure exact capped exponential backoff intervals (50ms -> 100ms -> 120ms cap)
                var options = new ConfigStoreOptions
                {
                    DebounceDelay = TimeSpan.FromMilliseconds(20),
                    InitialRetryDelay = TimeSpan.FromMilliseconds(50),
                    MaxRetryDelay = TimeSpan.FromMilliseconds(120),
                    MaxRetryAttempts = 3,
                    ErrorNotificationInterval = TimeSpan.Zero, // observe every attempt timestamp
                    DisposeFlushTimeout = TimeSpan.FromSeconds(3)
                };

                var attemptRecords = new List<(ConfigSaveErrorEventArgs Args, long Timestamp)>();
                using (var store = new ConfigStore(dir, doc, options))
                {
                    var p = store.Current.GetActiveProfile();
                    p.Connection.Address = "127.0.0.1:2001";
                    store.SaveImmediate();

                    store.SaveFailed += e =>
                    {
                        lock (attemptRecords)
                            attemptRecords.Add((e, Stopwatch.GetTimestamp()));
                    };

                    using (var locker = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        p.Connection.Address = "127.0.0.1:2002-backoff";
                        store.ScheduleSave();

                        var flushed = await store.WaitForFlushAsync(TimeSpan.FromSeconds(5));
                        Assert.False(flushed);

                        List<(ConfigSaveErrorEventArgs Args, long Timestamp)> snapshot;
                        lock (attemptRecords)
                            snapshot = [.. attemptRecords];

                        Assert.Equal(4, snapshot.Count, "Expected exactly 4 attempts (1 initial + 3 retries).");
                        Assert.Equal(1, snapshot[0].Args.Attempt);
                        Assert.Equal(TimeSpan.FromMilliseconds(50), snapshot[0].Args.NextRetryDelay);
                        Assert.False(snapshot[0].Args.RetriesExhausted);

                        Assert.Equal(2, snapshot[1].Args.Attempt);
                        Assert.Equal(TimeSpan.FromMilliseconds(100), snapshot[1].Args.NextRetryDelay);
                        Assert.False(snapshot[1].Args.RetriesExhausted);

                        Assert.Equal(3, snapshot[2].Args.Attempt);
                        Assert.Equal(TimeSpan.FromMilliseconds(120), snapshot[2].Args.NextRetryDelay);
                        Assert.False(snapshot[2].Args.RetriesExhausted);

                        Assert.Equal(4, snapshot[3].Args.Attempt);
                        Assert.Null(snapshot[3].Args.NextRetryDelay);
                        Assert.True(snapshot[3].Args.RetriesExhausted);

                        var delta12Ms = Stopwatch.GetElapsedTime(snapshot[0].Timestamp, snapshot[1].Timestamp).TotalMilliseconds;
                        var delta23Ms = Stopwatch.GetElapsedTime(snapshot[1].Timestamp, snapshot[2].Timestamp).TotalMilliseconds;
                        var delta34Ms = Stopwatch.GetElapsedTime(snapshot[2].Timestamp, snapshot[3].Timestamp).TotalMilliseconds;
                        var totalSpanMs = Stopwatch.GetElapsedTime(snapshot[0].Timestamp, snapshot[3].Timestamp).TotalMilliseconds;

                        Assert.True(delta12Ms >= 35, $"Retry 1 backoff expected ~50ms, measured {delta12Ms:F1}ms.");
                        Assert.True(delta23Ms >= 80, $"Retry 2 backoff expected ~100ms, measured {delta23Ms:F1}ms.");
                        Assert.True(delta34Ms >= 100, $"Retry 3 capped backoff expected ~120ms, measured {delta34Ms:F1}ms.");
                        Assert.True(totalSpanMs >= 230, $"Total backoff span expected ~270ms, measured {totalSpanMs:F1}ms.");

                        await Task.Delay(160);
                        lock (attemptRecords)
                            Assert.Equal(4, attemptRecords.Count, "No additional retry may fire after RetriesExhausted.");
                    }
                }

                // Part B: Release lock mid-backoff -> background retry automatically persists latest value
                var autoDir = CreateTempDir();
                try
                {
                    var autoOptions = new ConfigStoreOptions
                    {
                        DebounceDelay = TimeSpan.FromMilliseconds(20),
                        InitialRetryDelay = TimeSpan.FromMilliseconds(60),
                        MaxRetryDelay = TimeSpan.FromMilliseconds(150),
                        MaxRetryAttempts = 3,
                        ErrorNotificationInterval = TimeSpan.Zero,
                        DisposeFlushTimeout = TimeSpan.FromSeconds(3)
                    };

                    var firstFailureSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (var store = new ConfigStore(autoDir, doc, autoOptions))
                    {
                        var p = store.Current.GetActiveProfile();
                        p.Connection.Address = "127.0.0.1:2100";
                        store.SaveImmediate();

                        store.SaveFailed += _ => firstFailureSeen.TrySetResult(true);

                        var locker = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        try
                        {
                            p.Connection.Address = "127.0.0.1:2101-auto-recovered";
                            store.ScheduleSave();

                            await firstFailureSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));
                            Assert.True(store.HasUnsavedChanges);
                            Assert.True(store.FlushedRevision < store.LatestRevision);
                        }
                        finally
                        {
                            locker.Dispose();
                        }

                        var autoRecovered = await store.WaitForFlushAsync(TimeSpan.FromSeconds(5));
                        Assert.True(autoRecovered, "Background backoff retry must persist pending revision once lock is released.");
                        Assert.False(store.HasUnsavedChanges);
                        Assert.Equal(store.LatestRevision, store.FlushedRevision);
                        Assert.Equal(0, store.ConsecutiveSaveFailures);
                    }

                    using var reloaded = new ConfigStore(autoDir, doc);
                    Assert.Equal("127.0.0.1:2101-auto-recovered", reloaded.Current.GetActiveProfile().Connection.Address);
                }
                finally
                {
                    CleanupDir(autoDir);
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.Add("Config.Store_Dispose_DrainsPendingDebouncedRevisionToDisk", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var options = new ConfigStoreOptions
                {
                    DebounceDelay = TimeSpan.FromSeconds(10), // would never fire naturally before Dispose
                    DisposeFlushTimeout = TimeSpan.FromSeconds(3)
                };

                var store = new ConfigStore(dir, doc, options);
                var p = store.Current.GetActiveProfile();
                p.Connection.Address = "127.0.0.1:3001-on-dispose";
                store.ScheduleSave();

                Assert.True(store.HasUnsavedChanges);
                Assert.Equal(1L, store.LatestRevision);
                Assert.Equal(0L, store.FlushedRevision);

                var sw = Stopwatch.StartNew();
                store.Dispose();
                sw.Stop();

                Assert.False(store.HasUnsavedChanges, "Dispose must drain pending revision cleanly.");
                Assert.Equal(1L, store.FlushedRevision);
                Assert.Equal(store.LatestRevision, store.FlushedRevision);
                Assert.True(sw.ElapsedMilliseconds < 2000, $"Dispose drain should bypass debounce and finish quickly, measured {sw.ElapsedMilliseconds}ms.");

                using var reloaded = new ConfigStore(dir, doc);
                Assert.Equal("127.0.0.1:3001-on-dispose", reloaded.Current.GetActiveProfile().Connection.Address);
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.Add("Config.Store_DisposeWhileLocked_DoesNotDeadlockOrCorruptBackup", () =>
        {
            var dir = CreateTempDir();
            try
            {
                var options = new ConfigStoreOptions
                {
                    DebounceDelay = TimeSpan.FromSeconds(5),
                    InitialRetryDelay = TimeSpan.FromMilliseconds(50),
                    MaxRetryDelay = TimeSpan.FromMilliseconds(100),
                    MaxRetryAttempts = 3,
                    DisposeFlushTimeout = TimeSpan.FromSeconds(2)
                };

                var store = new ConfigStore(dir, doc, options);
                var p = store.Current.GetActiveProfile();
                p.Connection.Address = "127.0.0.1:4001-bak";
                store.SaveImmediate();

                p.Connection.Address = "127.0.0.1:4002-primary";
                store.SaveImmediate();

                var expectedBackup = File.ReadAllText(store.BackupPath);

                using (var locker = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    p.Connection.Address = "127.0.0.1:4003-locked-on-exit";
                    store.ScheduleSave();

                    var sw = Stopwatch.StartNew();
                    store.Dispose();
                    sw.Stop();

                    Assert.True(sw.ElapsedMilliseconds < 1500, $"Dispose while locked must not hang/deadlock, measured {sw.ElapsedMilliseconds}ms.");
                    Assert.True(store.HasUnsavedChanges, "Unsaved flag must stay true when exit flush fails.");
                    Assert.True(store.FlushedRevision < store.LatestRevision);

                    var backupAfterDispose = File.ReadAllText(store.BackupPath);
                    Assert.Equal(expectedBackup, backupAfterDispose);
                    var parsedBak = JsonSerializer.Deserialize<HaaConfig>(backupAfterDispose, ConfigStore.SerializerOptions);
                    Assert.NotNull(parsedBak);
                    Assert.Equal("127.0.0.1:4001-bak", parsedBak!.GetActiveProfile().Connection.Address);
                }

                using var reloaded = new ConfigStore(dir, doc);
                Assert.Equal("127.0.0.1:4002-primary", reloaded.Current.GetActiveProfile().Connection.Address);
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.Add("Config.Module13_LegacyHaaJsonMigration_EntryPriorityAndStrictlyIdempotent", () =>
        {
            const string legacyHaaJson = """
                {
                  "version": 1,
                  "activeProfileId": "default",
                  "profiles": [
                    {
                      "id": "default",
                      "name": "默认配置",
                      "resource": "Official_CN",
                      "tasks": [
                        {
                          "name": "启动游戏",
                          "entry": "Combat.Entry",
                          "enabled": true,
                          "options": {
                            "choose_stage_AP": { "value": "进入当前作战" },
                            "play_times": { "inputs": { "挑战次数": "3" } }
                          }
                        },
                        {
                          "name": "活动刷体力",
                          "entry": "Combat.Entry",
                          "enabled": false,
                          "options": {
                            "choose_stage_AP": { "value": "活动关卡" },
                            "play_times": { "inputs": { "挑战次数": "7" } }
                          }
                        },
                        {
                          "name": "领取奖励",
                          "entry": "",
                          "enabled": true
                        },
                        {
                          "name": "我的启动项",
                          "entry": "Startup.Entry",
                          "enabled": true
                        }
                      ]
                    }
                  ]
                }
                """;

            var dirA = CreateTempDir();
            var dirB = CreateTempDir();
            var mfwDir = CreateTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(dirA, "config"));
                Directory.CreateDirectory(Path.Combine(dirB, "config"));
                File.WriteAllText(Path.Combine(dirA, "config", "haa.json"), legacyHaaJson);
                File.WriteAllText(Path.Combine(dirB, "config", "haa.json"), legacyHaaJson);

                using var storeA = new ConfigStore(dirA, doc);
                using var storeB = new ConfigStore(dirB, doc);

                var tasksA = storeA.Current.GetActiveProfile().Tasks;
                var tasksB = storeB.Current.GetActiveProfile().Tasks;

                // 4 legacy tasks (including 2 Combat.Entry copies) + 2 missing interface tasks (Dungeon.Entry, CheckWeeklyMissions.Entry)
                Assert.Equal(6, tasksA.Count);
                Assert.Equal(6, tasksB.Count);

                // Entry match MUST take priority over conflicting legacy Name ("启动游戏" with Entry="Combat.Entry" binds Combat.Entry!)
                Assert.Equal("Combat.Entry", tasksA[0].TaskTypeId);
                Assert.Equal("Combat.Entry", tasksA[0].Entry);
                Assert.Equal("启动游戏", tasksA[0].DisplayName);
                Assert.True(tasksA[0].Enabled);
                Assert.Equal("3", tasksA[0].Options["play_times"].Inputs!["挑战次数"]);

                // Second duplicate Combat.Entry copy preserved with distinct InstanceId & distinct options
                Assert.Equal("Combat.Entry", tasksA[1].TaskTypeId);
                Assert.Equal("Combat.Entry", tasksA[1].Entry);
                Assert.Equal("活动刷体力", tasksA[1].DisplayName);
                Assert.False(tasksA[1].Enabled);
                Assert.Equal("7", tasksA[1].Options["play_times"].Inputs!["挑战次数"]);
                Assert.False(string.Equals(tasksA[0].InstanceId, tasksA[1].InstanceId, StringComparison.Ordinal), "Sibling copies must have distinct InstanceId.");

                // Fallback Name match when legacy Entry is empty
                Assert.Equal("Reward.Entry", tasksA[2].TaskTypeId);
                Assert.Equal("Reward.Entry", tasksA[2].Entry);
                Assert.Equal("领取奖励", tasksA[2].DisplayName);

                // Renamed Startup task preserved by Entry match
                Assert.Equal("Startup.Entry", tasksA[3].TaskTypeId);
                Assert.Equal("我的启动项", tasksA[3].DisplayName);

                // Every task has a non-empty unique InstanceId
                Assert.Equal(tasksA.Count, tasksA.Select(t => t.InstanceId).Distinct(StringComparer.Ordinal).Count());
                Assert.True(tasksA.All(t => !string.IsNullOrWhiteSpace(t.InstanceId)));

                // Strict idempotency: migrating same legacy haa.json in two independent runs yields byte-for-byte identical JSON
                var jsonA = JsonSerializer.Serialize(storeA.Current, ConfigStore.SerializerOptions);
                var jsonB = JsonSerializer.Serialize(storeB.Current, ConfigStore.SerializerOptions);
                Assert.Equal(jsonA, jsonB);

                // Re-running EnsureProfileTasksMatchInterface repeatedly on already-migrated profile is a strict no-op
                for (int pass = 0; pass < 3; pass++)
                    LegacyConfigMigrator.EnsureProfileTasksMatchInterface(storeA.Current.GetActiveProfile(), doc);
                var jsonAAfterRemigrate = JsonSerializer.Serialize(storeA.Current, ConfigStore.SerializerOptions);
                Assert.Equal(jsonA, jsonAAfterRemigrate);

                // Persisting and reloading from disk yields byte-for-byte identical JSON and omits legacy task "name"
                storeA.SaveImmediate();
                var persistedJson = File.ReadAllText(storeA.ConfigPath);
                Assert.Contains("\"instanceId\"", persistedJson);
                Assert.Contains("\"taskTypeId\"", persistedJson);
                Assert.Contains("\"displayName\"", persistedJson);
                using (var reloadedA = new ConfigStore(dirA, doc))
                {
                    var jsonReloaded = JsonSerializer.Serialize(reloadedA.Current, ConfigStore.SerializerOptions);
                    Assert.Equal(jsonA, jsonReloaded);
                }

                // Legacy MFW c_*.json repeated TryMigrate is also strictly idempotent and prioritizes Entry over Name
                var mfwCfgDir = Path.Combine(mfwDir, "config");
                var mfwLegacyDir = Path.Combine(mfwCfgDir, "configs");
                Directory.CreateDirectory(mfwLegacyDir);
                File.WriteAllText(Path.Combine(mfwCfgDir, "multi_config.json"), """{"current": "c_idem"}""");
                File.WriteAllText(Path.Combine(mfwLegacyDir, "c_idem.json"), """
                    {
                      "adb": { "adb_path": "C:\\adb.exe", "address": "127.0.0.1:5555" },
                      "tasks": [
                        { "name": "地城作战", "entry": "Combat.Entry", "enabled": true },
                        { "name": "二号刷本", "entry": "Combat.Entry", "enabled": false }
                      ]
                    }
                    """);

                var mig1 = LegacyConfigMigrator.TryMigrate(mfwDir, doc);
                var mig2 = LegacyConfigMigrator.TryMigrate(mfwDir, doc);
                Assert.NotNull(mig1);
                Assert.NotNull(mig2);
                Assert.Equal("Combat.Entry", mig1!.GetActiveProfile().Tasks[0].TaskTypeId);
                Assert.Equal("地城作战", mig1.GetActiveProfile().Tasks[0].DisplayName);
                Assert.Equal("Combat.Entry", mig1.GetActiveProfile().Tasks[1].TaskTypeId);
                Assert.Equal("二号刷本", mig1.GetActiveProfile().Tasks[1].DisplayName);
                Assert.False(mig1.GetActiveProfile().Tasks[1].Enabled);
                Assert.Equal(
                    JsonSerializer.Serialize(mig1, ConfigStore.SerializerOptions),
                    JsonSerializer.Serialize(mig2, ConfigStore.SerializerOptions));

                Console.WriteLine($"    [Metric 1.3/Core-Migration] migratedTasks={tasksA.Count} uniqueIds={tasksA.Select(t => t.InstanceId).Distinct().Count()} entryPriority=true byteIdenticalIdempotent=true");
            }
            finally
            {
                CleanupDir(dirA);
                CleanupDir(dirB);
                CleanupDir(mfwDir);
            }
        });

        runner.Add("Config.Module13_TaskInstances_RenameDuplicateDisableReorderAndOptionsRoundTrip", () =>
        {
            var dir = CreateTempDir();
            try
            {
                List<string> expectedOrderIds;
                string copy1Id;
                string copy2Id;

                using (var store = new ConfigStore(dir, doc))
                {
                    var profile = store.Current.GetActiveProfile();
                    var combat1 = profile.Tasks.First(t => t.TaskTypeId == "Combat.Entry");
                    combat1.DisplayName = "主线体力";
                    combat1.Options["choose_stage_AP"] = new OptionValue { Value = "进入当前作战" };
                    combat1.Options["play_times"] = new OptionValue { Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["挑战次数"] = "4" } };

                    var combat2 = new TaskEntryConfig
                    {
                        InstanceId = TaskEntryConfig.CreateInstanceId(),
                        TaskTypeId = "Combat.Entry",
                        Entry = "Combat.Entry",
                        DisplayName = "活动体力",
                        Enabled = false,
                        Options = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                        {
                            ["choose_stage_AP"] = new OptionValue { Value = "活动关卡" },
                            ["play_times"] = new OptionValue { Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["挑战次数"] = "9" } }
                        }
                    };
                    profile.Tasks.Insert(0, combat2); // Reorder: place duplicate at index 0

                    copy1Id = combat1.InstanceId;
                    copy2Id = combat2.InstanceId;
                    Assert.False(string.Equals(copy1Id, copy2Id, StringComparison.Ordinal));
                    expectedOrderIds = profile.Tasks.Select(t => t.InstanceId).ToList();

                    store.SaveImmediate();
                }

                using (var reloaded = new ConfigStore(dir, doc))
                {
                    var tasks = reloaded.Current.GetActiveProfile().Tasks;
                    Assert.Equal(expectedOrderIds.Count, tasks.Count);
                    for (int i = 0; i < expectedOrderIds.Count; i++)
                        Assert.Equal(expectedOrderIds[i], tasks[i].InstanceId);

                    var rCopy2 = tasks.First(t => t.InstanceId == copy2Id);
                    var rCopy1 = tasks.First(t => t.InstanceId == copy1Id);
                    Assert.Equal(0, tasks.IndexOf(rCopy2));
                    Assert.Equal("Combat.Entry", rCopy2.TaskTypeId);
                    Assert.Equal("活动体力", rCopy2.DisplayName);
                    Assert.False(rCopy2.Enabled);
                    Assert.Equal("活动关卡", rCopy2.Options["choose_stage_AP"].Value);
                    Assert.Equal("9", rCopy2.Options["play_times"].Inputs!["挑战次数"]);

                    Assert.Equal("Combat.Entry", rCopy1.TaskTypeId);
                    Assert.Equal("主线体力", rCopy1.DisplayName);
                    Assert.True(rCopy1.Enabled);
                    Assert.Equal("进入当前作战", rCopy1.Options["choose_stage_AP"].Value);
                    Assert.Equal("4", rCopy1.Options["play_times"].Inputs!["挑战次数"]);
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.AddAsync("Config.P0_2_MissingTemplatePreservesTaskAcrossTwoSavesAndBackups_BlocksExecution_AndRestoresCleanly", async () =>
        {
            var dir = CreateTempDir();
            try
            {
                const string customStartupId = "custom-startup-instance-001";
                const string customStartupName = "我的自定义启动项";
                List<string> expectedOrderIds;
                int expectedStartupIndex;

                // Step 1: Load real InterfaceDocument, rename/disable/reorder Startup.Entry with custom InstanceId & options, SaveNow()
                using (var store = new ConfigStore(dir, doc))
                {
                    var profile = store.Current.GetActiveProfile();
                    var startup = profile.Tasks.First(t => t.TaskTypeId == "Startup.Entry");
                    startup.InstanceId = customStartupId;
                    startup.DisplayName = customStartupName;
                    startup.Enabled = false;
                    startup.Options["custom_mode"] = new OptionValue { Value = "preserve-me" };
                    startup.Options["custom_input"] = new OptionValue
                    {
                        Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["note"] = "keep-42" }
                    };

                    // Move to a non-default position so exact order preservation is verified
                    profile.Tasks.Remove(startup);
                    expectedStartupIndex = Math.Min(2, profile.Tasks.Count);
                    profile.Tasks.Insert(expectedStartupIndex, startup);

                    expectedOrderIds = profile.Tasks.Select(t => t.InstanceId).ToList();
                    Assert.False(startup.IsTemplateMissing);
                    store.SaveNow();
                }

                // Step 2: Remove Startup.Entry from an in-memory copy of InterfaceDocument and reload ConfigStore
                var docWithoutStartup = doc with
                {
                    Tasks = doc.Tasks
                        .Where(t => !string.Equals(t.Entry, "Startup.Entry", StringComparison.Ordinal))
                        .ToList()
                };

                using (var storeMissing = new ConfigStore(dir, docWithoutStartup))
                {
                    var profileMissing = storeMissing.Current.GetActiveProfile();
                    Assert.Equal(expectedOrderIds.Count, profileMissing.Tasks.Count);
                    for (int i = 0; i < expectedOrderIds.Count; i++)
                        Assert.Equal(expectedOrderIds[i], profileMissing.Tasks[i].InstanceId);

                    var missingStartup = profileMissing.Tasks[expectedStartupIndex];
                    Assert.Equal(customStartupId, missingStartup.InstanceId);
                    Assert.Equal("Startup.Entry", missingStartup.TaskTypeId);
                    Assert.Equal("Startup.Entry", missingStartup.Entry);
                    Assert.Equal(customStartupName, missingStartup.DisplayName);
                    Assert.False(missingStartup.Enabled, "Missing template must NEVER overwrite user's persisted Enabled flag.");
                    Assert.Equal("preserve-me", missingStartup.Options["custom_mode"].Value);
                    Assert.Equal("keep-42", missingStartup.Options["custom_input"].Inputs!["note"]);
                    Assert.True(missingStartup.IsTemplateMissing, "Runtime IsTemplateMissing must be true when template is absent.");
                    Assert.True(profileMissing.Tasks.Where(t => t.InstanceId != customStartupId).All(t => !t.IsTemplateMissing));

                    // Step 3: Save once, then mutate an unrelated UI pref and save a SECOND time -> BOTH haa.json AND haa.json.bak retain task!
                    storeMissing.SaveNow();
                    storeMissing.Current.Ui.Theme = "Dark";
                    storeMissing.Current.Ui.CompactLogs = false;
                    storeMissing.SaveNow();

                    Assert.True(File.Exists(storeMissing.ConfigPath));
                    Assert.True(File.Exists(storeMissing.BackupPath));

                    var primaryJson = File.ReadAllText(storeMissing.ConfigPath);
                    var backupJson = File.ReadAllText(storeMissing.BackupPath);
                    Assert.False(primaryJson.Contains("isTemplateMissing", StringComparison.OrdinalIgnoreCase), "Runtime-only IsTemplateMissing must never serialize to haa.json.");
                    Assert.False(backupJson.Contains("isTemplateMissing", StringComparison.OrdinalIgnoreCase), "Runtime-only IsTemplateMissing must never serialize to haa.json.bak.");

                    var parsedPrimary = JsonSerializer.Deserialize<HaaConfig>(primaryJson, ConfigStore.SerializerOptions);
                    var parsedBackup = JsonSerializer.Deserialize<HaaConfig>(backupJson, ConfigStore.SerializerOptions);
                    Assert.NotNull(parsedPrimary);
                    Assert.NotNull(parsedBackup);
                    Assert.Equal("Dark", parsedPrimary!.Ui.Theme);
                    Assert.Equal("Light", parsedBackup!.Ui.Theme);

                    foreach (var persistedCfg in new[] { parsedPrimary, parsedBackup })
                    {
                        var persistedTasks = persistedCfg.GetActiveProfile().Tasks;
                        Assert.Equal(expectedOrderIds.Count, persistedTasks.Count);
                        for (int i = 0; i < expectedOrderIds.Count; i++)
                            Assert.Equal(expectedOrderIds[i], persistedTasks[i].InstanceId);

                        var persistedStartup = persistedTasks[expectedStartupIndex];
                        Assert.Equal(customStartupId, persistedStartup.InstanceId);
                        Assert.Equal("Startup.Entry", persistedStartup.TaskTypeId);
                        Assert.Equal("Startup.Entry", persistedStartup.Entry);
                        Assert.Equal(customStartupName, persistedStartup.DisplayName);
                        Assert.False(persistedStartup.Enabled);
                        Assert.Equal("preserve-me", persistedStartup.Options["custom_mode"].Value);
                        Assert.Equal("keep-42", persistedStartup.Options["custom_input"].Inputs!["note"]);
                    }
                }

                // Step 4: Run TaskRunner with missing-template task enabled -> 0 RunTaskAsync calls for it & warning log emitted
                // 4A: Solo missing-template task enabled -> skips cleanly without running anything
                {
                    var sessionSolo = new FakeRunnerSession();
                    var logsSolo = new List<HaaLogEntry>();
                    var taskRunnerSolo = new TaskRunner(
                        repoRoot,
                        new FakeRunnerRuntimeFactory(sessionSolo),
                        new EmulatorDiscovery(new FakeEmptyEmulatorEnv()),
                        new FakeRunnerAgentLauncher(),
                        new FakeRunnerPostActionSystem());
                    taskRunnerSolo.LogEmitted += logsSolo.Add;

                    var soloProfile = HaaProfile.CreateDefault();
                    soloProfile.Connection.AdbPath = @"C:\adb.exe";
                    soloProfile.Connection.Address = "emulator-5554";
                    var missingEnabledTask = new TaskEntryConfig
                    {
                        InstanceId = customStartupId,
                        TaskTypeId = "Startup.Entry",
                        Entry = "Startup.Entry",
                        DisplayName = customStartupName,
                        Enabled = true,
                        IsTemplateMissing = true
                    };
                    soloProfile.Tasks.Add(missingEnabledTask);

                    var soloOutcome = await taskRunnerSolo.RunAsync(soloProfile, docWithoutStartup);
                    Assert.False(soloOutcome.Succeeded);
                    Assert.True(soloOutcome.PreflightFailed);
                    Assert.Equal(0, sessionSolo.ExecutedTasks.Count);
                    Assert.Equal(TaskRunState.Skipped, soloOutcome.TaskStates[customStartupId]);
                    Assert.True(missingEnabledTask.Enabled, "TaskRunner must never overwrite persisted Enabled flag.");
                    Assert.True(
                        logsSolo.Any(l =>
                            l.Level == LogLevel.Warning &&
                            l.Message.Contains(customStartupName, StringComparison.Ordinal) &&
                            l.Message.Contains("Startup.Entry", StringComparison.Ordinal) &&
                            l.Message.Contains("任务模板缺失，已跳过执行并保留配置", StringComparison.Ordinal)),
                        "Expected warning log naming DisplayName, Entry, and missing-template skip notice.");
                }

                // 4B: Missing-template task enabled alongside valid Reward.Entry -> skips missing task (0 calls), executes Reward.Entry
                {
                    var sessionMixed = new FakeRunnerSession();
                    var logsMixed = new List<HaaLogEntry>();
                    var taskRunnerMixed = new TaskRunner(
                        repoRoot,
                        new FakeRunnerRuntimeFactory(sessionMixed),
                        new EmulatorDiscovery(new FakeEmptyEmulatorEnv()),
                        new FakeRunnerAgentLauncher(),
                        new FakeRunnerPostActionSystem());
                    taskRunnerMixed.LogEmitted += logsMixed.Add;

                    var mixedProfile = HaaProfile.CreateDefault();
                    mixedProfile.Connection.AdbPath = @"C:\adb.exe";
                    mixedProfile.Connection.Address = "emulator-5554";
                    mixedProfile.Tasks.Add(new TaskEntryConfig
                    {
                        InstanceId = customStartupId,
                        TaskTypeId = "Startup.Entry",
                        Entry = "Startup.Entry",
                        DisplayName = customStartupName,
                        Enabled = true,
                        IsTemplateMissing = true
                    });
                    mixedProfile.Tasks.Add(new TaskEntryConfig
                    {
                        InstanceId = "valid-reward-id",
                        TaskTypeId = "Reward.Entry",
                        Entry = "Reward.Entry",
                        DisplayName = "领取奖励",
                        Enabled = true,
                        IsTemplateMissing = false
                    });

                    var mixedOutcome = await taskRunnerMixed.RunAsync(mixedProfile, docWithoutStartup);
                    Assert.True(mixedOutcome.Succeeded, mixedOutcome.Summary);
                    Assert.Equal(1, sessionMixed.ExecutedTasks.Count);
                    Assert.Equal("Reward.Entry", sessionMixed.ExecutedTasks[0].Entry);
                    Assert.Equal(0, sessionMixed.ExecutedTasks.Count(e => e.Entry == "Startup.Entry"));
                    Assert.Equal(TaskRunState.Skipped, mixedOutcome.TaskStates[customStartupId]);
                    Assert.Equal(TaskRunState.Succeeded, mixedOutcome.TaskStates["valid-reward-id"]);
                    Assert.True(
                        logsMixed.Any(l =>
                            l.Level == LogLevel.Warning &&
                            l.Message.Contains(customStartupName, StringComparison.Ordinal) &&
                            l.Message.Contains("Startup.Entry", StringComparison.Ordinal) &&
                            l.Message.Contains("任务模板缺失，已跳过执行并保留配置", StringComparison.Ordinal)));
                }

                // Step 5: Restore original InterfaceDocument and reload ConfigStore -> 100% restored, IsTemplateMissing == false, zero duplicates!
                using (var storeRestored = new ConfigStore(dir, doc))
                {
                    var restoredTasks = storeRestored.Current.GetActiveProfile().Tasks;
                    Assert.Equal(expectedOrderIds.Count, restoredTasks.Count);
                    for (int i = 0; i < expectedOrderIds.Count; i++)
                        Assert.Equal(expectedOrderIds[i], restoredTasks[i].InstanceId);

                    Assert.Equal(1, restoredTasks.Count(t => string.Equals(t.TaskTypeId, "Startup.Entry", StringComparison.Ordinal)));
                    var restoredStartup = restoredTasks[expectedStartupIndex];
                    Assert.Equal(customStartupId, restoredStartup.InstanceId);
                    Assert.Equal("Startup.Entry", restoredStartup.TaskTypeId);
                    Assert.Equal("Startup.Entry", restoredStartup.Entry);
                    Assert.Equal(customStartupName, restoredStartup.DisplayName);
                    Assert.False(restoredStartup.Enabled);
                    Assert.Equal("preserve-me", restoredStartup.Options["custom_mode"].Value);
                    Assert.Equal("keep-42", restoredStartup.Options["custom_input"].Inputs!["note"]);
                    Assert.False(restoredStartup.IsTemplateMissing);
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        });

        runner.Add("Config.P0_2_ExplicitEntryRenameMap_MigratesCleanlyPreservesInstanceAndStaysIdempotent", () =>
        {
            const string legacyInstanceId = "legacy-combat-instance-777";
            var profile = HaaProfile.CreateDefault();
            profile.Tasks =
            [
                new TaskEntryConfig
                {
                    InstanceId = "id-startup-0",
                    TaskTypeId = "Startup.Entry",
                    Entry = "Startup.Entry",
                    DisplayName = "启动游戏",
                    Enabled = true
                },
                new TaskEntryConfig
                {
                    InstanceId = legacyInstanceId,
                    TaskTypeId = "Legacy.OldEntry",
                    Entry = "Legacy.OldEntry",
                    DisplayName = "我的旧版作战",
                    Enabled = false,
                    Options = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        ["choose_stage_AP"] = new OptionValue { Value = "活动关卡" },
                        ["play_times"] = new OptionValue
                        {
                            Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["挑战次数"] = "5" }
                        }
                    }
                },
                new TaskEntryConfig
                {
                    InstanceId = "id-unmapped-collision",
                    TaskTypeId = "Legacy.UnmappedEntry",
                    Entry = "Legacy.UnmappedEntry",
                    // Intentionally matches Dungeon.Entry's Name to prove explicit unknown Entry is NOT hijacked by DisplayName
                    DisplayName = "地城作战",
                    Enabled = false
                }
            ];

            var renameMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Legacy.OldEntry"] = "Combat.Entry"
            };

            LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profile, doc, renameMap);

            // Index 1 migrated cleanly to Combat.Entry while preserving InstanceId, DisplayName, Enabled, Options, and order
            var migratedCombat = profile.Tasks[1];
            Assert.Equal(legacyInstanceId, migratedCombat.InstanceId);
            Assert.Equal("Combat.Entry", migratedCombat.TaskTypeId);
            Assert.Equal("Combat.Entry", migratedCombat.Entry);
            Assert.Equal("我的旧版作战", migratedCombat.DisplayName);
            Assert.False(migratedCombat.Enabled);
            Assert.False(migratedCombat.IsTemplateMissing);
            Assert.Equal("活动关卡", migratedCombat.Options["choose_stage_AP"].Value);
            Assert.Equal("5", migratedCombat.Options["play_times"].Inputs!["挑战次数"]);
            Assert.Equal(1, profile.Tasks.Count(t => string.Equals(t.TaskTypeId, "Combat.Entry", StringComparison.Ordinal)));

            // Unmapped entry stays preserved in place at index 2 with IsTemplateMissing == true (NOT re-bound to Dungeon.Entry)
            var unmapped = profile.Tasks[2];
            Assert.Equal("id-unmapped-collision", unmapped.InstanceId);
            Assert.Equal("Legacy.UnmappedEntry", unmapped.TaskTypeId);
            Assert.Equal("Legacy.UnmappedEntry", unmapped.Entry);
            Assert.Equal("地城作战", unmapped.DisplayName);
            Assert.False(unmapped.Enabled);
            Assert.True(unmapped.IsTemplateMissing);

            // Idempotency: repeated passes with or without renameMap produce byte-for-byte identical JSON
            var baselineJson = JsonSerializer.Serialize(profile, ConfigStore.SerializerOptions);
            for (int pass = 0; pass < 3; pass++)
            {
                LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profile, doc, pass % 2 == 0 ? renameMap : null);
                Assert.Equal(baselineJson, JsonSerializer.Serialize(profile, ConfigStore.SerializerOptions));
            }
        });

        runner.AddAsync("Config.P1_4_ImmutableSnapshot_ConcurrentMutationsStress_ZeroExceptionsNoCorruptJsonAndLatestRevisionPersisted", async () =>
        {
            // Part A: Verify WriterLoopAsync writes the immutable snapshot captured on the owner thread
            // at ScheduleSave() time, NOT subsequent unscheduled mutations to mutable Current.
            var snapDir = CreateTempDir();
            try
            {
                var snapOptions = new ConfigStoreOptions
                {
                    DebounceDelay = TimeSpan.FromMilliseconds(120),
                    DisposeFlushTimeout = TimeSpan.FromSeconds(3)
                };

                using var store = new ConfigStore(snapDir, doc, snapOptions);
                var profile = store.Current.GetActiveProfile();
                profile.Connection.Address = "127.0.0.1:snap-baseline";
                store.SaveImmediate(); // rev 1

                profile.Connection.Address = "127.0.0.1:snap-scheduled";
                store.ScheduleSave(); // rev 2: immutable UTF-8 JSON bytes captured right here

                // Mutate Current immediately BEFORE debounce elapses, WITHOUT calling ScheduleSave()
                profile.Connection.Address = "127.0.0.1:unscheduled-mutation";
                profile.Tasks[0].Options["unscheduled_key"] = new OptionValue { Value = "must-not-appear" };
                profile.Tasks.Add(new TaskEntryConfig
                {
                    InstanceId = "unscheduled-task-id",
                    TaskTypeId = "Combat.Entry",
                    Entry = "Combat.Entry",
                    DisplayName = "Unscheduled Copy",
                    Enabled = false
                });

                var flushed = await store.WaitForFlushAsync(TimeSpan.FromSeconds(3));
                Assert.True(flushed);
                Assert.Equal(2L, store.LatestRevision);
                Assert.Equal(2L, store.FlushedRevision);

                var diskJson = File.ReadAllText(store.ConfigPath);
                var diskConfig = JsonSerializer.Deserialize<HaaConfig>(diskJson, ConfigStore.SerializerOptions);
                Assert.NotNull(diskConfig);
                var diskProfile = diskConfig!.GetActiveProfile();
                Assert.Equal("127.0.0.1:snap-scheduled", diskProfile.Connection.Address);
                Assert.False(diskProfile.Tasks[0].Options.ContainsKey("unscheduled_key"));
                Assert.False(diskProfile.Tasks.Any(t => t.InstanceId == "unscheduled-task-id"));
            }
            finally
            {
                CleanupDir(snapDir);
            }

            // Part B: 250 rapid mutations to Profiles[0].Tasks and Options while WriterLoopAsync writes continuously
            // + concurrent disk reader asserting 0 corrupt JSON files.
            var stressDir = CreateTempDir();
            try
            {
                const int totalMutations = 250;
                var stressOptions = new ConfigStoreOptions
                {
                    DebounceDelay = TimeSpan.Zero,
                    InitialRetryDelay = TimeSpan.FromMilliseconds(20),
                    MaxRetryDelay = TimeSpan.FromMilliseconds(80),
                    MaxRetryAttempts = 3,
                    ErrorNotificationInterval = TimeSpan.Zero,
                    DisposeFlushTimeout = TimeSpan.FromSeconds(5)
                };

                var failures = new List<ConfigSaveErrorEventArgs>();
                int savedCount = 0;
                int readerCount = 0;
                var readerErrors = new List<string>();
                using var readerCts = new CancellationTokenSource();

                long expectedLatestRevision;
                int expectedTaskCount;
                string expectedFinalAddress;
                string expectedFinalDisplayName;
                string expectedFinalOptionVal;
                string expectedFinalInputVal;

                using (var store = new ConfigStore(stressDir, doc, stressOptions))
                {
                    store.SaveFailed += e =>
                    {
                        lock (failures)
                            failures.Add(e);
                    };
                    store.Saved += _ => Interlocked.Increment(ref savedCount);

                    var profile = store.Current.GetActiveProfile();
                    profile.Connection.Address = "127.0.0.1:stress-init";
                    store.SaveImmediate(); // rev 1

                    var readerTask = Task.Run(() =>
                    {
                        while (!readerCts.IsCancellationRequested)
                        {
                            try
                            {
                                using var fs = new FileStream(
                                    store.ConfigPath,
                                    FileMode.Open,
                                    FileAccess.Read,
                                    FileShare.ReadWrite | FileShare.Delete);
                                using var sr = new StreamReader(fs);
                                var content = sr.ReadToEnd();
                                if (string.IsNullOrWhiteSpace(content))
                                {
                                    lock (readerErrors)
                                        readerErrors.Add("Observed empty config file during concurrent read.");
                                }
                                else
                                {
                                    var parsed = JsonSerializer.Deserialize<HaaConfig>(content, ConfigStore.SerializerOptions);
                                    if (parsed is null)
                                    {
                                        lock (readerErrors)
                                            readerErrors.Add("Deserialized null HaaConfig during concurrent read.");
                                    }
                                    Interlocked.Increment(ref readerCount);
                                }
                            }
                            catch (IOException)
                            {
                                // Transient sharing violation during atomic replace is expected on Windows.
                            }
                            catch (UnauthorizedAccessException)
                            {
                                // Transient access conflict during atomic replace.
                            }
                            catch (Exception ex)
                            {
                                lock (readerErrors)
                                    readerErrors.Add($"{ex.GetType().Name}: {ex.Message}");
                            }

                            Thread.Sleep(1);
                        }
                    });

                    var addedIds = new List<string>();
                    for (int i = 1; i <= totalMutations; i++)
                    {
                        profile.Connection.Address = $"127.0.0.1:stress-{i}";
                        var targetTask = profile.Tasks[0];
                        targetTask.DisplayName = $"StressTask-{i}";
                        targetTask.Enabled = (i % 2 == 0);
                        targetTask.Options[$"opt_{i % 10}"] = new OptionValue
                        {
                            Value = $"val-{i}",
                            Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["step"] = i.ToString()
                            }
                        };

                        if (i % 5 == 0)
                        {
                            var id = $"stress-extra-{i}";
                            profile.Tasks.Add(new TaskEntryConfig
                            {
                                InstanceId = id,
                                TaskTypeId = "Combat.Entry",
                                Entry = "Combat.Entry",
                                DisplayName = $"Extra-{i}",
                                Enabled = i % 10 == 0
                            });
                            addedIds.Add(id);
                        }
                        else if (i % 7 == 0 && addedIds.Count > 0)
                        {
                            var removeId = addedIds[0];
                            addedIds.RemoveAt(0);
                            profile.Tasks.RemoveAll(t => t.InstanceId == removeId);
                        }

                        if (profile.Tasks.Count > 1 && i % 11 == 0)
                        {
                            var last = profile.Tasks[^1];
                            profile.Tasks.RemoveAt(profile.Tasks.Count - 1);
                            profile.Tasks.Insert(1, last);
                        }

                        store.Current.Ui.BackgroundOpacity = 0.2 + (i % 8) * 0.1;
                        store.ScheduleSave();
                    }

                    expectedLatestRevision = store.LatestRevision;
                    expectedTaskCount = profile.Tasks.Count;
                    expectedFinalAddress = $"127.0.0.1:stress-{totalMutations}";
                    expectedFinalDisplayName = $"StressTask-{totalMutations}";
                    expectedFinalOptionVal = $"val-{totalMutations}";
                    expectedFinalInputVal = totalMutations.ToString();

                    var flushed = await store.WaitForFlushAsync(TimeSpan.FromSeconds(10));
                    readerCts.Cancel();
                    await readerTask;

                    Assert.True(flushed, "Stress mutations must flush cleanly to disk.");
                    Assert.Equal(expectedLatestRevision, store.FlushedRevision);
                    Assert.Equal(totalMutations + 1L, store.LatestRevision);
                    Assert.False(store.HasUnsavedChanges);
                    Assert.Equal(0, store.ConsecutiveSaveFailures);
                    Assert.Null(store.LastSaveError);
                    Assert.True(savedCount >= 1, "Background WriterLoopAsync should have executed writes during stress loop.");

                    lock (failures)
                    {
                        var nonIoFailures = failures.Where(f => f.Exception is not IOException).ToList();
                        Assert.Equal(0, nonIoFailures.Count, $"Expected 0 non-IO SaveFailed events (e.g. collection-modified races), got {nonIoFailures.Count}: {nonIoFailures.FirstOrDefault()?.Exception}");
                    }

                    lock (readerErrors)
                        Assert.Equal(0, readerErrors.Count, $"Observed corrupt reads: {string.Join(" | ", readerErrors.Take(3))}");
                }

                // Final disk file must parse cleanly and match latest revision
                var finalJson = File.ReadAllText(Path.Combine(stressDir, "config", "haa.json"));
                var finalConfig = JsonSerializer.Deserialize<HaaConfig>(finalJson, ConfigStore.SerializerOptions);
                Assert.NotNull(finalConfig);
                var finalProfile = finalConfig!.GetActiveProfile();
                Assert.Equal(expectedTaskCount, finalProfile.Tasks.Count);
                Assert.Equal(expectedFinalAddress, finalProfile.Connection.Address);
                var finalTask0 = finalProfile.Tasks[0];
                Assert.Equal(expectedFinalDisplayName, finalTask0.DisplayName);
                Assert.Equal(expectedFinalOptionVal, finalTask0.Options[$"opt_{totalMutations % 10}"].Value);
                Assert.Equal(expectedFinalInputVal, finalTask0.Options[$"opt_{totalMutations % 10}"].Inputs!["step"]);

                using var reloaded = new ConfigStore(stressDir, doc);
                Assert.False(reloaded.LoadedFromBackup);
                Assert.Equal(expectedFinalAddress, reloaded.Current.GetActiveProfile().Connection.Address);

                Console.WriteLine($"    [Metric P1-4/ConfigSnap] mutations={totalMutations} savedWrites={savedCount} concurrentReads={readerCount} transientIoRetries={failures.Count} nonIoFailures=0 corruptReads=0 finalRev={expectedLatestRevision}");
            }
            finally
            {
                CleanupDir(stressDir);
            }
        });
    }

    private sealed class FakeRunnerSession : IMaaSession
    {
        public string FrameworkVersion => "6.0.0-fake";
        public bool IsConnected { get; private set; }
        public bool IsAgentConnected { get; private set; }
        public string RunId { get; set; } = "";
        public List<(string Entry, string OverrideJson)> ExecutedTasks { get; } = [];
        public event Action<MaaEventMessage>? TaskerEvent;

        public void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw) { }
        public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default)
            => Task.FromResult(bundlePaths.Count > 0);
        public Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.FromResult(true);
        }
        public string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000) => "54321";
        public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            IsAgentConnected = true;
            return Task.FromResult(true);
        }
        public void DisconnectAgent() => IsAgentConnected = false;
        public Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default)
        {
            ExecutedTasks.Add((entry, pipelineOverrideJson));
            TaskerEvent?.Invoke(new MaaEventMessage("Tasker.Task.Starting", "{}"));
            return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
        }
        public void PostStop() { }
        public Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<MaaImageFrame?>(null);
        public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320) => null;
        public (int Width, int Height)? GetResolution() => (1280, 720);
        public void Dispose() { }
    }

    private sealed class FakeRunnerRuntimeFactory(FakeRunnerSession session) : IMaaRuntimeFactory
    {
        public IMaaSession CreateSession() => session;
    }

    private sealed class FakeRunnerAgentLauncher : IAgentProcessLauncher
    {
        private sealed class FakeHandle : IAgentProcessHandle
        {
            public bool HasExited => true;
            public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(true);
            public void KillTree() { }
            public void Dispose() { }
        }

        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine)
            => new FakeHandle();
    }

    private sealed class FakeRunnerPostActionSystem : IPostActionSystem
    {
        public Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default) => Task.CompletedTask;
        public Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default) => Task.CompletedTask;
        public Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CloseSoftwareAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ShutdownSystemAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeEmptyEmulatorEnv : IEmulatorEnvironment
    {
        public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() => [];
        public string? ReadRegistryString(bool localMachine, string subKey, string valueName) => null;
        public bool FileExists(string path) => false;
        public bool DirectoryExists(string path) => false;
        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => [];
        public Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
            => Task.FromResult(new CommandResult(1, "", ""));
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"haa-cfg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}

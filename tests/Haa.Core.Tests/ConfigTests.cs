using Haa.Core.Config;
using Haa.Core.Interface;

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

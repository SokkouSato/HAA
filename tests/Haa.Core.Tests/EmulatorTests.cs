using Haa.Core.Config;
using Haa.Core.Emulator;

namespace Haa.Core.Tests;

public static class EmulatorTests
{
    private sealed class FakeEmulatorEnvironment : IEmulatorEnvironment
    {
        public List<RunningProcessInfo> Processes { get; } = [];
        public Dictionary<string, string> Registry { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> DirFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, IReadOnlyList<string>, CommandResult>? CommandHandler { get; set; }
        public List<string> InvokedCommands { get; } = [];

        public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() => Processes;

        public string? ReadRegistryString(bool localMachine, string subKey, string valueName)
        {
            var key = $"{(localMachine ? "HKLM" : "HKCU")}\\{subKey}\\{valueName}";
            return Registry.TryGetValue(key, out var v) ? v : null;
        }

        public bool FileExists(string path) => Files.Contains(Path.GetFullPath(path));
        public bool DirectoryExists(string path) => DirFiles.ContainsKey(Path.GetFullPath(path)) || Files.Any(f => f.StartsWith(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
            => DirFiles.TryGetValue(Path.GetFullPath(directory), out var list) ? list : [];

        public Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            InvokedCommands.Add($"{Path.GetFileName(fileName)} {string.Join(' ', arguments)}");
            var res = CommandHandler?.Invoke(fileName, arguments) ?? new CommandResult(0, "", "");
            return Task.FromResult(res);
        }
    }

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("Emulator.Discover_Stage1ProcessAndStage3AdbDevices_SkipsPortProbe", async () =>
        {
            var env = new FakeEmulatorEnvironment();
            var ldExe = Path.GetFullPath(@"C:\LDPlayer\dnplayer.exe");
            var ldAdb = Path.GetFullPath(@"C:\LDPlayer\adb.exe");
            env.Processes.Add(new RunningProcessInfo(4242, "dnplayer", ldExe));
            env.Files.Add(ldExe);
            env.Files.Add(ldAdb);

            env.CommandHandler = (_, args) =>
            {
                if (args[0] == "devices")
                    return new CommandResult(0, "List of devices attached\nemulator-5554          device product:aosp model:LDPlayer9\n", "");
                return new CommandResult(0, "", "");
            };

            var discovery = new EmulatorDiscovery(env);
            var found = await discovery.DiscoverAsync();
            Assert.Equal(1, found.Count);
            Assert.True(found[0].IsOnline);
            Assert.Equal("emulator-5554", found[0].Address);
            Assert.Equal(0, found[0].LdIndex);
            Assert.False(env.InvokedCommands.Any(c => c.Contains("connect")), "Should NOT probe ports when online device already found.");
        });

        runner.AddAsync("Emulator.Discover_FallsBackToPortProbeWhenEmptyAndOfflineRegistry", async () =>
        {
            var env = new FakeEmulatorEnvironment();
            var ldDir = Path.GetFullPath(@"D:\LD9");
            var ldAdb = Path.Combine(ldDir, "adb.exe");
            var ldExe = Path.Combine(ldDir, "dnplayer.exe");
            var cfgDir = Path.Combine(ldDir, "vms", "config");
            env.Registry[@"HKCU\Software\leidian\ldplayer9\InstallDir"] = ldDir;
            env.Files.Add(ldAdb);
            env.Files.Add(ldExe);
            env.DirFiles[cfgDir] = [Path.Combine(cfgDir, "leidian0.config"), Path.Combine(cfgDir, "leidian2.config")];

            var connectCalled = false;
            env.CommandHandler = (_, args) =>
            {
                if (args[0] == "connect")
                {
                    connectCalled = true;
                    return new CommandResult(0, args[1] == "127.0.0.1:16384" ? "connected to 127.0.0.1:16384" : "cannot connect", "");
                }
                if (args[0] == "devices")
                {
                    return connectCalled
                        ? new CommandResult(0, "List of devices attached\n127.0.0.1:16384 device model:MuMu12\n", "")
                        : new CommandResult(0, "List of devices attached\n", "");
                }
                return new CommandResult(0, "", "");
            };

            var discovery = new EmulatorDiscovery(env);
            var found = await discovery.DiscoverAsync();
            Assert.True(connectCalled, "Port probe must run when initial adb devices is empty.");
            Assert.Equal("127.0.0.1:16384", found[0].Address);
            Assert.True(found[0].IsOnline);
            Assert.Equal("adb-connect", found[0].Source);
            // Offline LD registry entries should also be available below online device
            Assert.True(found.Any(d => !d.IsOnline && d.Address == "emulator-5554"));
            Assert.True(found.Any(d => !d.IsOnline && d.Address == "emulator-5558"));
        });

        runner.AddAsync("Emulator.LdPid_ResolvesFromLdConsoleAndFallsBackToUniqueProcess", async () =>
        {
            var env = new FakeEmulatorEnvironment();
            var ldDir = Path.GetFullPath(@"C:\LDPlayer9");
            var console = Path.Combine(ldDir, "ldconsole.exe");
            var adb = Path.Combine(ldDir, "adb.exe");
            env.Files.Add(console);
            env.Files.Add(adb);
            env.CommandHandler = (_, args) => new CommandResult(0, "0,雷电模拟器,100,200,1,9876,9877\n1,多开1,101,201,1,5432,5433\n", "");

            var discovery = new EmulatorDiscovery(env);
            var (_, pid1) = await discovery.ResolveLdPlayerPidAsync(adb, null, targetIndex: 1);
            Assert.Equal(5432, pid1);

            // Fallback to unique dnplayer.exe PID when ldconsole fails
            env.CommandHandler = (_, _) => new CommandResult(1, "", "err");
            env.Processes.Add(new RunningProcessInfo(7777, "dnplayer", Path.Combine(ldDir, "dnplayer.exe")));
            var (_, fallbackPid) = await discovery.ResolveLdPlayerPidAsync(adb, null, targetIndex: 0);
            Assert.Equal(7777, fallbackPid);
        });

        runner.Add("Emulator.ManualConfigProtection_NeverOverwritesUserInput", () =>
        {
            var conn = new ConnectionConfig { AdbPath = @"C:\my\adb.exe", Address = "127.0.0.1:9999" };
            var dev = new DiscoveredDevice("LD", @"D:\LD\adb.exe", "emulator-5554", "LDPlayer", @"D:\LD\dnplayer.exe", "adb-devices", true);

            var changed = EmulatorDiscovery.ApplyDiscoveredDeviceSafely(conn, dev, forceOverwrite: false);
            Assert.True(changed); // only EmulatorPath was empty
            Assert.Equal(@"C:\my\adb.exe", conn.AdbPath);
            Assert.Equal("127.0.0.1:9999", conn.Address);
            Assert.Equal(@"D:\LD\dnplayer.exe", conn.EmulatorPath);
        });

        runner.Add("Emulator.MaaExtrasAndTouchModes_BuildExpectedConfigAndMasks", () =>
        {
            var json = Haa.Core.Maa.NativeMaaSession.BuildAdbExtraConfigJson(
                ldExtrasEnabled: true, ldInstallDir: @"D:\LD9", ldPid: 1234, ldIndex: 1,
                mumuExtrasEnabled: true, mumuInstallDir: @"D:\MuMu12", mumuIndex: 2,
                avdExtrasEnabled: true,
                modAvdExtrasEnabled: true, modAvdInstallDir: @"D:\ModAVD",
                androwsExtrasEnabled: true);
            Assert.Contains("\"ld\"", json);
            Assert.Contains("\"mumu\"", json);
            Assert.Contains("\"avd\"", json);
            Assert.Contains("\"modavd\"", json);
            Assert.Contains("\"androws\"", json);
            Assert.Equal(2, EmulatorDiscovery.InferMuMuIndexFromAddress("127.0.0.1:16448"));

            var conn = new ConnectionConfig { TouchMode = "MiniTouch" };
            Assert.Equal(Haa.Core.Maa.MaaAdbInputMethods.MinitouchAndAdbKey, Haa.Core.Maa.NativeMaaSession.ResolveInputMethodMask(conn));
            conn.TouchMode = "MaaTouch";
            Assert.Equal(Haa.Core.Maa.MaaAdbInputMethods.Maatouch, Haa.Core.Maa.NativeMaaSession.ResolveInputMethodMask(conn));
            conn.TouchMode = "AdbShell";
            Assert.Equal(Haa.Core.Maa.MaaAdbInputMethods.AdbShell, Haa.Core.Maa.NativeMaaSession.ResolveInputMethodMask(conn));
            conn.TouchMode = "EmulatorExtras";
            conn.MumuExtrasEnabled = true;
            Assert.True((Haa.Core.Maa.NativeMaaSession.ResolveInputMethodMask(conn) & Haa.Core.Maa.MaaAdbInputMethods.EmulatorExtras) != 0);
        });
    }
}

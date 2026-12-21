using System.Text.Json;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Maa;

namespace Haa.Core.Tests;

public static class MaaConnectOptionsBuilderTests
{
    private sealed class FakeEmulatorEnvironment : IEmulatorEnvironment
    {
        public List<RunningProcessInfo> Processes { get; } = [];
        public Dictionary<string, string> Registry { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, IReadOnlyList<string>, CommandResult>? CommandHandler { get; set; }
        public List<string> InvokedCommands { get; } = [];

        public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() => Processes;

        public string? ReadRegistryString(bool localMachine, string subKey, string valueName)
        {
            var key = $"{(localMachine ? "HKLM" : "HKCU")}\\{subKey}\\{valueName}";
            return Registry.TryGetValue(key, out var v) ? v : null;
        }

        public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && Files.Contains(Path.GetFullPath(path));

        public bool DirectoryExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Directories.Contains(full) ||
                   Files.Any(f => f.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => [];

        public Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            InvokedCommands.Add($"{Path.GetFileName(fileName)} {string.Join(' ', arguments)}");
            var res = CommandHandler?.Invoke(fileName, arguments) ?? new CommandResult(0, "", "");
            return Task.FromResult(res);
        }
    }

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("MaaConnectOptionsBuilder.LdExtras_ExplicitLdInstallDir_TakesPriorityOverEmulatorPath", async () =>
        {
            var seenHints = new List<string?>();
            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, hint, idx, _) =>
                {
                    seenHints.Add(hint);
                    Assert.Equal(2, idx);
                    return Task.FromResult<(string?, int?)>((@"D:\ExplicitLD9", 4321));
                },
                resolveMuMuInstallDir: (_, _, _) => null);

            var snapshot = new DeviceConnectionSnapshot(
                AdbPath: @"C:\Android\adb.exe",
                Address: "emulator-5558",
                EmulatorPath: @"E:\AutoLD9\dnplayer.exe",
                LdExtrasEnabled: true,
                LdInstallDir: @"D:\ExplicitLD9",
                LdIndex: 2,
                ScreencapMethod: MaaAdbScreencapMethods.Encode);

            var opts = await builder.BuildAsync(snapshot);

            Assert.Equal(1, seenHints.Count);
            Assert.Equal(@"D:\ExplicitLD9", seenHints[0]);
            Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, opts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default, opts.InputMethods);

            using var doc = JsonDocument.Parse(opts.ConfigJson);
            var ld = doc.RootElement.GetProperty("extras").GetProperty("ld");
            Assert.True(ld.GetProperty("enable").GetBoolean());
            Assert.Equal(@"D:\ExplicitLD9", ld.GetProperty("path").GetString());
            Assert.Equal(2, ld.GetProperty("index").GetInt32());
            Assert.Equal(4321, ld.GetProperty("pid").GetInt32());
        });

        runner.AddAsync("MaaConnectOptionsBuilder.LdExtras_FallsBackToAutoDetect_WhenExplicitDirEmptyOrMissing", async () =>
        {
            // Case 1: Empty LdInstallDir falls back directly to EmulatorPath hint
            string? capturedHint = null;
            var builder1 = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, hint, _, _) =>
                {
                    capturedHint = hint;
                    return Task.FromResult<(string?, int?)>((@"E:\AutoLD9", 7788));
                },
                resolveMuMuInstallDir: (_, _, _) => null);

            var snap1 = new DeviceConnectionSnapshot(
                AdbPath: @"E:\AutoLD9\adb.exe",
                Address: "emulator-5554",
                EmulatorPath: @"E:\AutoLD9\dnplayer.exe",
                LdExtrasEnabled: true,
                LdInstallDir: "");

            var opts1 = await builder1.BuildAsync(snap1);
            Assert.Equal(@"E:\AutoLD9\dnplayer.exe", capturedHint);
            Assert.Contains("\"pid\":7788", opts1.ConfigJson);

            // Case 2: Non-existent explicit LdInstallDir skipped by directoryExists and falls back to EmulatorPath
            var seenHints = new List<string?>();
            var builder2 = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, hint, _, _) =>
                {
                    seenHints.Add(hint);
                    return Task.FromResult<(string?, int?)>((@"E:\AutoLD9", 8899));
                },
                resolveMuMuInstallDir: (_, _, _) => null,
                directoryExists: dir => string.Equals(dir, @"E:\AutoLD9", StringComparison.OrdinalIgnoreCase));

            var snap2 = new DeviceConnectionSnapshot(
                AdbPath: @"C:\Android\adb.exe",
                Address: "emulator-5554",
                EmulatorPath: @"E:\AutoLD9\dnplayer.exe",
                LdExtrasEnabled: true,
                LdInstallDir: @"Z:\MissingLD");

            var opts2 = await builder2.BuildAsync(snap2);
            Assert.Equal(1, seenHints.Count);
            Assert.Equal(@"E:\AutoLD9\dnplayer.exe", seenHints[0]);
            Assert.Contains("\"pid\":8899", opts2.ConfigJson);

            // Case 3: Real EmulatorDiscovery integration with explicit directory without trailing backslash
            var env = new FakeEmulatorEnvironment();
            var explicitDir = Path.GetFullPath(@"D:\LDPlayer9");
            env.Directories.Add(explicitDir);
            env.Files.Add(Path.Combine(explicitDir, "ldconsole.exe"));
            env.CommandHandler = (_, args) => args.Count > 0 && args[0] == "list2"
                ? new CommandResult(0, "0,雷电0,10,20,1,6100,6101\n1,雷电1,11,21,1,6200,6201\n", "")
                : new CommandResult(0, "", "");

            var builder3 = new MaaConnectOptionsBuilder(new EmulatorDiscovery(env));
            var snap3 = new DeviceConnectionSnapshot(
                AdbPath: @"C:\Standalone\adb.exe",
                Address: "emulator-5556",
                LdExtrasEnabled: true,
                LdInstallDir: explicitDir,
                LdIndex: 1);

            var opts3 = await builder3.BuildAsync(snap3, ensureTcpConnected: false);
            using var doc3 = JsonDocument.Parse(opts3.ConfigJson);
            var ld3 = doc3.RootElement.GetProperty("extras").GetProperty("ld");
            Assert.Equal(explicitDir, ld3.GetProperty("path").GetString());
            Assert.Equal(6200, ld3.GetProperty("pid").GetInt32());
            Assert.Equal(1, ld3.GetProperty("index").GetInt32());
        });

        runner.AddAsync("MaaConnectOptionsBuilder.LdExtras_NoRunningPid_FallsBackToStandardScreencap", async () =>
        {
            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((@"D:\LD9", null)),
                resolveMuMuInstallDir: (_, _, _) => null);

            var snapshot = new DeviceConnectionSnapshot(
                AdbPath: @"D:\LD9\adb.exe",
                Address: "emulator-5554",
                LdExtrasEnabled: true,
                LdInstallDir: @"D:\LD9",
                ScreencapMethod: MaaAdbScreencapMethods.Encode);

            var result = await builder.BuildDetailedAsync(snapshot);

            Assert.False(result.ExtrasConfigured);
            Assert.Null(result.ResolvedLdPid);
            Assert.Equal("{}", result.Options.ConfigJson);
            Assert.Equal(MaaAdbScreencapMethods.Encode, result.Options.ScreencapMethods);
        });

        runner.AddAsync("MaaConnectOptionsBuilder.MumuExtras_InfersIndexFromPort_AndRespectsExplicitIndex", async () =>
        {
            var tcpCalls = new List<string>();
            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, addr, _) =>
                {
                    tcpCalls.Add(addr);
                    return Task.FromResult(true);
                },
                resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((null, null)),
                resolveMuMuInstallDir: (explicitDir, _, _) => explicitDir ?? @"D:\AutoMuMu12");

            // Port 16448 = 16384 + 32 * 2 -> inferred index 2
            var inferredSnap = new DeviceConnectionSnapshot(
                AdbPath: @"D:\MuMu12\shell\adb.exe",
                Address: "127.0.0.1:16448",
                MumuExtrasEnabled: true,
                MumuInstallDir: @"D:\MuMu12",
                MumuIndex: 0,
                ScreencapMethod: MaaAdbScreencapMethods.RawWithGzip);

            var inferredOpts = await builder.BuildAsync(inferredSnap, ensureTcpConnected: true);
            Assert.Equal(1, tcpCalls.Count);
            Assert.Equal("127.0.0.1:16448", tcpCalls[0]);
            Assert.Equal(MaaAdbScreencapMethods.RawWithGzip | MaaAdbScreencapMethods.EmulatorExtras, inferredOpts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default | MaaAdbInputMethods.EmulatorExtras, inferredOpts.InputMethods);

            using (var doc = JsonDocument.Parse(inferredOpts.ConfigJson))
            {
                var mumu = doc.RootElement.GetProperty("extras").GetProperty("mumu");
                Assert.True(mumu.GetProperty("enable").GetBoolean());
                Assert.Equal(@"D:\MuMu12", mumu.GetProperty("path").GetString());
                Assert.Equal(2, mumu.GetProperty("index").GetInt32());
            }

            // Explicit MumuIndex=4 overrides port 16416 (which would infer index 1); ensureTcpConnected=false skips TCP call
            var explicitSnap = inferredSnap with
            {
                Address = "127.0.0.1:16416",
                MumuInstallDir = "",
                MumuIndex = 4,
            };

            var explicitOpts = await builder.BuildAsync(explicitSnap, ensureTcpConnected: false);
            Assert.Equal(1, tcpCalls.Count); // unchanged
            using (var doc = JsonDocument.Parse(explicitOpts.ConfigJson))
            {
                var mumu = doc.RootElement.GetProperty("extras").GetProperty("mumu");
                Assert.Equal(@"D:\AutoMuMu12", mumu.GetProperty("path").GetString());
                Assert.Equal(4, mumu.GetProperty("index").GetInt32());
            }

            // Missing MuMu dir falls back to standard screencap
            var fallbackBuilder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((null, null)),
                resolveMuMuInstallDir: (_, _, _) => null);

            var fallbackOpts = await fallbackBuilder.BuildAsync(inferredSnap, ensureTcpConnected: false);
            Assert.Equal("{}", fallbackOpts.ConfigJson);
            Assert.Equal(MaaAdbScreencapMethods.RawWithGzip, fallbackOpts.ScreencapMethods);
        });

        runner.AddAsync("MaaConnectOptionsBuilder.AvdModAvdAndrowsExtras_BuildExpectedConfigAndMasks", async () =>
        {
            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((null, null)),
                resolveMuMuInstallDir: (_, _, _) => null);

            // AVD
            var avdOpts = await builder.BuildAsync(new DeviceConnectionSnapshot(
                AdbPath: @"C:\sdk\adb.exe",
                Address: "emulator-5554",
                AvdExtrasEnabled: true,
                ScreencapMethod: MaaAdbScreencapMethods.Encode), ensureTcpConnected: false);

            Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, avdOpts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default, avdOpts.InputMethods);
            using (var doc = JsonDocument.Parse(avdOpts.ConfigJson))
            {
                Assert.True(doc.RootElement.GetProperty("extras").GetProperty("avd").GetProperty("enable").GetBoolean());
            }

            // ModAVD with valid dir
            var modAvdOpts = await builder.BuildAsync(new DeviceConnectionSnapshot(
                AdbPath: @"C:\sdk\adb.exe",
                Address: "emulator-5554",
                ModAvdExtrasEnabled: true,
                ModAvdInstallDir: @"  D:\ModAVD  ",
                ScreencapMethod: MaaAdbScreencapMethods.Encode), ensureTcpConnected: false);

            Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, modAvdOpts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default | MaaAdbInputMethods.EmulatorExtras, modAvdOpts.InputMethods);
            using (var doc = JsonDocument.Parse(modAvdOpts.ConfigJson))
            {
                var modAvd = doc.RootElement.GetProperty("extras").GetProperty("modavd");
                Assert.True(modAvd.GetProperty("enable").GetBoolean());
                Assert.Equal(@"D:\ModAVD", modAvd.GetProperty("path").GetString());
            }

            // ModAVD with blank dir falls back to standard screencap
            var modAvdBlankOpts = await builder.BuildAsync(new DeviceConnectionSnapshot(
                AdbPath: @"C:\sdk\adb.exe",
                Address: "emulator-5554",
                ModAvdExtrasEnabled: true,
                ModAvdInstallDir: "   ",
                ScreencapMethod: MaaAdbScreencapMethods.Encode), ensureTcpConnected: false);

            Assert.Equal("{}", modAvdBlankOpts.ConfigJson);
            Assert.Equal(MaaAdbScreencapMethods.Encode, modAvdBlankOpts.ScreencapMethods);

            // Androws
            var androwsOpts = await builder.BuildAsync(new DeviceConnectionSnapshot(
                AdbPath: @"C:\sdk\adb.exe",
                Address: "127.0.0.1:5555",
                AndrowsExtrasEnabled: true,
                ScreencapMethod: MaaAdbScreencapMethods.Encode), ensureTcpConnected: false);

            Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, androwsOpts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default | MaaAdbInputMethods.EmulatorExtras, androwsOpts.InputMethods);
            using (var doc = JsonDocument.Parse(androwsOpts.ConfigJson))
            {
                Assert.True(doc.RootElement.GetProperty("extras").GetProperty("androws").GetProperty("enable").GetBoolean());
            }
        });

        runner.AddAsync("MaaConnectOptionsBuilder.StandardFallback_TouchModeAndScreencapMasksAndClamping", async () =>
        {
            var tcpConnected = false;
            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) =>
                {
                    tcpConnected = true;
                    return Task.FromResult(true);
                },
                resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((null, null)),
                resolveMuMuInstallDir: (_, _, _) => null);

            // Non-TCP emulator serial should not trigger adb connect even when ensureTcpConnected=true
            var baseSnap = new DeviceConnectionSnapshot(
                AdbPath: @"C:\adb\adb.exe",
                Address: "emulator-5554",
                TouchMode: "Auto",
                ConnectTimeoutSeconds: 1, // clamped to 3
                AgentBinaryPath: @"D:\HAA\MaaAgentBinary",
                DisplayShortSide: 1080,
                DisplayRaw: true);

            var baseOpts = await builder.BuildAsync(baseSnap, ensureTcpConnected: true);
            Assert.False(tcpConnected, "Non-TCP address must not invoke EnsureTcpConnectedAsync.");
            Assert.Equal("{}", baseOpts.ConfigJson);
            Assert.Equal(MaaAdbScreencapMethods.Default, baseOpts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default, baseOpts.InputMethods);
            Assert.Equal(TimeSpan.FromSeconds(3), baseOpts.Timeout);
            Assert.Equal(@"D:\HAA\MaaAgentBinary", baseOpts.AgentBinaryPath);
            Assert.Equal(1080, baseOpts.DisplayShortSide);
            Assert.True(baseOpts.DisplayRaw);

            // TouchMode mappings
            var miniOpts = await builder.BuildAsync(baseSnap with { TouchMode = "MiniTouch", ConnectTimeoutSeconds = 999 }, ensureTcpConnected: false);
            Assert.Equal(MaaAdbInputMethods.MinitouchAndAdbKey, miniOpts.InputMethods);
            Assert.Equal(TimeSpan.FromSeconds(120), miniOpts.Timeout);

            var maaOpts = await builder.BuildAsync(baseSnap with { TouchMode = "MaaTouch" }, ensureTcpConnected: false);
            Assert.Equal(MaaAdbInputMethods.Maatouch, maaOpts.InputMethods);

            var shellOpts = await builder.BuildAsync(baseSnap with { TouchMode = "AdbShell" }, ensureTcpConnected: false);
            Assert.Equal(MaaAdbInputMethods.AdbShell, shellOpts.InputMethods);

            // TouchMode = EmulatorExtras without input-capable extras falls back to Default
            var extrasNoCap = await builder.BuildAsync(baseSnap with { TouchMode = "EmulatorExtras" }, ensureTcpConnected: false);
            Assert.Equal(MaaAdbInputMethods.Default, extrasNoCap.InputMethods);

            // TouchMode = EmulatorExtras with Androws enables EmulatorExtras | Default
            var extrasWithCap = await builder.BuildAsync(baseSnap with { TouchMode = "EmulatorExtras", AndrowsExtrasEnabled = true }, ensureTcpConnected: false);
            Assert.Equal(MaaAdbInputMethods.EmulatorExtras | MaaAdbInputMethods.Default, extrasWithCap.InputMethods);

            // Explicit non-zero InputMethod & ScreencapMethod & Timeout override
            var explicitMaskOpts = await builder.BuildAsync(baseSnap with
            {
                TouchMode = "MiniTouch",
                InputMethod = MaaAdbInputMethods.AdbShell,
                ScreencapMethod = MaaAdbScreencapMethods.EncodeToFileAndPull,
                Timeout = TimeSpan.FromSeconds(22),
            }, ensureTcpConnected: false);

            Assert.Equal(MaaAdbInputMethods.AdbShell, explicitMaskOpts.InputMethods);
            Assert.Equal(MaaAdbScreencapMethods.EncodeToFileAndPull, explicitMaskOpts.ScreencapMethods);
            Assert.Equal(TimeSpan.FromSeconds(22), explicitMaskOpts.Timeout);
        });

        runner.AddAsync("DeviceConnectionSnapshot.FromConfig_IsImmutableAcrossSourceMutations", async () =>
        {
            var cfg = new ConnectionConfig
            {
                PresetName = "MuMu 模拟器 12",
                AdbPath = @"  D:\MuMu12\shell\adb.exe  ",
                Address = "  127.0.0.1:16416  ",
                EmulatorPath = @"D:\MuMu12\shell\MuMuPlayer.exe",
                LdExtrasEnabled = false,
                LdInstallDir = @"D:\LD9",
                LdIndex = 1,
                MumuExtrasEnabled = true,
                MumuInstallDir = @"D:\MuMu12",
                MumuIndex = 2,
                AvdExtrasEnabled = false,
                ModAvdExtrasEnabled = false,
                ModAvdInstallDir = @"D:\ModAVD",
                AndrowsExtrasEnabled = false,
                TouchMode = "MaaTouch",
                ScreencapMethod = MaaAdbScreencapMethods.Encode,
                InputMethod = 0,
                ConnectTimeoutSeconds = 25,
            };

            var snapshot = DeviceConnectionSnapshot.FromConfig(cfg);

            // Mutate every single property on the source ConnectionConfig
            cfg.PresetName = "雷电模拟器";
            cfg.AdbPath = @"Z:\Mutated\adb.exe";
            cfg.Address = "127.0.0.1:5555";
            cfg.EmulatorPath = @"Z:\Mutated\dnplayer.exe";
            cfg.LdExtrasEnabled = true;
            cfg.LdInstallDir = @"Z:\MutatedLD";
            cfg.LdIndex = 9;
            cfg.MumuExtrasEnabled = false;
            cfg.MumuInstallDir = @"Z:\MutatedMuMu";
            cfg.MumuIndex = 7;
            cfg.AvdExtrasEnabled = true;
            cfg.ModAvdExtrasEnabled = true;
            cfg.ModAvdInstallDir = @"Z:\MutatedModAVD";
            cfg.AndrowsExtrasEnabled = true;
            cfg.TouchMode = "AdbShell";
            cfg.ScreencapMethod = MaaAdbScreencapMethods.RawWithGzip;
            cfg.InputMethod = MaaAdbInputMethods.AdbShell;
            cfg.ConnectTimeoutSeconds = 90;

            // Verify snapshot preserved original captured values
            Assert.Equal("MuMu 模拟器 12", snapshot.PresetName);
            Assert.Equal(@"D:\MuMu12\shell\adb.exe", snapshot.AdbPath);
            Assert.Equal("127.0.0.1:16416", snapshot.Address);
            Assert.Equal(@"D:\MuMu12\shell\MuMuPlayer.exe", snapshot.EmulatorPath);
            Assert.False(snapshot.LdExtrasEnabled);
            Assert.Equal(@"D:\LD9", snapshot.LdInstallDir);
            Assert.Equal(1, snapshot.LdIndex);
            Assert.True(snapshot.MumuExtrasEnabled);
            Assert.Equal(@"D:\MuMu12", snapshot.MumuInstallDir);
            Assert.Equal(2, snapshot.MumuIndex);
            Assert.False(snapshot.AvdExtrasEnabled);
            Assert.False(snapshot.ModAvdExtrasEnabled);
            Assert.Equal(@"D:\ModAVD", snapshot.ModAvdInstallDir);
            Assert.False(snapshot.AndrowsExtrasEnabled);
            Assert.Equal("MaaTouch", snapshot.TouchMode);
            Assert.Equal(MaaAdbScreencapMethods.Encode, snapshot.ScreencapMethod);
            Assert.Equal(0UL, snapshot.InputMethod);
            Assert.Equal(25, snapshot.ConnectTimeoutSeconds);

            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, _, _, _) => Task.FromResult<(string?, int?)>((null, null)),
                resolveMuMuInstallDir: (explicitDir, _, _) => explicitDir);

            var opts = await builder.BuildAsync(snapshot, ensureTcpConnected: false);
            Assert.Equal(@"D:\MuMu12\shell\adb.exe", opts.AdbPath);
            Assert.Equal("127.0.0.1:16416", opts.Address);
            Assert.Equal(MaaAdbInputMethods.Maatouch, opts.InputMethods);
            Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, opts.ScreencapMethods);
            Assert.Equal(TimeSpan.FromSeconds(25), opts.Timeout);
            Assert.Contains("\"mumu\"", opts.ConfigJson);
            Assert.False(opts.ConfigJson.Contains("\"ld\"", StringComparison.Ordinal));
            Assert.False(opts.ConfigJson.Contains("\"avd\"", StringComparison.Ordinal));
            Assert.False(opts.ConfigJson.Contains("\"androws\"", StringComparison.Ordinal));
        });

        runner.AddAsync("MaaConnectOptionsBuilder.StatelessConcurrentBuilds_HaveNoCrossTalk", async () =>
        {
            var builder = new MaaConnectOptionsBuilder(
                ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                resolveLdPlayerPidAsync: (_, hint, idx, _) =>
                    Task.FromResult<(string?, int?)>((hint, 5000 + idx)),
                resolveMuMuInstallDir: (explicitDir, _, _) => explicitDir);

            var ldSnap = new DeviceConnectionSnapshot(@"C:\ld\adb.exe", "emulator-5554", LdExtrasEnabled: true, LdInstallDir: @"C:\ld", LdIndex: 1);
            var mumuSnap = new DeviceConnectionSnapshot(@"C:\mumu\adb.exe", "127.0.0.1:16416", MumuExtrasEnabled: true, MumuInstallDir: @"C:\mumu");
            var plainSnap = new DeviceConnectionSnapshot(@"C:\adb\adb.exe", "emulator-5556", TouchMode: "AdbShell");

            var results = await Task.WhenAll(
                builder.BuildAsync(ldSnap, ensureTcpConnected: false),
                builder.BuildAsync(mumuSnap, ensureTcpConnected: false),
                builder.BuildAsync(plainSnap, ensureTcpConnected: false));

            Assert.Contains("\"ld\"", results[0].ConfigJson);
            Assert.False(results[0].ConfigJson.Contains("\"mumu\"", StringComparison.Ordinal));
            Assert.Contains("\"mumu\"", results[1].ConfigJson);
            Assert.False(results[1].ConfigJson.Contains("\"ld\"", StringComparison.Ordinal));
            Assert.Equal("{}", results[2].ConfigJson);
            Assert.Equal(MaaAdbInputMethods.AdbShell, results[2].InputMethods);
        });
    }
}

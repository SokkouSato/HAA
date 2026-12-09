using System.Text.RegularExpressions;
using Haa.Core.Config;

namespace Haa.Core.Emulator;

/// <summary>
/// 4-stage MAA-style emulator & ADB discovery:
/// 1) Running process scan (< 50ms)
/// 2) Registry offline installation fallback (LDPlayer, MuMu 12, BlueStacks)
/// 3) Concurrent `adb devices -l` (3s) + fallback common-port `adb connect` probe (2s)
/// 4) Runtime-only LDPlayer Extras PID resolution (`ldconsole.exe list2` -> `dnconsole.exe` -> unique `dnplayer.exe` PID)
/// </summary>
public sealed class EmulatorDiscovery
{
    private static readonly string[] CommonProbeAddresses =
    [
        "127.0.0.1:16384", // MuMu 12 #0
        "127.0.0.1:16416", // MuMu 12 #1
        "127.0.0.1:7555",  // MuMu 6 / BlueStacks
        "127.0.0.1:5555",  // LDPlayer / BlueStacks / Tencent
        "127.0.0.1:62001", // Nox
        "127.0.0.1:21503", // MEmu
        "127.0.0.1:58526", // WSA
    ];

    private static readonly (string ProcName, string Type, string[] RelativeAdbPaths)[] ProcessRules =
    [
        ("dnplayer", "LDPlayer", ["adb.exe"]),
        ("MuMuPlayer", "MuMu12", ["adb.exe", @"..\shell\adb.exe", @"..\..\shell\adb.exe", @"nx_main\adb.exe"]),
        ("MuMuNxDevice", "MuMu12", ["adb.exe", @"..\nx_main\adb.exe", @"..\shell\adb.exe"]),
        ("MuMuVMMHeadless", "MuMu12", ["adb.exe", @"..\shell\adb.exe", @"..\..\shell\adb.exe"]),
        ("NemuPlayer", "MuMu12", ["adb.exe", @"..\vmonitor\bin\adb_server.exe"]),
        ("HD-Player", "BlueStacks", ["HD-Adb.exe", "adb.exe"]),
        ("Nox", "Nox", ["nox_adb.exe", "adb.exe"]),
        ("MEmu", "MEmu", ["adb.exe"]),
        ("WsaClient", "WSA", ["adb.exe"]),
        ("qemu-system-x86_64", "AVD", [@"..\..\platform-tools\adb.exe", "adb.exe"]),
    ];

    private readonly IEmulatorEnvironment _env;

    public EmulatorDiscovery(IEmulatorEnvironment? env = null)
    {
        _env = env ?? new WindowsEmulatorEnvironment();
    }

    public async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(
        string? configuredAdbPath = null,
        CancellationToken ct = default)
    {
        var candidateAdbs = new List<(string AdbPath, string EmulatorType, string EmulatorPath, string Source)>();
        var offlineFallbackDevices = new List<DiscoveredDevice>();

        // Always prioritize user's manually configured ADB path first.
        if (!string.IsNullOrWhiteSpace(configuredAdbPath) && _env.FileExists(configuredAdbPath))
        {
            candidateAdbs.Add((Path.GetFullPath(configuredAdbPath), "Custom", "", "configured"));
        }

        // Stage 1: Running emulator process scan (< 50 ms)
        var running = _env.GetRunningProcesses();
        foreach (var proc in running)
        {
            foreach (var (procName, emuType, relPaths) in ProcessRules)
            {
                if (!proc.ProcessName.Equals(procName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var dir = Path.GetDirectoryName(proc.ExecutablePath);
                if (string.IsNullOrEmpty(dir)) continue;

                foreach (var rel in relPaths)
                {
                    var adbCandidate = Path.GetFullPath(Path.Combine(dir, rel));
                    if (_env.FileExists(adbCandidate))
                    {
                        AddCandidateAdb(candidateAdbs, adbCandidate, emuType, proc.ExecutablePath, "process");
                        break;
                    }
                }
            }
        }

        // Stage 2: Registry offline installation fallback
        DiscoverFromRegistry(candidateAdbs, offlineFallbackDevices);

        // Stage 3: Concurrent `adb devices -l` (3s timeout)
        var onlineDevices = new List<DiscoveredDevice>();
        if (candidateAdbs.Count > 0)
        {
            var queryTasks = candidateAdbs.Select(c => QueryAdbDevicesAsync(c.AdbPath, c.EmulatorType, c.EmulatorPath, "adb-devices", ct));
            var batches = await Task.WhenAll(queryTasks);
            foreach (var batch in batches)
                onlineDevices.AddRange(batch);

            // If no online devices found yet, probe common emulator ports concurrently (2s timeout)
            if (onlineDevices.Count == 0)
            {
                var primary = candidateAdbs[0];
                var probeTasks = CommonProbeAddresses.Select(addr =>
                    _env.RunCommandAsync(primary.AdbPath, ["connect", addr], TimeSpan.FromSeconds(2), ct));
                await Task.WhenAll(probeTasks);

                var probed = await QueryAdbDevicesAsync(primary.AdbPath, primary.EmulatorType, primary.EmulatorPath, "adb-connect", ct);
                onlineDevices.AddRange(probed);
            }
        }

        // Deduplicate by (AdbPath, Address), keeping online devices ahead of offline fallbacks.
        var merged = new List<DiscoveredDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dev in onlineDevices)
        {
            var key = $"{dev.AdbPath}|{dev.Address}";
            if (seen.Add(key))
                merged.Add(dev);
        }

        foreach (var dev in offlineFallbackDevices)
        {
            var key = $"{dev.AdbPath}|{dev.Address}";
            if (seen.Add(key))
                merged.Add(dev);
        }

        return merged;
    }

    /// <summary>
    /// Stage 4: Resolves runtime-only LDPlayer PID (`ldconsole.exe list2` -> `dnconsole.exe list2` -> unique `dnplayer.exe` PID).
    /// Never persists PID to configuration.
    /// </summary>
    public async Task<(string? InstallDir, int? Pid)> ResolveLdPlayerPidAsync(
        string? adbPath,
        string? emulatorPath,
        int targetIndex = 0,
        CancellationToken ct = default)
    {
        var installDir = ResolveLdInstallDir(adbPath, emulatorPath);
        if (string.IsNullOrWhiteSpace(installDir))
            return (null, null);

        foreach (var consoleName in new[] { "ldconsole.exe", "dnconsole.exe" })
        {
            var consolePath = Path.Combine(installDir, consoleName);
            if (!_env.FileExists(consolePath))
                continue;

            var res = await _env.RunCommandAsync(consolePath, ["list2"], TimeSpan.FromSeconds(3), ct);
            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
            {
                var parsed = ParseLdConsoleList2Pid(res.StdOut, targetIndex);
                if (parsed is > 0)
                    return (installDir, parsed);
            }
        }

        // Fallback: unique running dnplayer.exe under installDir
        var matchingPids = _env.GetRunningProcesses()
            .Where(p => p.ProcessName.Equals("dnplayer", StringComparison.OrdinalIgnoreCase)
                     && p.ExecutablePath.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Pid)
            .ToList();

        if (matchingPids.Count == 1)
            return (installDir, matchingPids[0]);

        return (installDir, null);
    }

    /// <summary>
    /// Resolves the MuMu 12 root directory containing `shell/sdk/external_renderer_ipc.dll` or `nx_main/sdk/external_renderer_ipc.dll`.
    /// </summary>
    public string? ResolveMuMuInstallDir(string? explicitDir, string? adbPath, string? emulatorPath)
    {
        foreach (var candidate in new[] { explicitDir, emulatorPath, adbPath })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var dir = _env.DirectoryExists(candidate) ? candidate : Path.GetDirectoryName(candidate);
            for (int up = 0; up < 3 && !string.IsNullOrWhiteSpace(dir); up++)
            {
                if (_env.FileExists(Path.Combine(dir, "shell", "sdk", "external_renderer_ipc.dll")) ||
                    _env.FileExists(Path.Combine(dir, "nx_main", "sdk", "external_renderer_ipc.dll")))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }

        foreach (var (lm, subKey, valName) in new[]
        {
            (true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayer-12.0", "InstallLocation"),
            (true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal-12.0", "InstallLocation"),
            (false, @"SOFTWARE\Netease\MuMuPlayer-12.0", "InstallDir"),
        })
        {
            var dir = _env.ReadRegistryString(lm, subKey, valName);
            if (!string.IsNullOrWhiteSpace(dir) &&
                (_env.FileExists(Path.Combine(dir, "shell", "sdk", "external_renderer_ipc.dll")) ||
                 _env.FileExists(Path.Combine(dir, "nx_main", "sdk", "external_renderer_ipc.dll"))))
            {
                return dir;
            }
        }

        return !string.IsNullOrWhiteSpace(explicitDir) && _env.DirectoryExists(explicitDir) ? explicitDir : null;
    }

    public static int InferMuMuIndexFromAddress(string? address, int fallbackIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(address)) return Math.Max(0, fallbackIndex);
        var idx = address.LastIndexOf(':');
        if (idx >= 0 && int.TryParse(address[(idx + 1)..], out var port) && port >= 16384 && (port - 16384) % 32 == 0)
            return (port - 16384) / 32;
        return Math.Max(0, fallbackIndex);
    }

    public async Task<bool> RestartAdbServerAsync(string adbPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adbPath)) return false;
        await _env.RunCommandAsync(adbPath, ["kill-server"], TimeSpan.FromSeconds(5), ct);
        var res = await _env.RunCommandAsync(adbPath, ["start-server"], TimeSpan.FromSeconds(8), ct);
        return res.ExitCode == 0;
    }

    public async Task KillAdbServerAsync(string adbPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adbPath)) return;
        await _env.RunCommandAsync(adbPath, ["kill-server"], TimeSpan.FromSeconds(4), ct);
    }

    /// <summary>
    /// Ensures `adb connect &lt;address&gt;` runs before MaaFramework connects to a TCP host:port endpoint.
    /// </summary>
    public async Task<bool> EnsureTcpConnectedAsync(string adbPath, string address, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(address))
            return false;

        if (!IsTcpAddress(address))
            return true;

        var res = await _env.RunCommandAsync(adbPath, ["connect", address], TimeSpan.FromSeconds(3), ct);
        return res.ExitCode == 0 &&
               (res.StdOut.Contains("connected", StringComparison.OrdinalIgnoreCase) ||
                res.StdOut.Contains("already", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Protects manually entered AdbPath / Address from being silently overwritten by auto-detection.
    /// Only fills fields that are currently blank.
    /// </summary>
    public static bool ApplyDiscoveredDeviceSafely(ConnectionConfig connection, DiscoveredDevice device, bool forceOverwrite = false)
    {
        var changed = false;
        if (forceOverwrite || string.IsNullOrWhiteSpace(connection.AdbPath))
        {
            if (!string.IsNullOrWhiteSpace(device.AdbPath) && !string.Equals(connection.AdbPath, device.AdbPath, StringComparison.OrdinalIgnoreCase))
            {
                connection.AdbPath = device.AdbPath;
                changed = true;
            }
        }

        if (forceOverwrite || string.IsNullOrWhiteSpace(connection.Address))
        {
            if (!string.IsNullOrWhiteSpace(device.Address) && !string.Equals(connection.Address, device.Address, StringComparison.OrdinalIgnoreCase))
            {
                connection.Address = device.Address;
                changed = true;
            }
        }

        if ((forceOverwrite || string.IsNullOrWhiteSpace(connection.EmulatorPath)) && !string.IsNullOrWhiteSpace(device.EmulatorPath))
        {
            if (!string.Equals(connection.EmulatorPath, device.EmulatorPath, StringComparison.OrdinalIgnoreCase))
            {
                connection.EmulatorPath = device.EmulatorPath;
                changed = true;
            }
        }

        return changed;
    }

    public static bool IsTcpAddress(string address) =>
        !string.IsNullOrWhiteSpace(address) && address.Contains(':') && !address.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);

    internal static int? ParseLdConsoleList2Pid(string output, int targetIndex)
    {
        // Format per line: index,title,topHwnd,bindHwnd,inAndroid,pid,vboxPid,...
        int? firstRunningPid = null;
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = rawLine.Split(',');
            if (cols.Length < 6) continue;
            if (!int.TryParse(cols[0].Trim(), out var idx)) continue;
            if (!int.TryParse(cols[4].Trim(), out var inAndroid) || inAndroid == 0) continue;
            if (!int.TryParse(cols[5].Trim(), out var pid) || pid <= 0) continue;

            if (idx == targetIndex)
                return pid;
            firstRunningPid ??= pid;
        }
        return firstRunningPid;
    }

    private void DiscoverFromRegistry(
        List<(string AdbPath, string EmulatorType, string EmulatorPath, string Source)> candidates,
        List<DiscoveredDevice> offlineFallbacks)
    {
        // LDPlayer 14 / 9
        foreach (var subKey in new[] { @"Software\leidian\ldplayer14", @"Software\leidian\ldplayer9", @"Software\ChangZhi\dnplayer2" })
        {
            var installDir = _env.ReadRegistryString(localMachine: false, subKey, "InstallDir");
            if (string.IsNullOrWhiteSpace(installDir)) continue;

            var adb = Path.Combine(installDir, "adb.exe");
            var exe = Path.Combine(installDir, "dnplayer.exe");
            if (!_env.FileExists(adb)) continue;

            AddCandidateAdb(candidates, adb, "LDPlayer", _env.FileExists(exe) ? exe : "", "registry");

            var configDir = Path.Combine(installDir, "vms", "config");
            var indices = new List<int>();
            foreach (var cfgFile in _env.EnumerateFiles(configDir, "leidian*.config"))
            {
                var m = Regex.Match(Path.GetFileName(cfgFile), @"^leidian(\d+)\.config$", RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value, out var idx))
                    indices.Add(idx);
            }
            if (indices.Count == 0) indices.Add(0);

            foreach (var idx in indices.Distinct().OrderBy(x => x))
            {
                var addr = $"emulator-{5554 + 2 * idx}";
                offlineFallbacks.Add(new DiscoveredDevice(
                    Name: $"雷电模拟器 #{idx} ({addr}, 离线)",
                    AdbPath: adb,
                    Address: addr,
                    EmulatorType: "LDPlayer",
                    EmulatorPath: _env.FileExists(exe) ? exe : "",
                    Source: "registry",
                    IsOnline: false,
                    LdIndex: idx));
            }
        }

        // MuMu 12
        foreach (var (lm, subKey, valName) in new[]
        {
            (true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayer-12.0", "InstallLocation"),
            (true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal-12.0", "InstallLocation"),
            (false, @"SOFTWARE\Netease\MuMuPlayer-12.0", "InstallDir"),
        })
        {
            var dir = _env.ReadRegistryString(lm, subKey, valName);
            if (string.IsNullOrWhiteSpace(dir)) continue;

            foreach (var rel in new[] { @"shell\adb.exe", @"nx_main\adb.exe", "adb.exe" })
            {
                var adb = Path.Combine(dir, rel);
                if (!_env.FileExists(adb)) continue;
                var exe = new[] { Path.Combine(dir, "shell", "MuMuPlayer.exe"), Path.Combine(dir, "nx_main", "MuMuManager.exe") }
                    .FirstOrDefault(_env.FileExists) ?? "";
                AddCandidateAdb(candidates, adb, "MuMu12", exe, "registry");
                offlineFallbacks.Add(new DiscoveredDevice(
                    Name: "MuMu 模拟器 12 (127.0.0.1:16384, 离线)",
                    AdbPath: adb,
                    Address: "127.0.0.1:16384",
                    EmulatorType: "MuMu12",
                    EmulatorPath: exe,
                    Source: "registry",
                    IsOnline: false));
                break;
            }
        }

        // BlueStacks
        foreach (var subKey in new[] { @"SOFTWARE\BlueStacks_nxt", @"SOFTWARE\BlueStacks_nxt_cn" })
        {
            var dir = _env.ReadRegistryString(localMachine: true, subKey, "InstallDir");
            if (string.IsNullOrWhiteSpace(dir)) continue;

            var adb = Path.Combine(dir, "HD-Adb.exe");
            var exe = Path.Combine(dir, "HD-Player.exe");
            if (!_env.FileExists(adb)) continue;

            AddCandidateAdb(candidates, adb, "BlueStacks", _env.FileExists(exe) ? exe : "", "registry");
            offlineFallbacks.Add(new DiscoveredDevice(
                Name: "BlueStacks (127.0.0.1:5555, 离线)",
                AdbPath: adb,
                Address: "127.0.0.1:5555",
                EmulatorType: "BlueStacks",
                EmulatorPath: _env.FileExists(exe) ? exe : "",
                Source: "registry",
                IsOnline: false));
        }

        // Nox 夜神模拟器
        foreach (var (lm, subKey, valName) in new[]
        {
            (true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Nox", "InstallLocation"),
            (true, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Nox", "InstallLocation"),
            (false, @"SOFTWARE\BigNox\VMS", "InstallPath"),
        })
        {
            var dir = _env.ReadRegistryString(lm, subKey, valName);
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var binDir = _env.DirectoryExists(Path.Combine(dir, "bin")) ? Path.Combine(dir, "bin") : dir;
            var adb = new[] { Path.Combine(binDir, "nox_adb.exe"), Path.Combine(binDir, "adb.exe") }.FirstOrDefault(_env.FileExists);
            if (string.IsNullOrEmpty(adb)) continue;
            var exe = Path.Combine(binDir, "Nox.exe");
            AddCandidateAdb(candidates, adb, "Nox", _env.FileExists(exe) ? exe : "", "registry");
            offlineFallbacks.Add(new DiscoveredDevice(
                Name: "夜神模拟器 (127.0.0.1:62001, 离线)",
                AdbPath: adb,
                Address: "127.0.0.1:62001",
                EmulatorType: "Nox",
                EmulatorPath: _env.FileExists(exe) ? exe : "",
                Source: "registry",
                IsOnline: false));
            break;
        }

        // MEmu 逍遥模拟器
        foreach (var (lm, subKey, valName) in new[]
        {
            (true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MEmu", "InstallLocation"),
            (true, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\MEmu", "InstallLocation"),
        })
        {
            var dir = _env.ReadRegistryString(lm, subKey, valName);
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var memuDir = _env.DirectoryExists(Path.Combine(dir, "MEmu")) ? Path.Combine(dir, "MEmu") : dir;
            var adb = Path.Combine(memuDir, "adb.exe");
            if (!_env.FileExists(adb)) continue;
            var exe = Path.Combine(memuDir, "MEmu.exe");
            AddCandidateAdb(candidates, adb, "MEmu", _env.FileExists(exe) ? exe : "", "registry");
            offlineFallbacks.Add(new DiscoveredDevice(
                Name: "逍遥模拟器 (127.0.0.1:21503, 离线)",
                AdbPath: adb,
                Address: "127.0.0.1:21503",
                EmulatorType: "MEmu",
                EmulatorPath: _env.FileExists(exe) ? exe : "",
                Source: "registry",
                IsOnline: false));
            break;
        }
    }

    private async Task<List<DiscoveredDevice>> QueryAdbDevicesAsync(
        string adbPath,
        string emuType,
        string emuPath,
        string source,
        CancellationToken ct)
    {
        var found = new List<DiscoveredDevice>();
        var res = await _env.RunCommandAsync(adbPath, ["devices", "-l"], TimeSpan.FromSeconds(3), ct);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
            return found;

        foreach (var rawLine in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("*", StringComparison.Ordinal))
                continue;

            var parts = Regex.Split(line, @"\s+");
            if (parts.Length < 2) continue;

            var serial = parts[0];
            var state = parts[1];
            if (!state.Equals("device", StringComparison.OrdinalIgnoreCase))
                continue;

            var model = parts.FirstOrDefault(p => p.StartsWith("model:", StringComparison.OrdinalIgnoreCase))?[6..] ?? emuType;
            int? ldIndex = null;
            if (serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(serial["emulator-".Length..], out var port) &&
                port >= 5554 && (port - 5554) % 2 == 0)
            {
                ldIndex = (port - 5554) / 2;
            }

            found.Add(new DiscoveredDevice(
                Name: $"{model} ({serial})",
                AdbPath: adbPath,
                Address: serial,
                EmulatorType: emuType,
                EmulatorPath: emuPath,
                Source: source,
                IsOnline: true,
                LdIndex: ldIndex));
        }

        return found;
    }

    private string? ResolveLdInstallDir(string? adbPath, string? emulatorPath)
    {
        foreach (var candidate in new[] { emulatorPath, adbPath })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var dir = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(dir) &&
                (_env.FileExists(Path.Combine(dir, "ldconsole.exe")) ||
                 _env.FileExists(Path.Combine(dir, "dnconsole.exe")) ||
                 _env.FileExists(Path.Combine(dir, "dnplayer.exe"))))
            {
                return dir;
            }
        }

        foreach (var subKey in new[] { @"Software\leidian\ldplayer14", @"Software\leidian\ldplayer9" })
        {
            var dir = _env.ReadRegistryString(localMachine: false, subKey, "InstallDir");
            if (!string.IsNullOrWhiteSpace(dir) && _env.DirectoryExists(dir))
                return dir;
        }
        return null;
    }

    private static void AddCandidateAdb(
        List<(string AdbPath, string EmulatorType, string EmulatorPath, string Source)> list,
        string adbPath,
        string emuType,
        string emuPath,
        string source)
    {
        if (!list.Any(c => c.AdbPath.Equals(adbPath, StringComparison.OrdinalIgnoreCase)))
            list.Add((adbPath, emuType, emuPath, source));
    }
}

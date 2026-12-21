using Haa.Core.Config;
using Haa.Core.Emulator;

namespace Haa.Core.Maa;

/// <summary>
/// Immutable point-in-time snapshot of all connection parameters required to build <see cref="MaaConnectOptions"/>.
/// Subsequent mutations to the source <see cref="ConnectionConfig"/> never affect an already captured snapshot.
/// </summary>
public sealed record DeviceConnectionSnapshot(
    string AdbPath,
    string Address,
    string EmulatorPath = "",
    string PresetName = "Auto",
    bool LdExtrasEnabled = false,
    string LdInstallDir = "",
    int LdIndex = 0,
    bool MumuExtrasEnabled = false,
    string MumuInstallDir = "",
    int MumuIndex = 0,
    bool AvdExtrasEnabled = false,
    bool ModAvdExtrasEnabled = false,
    string ModAvdInstallDir = "",
    bool AndrowsExtrasEnabled = false,
    string TouchMode = "Auto",
    ulong ScreencapMethod = 0,
    ulong InputMethod = 0,
    int ConnectTimeoutSeconds = 15,
    string AgentBinaryPath = "",
    int DisplayShortSide = 720,
    bool DisplayRaw = false,
    TimeSpan? Timeout = null)
{
    public static DeviceConnectionSnapshot FromConfig(
        ConnectionConfig cfg,
        string? adbPathOverride = null,
        string? addressOverride = null,
        string? emulatorPathOverride = null,
        string agentBinaryPath = "",
        int displayShortSide = 720,
        bool displayRaw = false,
        TimeSpan? timeoutOverride = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        return new DeviceConnectionSnapshot(
            AdbPath: (adbPathOverride ?? cfg.AdbPath ?? "").Trim(),
            Address: (addressOverride ?? cfg.Address ?? "").Trim(),
            EmulatorPath: (emulatorPathOverride ?? cfg.EmulatorPath ?? "").Trim(),
            PresetName: string.IsNullOrWhiteSpace(cfg.PresetName) ? "Auto" : cfg.PresetName.Trim(),
            LdExtrasEnabled: cfg.LdExtrasEnabled,
            LdInstallDir: (cfg.LdInstallDir ?? "").Trim(),
            LdIndex: Math.Max(0, cfg.LdIndex),
            MumuExtrasEnabled: cfg.MumuExtrasEnabled,
            MumuInstallDir: (cfg.MumuInstallDir ?? "").Trim(),
            MumuIndex: Math.Max(0, cfg.MumuIndex),
            AvdExtrasEnabled: cfg.AvdExtrasEnabled,
            ModAvdExtrasEnabled: cfg.ModAvdExtrasEnabled,
            ModAvdInstallDir: (cfg.ModAvdInstallDir ?? "").Trim(),
            AndrowsExtrasEnabled: cfg.AndrowsExtrasEnabled,
            TouchMode: string.IsNullOrWhiteSpace(cfg.TouchMode) ? "Auto" : cfg.TouchMode.Trim(),
            ScreencapMethod: cfg.ScreencapMethod,
            InputMethod: cfg.InputMethod,
            ConnectTimeoutSeconds: cfg.ConnectTimeoutSeconds,
            AgentBinaryPath: (agentBinaryPath ?? "").Trim(),
            DisplayShortSide: displayShortSide,
            DisplayRaw: displayRaw,
            Timeout: timeoutOverride);
    }
}

/// <summary>
/// Structured result returned by <see cref="MaaConnectOptionsBuilder.BuildDetailedAsync"/>
/// containing both the final <see cref="MaaConnectOptions"/> and resolved emulator-extras metadata.
/// </summary>
public sealed record MaaConnectBuildResult(
    MaaConnectOptions Options,
    bool ExtrasConfigured,
    string? ResolvedLdInstallDir,
    int? ResolvedLdPid,
    string? ResolvedMumuInstallDir,
    int ResolvedMumuIndex,
    string? ResolvedModAvdInstallDir);

public interface IMaaConnectOptionsBuilder
{
    Task<MaaConnectOptions> BuildAsync(
        DeviceConnectionSnapshot snapshot,
        bool ensureTcpConnected = true,
        CancellationToken ct = default);
}

/// <summary>
/// Pure stateless builder that constructs <see cref="MaaConnectOptions"/> from a <see cref="DeviceConnectionSnapshot"/>.
/// Default behavior mirrors TaskRunner's ADB connection option resolution 1:1 while allowing
/// deterministic delegate injection for unit testing without physical devices or emulators.
/// </summary>
public sealed class MaaConnectOptionsBuilder : IMaaConnectOptionsBuilder
{
    private readonly Func<string, string, CancellationToken, Task<bool>> _ensureTcpConnectedAsync;
    private readonly Func<string?, string?, int, CancellationToken, Task<(string? InstallDir, int? Pid)>> _resolveLdPlayerPidAsync;
    private readonly Func<string?, string?, string?, string?> _resolveMuMuInstallDir;
    private readonly Func<string, bool>? _directoryExists;

    public MaaConnectOptionsBuilder(
        EmulatorDiscovery? discovery = null,
        Func<string, string, CancellationToken, Task<bool>>? ensureTcpConnectedAsync = null,
        Func<string?, string?, int, CancellationToken, Task<(string? InstallDir, int? Pid)>>? resolveLdPlayerPidAsync = null,
        Func<string?, string?, string?, string?>? resolveMuMuInstallDir = null,
        Func<string, bool>? directoryExists = null)
    {
        var needsDiscovery =
            ensureTcpConnectedAsync is null ||
            resolveLdPlayerPidAsync is null ||
            resolveMuMuInstallDir is null;

        var disc = discovery ?? (needsDiscovery ? new EmulatorDiscovery() : null);

        _ensureTcpConnectedAsync = ensureTcpConnectedAsync
            ?? ((adb, addr, ct) => disc!.EnsureTcpConnectedAsync(adb, addr, ct));

        _resolveLdPlayerPidAsync = resolveLdPlayerPidAsync
            ?? ((adb, ldHint, idx, ct) => disc!.ResolveLdPlayerPidAsync(adb, NormalizeLdHintForDiscovery(ldHint), idx, ct));

        _resolveMuMuInstallDir = resolveMuMuInstallDir
            ?? ((explicitDir, adb, emu) => disc!.ResolveMuMuInstallDir(explicitDir, adb, emu));

        _directoryExists = directoryExists;
    }

    public async Task<MaaConnectOptions> BuildAsync(
        DeviceConnectionSnapshot snapshot,
        bool ensureTcpConnected = true,
        CancellationToken ct = default)
    {
        var detailed = await BuildDetailedAsync(snapshot, ensureTcpConnected, ct).ConfigureAwait(false);
        return detailed.Options;
    }

    public async Task<MaaConnectBuildResult> BuildDetailedAsync(
        DeviceConnectionSnapshot snapshot,
        bool ensureTcpConnected = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        var adbPath = (snapshot.AdbPath ?? "").Trim();
        var address = (snapshot.Address ?? "").Trim();
        var emuPath = (snapshot.EmulatorPath ?? "").Trim();
        var agentBinaryPath = (snapshot.AgentBinaryPath ?? "").Trim();

        if (ensureTcpConnected && EmulatorDiscovery.IsTcpAddress(address))
        {
            await _ensureTcpConnectedAsync(adbPath, address, ct).ConfigureAwait(false);
        }

        var maskConfig = ToMaskConnectionConfig(snapshot);
        var input = NativeMaaSession.ResolveInputMethodMask(maskConfig);

        // ---- LDPlayer Extras ----
        string? ldDir = null;
        int? ldPid = null;
        var ldIndex = Math.Max(0, snapshot.LdIndex);
        if (snapshot.LdExtrasEnabled)
        {
            var rawLdDir = (snapshot.LdInstallDir ?? "").Trim();
            var explicitLdDir = !string.IsNullOrWhiteSpace(rawLdDir) &&
                                (_directoryExists is null || _directoryExists(rawLdDir))
                ? rawLdDir
                : null;

            var primaryHint = !string.IsNullOrWhiteSpace(explicitLdDir) ? explicitLdDir : emuPath;
            (ldDir, ldPid) = await _resolveLdPlayerPidAsync(adbPath, primaryHint, ldIndex, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(explicitLdDir) &&
                (ldPid is not > 0 || string.IsNullOrWhiteSpace(ldDir)) &&
                !string.IsNullOrWhiteSpace(emuPath) &&
                !PathsReferToSameDirectory(explicitLdDir, emuPath))
            {
                (ldDir, ldPid) = await _resolveLdPlayerPidAsync(adbPath, emuPath, ldIndex, ct).ConfigureAwait(false);
            }

            if (ldPid is > 0 && !string.IsNullOrWhiteSpace(ldDir))
            {
                ldDir = ldDir.Trim();
            }
            else
            {
                ldDir = null;
                ldPid = null;
            }
        }

        // ---- MuMu 12 Extras ----
        string? mumuDir = null;
        var mumuIdx = Math.Max(0, snapshot.MumuIndex);
        if (snapshot.MumuExtrasEnabled)
        {
            var rawMumuDir = (snapshot.MumuInstallDir ?? "").Trim();
            var explicitMumuDir = !string.IsNullOrWhiteSpace(rawMumuDir) &&
                                  (_directoryExists is null || _directoryExists(rawMumuDir))
                ? rawMumuDir
                : null;

            mumuDir = _resolveMuMuInstallDir(explicitMumuDir, adbPath, emuPath);
            mumuDir = !string.IsNullOrWhiteSpace(mumuDir) ? mumuDir.Trim() : null;

            if (mumuIdx == 0)
                mumuIdx = EmulatorDiscovery.InferMuMuIndexFromAddress(address, mumuIdx);
        }

        // ---- ModAVD Extras ----
        string? modAvdDir = null;
        if (snapshot.ModAvdExtrasEnabled && !string.IsNullOrWhiteSpace(snapshot.ModAvdInstallDir))
        {
            var candidate = snapshot.ModAvdInstallDir.Trim();
            if (_directoryExists is null || _directoryExists(candidate))
                modAvdDir = candidate;
        }

        var extrasConfigured =
            (snapshot.LdExtrasEnabled && ldPid is > 0 && !string.IsNullOrWhiteSpace(ldDir)) ||
            (snapshot.MumuExtrasEnabled && !string.IsNullOrWhiteSpace(mumuDir)) ||
            snapshot.AvdExtrasEnabled ||
            (snapshot.ModAvdExtrasEnabled && !string.IsNullOrWhiteSpace(modAvdDir)) ||
            snapshot.AndrowsExtrasEnabled;

        var screencap = NativeMaaSession.ResolveScreencapMethodMask(maskConfig, extrasConfigured);
        var extraConfigJson = NativeMaaSession.BuildAdbExtraConfigJson(
            ldExtrasEnabled: snapshot.LdExtrasEnabled,
            ldInstallDir: ldDir,
            ldPid: ldPid,
            ldIndex: ldIndex,
            mumuExtrasEnabled: snapshot.MumuExtrasEnabled,
            mumuInstallDir: mumuDir,
            mumuIndex: mumuIdx,
            avdExtrasEnabled: snapshot.AvdExtrasEnabled,
            modAvdExtrasEnabled: snapshot.ModAvdExtrasEnabled,
            modAvdInstallDir: modAvdDir,
            androwsExtrasEnabled: snapshot.AndrowsExtrasEnabled);

        var timeout = snapshot.Timeout is { } explicitTimeout && explicitTimeout > TimeSpan.Zero
            ? explicitTimeout
            : TimeSpan.FromSeconds(Math.Clamp(snapshot.ConnectTimeoutSeconds, 3, 120));

        var options = new MaaConnectOptions(
            AdbPath: adbPath,
            Address: address,
            ScreencapMethods: screencap,
            InputMethods: input,
            ConfigJson: extraConfigJson,
            AgentBinaryPath: agentBinaryPath,
            DisplayShortSide: snapshot.DisplayShortSide,
            DisplayRaw: snapshot.DisplayRaw,
            Timeout: timeout);

        return new MaaConnectBuildResult(
            Options: options,
            ExtrasConfigured: extrasConfigured,
            ResolvedLdInstallDir: ldDir,
            ResolvedLdPid: ldPid,
            ResolvedMumuInstallDir: mumuDir,
            ResolvedMumuIndex: mumuIdx,
            ResolvedModAvdInstallDir: modAvdDir);
    }

    private static ConnectionConfig ToMaskConnectionConfig(DeviceConnectionSnapshot snapshot) => new()
    {
        LdExtrasEnabled = snapshot.LdExtrasEnabled,
        MumuExtrasEnabled = snapshot.MumuExtrasEnabled,
        AvdExtrasEnabled = snapshot.AvdExtrasEnabled,
        ModAvdExtrasEnabled = snapshot.ModAvdExtrasEnabled,
        AndrowsExtrasEnabled = snapshot.AndrowsExtrasEnabled,
        TouchMode = string.IsNullOrWhiteSpace(snapshot.TouchMode) ? "Auto" : snapshot.TouchMode.Trim(),
        ScreencapMethod = snapshot.ScreencapMethod,
        InputMethod = snapshot.InputMethod,
    };

    private static string? NormalizeLdHintForDiscovery(string? ldHint)
    {
        if (string.IsNullOrWhiteSpace(ldHint))
            return ldHint;

        var trimmed = ldHint.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            Path.EndsInDirectorySeparator(trimmed))
        {
            return trimmed;
        }

        return trimmed + Path.DirectorySeparatorChar;
    }

    private static bool PathsReferToSameDirectory(string dirPath, string candidatePath)
    {
        var normalizedDir = Path.TrimEndingDirectorySeparator(dirPath.Trim());
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(candidatePath.Trim());
        if (string.Equals(normalizedDir, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
            return true;

        var candidateParent = Path.GetDirectoryName(normalizedCandidate);
        return !string.IsNullOrWhiteSpace(candidateParent) &&
               string.Equals(normalizedDir, Path.TrimEndingDirectorySeparator(candidateParent), StringComparison.OrdinalIgnoreCase);
    }
}

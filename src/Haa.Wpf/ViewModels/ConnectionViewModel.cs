using System.Collections.ObjectModel;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

/// <summary>
/// Global single-source ConnectionViewModel shared by:
/// 1) Startup Task gear panel ("启动游戏")
/// 2) Settings -> Connection section
/// 3) Toolbox -> Screenshot test
/// Guarantees instant synchronization and eliminates triple-state conflicts.
/// </summary>
public sealed class ConnectionViewModel : ObservableObject
{
    private readonly ConfigStore _configStore;
    private readonly EmulatorDiscovery _discovery;
    private readonly IMaaRuntimeFactory _runtimeFactory;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;

    private HaaProfile _profile;
    private DiscoveredDevice? _selectedDetectedDevice;
    private bool _isBusy;
    private string _statusMessage = "";
    private bool _statusIsError;

    public ObservableCollection<DiscoveredDevice> DetectedDevices { get; } = [];
    public ObservableCollection<string> RecentAddresses { get; } = [];
    public ObservableCollection<InterfaceResourceConfig> AvailableResources { get; } = [];
    public IReadOnlyList<string> PresetOptions { get; } =
    [
        "自动识别",
        "雷电模拟器",
        "MuMu 模拟器 12",
        "蓝叠模拟器 (BlueStacks)",
        "夜神模拟器",
        "逍遥模拟器",
        "AVD / ModAVD",
        "Androws",
        "WSA / 通用 ADB"
    ];

    public IReadOnlyList<LabeledOption> TouchModeOptions { get; } =
    [
        new("Auto", "自动 (推荐)"),
        new("MiniTouch", "MiniTouch"),
        new("MaaTouch", "MaaTouch"),
        new("AdbShell", "ADB Shell"),
        new("EmulatorExtras", "增强触控 (MuMu 12 / ModAVD / Androws)"),
    ];

    private string _benchmarkSummary = "截图耗时 min/avg/max(ms): --- / --- / ---";

    public ConnectionViewModel(
        ConfigStore configStore,
        InterfaceDocument interfaceDoc,
        EmulatorDiscovery discovery,
        IMaaRuntimeFactory runtimeFactory,
        IUiDispatcher dispatcher,
        IDialogService dialogs)
    {
        _configStore = configStore;
        _discovery = discovery;
        _runtimeFactory = runtimeFactory;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _profile = _configStore.Current.GetActiveProfile();

        foreach (var r in interfaceDoc.Resources)
            AvailableResources.Add(r);

        SyncRecentAddressesFromProfile();

        DetectDevicesCommand = new AsyncRelayCommand(DetectDevicesAsync, () => !IsBusy);
        BrowseAdbCommand = new RelayCommand(BrowseAdb);
        BrowseEmulatorCommand = new RelayCommand(BrowseEmulator);
        TestLaunchEmulatorCommand = new RelayCommand(TestLaunchEmulator);
        TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync, () => !IsBusy);
        BenchmarkScreencapCommand = new AsyncRelayCommand(BenchmarkScreencapAsync, () => !IsBusy);
        ApplySelectedDeviceCommand = new RelayCommand(ApplySelectedDevice, () => SelectedDetectedDevice is not null);
        RemoveRecentAddressCommand = new RelayCommand<string>(RemoveRecentAddress);
    }

    public AsyncRelayCommand DetectDevicesCommand { get; }
    public RelayCommand BrowseAdbCommand { get; }
    public RelayCommand BrowseEmulatorCommand { get; }
    public RelayCommand TestLaunchEmulatorCommand { get; }
    public AsyncRelayCommand TestConnectionCommand { get; }
    public AsyncRelayCommand BenchmarkScreencapCommand { get; }
    public RelayCommand ApplySelectedDeviceCommand { get; }
    public RelayCommand<string> RemoveRecentAddressCommand { get; }

    public void BindProfile(HaaProfile profile)
    {
        _profile = profile;
        SyncRecentAddressesFromProfile();
        OnPropertyChanged(nameof(PresetName));
        OnPropertyChanged(nameof(AdbPath));
        OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(EmulatorPath));
        OnPropertyChanged(nameof(EmulatorArgs));
        OnPropertyChanged(nameof(LdExtrasEnabled));
        OnPropertyChanged(nameof(LdInstallDir));
        OnPropertyChanged(nameof(LdManualIndex));
        OnPropertyChanged(nameof(LdIndex));
        OnPropertyChanged(nameof(MumuExtrasEnabled));
        OnPropertyChanged(nameof(MumuInstallDir));
        OnPropertyChanged(nameof(MumuIndex));
        OnPropertyChanged(nameof(AvdExtrasEnabled));
        OnPropertyChanged(nameof(ModAvdExtrasEnabled));
        OnPropertyChanged(nameof(ModAvdInstallDir));
        OnPropertyChanged(nameof(AndrowsExtrasEnabled));
        OnPropertyChanged(nameof(TouchMode));
        OnPropertyChanged(nameof(LaunchEmulatorOnConnectFail));
        OnPropertyChanged(nameof(RestartAdbServerOnFail));
        OnPropertyChanged(nameof(KillAdbOnExit));
        OnPropertyChanged(nameof(AutoLaunchEmulatorOnStart));
        OnPropertyChanged(nameof(IsLdSectionVisible));
        OnPropertyChanged(nameof(IsMumuSectionVisible));
        OnPropertyChanged(nameof(IsAvdSectionVisible));
        OnPropertyChanged(nameof(IsAndrowsSectionVisible));
        OnPropertyChanged(nameof(ConnectTimeoutSeconds));
        OnPropertyChanged(nameof(EmulatorLaunchWaitSeconds));
        OnPropertyChanged(nameof(AutoDetectOnStart));
        OnPropertyChanged(nameof(ResourceName));
        OnPropertyChanged(nameof(DisplayAddress));
    }

    public string PresetName
    {
        get => MapPresetToDisplay(_profile.Connection.PresetName);
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "自动识别" : value;
            if (MapPresetToDisplay(_profile.Connection.PresetName) == normalized) return;
            _profile.Connection.PresetName = normalized;
            if (normalized == "雷电模拟器" && !LdExtrasEnabled)
                LdExtrasEnabled = true;
            else if (normalized == "MuMu 模拟器 12" && !MumuExtrasEnabled)
                MumuExtrasEnabled = true;
            OnPropertyChanged(nameof(PresetName));
            OnPropertyChanged(nameof(IsLdSectionVisible));
            OnPropertyChanged(nameof(IsMumuSectionVisible));
            OnPropertyChanged(nameof(IsAvdSectionVisible));
            OnPropertyChanged(nameof(IsAndrowsSectionVisible));
            _configStore.ScheduleSave();
        }
    }

    public bool IsLdSectionVisible => PresetName is "自动识别" or "雷电模拟器" || LdExtrasEnabled;
    public bool IsMumuSectionVisible => PresetName is "自动识别" or "MuMu 模拟器 12" || MumuExtrasEnabled;
    public bool IsAvdSectionVisible => PresetName == "AVD / ModAVD" || AvdExtrasEnabled || ModAvdExtrasEnabled;
    public bool IsAndrowsSectionVisible => PresetName == "Androws" || AndrowsExtrasEnabled;

    private static string MapPresetToDisplay(string? preset) => preset switch
    {
        null or "" or "Auto" => "自动识别",
        "LDPlayer" => "雷电模拟器",
        "MuMu" or "MuMu 模拟器" or "MuMu12" => "MuMu 模拟器 12",
        "BlueStacks" => "蓝叠模拟器 (BlueStacks)",
        "Nox" => "夜神模拟器",
        "MEmu" => "逍遥模拟器",
        "AVD" or "ModAVD" => "AVD / ModAVD",
        "Androws" => "Androws",
        "Custom" or "通用 ADB" or "WSA" => "WSA / 通用 ADB",
        _ => preset
    };

    private void SyncRecentAddressesFromProfile()
    {
        RecentAddresses.Clear();
        foreach (var addr in _profile.Connection.RecentAddresses.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
            RecentAddresses.Add(addr);
        if (!string.IsNullOrWhiteSpace(_profile.Connection.Address) &&
            !RecentAddresses.Contains(_profile.Connection.Address, StringComparer.OrdinalIgnoreCase))
        {
            RecentAddresses.Insert(0, _profile.Connection.Address);
        }
    }

    public void RememberAddress(string? addr)
    {
        if (string.IsNullOrWhiteSpace(addr)) return;
        var clean = addr.Trim();
        var existingIdx = -1;
        for (int i = 0; i < RecentAddresses.Count; i++)
        {
            if (string.Equals(RecentAddresses[i], clean, StringComparison.OrdinalIgnoreCase))
            {
                existingIdx = i;
                break;
            }
        }
        if (existingIdx > 0)
            RecentAddresses.Move(existingIdx, 0);
        else if (existingIdx < 0)
            RecentAddresses.Insert(0, clean);

        while (RecentAddresses.Count > 10)
            RecentAddresses.RemoveAt(RecentAddresses.Count - 1);

        _profile.Connection.RecentAddresses = [.. RecentAddresses];
        _configStore.ScheduleSave();
    }

    private void RemoveRecentAddress(string? addr)
    {
        if (string.IsNullOrWhiteSpace(addr)) return;
        for (int i = RecentAddresses.Count - 1; i >= 0; i--)
        {
            if (string.Equals(RecentAddresses[i], addr, StringComparison.OrdinalIgnoreCase))
                RecentAddresses.RemoveAt(i);
        }
        _profile.Connection.RecentAddresses = [.. RecentAddresses];
        _configStore.ScheduleSave();
    }

    public string AdbPath
    {
        get => _profile.Connection.AdbPath;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.AdbPath == v) return;
            _profile.Connection.AdbPath = v;
            OnPropertyChanged(nameof(AdbPath));
            _configStore.ScheduleSave();
        }
    }

    public string Address
    {
        get => _profile.Connection.Address;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.Address == v) return;
            _profile.Connection.Address = v;
            OnPropertyChanged(nameof(Address));
            OnPropertyChanged(nameof(DisplayAddress));
            _configStore.ScheduleSave();
        }
    }

    public string DisplayAddress => string.IsNullOrWhiteSpace(Address) ? "未配置设备" : Address;

    public string EmulatorPath
    {
        get => _profile.Connection.EmulatorPath;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.EmulatorPath == v) return;
            _profile.Connection.EmulatorPath = v;
            OnPropertyChanged(nameof(EmulatorPath));
            _configStore.ScheduleSave();
        }
    }

    public string EmulatorArgs
    {
        get => _profile.Connection.EmulatorArgs;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.EmulatorArgs == v) return;
            _profile.Connection.EmulatorArgs = v;
            OnPropertyChanged(nameof(EmulatorArgs));
            _configStore.ScheduleSave();
        }
    }

    public bool LdExtrasEnabled
    {
        get => _profile.Connection.LdExtrasEnabled;
        set
        {
            if (_profile.Connection.LdExtrasEnabled == value) return;
            _profile.Connection.LdExtrasEnabled = value;
            OnPropertyChanged(nameof(LdExtrasEnabled));
            OnPropertyChanged(nameof(IsLdSectionVisible));
            _configStore.ScheduleSave();
        }
    }

    public string LdInstallDir
    {
        get => _profile.Connection.LdInstallDir;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.LdInstallDir == v) return;
            _profile.Connection.LdInstallDir = v;
            OnPropertyChanged(nameof(LdInstallDir));
            _configStore.ScheduleSave();
        }
    }

    public bool LdManualIndex
    {
        get => _profile.Connection.LdManualIndex;
        set
        {
            if (_profile.Connection.LdManualIndex == value) return;
            _profile.Connection.LdManualIndex = value;
            OnPropertyChanged(nameof(LdManualIndex));
            _configStore.ScheduleSave();
        }
    }

    public int LdIndex
    {
        get => _profile.Connection.LdIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 32);
            if (_profile.Connection.LdIndex == clamped) return;
            _profile.Connection.LdIndex = clamped;
            OnPropertyChanged(nameof(LdIndex));
            _configStore.ScheduleSave();
        }
    }

    public bool MumuExtrasEnabled
    {
        get => _profile.Connection.MumuExtrasEnabled;
        set
        {
            if (_profile.Connection.MumuExtrasEnabled == value) return;
            _profile.Connection.MumuExtrasEnabled = value;
            OnPropertyChanged(nameof(MumuExtrasEnabled));
            OnPropertyChanged(nameof(IsMumuSectionVisible));
            _configStore.ScheduleSave();
        }
    }

    public string MumuInstallDir
    {
        get => _profile.Connection.MumuInstallDir;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.MumuInstallDir == v) return;
            _profile.Connection.MumuInstallDir = v;
            OnPropertyChanged(nameof(MumuInstallDir));
            _configStore.ScheduleSave();
        }
    }

    public int MumuIndex
    {
        get => _profile.Connection.MumuIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 32);
            if (_profile.Connection.MumuIndex == clamped) return;
            _profile.Connection.MumuIndex = clamped;
            OnPropertyChanged(nameof(MumuIndex));
            _configStore.ScheduleSave();
        }
    }

    public bool AvdExtrasEnabled
    {
        get => _profile.Connection.AvdExtrasEnabled;
        set
        {
            if (_profile.Connection.AvdExtrasEnabled == value) return;
            _profile.Connection.AvdExtrasEnabled = value;
            OnPropertyChanged(nameof(AvdExtrasEnabled));
            OnPropertyChanged(nameof(IsAvdSectionVisible));
            _configStore.ScheduleSave();
        }
    }

    public bool ModAvdExtrasEnabled
    {
        get => _profile.Connection.ModAvdExtrasEnabled;
        set
        {
            if (_profile.Connection.ModAvdExtrasEnabled == value) return;
            _profile.Connection.ModAvdExtrasEnabled = value;
            OnPropertyChanged(nameof(ModAvdExtrasEnabled));
            OnPropertyChanged(nameof(IsAvdSectionVisible));
            _configStore.ScheduleSave();
        }
    }

    public string ModAvdInstallDir
    {
        get => _profile.Connection.ModAvdInstallDir;
        set
        {
            var v = value ?? "";
            if (_profile.Connection.ModAvdInstallDir == v) return;
            _profile.Connection.ModAvdInstallDir = v;
            OnPropertyChanged(nameof(ModAvdInstallDir));
            _configStore.ScheduleSave();
        }
    }

    public bool AndrowsExtrasEnabled
    {
        get => _profile.Connection.AndrowsExtrasEnabled;
        set
        {
            if (_profile.Connection.AndrowsExtrasEnabled == value) return;
            _profile.Connection.AndrowsExtrasEnabled = value;
            OnPropertyChanged(nameof(AndrowsExtrasEnabled));
            OnPropertyChanged(nameof(IsAndrowsSectionVisible));
            _configStore.ScheduleSave();
        }
    }

    public string TouchMode
    {
        get => string.IsNullOrWhiteSpace(_profile.Connection.TouchMode) ? "Auto" : _profile.Connection.TouchMode;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "Auto" : value;
            if (_profile.Connection.TouchMode == v) return;
            _profile.Connection.TouchMode = v;
            OnPropertyChanged(nameof(TouchMode));
            _configStore.ScheduleSave();
        }
    }

    public bool LaunchEmulatorOnConnectFail
    {
        get => _profile.Connection.LaunchEmulatorOnConnectFail;
        set
        {
            if (_profile.Connection.LaunchEmulatorOnConnectFail == value) return;
            _profile.Connection.LaunchEmulatorOnConnectFail = value;
            OnPropertyChanged(nameof(LaunchEmulatorOnConnectFail));
            _configStore.ScheduleSave();
        }
    }

    public bool RestartAdbServerOnFail
    {
        get => _profile.Connection.RestartAdbServerOnFail;
        set
        {
            if (_profile.Connection.RestartAdbServerOnFail == value) return;
            _profile.Connection.RestartAdbServerOnFail = value;
            OnPropertyChanged(nameof(RestartAdbServerOnFail));
            _configStore.ScheduleSave();
        }
    }

    public bool KillAdbOnExit
    {
        get => _profile.Connection.KillAdbOnExit;
        set
        {
            if (_profile.Connection.KillAdbOnExit == value) return;
            _profile.Connection.KillAdbOnExit = value;
            OnPropertyChanged(nameof(KillAdbOnExit));
            _configStore.ScheduleSave();
        }
    }

    public bool AutoLaunchEmulatorOnStart
    {
        get => _profile.Connection.AutoLaunchEmulatorOnStart;
        set
        {
            if (_profile.Connection.AutoLaunchEmulatorOnStart == value) return;
            _profile.Connection.AutoLaunchEmulatorOnStart = value;
            OnPropertyChanged(nameof(AutoLaunchEmulatorOnStart));
            _configStore.ScheduleSave();
        }
    }

    public string BenchmarkSummary
    {
        get => _benchmarkSummary;
        private set => SetProperty(ref _benchmarkSummary, value);
    }

    public int ConnectTimeoutSeconds
    {
        get => _profile.Connection.ConnectTimeoutSeconds;
        set
        {
            var clamped = Math.Clamp(value, 3, 120);
            if (_profile.Connection.ConnectTimeoutSeconds == clamped) return;
            _profile.Connection.ConnectTimeoutSeconds = clamped;
            OnPropertyChanged(nameof(ConnectTimeoutSeconds));
            _configStore.ScheduleSave();
        }
    }

    public int EmulatorLaunchWaitSeconds
    {
        get => _profile.Connection.EmulatorLaunchWaitSeconds;
        set
        {
            var clamped = Math.Clamp(value, 5, 120);
            if (_profile.Connection.EmulatorLaunchWaitSeconds == clamped) return;
            _profile.Connection.EmulatorLaunchWaitSeconds = clamped;
            OnPropertyChanged(nameof(EmulatorLaunchWaitSeconds));
            _configStore.ScheduleSave();
        }
    }

    public bool AutoDetectOnStart
    {
        get => _profile.Connection.AutoDetectOnStart;
        set
        {
            if (_profile.Connection.AutoDetectOnStart == value) return;
            _profile.Connection.AutoDetectOnStart = value;
            OnPropertyChanged(nameof(AutoDetectOnStart));
            _configStore.ScheduleSave();
        }
    }

    public string ResourceName
    {
        get => _profile.Resource;
        set
        {
            var v = value ?? "";
            if (_profile.Resource == v) return;
            _profile.Resource = v;
            OnPropertyChanged(nameof(ResourceName));
            _configStore.ScheduleSave();
        }
    }

    /// <summary>
    /// Separate device selector (NEVER dual-bound to editable Address Text!).
    /// Selecting a detected device explicitly copies its fields into AdbPath/Address/EmulatorPath.
    /// </summary>
    public DiscoveredDevice? SelectedDetectedDevice
    {
        get => _selectedDetectedDevice;
        set
        {
            if (!SetProperty(ref _selectedDetectedDevice, value)) return;
            ApplySelectedDeviceCommand.RaiseCanExecuteChanged();
            if (value is not null)
                ApplySelectedDevice();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            DetectDevicesCommand.RaiseCanExecuteChanged();
            TestConnectionCommand.RaiseCanExecuteChanged();
            BenchmarkScreencapCommand.RaiseCanExecuteChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public async Task DetectDevicesAsync()
    {
        IsBusy = true;
        SetStatus("正在扫描运行中模拟器与本地安装...", isError: false);

        try
        {
            var currentAdb = AdbPath;
            var found = await Task.Run(() => _discovery.DiscoverAsync(currentAdb));

            _dispatcher.Invoke(() =>
            {
                DetectedDevices.Clear();
                foreach (var d in found)
                {
                    DetectedDevices.Add(d);
                    RememberAddress(d.Address);
                }

                if (found.Count == 0)
                {
                    SetStatus("未检测到模拟器或 ADB 设备，请启动模拟器或手动选择 ADB 路径。", isError: true);
                    return;
                }

                // Prefer matching current address, else first online device, else first discovered.
                var preferred = found.FirstOrDefault(d => string.Equals(d.Address, Address, StringComparison.OrdinalIgnoreCase))
                             ?? found.FirstOrDefault(d => d.IsOnline)
                             ?? found[0];

                // Protect manual user input: only auto-fill blank fields!
                var changed = EmulatorDiscovery.ApplyDiscoveredDeviceSafely(_profile.Connection, preferred, forceOverwrite: false);
                if (changed)
                {
                    OnPropertyChanged(nameof(AdbPath));
                    OnPropertyChanged(nameof(Address));
                    OnPropertyChanged(nameof(EmulatorPath));
                    OnPropertyChanged(nameof(DisplayAddress));
                    _configStore.ScheduleSave();
                }

                // Only pre-select the dropdown item if it actually matches the current Address;
                // otherwise leave SelectedDetectedDevice null so clicking the item applies it cleanly!
                var matchedCurrent = found.FirstOrDefault(d => string.Equals(d.Address, Address, StringComparison.OrdinalIgnoreCase));
                _selectedDetectedDevice = matchedCurrent;
                OnPropertyChanged(nameof(SelectedDetectedDevice));
                ApplySelectedDeviceCommand.RaiseCanExecuteChanged();

                var onlineCount = found.Count(d => d.IsOnline);
                SetStatus($"已发现 {found.Count} 个设备（在线 {onlineCount} 个）。", isError: false);
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => SetStatus($"检测失败：{ex.Message}", isError: true));
        }
        finally
        {
            _dispatcher.Invoke(() => IsBusy = false);
        }
    }

    private void ApplySelectedDevice()
    {
        if (_selectedDetectedDevice is null) return;
        AdbPath = _selectedDetectedDevice.AdbPath;
        Address = _selectedDetectedDevice.Address;
        RememberAddress(_selectedDetectedDevice.Address);
        if (!string.IsNullOrWhiteSpace(_selectedDetectedDevice.EmulatorPath))
            EmulatorPath = _selectedDetectedDevice.EmulatorPath;
        if (_selectedDetectedDevice.LdIndex.HasValue)
            LdIndex = _selectedDetectedDevice.LdIndex.Value;
        SetStatus($"已应用设备：{_selectedDetectedDevice.Name}", isError: false);
    }

    private void BrowseAdb()
    {
        var initialDir = !string.IsNullOrWhiteSpace(AdbPath) ? Path.GetDirectoryName(AdbPath) : null;
        var picked = _dialogs.PickFile("选择 ADB 可执行文件", "ADB 程序 (*.exe)|*.exe|所有文件 (*.*)|*.*", initialDir);
        if (string.IsNullOrWhiteSpace(picked))
            return;

        var fileName = Path.GetFileName(picked);
        if (!fileName.Contains("adb", StringComparison.OrdinalIgnoreCase))
        {
            var proceed = _dialogs.Confirm(
                "确认 ADB 路径",
                $"所选文件为 \"{fileName}\"，文件名不包含 adb，确认仍要将其设为 ADB 路径吗？");
            if (!proceed)
                return;
        }

        AdbPath = picked;
        SetStatus($"已选择 ADB：{picked}", isError: false);
    }

    private void BrowseEmulator()
    {
        var initialDir = !string.IsNullOrWhiteSpace(EmulatorPath) ? Path.GetDirectoryName(EmulatorPath) : null;
        var picked = _dialogs.PickFile("选择模拟器启动程序", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*", initialDir);
        if (string.IsNullOrWhiteSpace(picked))
            return;

        EmulatorPath = picked;
        SetStatus($"已选择模拟器：{picked}", isError: false);
    }

    private void TestLaunchEmulator()
    {
        if (string.IsNullOrWhiteSpace(EmulatorPath) || !File.Exists(EmulatorPath))
        {
            SetStatus("请先选择有效的模拟器程序路径。", isError: true);
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = EmulatorPath,
                Arguments = EmulatorArgs ?? "",
                UseShellExecute = true
            });
            SetStatus($"已尝试启动：{Path.GetFileName(EmulatorPath)}", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"启动失败：{ex.Message}", isError: true);
        }
    }

    public async Task BenchmarkScreencapAsync()
    {
        if (string.IsNullOrWhiteSpace(AdbPath) || string.IsNullOrWhiteSpace(Address))
        {
            SetStatus("请先填写 ADB 路径和设备地址。", isError: true);
            return;
        }

        IsBusy = true;
        BenchmarkSummary = "截图测试中...";
        try
        {
            var adb = AdbPath.Trim();
            var addr = Address.Trim();
            var conn = _profile.Connection;
            var timeout = TimeSpan.FromSeconds(Math.Clamp(ConnectTimeoutSeconds, 3, 30));

            var (ok, minMs, avgMs, maxMs, dimText) = await Task.Run(async () =>
            {
                if (EmulatorDiscovery.IsTcpAddress(addr))
                    await _discovery.EnsureTcpConnectedAsync(adb, addr);

                string? ldDir = null;
                int? ldPid = null;
                if (conn.LdExtrasEnabled)
                    (ldDir, ldPid) = await _discovery.ResolveLdPlayerPidAsync(adb, !string.IsNullOrWhiteSpace(conn.LdInstallDir) ? conn.LdInstallDir : conn.EmulatorPath, conn.LdIndex);

                string? mumuDir = conn.MumuExtrasEnabled
                    ? _discovery.ResolveMuMuInstallDir(conn.MumuInstallDir, adb, conn.EmulatorPath)
                    : null;
                var mumuIdx = conn.MumuIndex > 0 ? conn.MumuIndex : EmulatorDiscovery.InferMuMuIndexFromAddress(addr, 0);

                var extrasConfigured =
                    (conn.LdExtrasEnabled && ldPid is > 0 && !string.IsNullOrWhiteSpace(ldDir)) ||
                    (conn.MumuExtrasEnabled && !string.IsNullOrWhiteSpace(mumuDir)) ||
                    conn.AvdExtrasEnabled ||
                    (conn.ModAvdExtrasEnabled && !string.IsNullOrWhiteSpace(conn.ModAvdInstallDir)) ||
                    conn.AndrowsExtrasEnabled;

                var extraJson = NativeMaaSession.BuildAdbExtraConfigJson(
                    ldExtrasEnabled: conn.LdExtrasEnabled, ldInstallDir: ldDir, ldPid: ldPid, ldIndex: conn.LdIndex,
                    mumuExtrasEnabled: conn.MumuExtrasEnabled, mumuInstallDir: mumuDir, mumuIndex: mumuIdx,
                    avdExtrasEnabled: conn.AvdExtrasEnabled,
                    modAvdExtrasEnabled: conn.ModAvdExtrasEnabled, modAvdInstallDir: conn.ModAvdInstallDir,
                    androwsExtrasEnabled: conn.AndrowsExtrasEnabled);

                using var session = _runtimeFactory.CreateSession();
                var connected = await session.ConnectControllerAsync(new MaaConnectOptions(
                    AdbPath: adb,
                    Address: addr,
                    ScreencapMethods: NativeMaaSession.ResolveScreencapMethodMask(conn, extrasConfigured),
                    InputMethods: NativeMaaSession.ResolveInputMethodMask(conn),
                    ConfigJson: extraJson,
                    Timeout: timeout));
                if (!connected) return (false, 0L, 0L, 0L, "");

                var samples = new List<long>(5);
                string dim = "";
                for (int i = 0; i < 5; i++)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var frame = await session.CaptureScreenAsync();
                    sw.Stop();
                    if (frame is not null)
                    {
                        samples.Add(sw.ElapsedMilliseconds);
                        dim = $"{frame.Width}×{frame.Height}";
                    }
                }
                if (samples.Count == 0) return (false, 0L, 0L, 0L, "");
                return (true, samples.Min(), (long)Math.Round(samples.Average()), samples.Max(), dim);
            });

            _dispatcher.Invoke(() =>
            {
                if (ok)
                {
                    BenchmarkSummary = $"截图耗时 min/avg/max(ms): {minMs} / {avgMs} / {maxMs} ({dimText})";
                    SetStatus($"截图测试完成（平均 {avgMs} ms）", isError: false);
                    _dialogs.ShowToast("HAA", $"截图测试完成：平均 {avgMs} ms ({dimText})", systemNotify: false);
                }
                else
                {
                    BenchmarkSummary = "截图耗时 min/avg/max(ms): --- / --- / ---";
                    SetStatus("截图测试失败，请确认设备已连接。", isError: true);
                    _dialogs.ShowToast("截图测试失败", "请确认设备已连接", isError: true, systemNotify: false);
                }
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                BenchmarkSummary = "截图耗时 min/avg/max(ms): --- / --- / ---";
                SetStatus($"截图测试异常：{ex.Message}", isError: true);
            });
        }
        finally
        {
            _dispatcher.Invoke(() => IsBusy = false);
        }
    }

    public async Task TestConnectionAsync()
    {
        if (string.IsNullOrWhiteSpace(AdbPath) || string.IsNullOrWhiteSpace(Address))
        {
            SetStatus("请先填写 ADB 路径和设备地址。", isError: true);
            return;
        }

        IsBusy = true;
        SetStatus($"正在测试连接 {Address}...", isError: false);
        try
        {
            var adb = AdbPath.Trim();
            var addr = Address.Trim();
            var timeout = TimeSpan.FromSeconds(Math.Clamp(ConnectTimeoutSeconds, 3, 30));

            var (ok, res) = await Task.Run(async () =>
            {
                if (EmulatorDiscovery.IsTcpAddress(addr))
                    await _discovery.EnsureTcpConnectedAsync(adb, addr);

                using var session = _runtimeFactory.CreateSession();
                var connected = await session.ConnectControllerAsync(new MaaConnectOptions(
                    AdbPath: adb,
                    Address: addr,
                    Timeout: timeout));
                return (connected, connected ? session.GetResolution() : null);
            });

            _dispatcher.Invoke(() =>
            {
                if (ok)
                {
                    RememberAddress(addr);
                    var dim = res is not null ? $"（分辨率 {res.Value.Width}×{res.Value.Height}）" : "";
                    SetStatus($"连接成功：{addr}{dim}", isError: false);
                    _dialogs.ShowToast("HAA", $"设备连接成功：{addr}{dim}", systemNotify: false);
                }
                else
                {
                    SetStatus($"连接失败：{addr}，请确认模拟器已开启 ADB 调试。", isError: true);
                    _dialogs.ShowToast("连接失败", $"{addr} 无法连接，请检查 ADB 调试", isError: true, systemNotify: false);
                }
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => SetStatus($"连接异常：{ex.Message}", isError: true));
        }
        finally
        {
            _dispatcher.Invoke(() => IsBusy = false);
        }
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        StatusIsError = isError;
    }
}

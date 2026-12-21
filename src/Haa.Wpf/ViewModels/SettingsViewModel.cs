using System.Collections.ObjectModel;
using System.IO.Compression;
using Haa.Core;
using Haa.Core.Config;
using Haa.Core.Interface;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public sealed record LabeledOption(string Value, string Label);
public sealed record AccentColorPreset(string Name, string Hex);

public sealed class ScheduleSlotViewModel : ObservableObject
{
    private readonly ScheduleSlotConfig _model;
    private readonly Action _onChanged;

    public int Index { get; }
    public string Label => $"定时 {Index + 1}";

    public ScheduleSlotViewModel(int index, ScheduleSlotConfig model, Action onChanged)
    {
        Index = index;
        _model = model;
        _onChanged = onChanged;
    }

    public bool Enabled
    {
        get => _model.Enabled;
        set
        {
            if (_model.Enabled == value) return;
            _model.Enabled = value;
            OnPropertyChanged(nameof(Enabled));
            _onChanged();
        }
    }

    public string HourText
    {
        get => Math.Clamp(_model.Hour, 0, 23).ToString("D2");
        set
        {
            if (int.TryParse((value ?? "").Trim(), out var h))
            {
                var clamped = Math.Clamp(h, 0, 23);
                if (_model.Hour != clamped)
                {
                    _model.Hour = clamped;
                    _onChanged();
                }
            }
            OnPropertyChanged(nameof(HourText));
        }
    }

    public string MinuteText
    {
        get => Math.Clamp(_model.Minute, 0, 59).ToString("D2");
        set
        {
            if (int.TryParse((value ?? "").Trim(), out var m))
            {
                var clamped = Math.Clamp(m, 0, 59);
                if (_model.Minute != clamped)
                {
                    _model.Minute = clamped;
                    _onChanged();
                }
            }
            OnPropertyChanged(nameof(MinuteText));
        }
    }

    public string ProfileId
    {
        get => string.IsNullOrWhiteSpace(_model.ProfileId) ? "default" : _model.ProfileId;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "default" : value;
            if (string.Equals(_model.ProfileId, next, StringComparison.Ordinal)) return;
            _model.ProfileId = next;
            OnPropertyChanged(nameof(ProfileId));
            _onChanged();
        }
    }
}

public sealed class SettingsCategoryItem : ObservableObject
{
    private bool _isVisible = true;
    private bool _isHighlighted;

    public string Key { get; }
    public string Title { get; }
    public string Keywords { get; }
    public bool IsAdvanced { get; }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }

    public SettingsCategoryItem(string key, string title, string keywords, bool isAdvanced = false)
    {
        Key = key;
        Title = title;
        Keywords = keywords;
        IsAdvanced = isAdvanced;
    }
}

/// <summary>
/// Tab 4 ("设置"):
/// Left column: SearchBox + Category list (clicking smooth-scrolls right panel) + Show/Hide Advanced Settings toggle.
/// Right column: Collapsible MAA-style cards with `?` tooltips, wallpaper/motion controls, log archive export, and advanced settings.
/// </summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly string _appRoot;
    private readonly ConfigStore _configStore;
    private readonly InterfaceDocument _interfaceDoc;
    private readonly UpdateService _updateService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;
    private readonly IDebugRetentionPolicyService _retentionPolicy;
    private readonly Action<HaaProfile> _onProfileSwitched;
    private readonly Action<string> _onThemeChanged;
    private readonly Action<string>? _onAccentColorChanged;
    private readonly Action<string> _onUpdateBannerChanged;
    private readonly Action? _onUiPreferencesChanged;
    private readonly IScheduledTaskCommandRunner? _scheduledTaskCommandRunner;
    private readonly Func<string>? _exePathProvider;
    private readonly SemaphoreSlim _scheduleSyncGate = new(1, 1);
    private readonly ResourceHotfixHintStore _hotfixHintStore;
    private int _disposed;

    private string _searchQuery = "";
    private string _accentColorInput = "#F0A020";
    private bool _showAdvancedSettings;
    private SettingsCategoryItem? _selectedCategory;
    private HaaProfile _activeProfile;

    private bool _isCheckingUpdate;
    private bool _isDownloadingUpdate;
    private double _downloadProgress;
    private string _updateStatus = "";
    private string _feedbackStatus = "";
    private string _scheduleSyncStatus = "";
    private Task<WakeTaskSyncResult>? _lastScheduleSyncTask;
    private string _resourceVersionOverride = "";
    private UpdateCheckResult? _lastCheckResult;
    private UpdateCheckResult? _lastResourceCheckResult;
    private CombinedUpdateCheckResult? _lastCombinedCheckResult;
    private DeferredResourceHotfixHint? _deferredResourceHotfix;
    private string _deferredResourceHotfixNotice = "";

    public ConnectionViewModel Connection { get; }
    public ObservableCollection<SettingsCategoryItem> Categories { get; } = [];
    public ObservableCollection<HaaProfile> Profiles { get; } = [];
    public ObservableCollection<ScheduleSlotViewModel> ScheduleSlots { get; } = [];

    public IReadOnlyList<LabeledOption> InferenceBackendChoices { get; } =
    [
        new("Auto", "自动 (推荐)"),
        new("DirectML", "DirectML (GPU)"),
        new("WebGPU", "WebGPU"),
        new("CPU", "CPU")
    ];

    public IReadOnlyList<LabeledOption> ThemeChoices { get; } =
    [
        new("Light", "浅色"),
        new("Dark", "深色"),
        new("System", "与系统同步")
    ];

    public IReadOnlyList<AccentColorPreset> AccentColorPresets { get; } =
    [
        new("琥珀橙", "#F0A020"),
        new("晴空蓝", "#2563EB"),
        new("翡翠绿", "#10B981"),
        new("紫罗兰", "#7C3AED"),
        new("蔷薇红", "#E11D48"),
        new("青碧色", "#0D9488"),
        new("靛青蓝", "#4F46E5"),
        new("珊瑚橙", "#EA580C"),
    ];

    public IReadOnlyList<LabeledOption> TransitionSpeedChoices { get; } =
    [
        new("Normal", "原速"),
        new("Fast", "快速"),
        new("None", "关闭")
    ];

    public IReadOnlyList<LabeledOption> StretchModeChoices { get; } =
    [
        new("UniformToFill", "拉伸填充"),
        new("Uniform", "等比适应"),
        new("Fill", "铺满窗口"),
        new("None", "原始大小")
    ];

    public IReadOnlyList<string> LogDateFormatChoices { get; } =
    [
        "HH:mm:ss",
        "HH:mm:ss.fff",
        "MM-dd HH:mm:ss"
    ];

    public IReadOnlyList<string> ChannelOptions { get; } = ["stable", "beta", "canary"];

    public IReadOnlyList<LabeledOption> ChannelChoices { get; } =
    [
        new("stable", "正式版 (Stable)"),
        new("beta", "公测版 (Beta)"),
        new("canary", "金丝雀版 (Canary)"),
    ];

    public IReadOnlyList<LabeledOption> LanguageChoices { get; } =
    [
        new("zh_cn", "简体中文"),
        new("zh_tw", "繁體中文"),
        new("ja_jp", "日本語"),
        new("en_us", "English"),
    ];

    public string HostVersion => HaaCoreInfo.ArchitectureVersion;
    public string ResourceVersion => string.IsNullOrWhiteSpace(_resourceVersionOverride) ? _interfaceDoc.Version : _resourceVersionOverride;
    public string ProductDescription => string.IsNullOrWhiteSpace(_interfaceDoc.Description)
        ? "HAA 原生 WPF + MaaFramework 同进程轻量化客户端"
        : _interfaceDoc.Description;

    public event Action<string>? ScrollToSectionRequested;

    public SettingsViewModel(
        string appRoot,
        ConfigStore configStore,
        InterfaceDocument interfaceDoc,
        ConnectionViewModel connection,
        UpdateService updateService,
        IUiDispatcher dispatcher,
        IDialogService dialogs,
        Action<HaaProfile> onProfileSwitched,
        Action<string> onThemeChanged,
        Action<string> onUpdateBannerChanged,
        Action? onUiPreferencesChanged = null,
        Action<string>? onAccentColorChanged = null,
        IScheduledTaskCommandRunner? scheduledTaskCommandRunner = null,
        Func<string>? exePathProvider = null,
        IDebugRetentionPolicyService? retentionPolicy = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _hotfixHintStore = new ResourceHotfixHintStore(_appRoot);
        _configStore = configStore;
        _interfaceDoc = interfaceDoc;
        Connection = connection;
        _updateService = updateService;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _retentionPolicy = retentionPolicy ?? DebugRetentionPolicyService.FromAppRoot(configStore, _appRoot);
        _retentionPolicy.PolicyChanged += OnRetentionPolicyChanged;
        _onProfileSwitched = onProfileSwitched;
        _onThemeChanged = onThemeChanged;
        _onAccentColorChanged = onAccentColorChanged;
        _onUpdateBannerChanged = onUpdateBannerChanged;
        _onUiPreferencesChanged = onUiPreferencesChanged;
        _scheduledTaskCommandRunner = scheduledTaskCommandRunner;
        _exePathProvider = exePathProvider;
        _activeProfile = configStore.Current.GetActiveProfile();
        _showAdvancedSettings = configStore.Current.Ui.ShowAdvancedSettings;
        _accentColorInput = App.NormalizeHexColor(configStore.Current.Ui.AccentColor);

        Categories.Add(new SettingsCategoryItem("Connection", "连接设置", "连接 adb 模拟器 雷电 mumu 蓝叠 夜神 逍遥 触控 增强 端口 超时 ld 预设"));
        Categories.Add(new SettingsCategoryItem("Startup", "启动设置", "启动 开机自启 自动运行 最小化 等待模拟器 附加命令"));
        Categories.Add(new SettingsCategoryItem("Resource", "运行设置", "运行 游戏 客户端 简中 日服 繁中 英服 脚本 限制时长 截图 调试 阻止休眠"));
        Categories.Add(new SettingsCategoryItem("Schedule", "定时执行", "定时 计划任务 唤醒 通知 强制定时 每天"));
        Categories.Add(new SettingsCategoryItem("UiAndLog", "界面设置", "界面 主题 主题色 颜色 配色 浅色 深色 过渡动画 标题栏 托盘 卡片 日志 缩略图 日期格式 悬停 右键 背景 模糊 不透明度"));
        Categories.Add(new SettingsCategoryItem("Update", "更新设置", "更新 版本 ota 完整包 渠道 canary beta stable 金丝雀 公测 代理 自动安装 检查"));
        Categories.Add(new SettingsCategoryItem("Feedback", "调试反馈", "日志 压缩包 文件夹 调试清理 截图"));
        Categories.Add(new SettingsCategoryItem("About", "关于", "关于 版本 公告 许可 开源 maa haa"));
        Categories.Add(new SettingsCategoryItem("Profiles", "切换配置", "多方案 配置 切换 新建 重命名 删除", isAdvanced: true));
        Categories.Add(new SettingsCategoryItem("Performance", "性能设置", "性能 gpu directml webgpu 推理 超时 agent 调试图 保留天数", isAdvanced: true));

        foreach (var p in configStore.Current.Profiles)
            Profiles.Add(p);

        configStore.Current.Schedule.EnsureSlotCount();
        for (int i = 0; i < configStore.Current.Schedule.Slots.Count; i++)
            ScheduleSlots.Add(new ScheduleSlotViewModel(i, configStore.Current.Schedule.Slots[i], () => OnScheduleChanged(forceSync: false)));

        _selectedCategory = Categories[0];

        CheckUpdateCommand = new AsyncRelayCommand(() => CheckUpdateAsync(silentIfLatest: false), () => !IsCheckingUpdate && !IsDownloadingUpdate);
        DownloadUpdateCommand = new AsyncRelayCommand(DownloadUpdateAsync, () => _lastCheckResult?.HasUpdate == true && !IsDownloadingUpdate);
        DownloadResourceUpdateCommand = new AsyncRelayCommand(DownloadResourceUpdateAsync, () => _lastResourceCheckResult?.HasUpdate == true && !IsDownloadingUpdate);
        InstallPendingUpdateCommand = new RelayCommand(InstallPendingUpdate, () => _updateService.Pending is not null);
        CreateProfileCommand = new RelayCommand(CreateProfile);
        RenameProfileCommand = new RelayCommand(RenameProfile);
        DeleteProfileCommand = new RelayCommand(DeleteProfile, () => Profiles.Count > 1);
        BrowseBackgroundImageCommand = new RelayCommand(BrowseBackgroundImage);
        ClearBackgroundImageCommand = new RelayCommand(ClearBackgroundImage, () => !string.IsNullOrWhiteSpace(BackgroundImagePath));
        OpenDebugFolderCommand = new RelayCommand(OpenDebugFolder);
        ExportLogArchiveCommand = new RelayCommand(ExportLogArchive);
        CleanDebugNowCommand = new AsyncRelayCommand(CleanDebugNowAsync);
        SelectAccentPresetCommand = new RelayCommand<string>(SelectAccentPreset);
        ApplyAccentColorCommand = new RelayCommand(ApplyCustomAccentColor);
        ResetAccentColorCommand = new RelayCommand(() =>
        {
            AccentColor = "#F0A020";
            _dialogs.ShowToast("HAA", "主题色已恢复默认", systemNotify: false);
        });
        OpenAnnouncementCommand = new RelayCommand(OpenAnnouncement);

        ApplyFilter();
        CheckDeferredResourceHotfixOnStartup();
    }

    public AsyncRelayCommand CheckUpdateCommand { get; }
    public AsyncRelayCommand DownloadUpdateCommand { get; }
    public AsyncRelayCommand DownloadResourceUpdateCommand { get; }
    public RelayCommand InstallPendingUpdateCommand { get; }
    public RelayCommand CreateProfileCommand { get; }
    public RelayCommand RenameProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand BrowseBackgroundImageCommand { get; }
    public RelayCommand ClearBackgroundImageCommand { get; }
    public RelayCommand OpenDebugFolderCommand { get; }
    public RelayCommand ExportLogArchiveCommand { get; }
    public AsyncRelayCommand CleanDebugNowCommand { get; }
    public RelayCommand<string> SelectAccentPresetCommand { get; }
    public RelayCommand ApplyAccentColorCommand { get; }
    public RelayCommand ResetAccentColorCommand { get; }
    public RelayCommand OpenAnnouncementCommand { get; }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (!SetProperty(ref _searchQuery, value ?? "")) return;
            ApplyFilter();
        }
    }

    public bool ShowAdvancedSettings
    {
        get => _showAdvancedSettings;
        set
        {
            if (!SetProperty(ref _showAdvancedSettings, value)) return;
            _configStore.Current.Ui.ShowAdvancedSettings = value;
            OnPropertyChanged(nameof(AdvancedToggleText));
            _configStore.ScheduleSave();
            ApplyFilter();
        }
    }

    public string AdvancedToggleText => ShowAdvancedSettings ? "隐藏高级设置" : "显示高级设置";

    public SettingsCategoryItem? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (!SetProperty(ref _selectedCategory, value)) return;
            if (value is not null)
                ScrollToSectionRequested?.Invoke(value.Key);
        }
    }

    private bool EffectiveShowAdvanced => ShowAdvancedSettings || !string.IsNullOrWhiteSpace(_searchQuery);

    public bool IsConnectionSectionVisible => MatchesSection("Connection");
    public bool IsStartupSectionVisible => MatchesSection("Startup");
    public bool IsResourceSectionVisible => MatchesSection("Resource");
    public bool IsScheduleSectionVisible => MatchesSection("Schedule");
    public bool IsUiAndLogSectionVisible => MatchesSection("UiAndLog");
    public bool IsUpdateSectionVisible => MatchesSection("Update");
    public bool IsFeedbackSectionVisible => MatchesSection("Feedback");
    public bool IsAboutSectionVisible => MatchesSection("About");
    public bool IsProfilesSectionVisible => EffectiveShowAdvanced && MatchesSection("Profiles");
    public bool IsPerformanceSectionVisible => EffectiveShowAdvanced && MatchesSection("Performance");

    public bool IsConnectionExpanded
    {
        get => GetExpanded("Connection");
        set => SetExpanded("Connection", value, nameof(IsConnectionExpanded));
    }

    public bool IsStartupExpanded
    {
        get => GetExpanded("Startup");
        set => SetExpanded("Startup", value, nameof(IsStartupExpanded));
    }

    public bool IsResourceExpanded
    {
        get => GetExpanded("Resource");
        set => SetExpanded("Resource", value, nameof(IsResourceExpanded));
    }

    public bool IsScheduleExpanded
    {
        get => GetExpanded("Schedule");
        set => SetExpanded("Schedule", value, nameof(IsScheduleExpanded));
    }

    public bool IsUiAndLogExpanded
    {
        get => GetExpanded("UiAndLog");
        set => SetExpanded("UiAndLog", value, nameof(IsUiAndLogExpanded));
    }

    public bool IsUpdateExpanded
    {
        get => GetExpanded("Update");
        set => SetExpanded("Update", value, nameof(IsUpdateExpanded));
    }

    public bool IsFeedbackExpanded
    {
        get => GetExpanded("Feedback");
        set => SetExpanded("Feedback", value, nameof(IsFeedbackExpanded));
    }

    public bool IsAboutExpanded
    {
        get => GetExpanded("About");
        set => SetExpanded("About", value, nameof(IsAboutExpanded));
    }

    public bool IsProfilesExpanded
    {
        get => GetExpanded("Profiles");
        set => SetExpanded("Profiles", value, nameof(IsProfilesExpanded));
    }

    public bool IsPerformanceExpanded
    {
        get => GetExpanded("Performance");
        set => SetExpanded("Performance", value, nameof(IsPerformanceExpanded));
    }

    private bool GetExpanded(string key) =>
        !_configStore.Current.Ui.CollapsedSettingSections.Contains(key, StringComparer.Ordinal);

    private void SetExpanded(string key, bool expanded, string propName)
    {
        var list = _configStore.Current.Ui.CollapsedSettingSections;
        var changed = expanded
            ? list.RemoveAll(k => string.Equals(k, key, StringComparison.Ordinal)) > 0
            : !list.Contains(key, StringComparer.Ordinal) && AddAndTrue(list, key);
        if (!changed) return;
        OnPropertyChanged(propName);
        _configStore.ScheduleSave();

        static bool AddAndTrue(List<string> l, string item) { l.Add(item); return true; }
    }

    // ---- Startup Preferences ----
    public bool AutoStartWithWindows
    {
        get => _configStore.Current.Ui.AutoStartWithWindows;
        set
        {
            if (_configStore.Current.Ui.AutoStartWithWindows == value) return;
            _configStore.Current.Ui.AutoStartWithWindows = value;
            ApplyWindowsAutoStartRegistry(value);
            OnPropertyChanged(nameof(AutoStartWithWindows));
            _configStore.ScheduleSave();
        }
    }

    private static void ApplyWindowsAutoStartRegistry(bool enable)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return;
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue("HAA", $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue("HAA", throwOnMissingValue: false);
            }
        }
        catch
        {
        }
    }

    public bool StartMinimized
    {
        get => _configStore.Current.Ui.StartMinimized;
        set
        {
            if (_configStore.Current.Ui.StartMinimized == value) return;
            _configStore.Current.Ui.StartMinimized = value;
            OnPropertyChanged(nameof(StartMinimized));
            _configStore.ScheduleSave();
        }
    }

    public bool AutoStartTasksOnLaunch
    {
        get => _configStore.Current.Ui.AutoStartTasksOnLaunch;
        set
        {
            if (_configStore.Current.Ui.AutoStartTasksOnLaunch == value) return;
            _configStore.Current.Ui.AutoStartTasksOnLaunch = value;
            OnPropertyChanged(nameof(AutoStartTasksOnLaunch));
            _configStore.ScheduleSave();
        }
    }

    public bool SkipAutoRunAfterUpdateRestart
    {
        get => _configStore.Current.Ui.SkipAutoRunAfterUpdateRestart;
        set
        {
            if (_configStore.Current.Ui.SkipAutoRunAfterUpdateRestart == value) return;
            _configStore.Current.Ui.SkipAutoRunAfterUpdateRestart = value;
            OnPropertyChanged(nameof(SkipAutoRunAfterUpdateRestart));
            _configStore.ScheduleSave();
        }
    }

    public bool ShowTrayIcon
    {
        get => _configStore.Current.Ui.ShowTrayIcon;
        set
        {
            if (_configStore.Current.Ui.ShowTrayIcon == value) return;
            _configStore.Current.Ui.ShowTrayIcon = value;
            OnPropertyChanged(nameof(ShowTrayIcon));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool MinimizeToTray
    {
        get => _configStore.Current.Ui.MinimizeToTray;
        set
        {
            if (_configStore.Current.Ui.MinimizeToTray == value) return;
            _configStore.Current.Ui.MinimizeToTray = value;
            OnPropertyChanged(nameof(MinimizeToTray));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    // ---- Schedule Preferences ----
    public string ScheduleSyncStatus
    {
        get => _scheduleSyncStatus;
        private set => SetProperty(ref _scheduleSyncStatus, value);
    }

    public Task<WakeTaskSyncResult>? LastScheduleSyncTask => _lastScheduleSyncTask;

    public bool ScheduleWakeComputerAndLaunch
    {
        get => _configStore.Current.Schedule.WakeComputerAndLaunch;
        set
        {
            if (_configStore.Current.Schedule.WakeComputerAndLaunch == value) return;
            _configStore.Current.Schedule.WakeComputerAndLaunch = value;
            OnPropertyChanged(nameof(ScheduleWakeComputerAndLaunch));
            OnScheduleChanged(forceSync: true);
        }
    }

    public bool ScheduleForceStart
    {
        get => _configStore.Current.Schedule.ForceStart;
        set
        {
            if (_configStore.Current.Schedule.ForceStart == value) return;
            _configStore.Current.Schedule.ForceStart = value;
            OnPropertyChanged(nameof(ScheduleForceStart));
            _configStore.ScheduleSave();
        }
    }

    public bool ScheduleShowWindowBeforeForceStart
    {
        get => _configStore.Current.Schedule.ShowWindowBeforeForceStart;
        set
        {
            if (_configStore.Current.Schedule.ShowWindowBeforeForceStart == value) return;
            _configStore.Current.Schedule.ShowWindowBeforeForceStart = value;
            OnPropertyChanged(nameof(ScheduleShowWindowBeforeForceStart));
            _configStore.ScheduleSave();
        }
    }

    public bool ScheduleNotifyBeforeRun
    {
        get => _configStore.Current.Schedule.NotifyBeforeRun;
        set
        {
            if (_configStore.Current.Schedule.NotifyBeforeRun == value) return;
            _configStore.Current.Schedule.NotifyBeforeRun = value;
            OnPropertyChanged(nameof(ScheduleNotifyBeforeRun));
            _configStore.ScheduleSave();
        }
    }

    public bool ScheduleUseCustomProfilePerSlot
    {
        get => _configStore.Current.Schedule.UseCustomProfilePerSlot;
        set
        {
            if (_configStore.Current.Schedule.UseCustomProfilePerSlot == value) return;
            _configStore.Current.Schedule.UseCustomProfilePerSlot = value;
            OnPropertyChanged(nameof(ScheduleUseCustomProfilePerSlot));
            _configStore.ScheduleSave();
        }
    }

    private void OnScheduleChanged(bool forceSync = false)
    {
        _configStore.ScheduleSave();
        // Always sync when WakeComputerAndLaunch is toggled (including true -> false deletion!)
        // or when slot settings change while system wake tasks are enabled.
        if (forceSync || _configStore.Current.Schedule.WakeComputerAndLaunch)
        {
            _lastScheduleSyncTask = SyncScheduleTasksAsync();
        }
    }

    public async Task<WakeTaskSyncResult> SyncScheduleTasksAsync(CancellationToken ct = default)
    {
        await _scheduleSyncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var src = _configStore.Current.Schedule;
            src.EnsureSlotCount();
            var snapshot = new ScheduleConfig
            {
                WakeComputerAndLaunch = src.WakeComputerAndLaunch,
                ForceStart = src.ForceStart,
                ShowWindowBeforeForceStart = src.ShowWindowBeforeForceStart,
                NotifyBeforeRun = src.NotifyBeforeRun,
                UseCustomProfilePerSlot = src.UseCustomProfilePerSlot,
                Slots = src.Slots.Select(s => new ScheduleSlotConfig
                {
                    Enabled = s.Enabled,
                    Hour = s.Hour,
                    Minute = s.Minute,
                    ProfileId = s.ProfileId,
                }).ToList()
            };

            var exePath = _exePathProvider?.Invoke() ?? Environment.ProcessPath ?? "";
            var result = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                snapshot,
                exePath,
                _scheduledTaskCommandRunner,
                ct).ConfigureAwait(false);

            _dispatcher.BeginInvoke(() =>
            {
                ScheduleSyncStatus = result.Message;
                if (!result.Ok)
                    _dialogs.ShowToast("计划任务同步失败", result.Message, isError: true, systemNotify: false);
            });

            return result;
        }
        finally
        {
            _scheduleSyncGate.Release();
        }
    }

    // ---- Runtime Preferences ----
    public bool SaveOnError
    {
        get => _activeProfile.Runtime.SaveOnError;
        set
        {
            if (_activeProfile.Runtime.SaveOnError == value) return;
            _activeProfile.Runtime.SaveOnError = value;
            OnPropertyChanged(nameof(SaveOnError));
            _configStore.ScheduleSave();
        }
    }

    public bool DrawDebug
    {
        get => _activeProfile.Runtime.DrawDebug;
        set
        {
            if (_activeProfile.Runtime.DrawDebug == value) return;
            _activeProfile.Runtime.DrawDebug = value;
            OnPropertyChanged(nameof(DrawDebug));
            _configStore.ScheduleSave();
        }
    }

    public bool PreventSleepWhileRunning
    {
        get => _configStore.Current.Ui.PreventSleepWhileRunning;
        set
        {
            if (_configStore.Current.Ui.PreventSleepWhileRunning == value) return;
            _configStore.Current.Ui.PreventSleepWhileRunning = value;
            OnPropertyChanged(nameof(PreventSleepWhileRunning));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public int AgentTimeoutSeconds
    {
        get => _activeProfile.Runtime.AgentTimeoutSeconds;
        set
        {
            var c = Math.Clamp(value, 5, 120);
            if (_activeProfile.Runtime.AgentTimeoutSeconds == c) return;
            _activeProfile.Runtime.AgentTimeoutSeconds = c;
            OnPropertyChanged(nameof(AgentTimeoutSeconds));
            _configStore.ScheduleSave();
        }
    }

    public string InferenceBackend
    {
        get => string.IsNullOrWhiteSpace(_activeProfile.Runtime.InferenceBackend) ? "Auto" : _activeProfile.Runtime.InferenceBackend;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "Auto" : value;
            if (_activeProfile.Runtime.InferenceBackend == v) return;
            _activeProfile.Runtime.InferenceBackend = v;
            OnPropertyChanged(nameof(InferenceBackend));
            _configStore.ScheduleSave();
        }
    }

    public string PreRunScript
    {
        get => _activeProfile.Runtime.PreRunScript;
        set
        {
            var v = value ?? "";
            if (_activeProfile.Runtime.PreRunScript == v) return;
            _activeProfile.Runtime.PreRunScript = v;
            OnPropertyChanged(nameof(PreRunScript));
            _configStore.ScheduleSave();
        }
    }

    public string PostRunScript
    {
        get => _activeProfile.Runtime.PostRunScript;
        set
        {
            var v = value ?? "";
            if (_activeProfile.Runtime.PostRunScript == v) return;
            _activeProfile.Runtime.PostRunScript = v;
            OnPropertyChanged(nameof(PostRunScript));
            _configStore.ScheduleSave();
        }
    }

    public bool RunScriptsOnManualStop
    {
        get => _activeProfile.Runtime.RunScriptsOnManualStop;
        set
        {
            if (_activeProfile.Runtime.RunScriptsOnManualStop == value) return;
            _activeProfile.Runtime.RunScriptsOnManualStop = value;
            OnPropertyChanged(nameof(RunScriptsOnManualStop));
            _configStore.ScheduleSave();
        }
    }

    public bool LimitRunDuration
    {
        get => _activeProfile.Runtime.LimitRunDuration;
        set
        {
            if (_activeProfile.Runtime.LimitRunDuration == value) return;
            _activeProfile.Runtime.LimitRunDuration = value;
            OnPropertyChanged(nameof(LimitRunDuration));
            _configStore.ScheduleSave();
        }
    }

    public int MaxRunDurationMinutes
    {
        get => _activeProfile.Runtime.MaxRunDurationMinutes;
        set
        {
            var c = Math.Clamp(value, 1, 720);
            if (_activeProfile.Runtime.MaxRunDurationMinutes == c) return;
            _activeProfile.Runtime.MaxRunDurationMinutes = c;
            OnPropertyChanged(nameof(MaxRunDurationMinutes));
            _configStore.ScheduleSave();
        }
    }

    // ---- UI & Motion Preferences ----
    public string Theme
    {
        get => _configStore.Current.Ui.Theme;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "Light" : value;
            if (_configStore.Current.Ui.Theme == v) return;
            _configStore.Current.Ui.Theme = v;
            OnPropertyChanged(nameof(Theme));
            _onThemeChanged(v);
            _configStore.ScheduleSave();
        }
    }

    public string AccentColor
    {
        get => App.NormalizeHexColor(_configStore.Current.Ui.AccentColor);
        set
        {
            var normalized = App.NormalizeHexColor(value, AccentColor);
            _accentColorInput = normalized;
            OnPropertyChanged(nameof(AccentColorInput));
            if (string.Equals(_configStore.Current.Ui.AccentColor, normalized, StringComparison.OrdinalIgnoreCase))
                return;
            _configStore.Current.Ui.AccentColor = normalized;
            OnPropertyChanged(nameof(AccentColor));
            _onAccentColorChanged?.Invoke(normalized);
            _configStore.ScheduleSave();
        }
    }

    public string AccentColorInput
    {
        get => _accentColorInput;
        set => SetProperty(ref _accentColorInput, value ?? "");
    }

    private void SelectAccentPreset(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        AccentColor = hex;
        _dialogs.ShowToast("HAA", $"主题色已切换为 {AccentColor}", systemNotify: false);
    }

    private void ApplyCustomAccentColor()
    {
        var raw = (_accentColorInput ?? "").Trim();
        var cleaned = raw.Length == 6 && raw.All(Uri.IsHexDigit) ? "#" + raw : raw;
        if (cleaned.Length != 7 || cleaned[0] != '#' || !cleaned[1..].All(Uri.IsHexDigit))
        {
            _dialogs.ShowToast("主题色格式错误", "请输入 6 位十六进制颜色，例如 #F0A020", isError: true, systemNotify: false);
            AccentColorInput = AccentColor;
            return;
        }
        AccentColor = cleaned;
        _dialogs.ShowToast("HAA", $"主题色已更新为 {AccentColor}", systemNotify: false);
    }

    private void OpenAnnouncement()
    {
        var doc = AnnouncementLoader.Load(_appRoot, HaaCoreInfo.ArchitectureVersion);
        if (doc is null)
        {
            _dialogs.Alert("公告", "当前未找到公告文件（assets/announcement.md）。");
            return;
        }
        var alreadyDismissed = string.Equals(
            _configStore.Current.Ui.LastDismissedAnnouncementKey,
            doc.AnnouncementKey,
            StringComparison.OrdinalIgnoreCase);
        var doNotShow = _dialogs.ShowAnnouncement(doc, requireScrollToBottom: !alreadyDismissed, initialChecked: alreadyDismissed);
        _configStore.Current.Ui.LastDismissedAnnouncementKey = doNotShow ? doc.AnnouncementKey : "";
        _configStore.ScheduleSave();
    }

    public string TransitionSpeed
    {
        get => _configStore.Current.Ui.TransitionSpeed;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "Normal" : value;
            if (_configStore.Current.Ui.TransitionSpeed == v) return;
            _configStore.Current.Ui.TransitionSpeed = v;
            TransitionHelper.SetSpeed(v);
            OnPropertyChanged(nameof(TransitionSpeed));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool ShowTitleVersion
    {
        get => _configStore.Current.Ui.ShowTitleVersion;
        set
        {
            if (_configStore.Current.Ui.ShowTitleVersion == value) return;
            _configStore.Current.Ui.ShowTitleVersion = value;
            OnPropertyChanged(nameof(ShowTitleVersion));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool ShowTitleResource
    {
        get => _configStore.Current.Ui.ShowTitleResource;
        set
        {
            if (_configStore.Current.Ui.ShowTitleResource == value) return;
            _configStore.Current.Ui.ShowTitleResource = value;
            OnPropertyChanged(nameof(ShowTitleResource));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool ShowTitleAddress
    {
        get => _configStore.Current.Ui.ShowTitleAddress;
        set
        {
            if (_configStore.Current.Ui.ShowTitleAddress == value) return;
            _configStore.Current.Ui.ShowTitleAddress = value;
            OnPropertyChanged(nameof(ShowTitleAddress));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool ShowTitleConnectionPreset
    {
        get => _configStore.Current.Ui.ShowTitleConnectionPreset;
        set
        {
            if (_configStore.Current.Ui.ShowTitleConnectionPreset == value) return;
            _configStore.Current.Ui.ShowTitleConnectionPreset = value;
            OnPropertyChanged(nameof(ShowTitleConnectionPreset));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool UseCardLogStyle
    {
        get => _configStore.Current.Ui.UseCardLogStyle;
        set
        {
            if (_configStore.Current.Ui.UseCardLogStyle == value) return;
            _configStore.Current.Ui.UseCardLogStyle = value;
            OnPropertyChanged(nameof(UseCardLogStyle));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool CompactLogs
    {
        get => _configStore.Current.Ui.CompactLogs;
        set
        {
            if (_configStore.Current.Ui.CompactLogs == value) return;
            _configStore.Current.Ui.CompactLogs = value;
            OnPropertyChanged(nameof(CompactLogs));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool ShowDetailedLogs
    {
        get => _configStore.Current.Ui.ShowDetailedLogs;
        set
        {
            if (_configStore.Current.Ui.ShowDetailedLogs == value) return;
            _configStore.Current.Ui.ShowDetailedLogs = value;
            OnPropertyChanged(nameof(ShowDetailedLogs));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public int MaxLogThumbnails
    {
        get => _configStore.Current.Ui.MaxLogThumbnails;
        set
        {
            var c = Math.Clamp(value, 0, 500);
            if (_configStore.Current.Ui.MaxLogThumbnails == c) return;
            _configStore.Current.Ui.MaxLogThumbnails = c;
            OnPropertyChanged(nameof(MaxLogThumbnails));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public string LogDateFormat
    {
        get => _configStore.Current.Ui.LogDateFormat;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "HH:mm:ss" : value;
            if (_configStore.Current.Ui.LogDateFormat == v) return;
            _configStore.Current.Ui.LogDateFormat = v;
            OnPropertyChanged(nameof(LogDateFormat));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public int LogRetentionDays
    {
        get => _retentionPolicy.LogRetentionDays;
        set
        {
            var clamped = DebugRetentionPolicyService.ClampLogRetentionDays(value);
            if (_retentionPolicy.LogRetentionDays == clamped) return;
            _retentionPolicy.UpdateDefaults(clamped, _retentionPolicy.MaxDebugImages);
        }
    }

    public int MaxDebugImages
    {
        get => _retentionPolicy.MaxDebugImages;
        set
        {
            var clamped = DebugRetentionPolicyService.ClampMaxDebugImages(value);
            if (_retentionPolicy.MaxDebugImages == clamped) return;
            _retentionPolicy.UpdateDefaults(_retentionPolicy.LogRetentionDays, clamped);
        }
    }

    private void OnRetentionPolicyChanged(DebugRetentionPolicySnapshot _)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_dispatcher.CheckAccess())
            NotifyRetentionPolicyChanged();
        else
            _dispatcher.BeginInvoke(NotifyRetentionPolicyChanged);
    }

    private void NotifyRetentionPolicyChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        OnPropertyChanged(nameof(LogRetentionDays));
        OnPropertyChanged(nameof(MaxDebugImages));
    }

    public bool HideTaskHoverActions
    {
        get => _configStore.Current.Ui.HideTaskHoverActions;
        set
        {
            if (_configStore.Current.Ui.HideTaskHoverActions == value) return;
            _configStore.Current.Ui.HideTaskHoverActions = value;
            OnPropertyChanged(nameof(HideTaskHoverActions));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool InvertTaskRightClick
    {
        get => _configStore.Current.Ui.InvertTaskRightClick;
        set
        {
            if (_configStore.Current.Ui.InvertTaskRightClick == value) return;
            _configStore.Current.Ui.InvertTaskRightClick = value;
            OnPropertyChanged(nameof(InvertTaskRightClick));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public bool InverseInsteadOfClear
    {
        get => _configStore.Current.Ui.InverseInsteadOfClear;
        set
        {
            if (_configStore.Current.Ui.InverseInsteadOfClear == value) return;
            _configStore.Current.Ui.InverseInsteadOfClear = value;
            OnPropertyChanged(nameof(InverseInsteadOfClear));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    // ---- Background Wallpaper Preferences ----
    public string BackgroundImagePath
    {
        get => _configStore.Current.Ui.BackgroundImagePath;
        set
        {
            var v = value ?? "";
            if (_configStore.Current.Ui.BackgroundImagePath == v) return;
            _configStore.Current.Ui.BackgroundImagePath = v;
            OnPropertyChanged(nameof(BackgroundImagePath));
            ClearBackgroundImageCommand.RaiseCanExecuteChanged();
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public double BackgroundOpacityPercent
    {
        get => Math.Round(_configStore.Current.Ui.BackgroundOpacity * 100.0);
        set
        {
            var clamped = Math.Clamp(value, 0, 100) / 100.0;
            if (Math.Abs(_configStore.Current.Ui.BackgroundOpacity - clamped) < 0.005) return;
            _configStore.Current.Ui.BackgroundOpacity = clamped;
            OnPropertyChanged(nameof(BackgroundOpacityPercent));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public double BackgroundBlurRadius
    {
        get => _configStore.Current.Ui.BackgroundBlurRadius;
        set
        {
            var clamped = Math.Clamp(value, 0, 40);
            if (Math.Abs(_configStore.Current.Ui.BackgroundBlurRadius - clamped) < 0.1) return;
            _configStore.Current.Ui.BackgroundBlurRadius = clamped;
            OnPropertyChanged(nameof(BackgroundBlurRadius));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public string BackgroundStretch
    {
        get => _configStore.Current.Ui.BackgroundStretch;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "UniformToFill" : value;
            if (_configStore.Current.Ui.BackgroundStretch == v) return;
            _configStore.Current.Ui.BackgroundStretch = v;
            OnPropertyChanged(nameof(BackgroundStretch));
            _onUiPreferencesChanged?.Invoke();
            _configStore.ScheduleSave();
        }
    }

    public string UiLanguage
    {
        get => string.IsNullOrWhiteSpace(_configStore.Current.Ui.Language) ? "zh_cn" : _configStore.Current.Ui.Language;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "zh_cn" : value.Trim().ToLowerInvariant();
            if (string.Equals(_configStore.Current.Ui.Language, next, StringComparison.OrdinalIgnoreCase))
                return;
            _configStore.Current.Ui.Language = next;
            OnPropertyChanged(nameof(UiLanguage));
            _configStore.ScheduleSave();
            _dialogs.ShowToast("HAA", "任务配置语言已保存，重启后完全生效", systemNotify: false);
        }
    }

    // ---- Update Preferences ----
    public string UpdateChannel
    {
        get => UpdateService.NormalizeChannel(_configStore.Current.Update.Channel);
        set
        {
            var normalized = UpdateService.NormalizeChannel(value);
            if (string.Equals(_configStore.Current.Update.Channel, normalized, StringComparison.OrdinalIgnoreCase)) return;
            _configStore.Current.Update.Channel = normalized;
            OnPropertyChanged(nameof(UpdateChannel));
            _configStore.ScheduleSave();
        }
    }

    public string UpdateFeedUrl
    {
        get => string.IsNullOrWhiteSpace(_configStore.Current.Update.FeedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : _configStore.Current.Update.FeedUrl;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? UpdatePreferences.DefaultGitHubFeedUrl : value.Trim();
            if (_configStore.Current.Update.FeedUrl == v) return;
            _configStore.Current.Update.FeedUrl = v;
            OnPropertyChanged(nameof(UpdateFeedUrl));
            _configStore.ScheduleSave();
        }
    }

    public string ResourceUpdateFeedUrl
    {
        get => _configStore.Current.Update.ResourceFeedUrl ?? "";
        set
        {
            var v = (value ?? "").Trim();
            if (_configStore.Current.Update.ResourceFeedUrl == v) return;
            _configStore.Current.Update.ResourceFeedUrl = v;
            OnPropertyChanged(nameof(ResourceUpdateFeedUrl));
            _configStore.ScheduleSave();
        }
    }

    public string HttpProxy
    {
        get => _configStore.Current.Update.HttpProxy;
        set
        {
            var v = value ?? "";
            if (_configStore.Current.Update.HttpProxy == v) return;
            _configStore.Current.Update.HttpProxy = v;
            OnPropertyChanged(nameof(HttpProxy));
            _configStore.ScheduleSave();
        }
    }

    public bool AutoCheckUpdates
    {
        get => _configStore.Current.Update.AutoCheck;
        set
        {
            if (_configStore.Current.Update.AutoCheck == value) return;
            _configStore.Current.Update.AutoCheck = value;
            OnPropertyChanged(nameof(AutoCheckUpdates));
            _configStore.ScheduleSave();
        }
    }

    public bool AutoDownloadUpdates
    {
        get => _configStore.Current.Update.AutoDownload;
        set
        {
            if (_configStore.Current.Update.AutoDownload == value) return;
            _configStore.Current.Update.AutoDownload = value;
            OnPropertyChanged(nameof(AutoDownloadUpdates));
            _configStore.ScheduleSave();
        }
    }

    public bool AutoInstallUpdates
    {
        get => _configStore.Current.Update.AutoInstall;
        set
        {
            if (_configStore.Current.Update.AutoInstall == value) return;
            _configStore.Current.Update.AutoInstall = value;
            OnPropertyChanged(nameof(AutoInstallUpdates));
            _configStore.ScheduleSave();
        }
    }

    public HaaProfile ActiveProfile
    {
        get => _activeProfile;
        set
        {
            if (value is null || ReferenceEquals(_activeProfile, value)) return;
            _activeProfile = value;
            _configStore.Current.ActiveProfileId = value.Id;
            OnPropertyChanged(nameof(ActiveProfile));
            OnPropertyChanged(nameof(SaveOnError));
            OnPropertyChanged(nameof(DrawDebug));
            OnPropertyChanged(nameof(AgentTimeoutSeconds));
            OnPropertyChanged(nameof(InferenceBackend));
            OnPropertyChanged(nameof(PreRunScript));
            OnPropertyChanged(nameof(PostRunScript));
            OnPropertyChanged(nameof(RunScriptsOnManualStop));
            OnPropertyChanged(nameof(LimitRunDuration));
            OnPropertyChanged(nameof(MaxRunDurationMinutes));
            _onProfileSwitched(value);
            _configStore.ScheduleSave();
        }
    }

    public bool IsCheckingUpdate
    {
        get => _isCheckingUpdate;
        private set
        {
            if (!SetProperty(ref _isCheckingUpdate, value)) return;
            CheckUpdateCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (!SetProperty(ref _isDownloadingUpdate, value)) return;
            CheckUpdateCommand.RaiseCanExecuteChanged();
            DownloadUpdateCommand.RaiseCanExecuteChanged();
            DownloadResourceUpdateCommand.RaiseCanExecuteChanged();
        }
    }

    public double DownloadProgress
    {
        get => _downloadProgress;
        private set => SetProperty(ref _downloadProgress, value);
    }

    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetProperty(ref _updateStatus, value);
    }

    public string FeedbackStatus
    {
        get => _feedbackStatus;
        private set => SetProperty(ref _feedbackStatus, value);
    }

    public bool HasPendingUpdate => _updateService.Pending is not null;
    public bool LastResourceCoveredBySoftwareFullPackage => _lastCombinedCheckResult?.ResourceCoveredBySoftwareFullPackage == true;
    public long LastSavedResourceBytes => _lastCombinedCheckResult?.SavedResourceBytes ?? 0;
    public bool HasDeferredResourceHotfix => _deferredResourceHotfix is not null;
    public DeferredResourceHotfixHint? DeferredResourceHotfix => _deferredResourceHotfix;
    public string DeferredResourceHotfixNotice
    {
        get => _deferredResourceHotfixNotice;
        private set => SetProperty(ref _deferredResourceHotfixNotice, value);
    }

    public void CheckDeferredResourceHotfixOnStartup()
    {
        var hint = _hotfixHintStore.LoadIfStillApplicable(ResourceVersion);
        if (hint is null)
        {
            ClearDeferredResourceHotfixState(clearStore: false);
            return;
        }

        _deferredResourceHotfix = hint;
        OnPropertyChanged(nameof(HasDeferredResourceHotfix));
        OnPropertyChanged(nameof(DeferredResourceHotfix));

        if (HasHigherPrecedenceSoftwarePending(out var pendingSoft))
        {
            var notice = $"已暂存软件更新；软件更新完成后将提示安装最新资源热修 {hint.ResourceVersion}";
            DeferredResourceHotfixNotice = notice;
            if (string.IsNullOrWhiteSpace(UpdateStatus))
                UpdateStatus = notice;
            var softTag = string.IsNullOrWhiteSpace(pendingSoft!.TargetVersion)
                ? ""
                : $" v{pendingSoft.TargetVersion.TrimStart('v', 'V')}";
            _onUpdateBannerChanged($"已暂存软件更新{softTag}；软件更新完成后将提示安装最新资源热修 {hint.ResourceVersion}");
            return;
        }

        var readyNotice = $"软件更新已完成，有待安装的最新资源热修 {hint.ResourceVersion}，请点击「检查更新」安装。";
        DeferredResourceHotfixNotice = readyNotice;
        UpdateStatus = readyNotice;
        _onUpdateBannerChanged($"有待安装的最新资源热修 {hint.ResourceVersion}，请点击检查更新");
    }

    private bool HasHigherPrecedenceSoftwarePending(out PendingUpdateRecord? pending)
    {
        pending = _updateService.Pending;
        if (pending is null || string.IsNullOrWhiteSpace(pending.PackagePath) || !File.Exists(pending.PackagePath))
        {
            pending = null;
            return false;
        }

        return PendingUpdateStore.GetPackageTypePriority(pending.PackageType) >
               PendingUpdateStore.GetPackageTypePriority("resource");
    }

    private void RecordDeferredResourceHotfix(string resourceVersion, string targetSoftwareVersion, string? notes = null)
    {
        var summary = SummarizeReleaseNotes(notes);
        var hint = _hotfixHintStore.Save(resourceVersion, targetSoftwareVersion, summary);
        _deferredResourceHotfix = hint;
        var notice = $"已暂存软件更新；软件更新完成后将提示安装最新资源热修 {hint.ResourceVersion}";
        DeferredResourceHotfixNotice = notice;
        UpdateStatus = notice;
        OnPropertyChanged(nameof(HasDeferredResourceHotfix));
        OnPropertyChanged(nameof(DeferredResourceHotfix));
        _onUpdateBannerChanged(notice);
    }

    private void ClearDeferredResourceHotfixState(bool clearStore)
    {
        if (clearStore)
            _hotfixHintStore.Clear();

        var hadHint = _deferredResourceHotfix is not null;
        _deferredResourceHotfix = null;
        DeferredResourceHotfixNotice = "";
        if (hadHint)
        {
            OnPropertyChanged(nameof(HasDeferredResourceHotfix));
            OnPropertyChanged(nameof(DeferredResourceHotfix));
        }
    }

    private static string SummarizeReleaseNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
            return "";
        var firstLine = notes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0) ?? "";
        return firstLine.Length <= 160 ? firstLine : firstLine[..160];
    }

    public async Task CheckUpdateAsync(bool silentIfLatest = false)
    {
        var softFeed = UpdateFeedUrl;

        IsCheckingUpdate = true;
        UpdateStatus = "正在检查软件与资源更新...";
        try
        {
            var combined = await _updateService.CheckForUpdatesAsync(
                softFeed,
                ResourceUpdateFeedUrl,
                ResourceVersion,
                UpdateChannel,
                httpProxy: HttpProxy);

            var soft = combined.Software;
            var res = combined.Resource;

            _dispatcher.Invoke(() =>
            {
                _lastCombinedCheckResult = combined;
                _lastCheckResult = soft;
                _lastResourceCheckResult = res;
                OnPropertyChanged(nameof(LastResourceCoveredBySoftwareFullPackage));
                OnPropertyChanged(nameof(LastSavedResourceBytes));
                DownloadUpdateCommand.RaiseCanExecuteChanged();
                DownloadResourceUpdateCommand.RaiseCanExecuteChanged();

                if (soft.HasUpdate && res.HasUpdate)
                {
                    if (combined.ResourceCoveredBySoftwareFullPackage)
                    {
                        if (_deferredResourceHotfix is not null &&
                            UpdateService.CompareVersions(_deferredResourceHotfix.ResourceVersion, res.LatestVersion) <= 0)
                        {
                            ClearDeferredResourceHotfixState(clearStore: true);
                        }
                        UpdateStatus = $"软件有更新 v{soft.LatestVersion.TrimStart('v', 'V')}（完整包已包含资源 {res.LatestVersion}，自动下载将跳过重复资源包）";
                        _onUpdateBannerChanged($"检测到软件更新：v{soft.LatestVersion.TrimStart('v', 'V')}（已含资源 {res.LatestVersion}）");
                    }
                    else
                    {
                        UpdateStatus = $"软件有更新 v{soft.LatestVersion.TrimStart('v', 'V')} / 资源有更新 {res.LatestVersion}";
                        _onUpdateBannerChanged($"检测到更新：软件 v{soft.LatestVersion.TrimStart('v', 'V')} / 资源 {res.LatestVersion}");
                    }
                    _dialogs.ShowToast("HAA", UpdateStatus, systemNotify: false, durationSeconds: 4.5);
                }
                else if (soft.HasUpdate)
                {
                    UpdateStatus = soft.Message;
                    _onUpdateBannerChanged($"检测到软件更新：v{soft.LatestVersion.TrimStart('v', 'V')}");
                    _dialogs.ShowToast("HAA", soft.Message, systemNotify: false, durationSeconds: 4.5);
                }
                else if (res.HasUpdate)
                {
                    UpdateStatus = res.Message;
                    _onUpdateBannerChanged($"检测到资源更新：{res.LatestVersion}");
                    _dialogs.ShowToast("HAA", res.Message, systemNotify: false, durationSeconds: 4.5);
                }
                else
                {
                    ClearDeferredResourceHotfixState(clearStore: true);
                    UpdateStatus = $"软件（v{HostVersion}）与资源（{ResourceVersion}）均为最新版本。";
                    _onUpdateBannerChanged("");
                    if (!silentIfLatest)
                        _dialogs.ShowToast("HAA", UpdateStatus, systemNotify: false);
                }
            });

            if (AutoDownloadUpdates)
            {
                if (soft.HasUpdate && soft.SelectedAsset is not null)
                {
                    await DownloadUpdateAsync();
                    // Skip downloading the separate resource package when the full software package already covers the target resource version,
                    // OR defer downloading an uncovered resource hotfix while a higher-precedence software update occupies the pending slot.
                    if (res.HasUpdate && res.SelectedAsset is not null && !combined.ResourceCoveredBySoftwareFullPackage)
                    {
                        if (HasHigherPrecedenceSoftwarePending(out var pendingSoft))
                        {
                            _dispatcher.Invoke(() => RecordDeferredResourceHotfix(
                                res.LatestVersion,
                                pendingSoft!.TargetVersion,
                                res.Notes));
                        }
                        else
                        {
                            await DownloadResourceUpdateAsync();
                        }
                    }
                }
                else if (res.HasUpdate && res.SelectedAsset is not null)
                {
                    if (HasHigherPrecedenceSoftwarePending(out var pendingSoft))
                    {
                        _dispatcher.Invoke(() => RecordDeferredResourceHotfix(
                            res.LatestVersion,
                            pendingSoft!.TargetVersion,
                            res.Notes));
                    }
                    else
                    {
                        await DownloadResourceUpdateAsync();
                    }
                }
            }
            else if (res.HasUpdate && !combined.ResourceCoveredBySoftwareFullPackage && HasHigherPrecedenceSoftwarePending(out var pendingSoft))
            {
                _dispatcher.Invoke(() => RecordDeferredResourceHotfix(
                    res.LatestVersion,
                    pendingSoft!.TargetVersion,
                    res.Notes));
            }
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                UpdateStatus = $"检查更新失败：{ex.Message}";
                if (!silentIfLatest)
                    _dialogs.ShowToast("检查更新失败", ex.Message, isError: true, systemNotify: false);
            });
        }
        finally
        {
            _dispatcher.Invoke(() => IsCheckingUpdate = false);
        }
    }

    public async Task DownloadUpdateAsync()
    {
        if (_lastCheckResult?.SelectedAsset is null) return;

        IsDownloadingUpdate = true;
        DownloadProgress = 0;
        UpdateStatus = $"正在下载软件更新 {_lastCheckResult.SelectedAsset.Name}...";
        try
        {
            var progress = new Progress<double>(p => _dispatcher.BeginInvoke(() => DownloadProgress = p * 100.0));
            var record = await _updateService.DownloadAndStageAsync(
                UpdateFeedUrl,
                _lastCheckResult.SelectedAsset,
                _lastCheckResult.LatestVersion,
                progress,
                httpProxy: HttpProxy);

            _dispatcher.Invoke(() =>
            {
                OnPropertyChanged(nameof(HasPendingUpdate));
                InstallPendingUpdateCommand.RaiseCanExecuteChanged();

                if (_lastResourceCheckResult?.HasUpdate == true &&
                    _lastCombinedCheckResult?.ResourceCoveredBySoftwareFullPackage != true)
                {
                    RecordDeferredResourceHotfix(
                        _lastResourceCheckResult.LatestVersion,
                        record.TargetVersion,
                        _lastResourceCheckResult.Notes);
                    _dialogs.ShowToast("HAA", DeferredResourceHotfixNotice, systemNotify: false, durationSeconds: 5.0);
                }
                else
                {
                    if (_lastResourceCheckResult?.HasUpdate == true &&
                        _lastCombinedCheckResult?.ResourceCoveredBySoftwareFullPackage == true &&
                        _deferredResourceHotfix is not null &&
                        UpdateService.CompareVersions(_deferredResourceHotfix.ResourceVersion, _lastResourceCheckResult.LatestVersion) <= 0)
                    {
                        ClearDeferredResourceHotfixState(clearStore: true);
                    }
                    UpdateStatus = $"软件更新 {record.TargetVersion}（{record.PackageType.ToUpperInvariant()}）已就绪，点击「立即安装」即可应用。";
                    _dialogs.ShowToast("HAA", $"软件更新 v{record.TargetVersion.TrimStart('v', 'V')} 已下载就绪", systemNotify: false, durationSeconds: 4.5);
                }
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                UpdateStatus = $"软件下载或校验失败：{ex.Message}";
                _dialogs.ShowToast("更新失败", ex.Message, isError: true, systemNotify: false);
            });
        }
        finally
        {
            _dispatcher.Invoke(() => IsDownloadingUpdate = false);
        }
    }

    public async Task DownloadResourceUpdateAsync()
    {
        if (_lastResourceCheckResult?.SelectedAsset is null) return;

        if (HasHigherPrecedenceSoftwarePending(out var pendingSoft))
        {
            _dispatcher.Invoke(() =>
            {
                RecordDeferredResourceHotfix(
                    _lastResourceCheckResult.LatestVersion,
                    pendingSoft!.TargetVersion,
                    _lastResourceCheckResult.Notes);
                _dialogs.ShowToast("HAA", DeferredResourceHotfixNotice, systemNotify: false, durationSeconds: 5.0);
            });
            return;
        }

        IsDownloadingUpdate = true;
        DownloadProgress = 0;
        UpdateStatus = $"正在下载资源更新 {_lastResourceCheckResult.SelectedAsset.Name}...";
        try
        {
            var resFeed = string.IsNullOrWhiteSpace(ResourceUpdateFeedUrl) ? UpdateFeedUrl : ResourceUpdateFeedUrl;
            var progress = new Progress<double>(p => _dispatcher.BeginInvoke(() => DownloadProgress = p * 100.0));
            var result = await _updateService.DownloadAndPrepareResourceUpdateAsync(
                resFeed,
                _lastResourceCheckResult.SelectedAsset,
                _lastResourceCheckResult.LatestVersion,
                progress,
                httpProxy: HttpProxy);

            _dispatcher.Invoke(() =>
            {
                if (result.Mode == ResourceUpdateApplyMode.StagedForRestart)
                {
                    _lastResourceCheckResult = _lastResourceCheckResult with { HasUpdate = false };
                    if (_deferredResourceHotfix is not null &&
                        UpdateService.CompareVersions(result.TargetVersion, _deferredResourceHotfix.ResourceVersion) >= 0)
                    {
                        ClearDeferredResourceHotfixState(clearStore: true);
                    }
                    DownloadResourceUpdateCommand.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(HasPendingUpdate));
                    InstallPendingUpdateCommand.RaiseCanExecuteChanged();
                    UpdateStatus = result.Message;
                    _onUpdateBannerChanged($"资源更新 {result.TargetVersion} 已就绪，重启生效");
                    _dialogs.ShowToast("HAA", $"资源更新 {result.TargetVersion} 已下载就绪，重启生效", systemNotify: false, durationSeconds: 5.0);
                }
                else if (result.Mode == ResourceUpdateApplyMode.SkippedHigherPrecedencePending)
                {
                    OnPropertyChanged(nameof(HasPendingUpdate));
                    InstallPendingUpdateCommand.RaiseCanExecuteChanged();
                    RecordDeferredResourceHotfix(
                        result.TargetVersion,
                        result.PendingRecord?.TargetVersion ?? "",
                        _lastResourceCheckResult.Notes);
                    _dialogs.ShowToast("HAA", DeferredResourceHotfixNotice, systemNotify: false, durationSeconds: 5.0);
                }
                else
                {
                    _resourceVersionOverride = result.TargetVersion;
                    _lastResourceCheckResult = _lastResourceCheckResult with { HasUpdate = false };
                    if (_deferredResourceHotfix is not null &&
                        UpdateService.CompareVersions(result.TargetVersion, _deferredResourceHotfix.ResourceVersion) >= 0)
                    {
                        ClearDeferredResourceHotfixState(clearStore: true);
                    }
                    OnPropertyChanged(nameof(ResourceVersion));
                    DownloadResourceUpdateCommand.RaiseCanExecuteChanged();
                    UpdateStatus = result.Message;
                    _onUpdateBannerChanged(_lastCheckResult?.HasUpdate == true
                        ? $"检测到软件更新：v{_lastCheckResult.LatestVersion.TrimStart('v', 'V')}"
                        : "");
                    _dialogs.ShowToast("HAA", $"资源已更新至 {result.TargetVersion}", systemNotify: false, durationSeconds: 4.5);
                }
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                UpdateStatus = $"资源更新失败：{ex.Message}";
                _dialogs.ShowToast("资源更新失败", ex.Message, isError: true, systemNotify: false);
            });
        }
        finally
        {
            _dispatcher.Invoke(() => IsDownloadingUpdate = false);
        }
    }

    private void InstallPendingUpdate()
    {
        try
        {
            if (_updateService.LaunchPendingUpdate())
            {
                _configStore.SaveImmediate();
                System.Windows.Application.Current?.Shutdown();
            }
        }
        catch (Exception ex)
        {
            UpdateStatus = $"启动更新器失败：{ex.Message}";
        }
    }

    private void BrowseBackgroundImage()
    {
        var initialDir = !string.IsNullOrWhiteSpace(BackgroundImagePath) && File.Exists(BackgroundImagePath)
            ? Path.GetDirectoryName(BackgroundImagePath)
            : Path.Combine(_appRoot, "assets");
        var picked = _dialogs.PickFile("选择背景图片", "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp", initialDir);
        if (!string.IsNullOrWhiteSpace(picked))
            BackgroundImagePath = picked;
    }

    private void ClearBackgroundImage()
    {
        BackgroundImagePath = "";
    }

    private void OpenDebugFolder()
    {
        _dialogs.OpenFolder(Path.Combine(_appRoot, "debug"));
    }

    private void ExportLogArchive()
    {
        var debugDir = Path.Combine(_appRoot, "debug");
        if (!Directory.Exists(debugDir))
        {
            FeedbackStatus = "暂无 debug 日志目录。";
            return;
        }

        var savePath = _dialogs.SaveFile("导出日志压缩包", "ZIP 压缩包 (*.zip)|*.zip", $"haa_logs_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
        if (string.IsNullOrWhiteSpace(savePath)) return;

        try
        {
            if (File.Exists(savePath)) File.Delete(savePath);
            using var zip = ZipFile.Open(savePath, ZipArchiveMode.Create);
            int count = 0;
            foreach (var file in Directory.EnumerateFiles(debugDir, "*.log", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(debugDir, file);
                zip.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
                count++;
            }
            var cfg = Path.Combine(_appRoot, "config", "haa.json");
            if (File.Exists(cfg))
                zip.CreateEntryFromFile(cfg, "haa.json", CompressionLevel.Optimal);

            FeedbackStatus = $"已导出 {count} 份日志至：{savePath}";
            _dialogs.ShowToast("HAA", $"已导出 {count} 份日志压缩包", systemNotify: false);
        }
        catch (Exception ex)
        {
            FeedbackStatus = $"导出日志失败：{ex.Message}";
            _dialogs.ShowToast("导出失败", ex.Message, isError: true, systemNotify: false);
        }
    }

    public async Task CleanDebugNowAsync()
    {
        try
        {
            var report = await _retentionPolicy.CleanAsync().ConfigureAwait(false);
            _dispatcher.Invoke(() =>
            {
                var kb = report.FreedBytes / 1024.0;
                FeedbackStatus = report.DeletedFiles > 0
                    ? $"已清理 {report.DeletedFiles} 个调试文件，释放 {kb:F1} KB。"
                    : "debug 目录无需清理。";
                _dialogs.ShowToast("HAA", FeedbackStatus, systemNotify: false);
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                FeedbackStatus = $"清理调试目录失败：{ex.Message}";
                _dialogs.ShowToast("清理失败", ex.Message, isError: true, systemNotify: false);
            });
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _retentionPolicy.PolicyChanged -= OnRetentionPolicyChanged;
    }

    private void CreateProfile()
    {
        var name = _dialogs.PromptText("新建配置方案", "请输入方案名称：", $"方案 {Profiles.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;

        var profile = HaaProfile.CreateDefault($"p_{Guid.NewGuid():N}"[..10], name.Trim());
        LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profile, _interfaceDoc);
        _configStore.Current.Profiles.Add(profile);
        Profiles.Add(profile);
        ActiveProfile = profile;
        DeleteProfileCommand.RaiseCanExecuteChanged();
        _configStore.ScheduleSave();
    }

    private void RenameProfile()
    {
        var name = _dialogs.PromptText("重命名当前方案", "请输入新的方案名称：", ActiveProfile.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        ActiveProfile.Name = name.Trim();
        var idx = Profiles.IndexOf(ActiveProfile);
        if (idx >= 0)
        {
            Profiles.RemoveAt(idx);
            Profiles.Insert(idx, ActiveProfile);
        }
        _configStore.ScheduleSave();
    }

    private void DeleteProfile()
    {
        if (Profiles.Count <= 1) return;
        if (!_dialogs.Confirm("删除配置方案", $"确定要删除方案「{ActiveProfile.Name}」吗？"))
            return;

        var toRemove = ActiveProfile;
        var next = Profiles.First(p => !ReferenceEquals(p, toRemove));
        ActiveProfile = next;
        Profiles.Remove(toRemove);
        _configStore.Current.Profiles.Remove(toRemove);
        DeleteProfileCommand.RaiseCanExecuteChanged();
        _configStore.ScheduleSave();
    }

    private void ApplyFilter()
    {
        var q = _searchQuery.Trim();
        var advVisible = EffectiveShowAdvanced;
        foreach (var cat in Categories)
        {
            var advAllowed = !cat.IsAdvanced || advVisible;
            var match = string.IsNullOrEmpty(q)
                     || cat.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || cat.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase);

            cat.IsVisible = advAllowed && match;
            cat.IsHighlighted = !string.IsNullOrEmpty(q) && match;
        }

        OnPropertyChanged(nameof(IsConnectionSectionVisible));
        OnPropertyChanged(nameof(IsStartupSectionVisible));
        OnPropertyChanged(nameof(IsResourceSectionVisible));
        OnPropertyChanged(nameof(IsScheduleSectionVisible));
        OnPropertyChanged(nameof(IsUiAndLogSectionVisible));
        OnPropertyChanged(nameof(IsUpdateSectionVisible));
        OnPropertyChanged(nameof(IsFeedbackSectionVisible));
        OnPropertyChanged(nameof(IsAboutSectionVisible));
        OnPropertyChanged(nameof(IsProfilesSectionVisible));
        OnPropertyChanged(nameof(IsPerformanceSectionVisible));
    }

    private bool MatchesSection(string key)
    {
        var cat = Categories.FirstOrDefault(c => c.Key == key);
        return cat?.IsVisible ?? true;
    }
}

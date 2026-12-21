using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Formation;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;

namespace Haa.Wpf.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private readonly string _appRoot;
    private readonly ConfigStore _configStore;
    private readonly InterfaceDocument _interfaceDoc;
    private readonly TaskRunner _runner;
    private readonly UpdateService _updateService;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;
    private readonly Action<string>? _applyTheme;
    private readonly Action<string>? _applyAccentColor;
    private readonly AppLaunchOptions _launchOptions;
    private readonly bool _hadPostUpdateResult;
    private readonly Func<DateTime> _schedulerClock;
    private readonly ScheduledTaskService _scheduler;
    private readonly IToolStateStore _toolStateStore;
    private readonly IDebugRetentionPolicyService _retentionPolicy;
    private readonly ICharacterCatalogService _characterCatalog;
    private readonly IMaaConnectOptionsBuilder _connectOptionsBuilder;
    private readonly DeviceConnectionReadModel _connectionReadModel;
    private int _startupAutoRunTriggered;
    private CopilotViewModel? _copilot;

    public event Action? BringToFrontRequested;
    public event Action? TrayPreferencesChanged;

    public AppLaunchOptions LaunchOptions => _launchOptions;
    internal ScheduledTaskService Scheduler => _scheduler;
    public void RequestBringToFront() => BringToFrontRequested?.Invoke();

    private int _selectedTabIndex;
    private bool _isTopMost;
    private string _updateBannerText = "";
    private string _integrityWarning = "";
    private bool _hasUnsavedConfigChanges;
    private string _configSaveErrorMessage = "";
    private string _loadedBackgroundPath = "";
    private BitmapSource? _backgroundImage;

    public ConnectionViewModel Connection { get; }
    public TaskQueueViewModel TaskQueue { get; }
    public bool IsCopilotInitialized => _copilot is not null;
    public CopilotViewModel Copilot => _copilot ??= new CopilotViewModel(
        _appRoot,
        _dialogs,
        onPresetsChanged: TaskQueue.RefreshCombatPresetChoices,
        catalogService: _characterCatalog);
    public ToolboxViewModel Toolbox { get; }
    public SettingsViewModel Settings { get; }
    internal IDeviceConnectionReadModel ConnectionReadModel => _connectionReadModel;
    internal IDebugRetentionPolicyService RetentionPolicy => _retentionPolicy;
    internal ICharacterCatalogService CharacterCatalog => _characterCatalog;
    internal IToolStateStore ToolStateStore => _toolStateStore;

    public MainViewModel(
        string appRoot,
        ConfigStore configStore,
        InterfaceDocument interfaceDoc,
        EmulatorDiscovery discovery,
        IMaaRuntimeFactory runtimeFactory,
        TaskRunner runner,
        UpdateService updateService,
        IUiDispatcher dispatcher,
        IDialogService dialogs,
        Action<string>? applyTheme = null,
        Action<string>? applyAccentColor = null,
        AppLaunchOptions? launchOptions = null,
        IScheduledTaskCommandRunner? scheduledTaskCommandRunner = null,
        Func<string>? exePathProvider = null,
        Func<DateTime>? schedulerClock = null,
        TimeSpan? schedulerLateWakeGraceWindow = null,
        IToolStateStore? toolStateStore = null,
        IDebugRetentionPolicyService? retentionPolicy = null,
        ICharacterCatalogService? characterCatalog = null,
        IMaaConnectOptionsBuilder? connectOptionsBuilder = null,
        IReadOnlyList<ToolDescriptor>? toolDescriptors = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _configStore = configStore;
        _interfaceDoc = interfaceDoc;
        _runner = runner;
        _updateService = updateService;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _applyTheme = applyTheme;
        _applyAccentColor = applyAccentColor;
        _launchOptions = launchOptions ?? AppLaunchOptions.Default;
        _schedulerClock = schedulerClock ?? (() => DateTime.Now);
        _toolStateStore = toolStateStore ?? new JsonToolStateStore(Path.Combine(_appRoot, "config", "tools"));
        _retentionPolicy = retentionPolicy ?? DebugRetentionPolicyService.FromAppRoot(configStore, _appRoot);
        _characterCatalog = characterCatalog ?? new CharacterCatalogService(_appRoot);
        _connectOptionsBuilder = connectOptionsBuilder ?? new MaaConnectOptionsBuilder(discovery);
        _scheduler = new ScheduledTaskService(
            () => _configStore.Current.Schedule,
            clock: _schedulerClock,
            lateWakeGraceWindow: schedulerLateWakeGraceWindow);
        _scheduler.SlotTriggered += OnScheduledSlotTriggered;
        _scheduler.LoopError += OnSchedulerLoopError;

        Connection = new ConnectionViewModel(configStore, interfaceDoc, discovery, runtimeFactory, dispatcher, dialogs);
        Connection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ConnectionViewModel.DisplayAddress) or nameof(ConnectionViewModel.Address) or nameof(ConnectionViewModel.PresetName) or nameof(ConnectionViewModel.ResourceName))
                OnPropertyChanged(nameof(TitleText));
        };
        _connectionReadModel = new DeviceConnectionReadModel(
            Connection,
            () => _configStore.Current.GetActiveProfile().Connection);

        TaskQueue = new TaskQueueViewModel(appRoot, configStore, interfaceDoc, Connection, runner, dispatcher, dialogs);
        var toolContext = new ToolHostContext(
            connection: _connectionReadModel,
            connectOptionsBuilder: _connectOptionsBuilder,
            sessionFactory: runtimeFactory.CreateSession,
            retentionPolicy: _retentionPolicy,
            characterCatalog: _characterCatalog,
            toolStateStore: _toolStateStore,
            dialogs: dialogs,
            dispatcher: dispatcher,
            appRoot: _appRoot);
        Toolbox = new ToolboxViewModel(toolContext, toolDescriptors);
        Settings = new SettingsViewModel(
            appRoot,
            configStore,
            interfaceDoc,
            Connection,
            updateService,
            dispatcher,
            dialogs,
            onProfileSwitched: OnProfileSwitched,
            onThemeChanged: theme => _applyTheme?.Invoke(theme),
            onUpdateBannerChanged: text => UpdateBannerText = text,
            onUiPreferencesChanged: RefreshUiPreferences,
            onAccentColorChanged: accent => _applyAccentColor?.Invoke(accent),
            scheduledTaskCommandRunner: scheduledTaskCommandRunner,
            exePathProvider: exePathProvider,
            retentionPolicy: _retentionPolicy);

        _runner.PhaseChanged += OnRunnerPhaseChanged;
        _configStore.SaveFailed += OnConfigSaveFailed;
        _configStore.Saved += OnConfigSaved;

        ToggleTopMostCommand = new RelayCommand(() => IsTopMost = !IsTopMost);
        OpenUpdateSectionCommand = new RelayCommand(() =>
        {
            SelectedTabIndex = 3;
            Settings.SelectedCategory = Settings.Categories.FirstOrDefault(c => c.Key == "Update");
        });
        DismissIntegrityWarningCommand = new RelayCommand(() => IntegrityWarning = "");
        RetrySaveConfigCommand = new RelayCommand(RetrySaveConfig);

        if (_configStore.HasUnsavedChanges && _configStore.LastSaveError is not null)
        {
            _hasUnsavedConfigChanges = true;
            _configSaveErrorMessage = BuildConfigSaveErrorMessage(_configStore.LastSaveError.Message);
        }

        ReloadBackgroundImage();

        var prevUpdateResult = _updateService.PendingStore.ConsumeResult();
        _hadPostUpdateResult = !string.IsNullOrWhiteSpace(prevUpdateResult);
        if (_hadPostUpdateResult)
        {
            TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
                DateTime.Now,
                prevUpdateResult!.Contains("失败") ? LogLevel.Error : LogLevel.Success,
                "Update",
                prevUpdateResult));
        }
    }

    public RelayCommand ToggleTopMostCommand { get; }
    public RelayCommand OpenUpdateSectionCommand { get; }
    public RelayCommand DismissIntegrityWarningCommand { get; }
    public RelayCommand RetrySaveConfigCommand { get; }

    public string TitleText
    {
        get
        {
            var ui = _configStore.Current.Ui;
            var profile = _configStore.Current.GetActiveProfile();
            var profileName = string.IsNullOrWhiteSpace(profile.Name) ? "Default" : profile.Name.Trim();
            var parts = new List<string> { $"HAA ({profileName})" };

            var commit = HaaCoreInfo.BuildCommit;
            var commitTag = string.IsNullOrEmpty(commit) ? "" : $"#{commit}";

            if (ui.ShowTitleVersion)
                parts.Add($"v{HaaCoreInfo.ArchitectureVersion}{commitTag}");

            if (ui.ShowTitleResource && !string.IsNullOrWhiteSpace(_interfaceDoc.Version))
            {
                var resVer = _interfaceDoc.Version.Trim();
                if (!resVer.Contains('#') && !string.IsNullOrEmpty(commitTag))
                    resVer += commitTag;
                parts.Add(resVer);
            }

            var preset = ui.ShowTitleConnectionPreset ? Connection.PresetName?.Trim() ?? "" : "";
            var addr = ui.ShowTitleAddress ? Connection.Address?.Trim() ?? "" : "";
            if (!string.IsNullOrEmpty(preset) && !string.IsNullOrEmpty(addr))
                parts.Add($"{preset} ({addr})");
            else if (!string.IsNullOrEmpty(preset))
                parts.Add(preset);
            else if (!string.IsNullOrEmpty(addr))
                parts.Add(addr);

            var resMeta = Connection.AvailableResources.FirstOrDefault(r =>
                string.Equals(r.Name, Connection.ResourceName, StringComparison.OrdinalIgnoreCase));
            var serverLabel = resMeta?.Description?.Trim() ?? Connection.ResourceName?.Trim() ?? "";
            if (!string.IsNullOrEmpty(serverLabel))
                parts.Add(serverLabel);

            return string.Join(" - ", parts);
        }
    }

    public BitmapSource? BackgroundImage
    {
        get => _backgroundImage;
        private set
        {
            if (SetProperty(ref _backgroundImage, value))
                OnPropertyChanged(nameof(HasBackgroundImage));
        }
    }

    public bool HasBackgroundImage => _backgroundImage is not null;
    public double BackgroundOpacity => _configStore.Current.Ui.BackgroundOpacity;
    public double BackgroundBlurRadius => _configStore.Current.Ui.BackgroundBlurRadius;
    public Stretch BackgroundStretchMode => _configStore.Current.Ui.BackgroundStretch switch
    {
        "Uniform" => Stretch.Uniform,
        "Fill" => Stretch.Fill,
        "None" => Stretch.None,
        _ => Stretch.UniformToFill
    };

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            var previous = _selectedTabIndex;
            if (!SetProperty(ref _selectedTabIndex, value)) return;
            if (previous == 2 && value != 2)
                Toolbox.SetHostTabActive(false);
            if (value == 1)
                Copilot.EnsureCatalogLoaded();
            if (value == 2)
                Toolbox.SetHostTabActive(true);
        }
    }

    public bool IsTopMost
    {
        get => _isTopMost;
        set => SetProperty(ref _isTopMost, value);
    }

    public string UpdateBannerText
    {
        get => _updateBannerText;
        private set
        {
            if (SetProperty(ref _updateBannerText, value))
                OnPropertyChanged(nameof(HasUpdateBanner));
        }
    }

    public bool HasUpdateBanner => !string.IsNullOrWhiteSpace(_updateBannerText);

    public string IntegrityWarning
    {
        get => _integrityWarning;
        private set
        {
            if (SetProperty(ref _integrityWarning, value))
                OnPropertyChanged(nameof(HasIntegrityWarning));
        }
    }

    public bool HasIntegrityWarning => !string.IsNullOrWhiteSpace(_integrityWarning);

    public bool HasUnsavedConfigChanges
    {
        get => _hasUnsavedConfigChanges;
        private set => SetProperty(ref _hasUnsavedConfigChanges, value);
    }

    public string ConfigSaveErrorMessage
    {
        get => _configSaveErrorMessage;
        private set => SetProperty(ref _configSaveErrorMessage, value);
    }

    public bool ShowTrayIcon => _configStore.Current.Ui.ShowTrayIcon;
    public bool MinimizeToTray => _configStore.Current.Ui.MinimizeToTray;

    public void RefreshUiPreferences()
    {
        TransitionHelper.SetSpeed(_configStore.Current.Ui.TransitionSpeed);
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(BackgroundOpacity));
        OnPropertyChanged(nameof(BackgroundBlurRadius));
        OnPropertyChanged(nameof(BackgroundStretchMode));
        OnPropertyChanged(nameof(ShowTrayIcon));
        OnPropertyChanged(nameof(MinimizeToTray));
        ReloadBackgroundImage();
        TaskQueue.RefreshUiPreferences();
        UpdateSleepInhibition(_runner.Phase != RunnerPhase.Idle);
        TrayPreferencesChanged?.Invoke();
    }

    public void ShowAnnouncementIfNeeded()
    {
        var doc = AnnouncementLoader.Load(_appRoot, HaaCoreInfo.ArchitectureVersion);
        if (doc is null) return;

        var dismissedKey = _configStore.Current.Ui.LastDismissedAnnouncementKey ?? "";
        if (string.Equals(dismissedKey, doc.AnnouncementKey, StringComparison.OrdinalIgnoreCase))
            return;

        var doNotShowAgain = _dialogs.ShowAnnouncement(doc, requireScrollToBottom: true, initialChecked: false);
        if (doNotShowAgain)
        {
            _configStore.Current.Ui.LastDismissedAnnouncementKey = doc.AnnouncementKey;
            _configStore.ScheduleSave();
        }
    }

    private void ReloadBackgroundImage()
    {
        var path = _configStore.Current.Ui.BackgroundImagePath?.Trim() ?? "";
        if (string.Equals(_loadedBackgroundPath, path, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(path) || _backgroundImage is not null))
        {
            return;
        }

        _loadedBackgroundPath = path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            BackgroundImage = null;
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            BackgroundImage = bmp;
        }
        catch
        {
            BackgroundImage = null;
        }
    }

    private void OnRunnerPhaseChanged(RunnerPhase phase)
    {
        UpdateSleepInhibition(phase != RunnerPhase.Idle);
    }

    private void UpdateSleepInhibition(bool running)
    {
        try
        {
            if (running && _configStore.Current.Ui.PreventSleepWhileRunning)
                SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
            else
                SetThreadExecutionState(ES_CONTINUOUS);
        }
        catch
        {
        }
    }

    public async Task RunPostStartupTasksAsync()
    {
        var integrity = await PackageIntegrity.CheckAsync(_appRoot);
        if (!integrity.IsValid)
        {
            _dispatcher.BeginInvoke(() =>
            {
                IntegrityWarning = integrity.BuildMessage();
                TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "Integrity", integrity.BuildMessage()));
            });
        }

        _ = _retentionPolicy.CleanAsync();

        if (_configStore.Current.Update.AutoCheck)
        {
            _ = Settings.CheckUpdateAsync(silentIfLatest: true);
        }

        bool autoRunClaimed = false;
        int? claimedSlotIndex = _launchOptions.ScheduleSlotIndex;

        if (_launchOptions.AutoRun)
        {
            var coldPayload = new ScheduleTriggerPayload(
                AutoRun: true,
                ScheduleSlotIndex: _launchOptions.ScheduleSlotIndex,
                TriggeredAtLocal: _schedulerClock());
            var decision = _scheduler.TryClaimExternalTrigger(coldPayload, _configStore.Current.Schedule);
            if (decision.ShouldRun)
            {
                autoRunClaimed = true;
                claimedSlotIndex = decision.ResolvedSlotIndex;

                if (claimedSlotIndex is int slotIdx)
                {
                    var sched = _configStore.Current.Schedule;
                    sched.EnsureSlotCount();
                    if (sched.UseCustomProfilePerSlot && slotIdx >= 0 && slotIdx < sched.Slots.Count)
                    {
                        var slotProfileId = sched.Slots[slotIdx].ProfileId;
                        if (!string.IsNullOrWhiteSpace(slotProfileId))
                        {
                            _dispatcher.Invoke(() =>
                            {
                                var target = Settings.Profiles.FirstOrDefault(p =>
                                    string.Equals(p.Id, slotProfileId, StringComparison.OrdinalIgnoreCase));
                                if (target is not null && !ReferenceEquals(Settings.ActiveProfile, target))
                                    Settings.ActiveProfile = target;
                            });
                        }
                    }
                }
            }
            else
            {
                var skipMsg = decision.SkipReason switch
                {
                    "slot_disabled" => $"检测到 --autorun 启动参数（定时 {(_launchOptions.ScheduleSlotIndex ?? 0) + 1}），该定时槽位未启用，已跳过自动执行。",
                    "schedule_disabled" => "检测到 --autorun 启动参数，当前未启用任何定时槽位，已跳过自动执行。",
                    "duplicate" => $"检测到 --autorun 启动参数（{decision.DedupKey}），该时段已触发，已去重跳过。",
                    _ => $"检测到 --autorun 启动参数，条件不满足（{decision.SkipReason}），已跳过自动执行。"
                };
                _dispatcher.BeginInvoke(() =>
                    TaskQueue.AppendLogOnUiThread(new HaaLogEntry(_schedulerClock(), LogLevel.Info, "Schedule", skipMsg)));
            }
        }

        var shouldAutoRun = autoRunClaimed ||
            (!_launchOptions.AutoRun &&
             _configStore.Current.Ui.AutoStartTasksOnLaunch &&
             !(_hadPostUpdateResult && _configStore.Current.Ui.SkipAutoRunAfterUpdateRestart));

        _scheduler.Start();

        if (_configStore.Current.GetActiveProfile().Connection.AutoLaunchEmulatorOnStart)
        {
            var emu = _configStore.Current.GetActiveProfile().Connection.EmulatorPath;
            var args = _configStore.Current.GetActiveProfile().Connection.EmulatorArgs ?? "";
            if (!string.IsNullOrWhiteSpace(emu) && File.Exists(emu))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = emu,
                        Arguments = args,
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }

        if (shouldAutoRun && Interlocked.Exchange(ref _startupAutoRunTriggered, 1) == 0)
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (TaskQueue.IsRunning) return;
                if (_launchOptions.AutoRun)
                {
                    var msg = claimedSlotIndex is int idx
                        ? $"检测到 --autorun 启动参数（定时 {idx + 1}），自动开始执行任务队列。"
                        : "检测到 --autorun 启动参数，自动开始执行任务队列。";
                    TaskQueue.AppendLogOnUiThread(new HaaLogEntry(_schedulerClock(), LogLevel.Info, "Schedule", msg));
                }
                _ = TaskQueue.LinkStartOrStopAsync();
            });
        }
    }

    /// <summary>
    /// Handles a forwarded `--autorun` schedule trigger payload sent by a secondary HAA instance over IPC.
    /// Enforces slot enablement and unified `(scheduledDate, slotIndex, hour, minute)` deduplication.
    /// </summary>
    public bool HandleForwardedScheduleTrigger(ScheduleTriggerPayload payload)
    {
        if (payload is null || !payload.AutoRun)
            return false;

        var decision = _scheduler.TryClaimExternalTrigger(payload, _configStore.Current.Schedule);
        if (!decision.ShouldRun)
        {
            var skipMsg = decision.SkipReason switch
            {
                "slot_disabled" => $"收到第二实例 --autorun 转发（定时 {(payload.ScheduleSlotIndex ?? 0) + 1}），该定时槽位未启用，已跳过。",
                "schedule_disabled" => "收到第二实例 --autorun 转发，当前未启用任何定时槽位，已跳过。",
                "duplicate" => $"收到第二实例 --autorun 转发（{decision.DedupKey}），该时段已触发，已去重跳过。",
                _ => $"收到第二实例 --autorun 转发，条件不满足（{decision.SkipReason}），已跳过。"
            };
            _dispatcher.BeginInvoke(() =>
                TaskQueue.AppendLogOnUiThread(new HaaLogEntry(_schedulerClock(), LogLevel.Info, "Schedule", skipMsg)));
            return false;
        }

        var logMsg = decision.ResolvedSlotIndex is int idx
            ? $"收到第二实例 --autorun 转发（定时 {idx + 1}），开始执行定时任务。"
            : "收到第二实例 --autorun 转发，开始执行任务队列。";
        DispatchScheduledRun(decision.ResolvedSlotIndex, decision.Slot, logMsg);
        return true;
    }

    private void OnSchedulerLoopError(string message, Exception ex)
    {
        _dispatcher.BeginInvoke(() =>
            TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "Schedule", message)));
    }

    private void OnScheduledSlotTriggered(int slotIndex, ScheduleSlotConfig slot)
        => DispatchScheduledRun(slotIndex, slot, logMessage: null);

    private void DispatchScheduledRun(int? slotIndex, ScheduleSlotConfig? slot, string? logMessage)
    {
        _dispatcher.BeginInvoke(async () =>
        {
            if (!string.IsNullOrWhiteSpace(logMessage))
                TaskQueue.AppendLogOnUiThread(new HaaLogEntry(_schedulerClock(), LogLevel.Info, "Schedule", logMessage));

            var sched = _configStore.Current.Schedule;
            if (sched.NotifyBeforeRun && slotIndex is int idx && slot is not null)
                _dialogs.ShowToast("HAA 定时执行", $"定时 {idx + 1}（{slot.Hour:D2}:{slot.Minute:D2}）已触发，开始执行任务。");

            if (sched.ForceStart && sched.ShowWindowBeforeForceStart)
                BringToFrontRequested?.Invoke();

            if (TaskQueue.IsRunning)
            {
                if (!sched.ForceStart) return;
                _runner.Stop();
                for (int i = 0; i < 40 && TaskQueue.IsRunning; i++)
                    await Task.Delay(200);
            }

            if (sched.UseCustomProfilePerSlot && slot is not null && !string.IsNullOrWhiteSpace(slot.ProfileId))
            {
                var target = Settings.Profiles.FirstOrDefault(p => string.Equals(p.Id, slot.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (target is not null && !ReferenceEquals(Settings.ActiveProfile, target))
                    Settings.ActiveProfile = target;
            }

            if (!TaskQueue.IsRunning)
                await TaskQueue.LinkStartOrStopAsync();
        });
    }

    private void OnProfileSwitched(HaaProfile profile)
    {
        Connection.BindProfile(profile);
        TaskQueue.LoadProfile(profile);
        OnPropertyChanged(nameof(TitleText));
    }

    private void OnConfigSaveFailed(ConfigSaveErrorEventArgs args)
    {
        var message = BuildConfigSaveErrorMessage(args);
        _dispatcher.BeginInvoke(() =>
        {
            if (!_configStore.HasUnsavedChanges)
                return;

            HasUnsavedConfigChanges = true;
            ConfigSaveErrorMessage = message;
        });
    }

    private void OnConfigSaved(HaaConfig _)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_configStore.HasUnsavedChanges)
                return;

            HasUnsavedConfigChanges = false;
            ConfigSaveErrorMessage = "";
        });
    }

    private void RetrySaveConfig()
    {
        try
        {
            _configStore.SaveNow();
            var stillUnsaved = _configStore.HasUnsavedChanges;
            HasUnsavedConfigChanges = stillUnsaved;
            if (!stillUnsaved)
                ConfigSaveErrorMessage = "";
        }
        catch (Exception ex)
        {
            var message = BuildConfigSaveErrorMessage(ex.Message);
            HasUnsavedConfigChanges = true;
            ConfigSaveErrorMessage = message;
            TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Error, "Config", message));
        }
    }

    private static string BuildConfigSaveErrorMessage(ConfigSaveErrorEventArgs args)
    {
        var reason = string.IsNullOrWhiteSpace(args.Exception.Message)
            ? args.Exception.GetType().Name
            : args.Exception.Message;
        return args.RetriesExhausted
            ? $"配置保存失败（已达最大重试次数）：{reason}。当前更改尚未写入磁盘，请检查文件占用或权限后重试。"
            : $"配置保存失败（第 {args.Attempt} 次尝试，正在重试）：{reason}";
    }

    private static string BuildConfigSaveErrorMessage(string reason) =>
        $"配置保存失败：{reason}。当前更改尚未写入磁盘，请检查文件占用或权限后重试。";

    public void Dispose()
    {
        _configStore.SaveFailed -= OnConfigSaveFailed;
        _configStore.Saved -= OnConfigSaved;
        _scheduler.SlotTriggered -= OnScheduledSlotTriggered;
        _scheduler.LoopError -= OnSchedulerLoopError;
        _scheduler.Dispose();
        _runner.PhaseChanged -= OnRunnerPhaseChanged;
        Toolbox.Dispose();
        Settings.Dispose();
        _connectionReadModel.Dispose();
        UpdateSleepInhibition(false);
        _runner.Dispose();
        _configStore.Dispose();
    }
}

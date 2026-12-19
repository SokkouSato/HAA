using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;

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
    private readonly ScheduledTaskService _scheduler;
    private int _startupAutoRunTriggered;
    private CopilotViewModel? _copilot;

    public event Action? BringToFrontRequested;
    public event Action? TrayPreferencesChanged;

    public AppLaunchOptions LaunchOptions => _launchOptions;
    public void RequestBringToFront() => BringToFrontRequested?.Invoke();

    private int _selectedTabIndex;
    private bool _isTopMost;
    private string _updateBannerText = "";
    private string _integrityWarning = "";
    private string _loadedBackgroundPath = "";
    private BitmapSource? _backgroundImage;

    public ConnectionViewModel Connection { get; }
    public TaskQueueViewModel TaskQueue { get; }
    public bool IsCopilotInitialized => _copilot is not null;
    public CopilotViewModel Copilot => _copilot ??= new CopilotViewModel(
        _appRoot,
        _dialogs,
        onPresetsChanged: TaskQueue.RefreshCombatPresetChoices);
    public ToolboxViewModel Toolbox { get; }
    public SettingsViewModel Settings { get; }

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
        Func<string>? exePathProvider = null)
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
        _scheduler = new ScheduledTaskService(() => _configStore.Current.Schedule);
        _scheduler.SlotTriggered += OnScheduledSlotTriggered;
        _scheduler.LoopError += OnSchedulerLoopError;

        Connection = new ConnectionViewModel(configStore, interfaceDoc, discovery, runtimeFactory, dispatcher, dialogs);
        Connection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ConnectionViewModel.DisplayAddress) or nameof(ConnectionViewModel.Address) or nameof(ConnectionViewModel.PresetName) or nameof(ConnectionViewModel.ResourceName))
                OnPropertyChanged(nameof(TitleText));
        };

        TaskQueue = new TaskQueueViewModel(appRoot, configStore, interfaceDoc, Connection, runner, dispatcher, dialogs);
        Toolbox = new ToolboxViewModel(appRoot, configStore, Connection, discovery, runtimeFactory, dispatcher, dialogs);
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
            exePathProvider: exePathProvider);

        _runner.PhaseChanged += OnRunnerPhaseChanged;

        ToggleTopMostCommand = new RelayCommand(() => IsTopMost = !IsTopMost);
        OpenUpdateSectionCommand = new RelayCommand(() =>
        {
            SelectedTabIndex = 3;
            Settings.SelectedCategory = Settings.Categories.FirstOrDefault(c => c.Key == "Update");
        });
        DismissIntegrityWarningCommand = new RelayCommand(() => IntegrityWarning = "");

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
            if (!SetProperty(ref _selectedTabIndex, value)) return;
            if (value == 1)
                Copilot.EnsureCatalogLoaded();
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

        var debugDir = Path.Combine(_appRoot, "debug");
        var days = _configStore.Current.Ui.LogRetentionDays;
        var cap = _configStore.Current.Ui.MaxDebugImages;
        _ = Task.Run(() => DebugCleanupService.Clean(debugDir, days, cap));

        if (_configStore.Current.Update.AutoCheck)
        {
            _ = Settings.CheckUpdateAsync(silentIfLatest: true);
        }

        var shouldAutoRun = _launchOptions.AutoRun ||
            (_configStore.Current.Ui.AutoStartTasksOnLaunch &&
             !(_hadPostUpdateResult && _configStore.Current.Ui.SkipAutoRunAfterUpdateRestart));

        if (_launchOptions.AutoRun)
        {
            // Prevent in-process scheduler from double-firing the exact minute that --autorun already handles.
            _scheduler.MarkSlotFiredForCurrentMinute(_configStore.Current.Schedule, _launchOptions.ScheduleSlotIndex);

            if (_launchOptions.ScheduleSlotIndex is int slotIdx)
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
                    var msg = _launchOptions.ScheduleSlotIndex is int idx
                        ? $"检测到 --autorun 启动参数（定时 {idx + 1}），自动开始执行任务队列。"
                        : "检测到 --autorun 启动参数，自动开始执行任务队列。";
                    TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Schedule", msg));
                }
                _ = TaskQueue.LinkStartOrStopAsync();
            });
        }
    }

    private void OnSchedulerLoopError(string message, Exception ex)
    {
        _dispatcher.BeginInvoke(() =>
            TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "Schedule", message)));
    }

    private void OnScheduledSlotTriggered(int slotIndex, ScheduleSlotConfig slot)
    {
        _dispatcher.BeginInvoke(async () =>
        {
            var sched = _configStore.Current.Schedule;
            if (sched.NotifyBeforeRun)
                _dialogs.ShowToast("HAA 定时执行", $"定时 {slotIndex + 1}（{slot.Hour:D2}:{slot.Minute:D2}）已触发，开始执行任务。");

            if (sched.ForceStart && sched.ShowWindowBeforeForceStart)
                BringToFrontRequested?.Invoke();

            if (TaskQueue.IsRunning)
            {
                if (!sched.ForceStart) return;
                _runner.Stop();
                for (int i = 0; i < 40 && TaskQueue.IsRunning; i++)
                    await Task.Delay(200);
            }

            if (sched.UseCustomProfilePerSlot && !string.IsNullOrWhiteSpace(slot.ProfileId))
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

    public void Dispose()
    {
        _scheduler.SlotTriggered -= OnScheduledSlotTriggered;
        _scheduler.LoopError -= OnSchedulerLoopError;
        _scheduler.Dispose();
        _runner.PhaseChanged -= OnRunnerPhaseChanged;
        Toolbox.Dispose();
        UpdateSleepInhibition(false);
        _runner.Dispose();
        _configStore.Dispose();
    }
}

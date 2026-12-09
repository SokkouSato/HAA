using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GongSolutions.Wpf.DragDrop;
using Haa.Core.Config;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public enum MiddlePanelMode
{
    Empty,
    Startup,
    TaskOptions,
    PostAction
}

public sealed class TaskItemViewModel : ObservableObject
{
    private readonly Action _onEnabledChanged;
    private bool _isSelected;
    private TaskRunState _runState = TaskRunState.Pending;

    public TaskEntryConfig Model { get; }
    public string DisplayName { get; private set; }
    public bool IsStartupTask => string.Equals(Model.Entry, "Startup.Entry", StringComparison.Ordinal);

    public TaskItemViewModel(TaskEntryConfig model, string displayName, Action onEnabledChanged)
    {
        Model = model;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? model.Name : displayName;
        _onEnabledChanged = onEnabledChanged;
    }

    public string Name
    {
        get => Model.Name;
        set
        {
            if (Model.Name == value) return;
            Model.Name = value;
            DisplayName = value;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    public bool IsEnabled
    {
        get => Model.Enabled;
        set
        {
            if (Model.Enabled == value) return;
            Model.Enabled = value;
            OnPropertyChanged(nameof(IsEnabled));
            _onEnabledChanged();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public TaskRunState RunState
    {
        get => _runState;
        set => SetProperty(ref _runState, value);
    }
}

public sealed class LogItemViewModel : ObservableObject
{
    private string _message;
    private int _repeatCount;
    private string _durationText;
    private BitmapSource? _thumbnail;
    private byte[]? _fullImageBytes;
    private string _dateFormat;

    public DateTime Timestamp { get; }
    public LogLevel Level { get; }
    public string Source { get; }
    public bool IsSectionDivider { get; }
    public string TimeText
    {
        get
        {
            try { return Timestamp.ToString(_dateFormat); }
            catch { return Timestamp.ToString("HH:mm:ss"); }
        }
    }

    public string LevelTag => Level switch
    {
        LogLevel.Success => "OK",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERR",
        LogLevel.Debug => "DBG",
        _ => "INFO"
    };

    public string Message
    {
        get => _message;
        private set
        {
            if (SetProperty(ref _message, value))
                OnPropertyChanged(nameof(FormattedLine));
        }
    }

    public int RepeatCount
    {
        get => _repeatCount;
        private set
        {
            if (SetProperty(ref _repeatCount, value))
            {
                OnPropertyChanged(nameof(RepeatText));
                OnPropertyChanged(nameof(HasRepeat));
                OnPropertyChanged(nameof(FormattedLine));
            }
        }
    }

    public string RepeatText => RepeatCount > 1 ? $"(×{RepeatCount})" : "";
    public bool HasRepeat => RepeatCount > 1;

    public string DurationText
    {
        get => _durationText;
        private set
        {
            if (SetProperty(ref _durationText, value))
            {
                OnPropertyChanged(nameof(HasDuration));
                OnPropertyChanged(nameof(FormattedLine));
            }
        }
    }

    public bool HasDuration => !string.IsNullOrWhiteSpace(_durationText);

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (SetProperty(ref _thumbnail, value))
                OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public string FormattedLine
    {
        get
        {
            if (IsSectionDivider) return Message;
            var rep = RepeatCount > 1 ? $" (×{RepeatCount})" : "";
            var dur = HasDuration ? $" ({DurationText})" : "";
            return $"[{TimeText}] [{LevelTag}] {Message}{dur}{rep}";
        }
    }

    public LogItemViewModel(HaaLogEntry entry, string dateFormat = "HH:mm:ss")
    {
        Timestamp = entry.Timestamp;
        Level = entry.Level;
        Source = entry.Source;
        IsSectionDivider = entry.IsSectionDivider;
        _message = entry.Message;
        _repeatCount = entry.RepeatCount;
        _durationText = entry.DurationText ?? "";
        _dateFormat = string.IsNullOrWhiteSpace(dateFormat) ? "HH:mm:ss" : dateFormat;
        _thumbnail = BitmapHelper.ToFrozenBitmapSource(entry.Thumbnail?.Downscale(320));
        _fullImageBytes = BitmapHelper.EncodeHighResJpeg(entry.Thumbnail);
    }

    public BitmapSource? GetFullPreviewBitmap()
        => BitmapHelper.DecodeFrozenImage(_fullImageBytes) ?? _thumbnail;

    public void ClearThumbnails()
    {
        Thumbnail = null;
        _fullImageBytes = null;
    }

    public void UpdateDateFormat(string dateFormat)
    {
        var fmt = string.IsNullOrWhiteSpace(dateFormat) ? "HH:mm:ss" : dateFormat;
        if (_dateFormat == fmt) return;
        _dateFormat = fmt;
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(FormattedLine));
    }

    public void IncrementRepeat(MaaImageFrame? newerFrame = null)
    {
        RepeatCount++;
        if (newerFrame is not null)
        {
            var thumb = BitmapHelper.ToFrozenBitmapSource(newerFrame.Downscale(320));
            if (thumb is not null)
                Thumbnail = thumb;
            var full = BitmapHelper.EncodeHighResJpeg(newerFrame);
            if (full is not null)
                _fullImageBytes = full;
        }
    }
}

/// <summary>
/// Tab 1 ("一键长草") three-column ViewModel.
/// Strictly enforces UI-thread mutations, in-place option diffing (never clearing ComboBox parent during callback),
/// O(1) incremental virtualized log updates, and guaranteed running-state reset in try/finally.
/// </summary>
public sealed class TaskQueueViewModel : ObservableObject, IDropTarget
{
    private static readonly HashSet<string> AdvancedOptionNames = new(StringComparer.Ordinal)
    {
        "force_open_support",
    };

    /// <summary>
    /// Legacy raw JSON / formation / support sub-options superseded by the top-level
    /// "战斗配队方案" + "自动战斗" selectors on Combat.Entry and Dungeon.Entry.
    /// Kept in interface.json & OptionCompiler for pipeline compilation, but hidden from UI.
    /// </summary>
    private static readonly HashSet<string> SupersededCombatOptionNames = new(StringComparer.Ordinal)
    {
        "json_load",
        "select_json",
        "select_support",
        "select_json_support",
        "select_support_notlist_basic_info",
        "select_support_notlist",
        "A",
        "B",
        "select_formation",
        "select_combat_list",
    };

    private readonly string _appRoot;
    private readonly ConfigStore _configStore;
    private readonly InterfaceDocument _interfaceDoc;
    private readonly TaskRunner _runner;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;

    private HaaProfile _profile;
    private TaskItemViewModel? _selectedTask;
    private MiddlePanelMode _middleMode = MiddlePanelMode.Startup;
    private bool _showAdvancedOptions;
    private bool _reconcilePending;
    private bool _isPostActionSelected;
    private string _bannerMessage = "";
    private bool _bannerIsError;
    private RunnerPhase _runnerPhase = RunnerPhase.Idle;
    private readonly List<HaaLogEntry> _rawLogs = [];

    public ConnectionViewModel Connection { get; }
    public PostActionViewModel PostAction { get; }

    public ObservableCollection<TaskItemViewModel> Tasks { get; } = [];
    public ObservableCollection<OptionFieldViewModel> ActiveOptionFields { get; } = [];
    public ObservableCollection<NamedOption> CombatPresetChoices { get; } = [];
    public ObservableCollection<NamedOption> CombatScriptChoices { get; } = [];
    public ObservableCollection<LogItemViewModel> VisibleLogs { get; } = [];
    public IReadOnlyList<InterfaceTaskConfig> TaskTemplates => _interfaceDoc.Tasks;
    private List<string> _presetFileNames = [];
    private string _selectedCombatPresetFile = "";
    private string _selectedCombatScript = "";
    private bool _syncingCombatPreset;
    private bool _hasAdvancedOptions;

    public TaskQueueViewModel(
        string appRoot,
        ConfigStore configStore,
        InterfaceDocument interfaceDoc,
        ConnectionViewModel connection,
        TaskRunner runner,
        IUiDispatcher dispatcher,
        IDialogService dialogs)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _configStore = configStore;
        _interfaceDoc = interfaceDoc;
        Connection = connection;
        _runner = runner;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _profile = configStore.Current.GetActiveProfile();
        PostAction = new PostActionViewModel(configStore, dialogs);

        SelectTaskCommand = new RelayCommand<TaskItemViewModel>(SelectTask);
        SelectPostActionCommand = new RelayCommand(SelectPostAction);
        AddTaskCommand = new RelayCommand<InterfaceTaskConfig>(AddTaskFromTemplate);
        DuplicateTaskCommand = new RelayCommand<TaskItemViewModel>(DuplicateTask);
        RenameTaskCommand = new RelayCommand<TaskItemViewModel>(RenameTask);
        DeleteTaskCommand = new RelayCommand<TaskItemViewModel>(DeleteTask);
        MoveTaskUpCommand = new RelayCommand<TaskItemViewModel>(t => MoveTask(t, -1));
        MoveTaskDownCommand = new RelayCommand<TaskItemViewModel>(t => MoveTask(t, +1));
        RunSingleTaskCommand = new RelayCommand<TaskItemViewModel>(t => _ = RunSubsetAsync(t, fromHere: false), _ => !IsRunning);
        RunFromHereCommand = new RelayCommand<TaskItemViewModel>(t => _ = RunSubsetAsync(t, fromHere: true), _ => !IsRunning);
        SelectAllCommand = new RelayCommand(() => SetAllEnabled(true));
        ClearSelectionCommand = new RelayCommand(ClearOrInverseSelection);
        LinkStartOrStopCommand = new RelayCommand(() => _ = LinkStartOrStopAsync());
        CopyLogsCommand = new RelayCommand(CopyLogs);
        ClearLogsCommand = new RelayCommand(ClearLogs);
        PreviewLogScreenshotCommand = new RelayCommand<LogItemViewModel>(PreviewLogScreenshot);
        DismissBannerCommand = new RelayCommand(() => BannerMessage = "");

        _runner.PhaseChanged += OnRunnerPhaseChanged;
        _runner.LogEmitted += OnRunnerLogEmitted;
        _runner.TaskStateChanged += OnRunnerTaskStateChanged;

        RefreshCombatPresetChoices();
        LoadProfile(_profile);
    }

    public RelayCommand<TaskItemViewModel> SelectTaskCommand { get; }
    public RelayCommand SelectPostActionCommand { get; }
    public RelayCommand<InterfaceTaskConfig> AddTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> DuplicateTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> RenameTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> DeleteTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> MoveTaskUpCommand { get; }
    public RelayCommand<TaskItemViewModel> MoveTaskDownCommand { get; }
    public RelayCommand<TaskItemViewModel> RunSingleTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> RunFromHereCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand LinkStartOrStopCommand { get; }
    public RelayCommand CopyLogsCommand { get; }
    public RelayCommand ClearLogsCommand { get; }
    public RelayCommand<LogItemViewModel> PreviewLogScreenshotCommand { get; }
    public RelayCommand DismissBannerCommand { get; }

    public void LoadProfile(HaaProfile profile)
    {
        _profile = profile;
        PostAction.BindProfile(profile);

        Tasks.Clear();
        foreach (var entry in profile.Tasks)
        {
            var spec = _interfaceDoc.Tasks.FirstOrDefault(t => string.Equals(t.Entry, entry.Entry, StringComparison.Ordinal));
            var label = string.Equals(entry.Name, spec?.Name, StringComparison.Ordinal) ? (spec?.Label ?? entry.Name) : entry.Name;
            Tasks.Add(new TaskItemViewModel(entry, label, OnTaskEnabledChanged));
        }

        OnPropertyChanged(nameof(SelectAllState));
        SelectTask(Tasks.FirstOrDefault());
    }

    public MiddlePanelMode MiddleMode
    {
        get => _middleMode;
        private set
        {
            if (SetProperty(ref _middleMode, value))
            {
                OnPropertyChanged(nameof(IsStartupPanelVisible));
                OnPropertyChanged(nameof(IsTaskOptionsPanelVisible));
                OnPropertyChanged(nameof(IsCombatTaskSelected));
                OnPropertyChanged(nameof(IsPostActionPanelVisible));
                OnPropertyChanged(nameof(MiddlePanelTitle));
            }
        }
    }

    public bool IsStartupPanelVisible => MiddleMode == MiddlePanelMode.Startup;
    public bool IsTaskOptionsPanelVisible => MiddleMode == MiddlePanelMode.TaskOptions;
    public bool IsCombatTaskSelected => IsTaskOptionsPanelVisible &&
                                        SelectedTask?.Model.Entry is "Dungeon.Entry" or "Combat.Entry";
    public bool IsPostActionPanelVisible => MiddleMode == MiddlePanelMode.PostAction;

    private OptionFieldViewModel? _combatTeamField;
    public OptionFieldViewModel? CombatTeamField
    {
        get => _combatTeamField;
        private set => SetProperty(ref _combatTeamField, value);
    }

    public bool HasAdvancedOptions
    {
        get => _hasAdvancedOptions;
        private set => SetProperty(ref _hasAdvancedOptions, value);
    }

    public string SelectedCombatPresetFile
    {
        get => _selectedCombatPresetFile;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _selectedCombatPresetFile, next) || _syncingCombatPreset)
                return;
            ApplySelectedCombatPresetToTask(next);
        }
    }

    public string SelectedCombatScript
    {
        get => _selectedCombatScript;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _selectedCombatScript, next) || _syncingCombatPreset)
                return;
            ApplySelectedCombatScriptToTask(next);
        }
    }

    public void RefreshCombatPresetChoices()
    {
        var list = PresetRepository.ListPresets(_appRoot);
        _presetFileNames = list.Select(p => p.FileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _syncingCombatPreset = true;
        try
        {
            CombatPresetChoices.Clear();
            CombatPresetChoices.Add(new NamedOption("", "不使用"));
            foreach (var p in list)
            {
                var tag = p.IsUserCustom ? "[自建]" : "[内置]";
                CombatPresetChoices.Add(new NamedOption(p.FileName, $"{tag} {p.FileName} / {p.SummaryText}"));
            }

            CombatScriptChoices.Clear();
            CombatScriptChoices.Add(new NamedOption("", "跟随配队方案"));
            CombatScriptChoices.Add(new NamedOption("__official__", "仅官方自动作战"));
            foreach (var p in list.Where(p => p.ActionStepCount > 0))
            {
                var tag = p.IsUserCustom ? "[自建]" : "[内置]";
                CombatScriptChoices.Add(new NamedOption(p.FileName, $"{tag} {p.FileName} / 动作 {p.ActionStepCount}"));
            }

            foreach (var field in ActiveOptionFields)
                field.RefreshPresetChoices(_presetFileNames);
        }
        finally
        {
            _syncingCombatPreset = false;
        }

        SyncSelectedCombatPresetFromTask();
    }

    private void SyncSelectedCombatPresetFromTask()
    {
        var file = "";
        var script = "";
        if (SelectedTask is not null && SelectedTask.Model.Entry is "Dungeon.Entry" or "Combat.Entry")
        {
            if (SelectedTask.Model.Options.TryGetValue("json_load", out var jl) &&
                string.Equals(jl.Value, "统一从选择的json文件中自动获取", StringComparison.Ordinal) &&
                SelectedTask.Model.Options.TryGetValue("select_json", out var sj) &&
                sj.Inputs is not null &&
                sj.Inputs.TryGetValue("全部文件名", out var fn) &&
                !string.IsNullOrWhiteSpace(fn))
            {
                file = fn.Trim();
            }

            if (SelectedTask.Model.Options.TryGetValue("haa_combat_script", out var sc) &&
                !string.IsNullOrWhiteSpace(sc.Value))
            {
                script = sc.Value.Trim();
            }
            else if (SelectedTask.Model.Options.TryGetValue("select_combat_list", out var scl) &&
                     scl.Inputs is not null &&
                     scl.Inputs.TryGetValue("战斗列表文件名", out var sclFn) &&
                     !string.IsNullOrWhiteSpace(sclFn))
            {
                script = sclFn.Trim();
            }
        }

        _syncingCombatPreset = true;
        try
        {
            if (!string.IsNullOrEmpty(file) && !CombatPresetChoices.Any(c => string.Equals(c.Key, file, StringComparison.OrdinalIgnoreCase)))
                CombatPresetChoices.Add(new NamedOption(file, file));
            _selectedCombatPresetFile = file;
            OnPropertyChanged(nameof(SelectedCombatPresetFile));

            if (!string.IsNullOrEmpty(script) && !CombatScriptChoices.Any(c => string.Equals(c.Key, script, StringComparison.OrdinalIgnoreCase)))
                CombatScriptChoices.Add(new NamedOption(script, script));
            _selectedCombatScript = script;
            OnPropertyChanged(nameof(SelectedCombatScript));
        }
        finally
        {
            _syncingCombatPreset = false;
        }
    }

    private void ApplySelectedCombatPresetToTask(string fileName)
    {
        if (SelectedTask is null || SelectedTask.Model.Entry is not ("Dungeon.Entry" or "Combat.Entry"))
            return;

        if (string.IsNullOrWhiteSpace(fileName))
        {
            SelectedTask.Model.Options["json_load"] = new OptionValue { Value = "自定义选择组合" };
            SelectedTask.Model.Options.Remove("select_json");
        }
        else
        {
            SelectedTask.Model.Options["json_load"] = new OptionValue { Value = "统一从选择的json文件中自动获取" };
            SelectedTask.Model.Options["select_json"] = new OptionValue
            {
                Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["全部文件名"] = fileName.Trim() }
            };
        }

        _configStore.ScheduleSave();
    }

    private void ApplySelectedCombatScriptToTask(string scriptKey)
    {
        if (SelectedTask is null || SelectedTask.Model.Entry is not ("Dungeon.Entry" or "Combat.Entry"))
            return;

        if (string.IsNullOrWhiteSpace(scriptKey))
            SelectedTask.Model.Options.Remove("haa_combat_script");
        else
            SelectedTask.Model.Options["haa_combat_script"] = new OptionValue { Value = scriptKey.Trim() };

        _configStore.ScheduleSave();
    }

    public string MiddlePanelTitle => MiddleMode switch
    {
        MiddlePanelMode.Startup => "启动与连接设置",
        MiddlePanelMode.PostAction => "完成后动作",
        MiddlePanelMode.TaskOptions => SelectedTask?.DisplayName ?? "任务设置",
        _ => "任务设置"
    };

    public TaskItemViewModel? SelectedTask
    {
        get => _selectedTask;
        private set => SetProperty(ref _selectedTask, value);
    }

    public bool IsPostActionSelected
    {
        get => _isPostActionSelected;
        private set => SetProperty(ref _isPostActionSelected, value);
    }

    public bool ShowAdvancedOptions
    {
        get => _showAdvancedOptions;
        set
        {
            if (!SetProperty(ref _showAdvancedOptions, value)) return;
            OnPropertyChanged(nameof(IsNormalOptionsMode));
            ScheduleOptionReconcile();
        }
    }

    public bool IsNormalOptionsMode
    {
        get => !_showAdvancedOptions;
        set
        {
            if (value) ShowAdvancedOptions = false;
        }
    }

    public bool? SelectAllState
    {
        get
        {
            if (Tasks.Count == 0) return false;
            var enabledCount = Tasks.Count(t => t.IsEnabled);
            if (enabledCount == 0) return false;
            if (enabledCount == Tasks.Count) return true;
            return null;
        }
        set => SetAllEnabled(value == true);
    }

    public bool IsRunning => _runnerPhase != RunnerPhase.Idle;
    public bool ShowTaskHoverActions => !IsRunning && !_configStore.Current.Ui.HideTaskHoverActions;
    public bool InvertTaskRightClick => _configStore.Current.Ui.InvertTaskRightClick;
    public string ClearOrInverseButtonText => _configStore.Current.Ui.InverseInsteadOfClear ? "反选" : "清空";

    public string StartButtonText => _runnerPhase switch
    {
        RunnerPhase.Idle => "Link Start!",
        RunnerPhase.Stopping => "强制停止",
        _ => "停止"
    };

    public bool CompactLogs
    {
        get => _configStore.Current.Ui.CompactLogs;
        set
        {
            if (_configStore.Current.Ui.CompactLogs == value) return;
            _configStore.Current.Ui.CompactLogs = value;
            OnPropertyChanged(nameof(CompactLogs));
            _configStore.ScheduleSave();
            RebuildVisibleLogs();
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
            _configStore.ScheduleSave();
            RebuildVisibleLogs();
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
            _configStore.ScheduleSave();
        }
    }

    public void RefreshUiPreferences()
    {
        OnPropertyChanged(nameof(UseCardLogStyle));
        OnPropertyChanged(nameof(CompactLogs));
        OnPropertyChanged(nameof(ShowDetailedLogs));
        OnPropertyChanged(nameof(ShowTaskHoverActions));
        OnPropertyChanged(nameof(InvertTaskRightClick));
        OnPropertyChanged(nameof(ClearOrInverseButtonText));
        RebuildVisibleLogs();
    }

    public string BannerMessage
    {
        get => _bannerMessage;
        set
        {
            if (SetProperty(ref _bannerMessage, value))
                OnPropertyChanged(nameof(HasBanner));
        }
    }

    public bool BannerIsError
    {
        get => _bannerIsError;
        set => SetProperty(ref _bannerIsError, value);
    }

    public bool HasBanner => !string.IsNullOrWhiteSpace(_bannerMessage);

    public void SelectTask(TaskItemViewModel? item)
    {
        IsPostActionSelected = false;
        foreach (var t in Tasks)
            t.IsSelected = ReferenceEquals(t, item);

        SelectedTask = item;
        if (item is null)
        {
            ActiveOptionFields.Clear();
            MiddleMode = MiddlePanelMode.Empty;
            return;
        }

        if (item.IsStartupTask)
        {
            ActiveOptionFields.Clear();
            MiddleMode = MiddlePanelMode.Startup;
        }
        else
        {
            MiddleMode = MiddlePanelMode.TaskOptions;
            ReconcileOptionsInPlace(fullReset: true);
        }
        OnPropertyChanged(nameof(IsCombatTaskSelected));
        SyncSelectedCombatPresetFromTask();
        OnPropertyChanged(nameof(MiddlePanelTitle));
    }

    public void SelectPostAction()
    {
        foreach (var t in Tasks)
            t.IsSelected = false;
        SelectedTask = null;
        IsPostActionSelected = true;
        ActiveOptionFields.Clear();
        CombatTeamField = null;
        MiddleMode = MiddlePanelMode.PostAction;
    }

    /// <summary>
    /// Schedules an in-place option diff on UI thread (DispatcherPriority.Normal) so ComboBox selection
    /// callbacks NEVER tear down their own visual tree!
    /// </summary>
    private void ScheduleOptionReconcile()
    {
        if (_reconcilePending) return;
        _reconcilePending = true;
        _dispatcher.BeginInvoke(() =>
        {
            _reconcilePending = false;
            ReconcileOptionsInPlace(fullReset: false);
        }, DispatcherPriority.Normal);
    }

    /// <summary>
    /// Computes the exact active option tree for SelectedTask and updates ActiveOptionFields IN PLACE
    /// (preserving unchanged parent OptionFieldViewModel instances and only inserting/removing child rows).
    /// </summary>
    private void ReconcileOptionsInPlace(bool fullReset)
    {
        if (SelectedTask is null || SelectedTask.IsStartupTask)
        {
            ActiveOptionFields.Clear();
            CombatTeamField = null;
            HasAdvancedOptions = false;
            return;
        }

        var specTask = _interfaceDoc.Tasks.FirstOrDefault(t => string.Equals(t.Entry, SelectedTask.Model.Entry, StringComparison.Ordinal));
        if (specTask is null)
        {
            ActiveOptionFields.Clear();
            CombatTeamField = null;
            HasAdvancedOptions = false;
            return;
        }

        var isCombatOrDungeon = SelectedTask.Model.Entry is "Dungeon.Entry" or "Combat.Entry";
        if (isCombatOrDungeon && _interfaceDoc.Options.TryGetValue("select_team", out var teamSpec))
        {
            if (fullReset || CombatTeamField is null || !string.Equals(CombatTeamField.OptionName, "select_team", StringComparison.Ordinal))
            {
                if (!SelectedTask.Model.Options.TryGetValue("select_team", out var teamVal))
                {
                    teamVal = new OptionValue();
                    SelectedTask.Model.Options["select_team"] = teamVal;
                }
                CombatTeamField = new OptionFieldViewModel(
                    teamSpec,
                    teamVal,
                    indentLevel: 0,
                    isAdvanced: false,
                    Path.Combine(_appRoot, "data", "state.json"),
                    onValueChanged: () => _configStore.ScheduleSave(),
                    onStructureChanged: ScheduleOptionReconcile,
                    presetChoices: _presetFileNames);
            }
        }
        else
        {
            CombatTeamField = null;
        }

        var desired = new List<(string OptName, int Indent, bool IsAdvanced)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var statePath = Path.Combine(_appRoot, "data", "state.json");
        var foundAdvanced = false;

        void Walk(string optName, int indent, bool parentAdvanced)
        {
            if (!visited.Add(optName) || !_interfaceDoc.Options.TryGetValue(optName, out var opt))
                return;

            if (isCombatOrDungeon && SupersededCombatOptionNames.Contains(optName))
                return;
            if (isCombatOrDungeon && string.Equals(optName, "select_team", StringComparison.Ordinal))
                return;

            var isAdv = parentAdvanced || AdvancedOptionNames.Contains(optName);
            if (isAdv)
                foundAdvanced = true;
            if (isAdv && !ShowAdvancedOptions)
                return;

            desired.Add((optName, indent, isAdv));
            SelectedTask.Model.Options.TryGetValue(optName, out var saved);

            if (opt.Type is "select" or "switch")
            {
                var selectedName = OptionCompiler.ResolveSelectedCaseName(opt, saved);
                var selectedCase = opt.Cases.FirstOrDefault(c => string.Equals(c.Name, selectedName, StringComparison.Ordinal));
                if (selectedCase is not null)
                {
                    foreach (var child in selectedCase.ChildOptions)
                        Walk(child, indent + 1, isAdv);
                }
            }
            else if (opt.Type == "checkbox")
            {
                var selected = OptionCompiler.ResolveSelectedCheckboxCases(opt, saved);
                foreach (var c in opt.Cases)
                {
                    if (selected.Contains(c.Name))
                    {
                        foreach (var child in c.ChildOptions)
                            Walk(child, indent + 1, isAdv);
                    }
                }
            }
        }

        foreach (var optName in specTask.Options)
            Walk(optName, 0, false);

        HasAdvancedOptions = foundAdvanced;

        if (fullReset)
        {
            ActiveOptionFields.Clear();
        }

        // In-place diff: preserve existing instances at matching names so active ComboBox stays intact!
        var existingByName = ActiveOptionFields.ToDictionary(f => f.OptionName, StringComparer.Ordinal);
        var desiredSet = desired.Select(d => d.OptName).ToHashSet(StringComparer.Ordinal);

        // 1. Remove fields that are no longer active
        for (int i = ActiveOptionFields.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(ActiveOptionFields[i].OptionName))
                ActiveOptionFields.RemoveAt(i);
        }

        // 2. Insert or reorder desired fields in place
        for (int targetIdx = 0; targetIdx < desired.Count; targetIdx++)
        {
            var (optName, indent, isAdv) = desired[targetIdx];
            if (existingByName.TryGetValue(optName, out var existing))
            {
                existing.UpdateIndent(indent);
                var curIdx = ActiveOptionFields.IndexOf(existing);
                if (curIdx >= 0 && curIdx != targetIdx)
                    ActiveOptionFields.Move(curIdx, targetIdx);
            }
            else
            {
                if (!SelectedTask.Model.Options.TryGetValue(optName, out var optVal))
                {
                    optVal = new OptionValue();
                    SelectedTask.Model.Options[optName] = optVal;
                }

                var vm = new OptionFieldViewModel(
                    _interfaceDoc.Options[optName],
                    optVal,
                    indent,
                    isAdv,
                    statePath,
                    onValueChanged: () => _configStore.ScheduleSave(),
                    onStructureChanged: ScheduleOptionReconcile,
                    presetChoices: _presetFileNames);
                ActiveOptionFields.Insert(targetIdx, vm);
            }
        }
    }

    private void AddTaskFromTemplate(InterfaceTaskConfig? template)
    {
        if (template is null) return;
        var entry = new TaskEntryConfig
        {
            Name = template.Name,
            Entry = template.Entry,
            Enabled = true
        };
        _profile.Tasks.Add(entry);
        var vm = new TaskItemViewModel(entry, template.Label, OnTaskEnabledChanged);
        Tasks.Add(vm);
        OnPropertyChanged(nameof(SelectAllState));
        SelectTask(vm);
        _configStore.ScheduleSave();
    }

    private void DuplicateTask(TaskItemViewModel? item)
    {
        if (item is null) return;
        var clone = new TaskEntryConfig
        {
            Name = item.Name + " (副本)",
            Entry = item.Model.Entry,
            Enabled = item.Model.Enabled,
            Options = CloneOptions(item.Model.Options)
        };
        var idx = Tasks.IndexOf(item);
        var insertIdx = idx >= 0 ? idx + 1 : Tasks.Count;
        _profile.Tasks.Insert(insertIdx, clone);
        var vm = new TaskItemViewModel(clone, clone.Name, OnTaskEnabledChanged);
        Tasks.Insert(insertIdx, vm);
        OnPropertyChanged(nameof(SelectAllState));
        SelectTask(vm);
        _configStore.ScheduleSave();
    }

    private void RenameTask(TaskItemViewModel? item)
    {
        if (item is null) return;
        var newName = _dialogs.PromptText("重命名任务", "请输入新的任务名称：", item.Name);
        if (string.IsNullOrWhiteSpace(newName)) return;
        item.Name = newName.Trim();
        OnPropertyChanged(nameof(MiddlePanelTitle));
        _configStore.ScheduleSave();
    }

    private void DeleteTask(TaskItemViewModel? item)
    {
        if (item is null) return;
        var idx = Tasks.IndexOf(item);
        if (idx < 0) return;

        Tasks.RemoveAt(idx);
        _profile.Tasks.Remove(item.Model);
        if (ReferenceEquals(SelectedTask, item))
        {
            SelectTask(Tasks.Count > 0 ? Tasks[Math.Min(idx, Tasks.Count - 1)] : null);
        }
        OnPropertyChanged(nameof(SelectAllState));
        _configStore.ScheduleSave();
    }

    private void MoveTask(TaskItemViewModel? item, int delta)
    {
        if (item is null) return;
        var oldIdx = Tasks.IndexOf(item);
        var newIdx = oldIdx + delta;
        if (oldIdx < 0 || newIdx < 0 || newIdx >= Tasks.Count) return;

        Tasks.Move(oldIdx, newIdx);
        SyncProfileTasksOrder();
    }

    private void ClearOrInverseSelection()
    {
        if (_configStore.Current.Ui.InverseInsteadOfClear)
        {
            foreach (var t in Tasks)
                t.IsEnabled = !t.IsEnabled;
            OnPropertyChanged(nameof(SelectAllState));
            _configStore.ScheduleSave();
        }
        else
        {
            SetAllEnabled(false);
        }
    }

    private void SetAllEnabled(bool enabled)
    {
        foreach (var t in Tasks)
            t.IsEnabled = enabled;
        OnPropertyChanged(nameof(SelectAllState));
        _configStore.ScheduleSave();
    }

    private void OnTaskEnabledChanged()
    {
        OnPropertyChanged(nameof(SelectAllState));
        _configStore.ScheduleSave();
    }

    public async Task LinkStartOrStopAsync()
    {
        if (IsRunning)
        {
            _runner.Stop();
            return;
        }

        BannerMessage = "";
        foreach (var t in Tasks)
            t.RunState = t.IsEnabled ? TaskRunState.Pending : TaskRunState.Skipped;

        var outcome = await _runner.RunAsync(_profile, _interfaceDoc);
        _dispatcher.Invoke(() =>
        {
            if (outcome.PreflightFailed)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务未启动", outcome.Summary, isError: true, systemNotify: false, durationSeconds: 4.5);
            }
            else if (!outcome.Succeeded)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务失败", outcome.Summary, isError: true, systemNotify: true, durationSeconds: 0);
            }
            else
            {
                BannerIsError = false;
                BannerMessage = "";
                var summary = string.IsNullOrWhiteSpace(outcome.Summary) ? "全部任务执行完成。" : outcome.Summary;
                _dialogs.ShowToast("HAA 任务完成", summary, isError: false, systemNotify: true, durationSeconds: 0);
            }
        });
    }

    private async Task RunSubsetAsync(TaskItemViewModel? target, bool fromHere)
    {
        if (target is null || IsRunning) return;
        var idx = Tasks.IndexOf(target);
        if (idx < 0) return;

        var subsetList = fromHere
            ? Tasks.Skip(idx).Where(t => t.IsEnabled || ReferenceEquals(t, target)).ToList()
            : [target];

        foreach (var t in Tasks)
            t.RunState = subsetList.Contains(t) ? TaskRunState.Pending : TaskRunState.Skipped;

        var subsetProfile = new HaaProfile
        {
            Id = _profile.Id,
            Name = _profile.Name,
            Connection = _profile.Connection,
            Resource = _profile.Resource,
            PostAction = fromHere ? _profile.PostAction : new PostActionConfig(),
            Runtime = _profile.Runtime,
            Tasks = subsetList.Select(t => new TaskEntryConfig
            {
                Name = t.Model.Name,
                Entry = t.Model.Entry,
                Enabled = true,
                Options = t.Model.Options
            }).ToList()
        };

        BannerMessage = "";
        var outcome = await _runner.RunAsync(subsetProfile, _interfaceDoc);
        _dispatcher.Invoke(() =>
        {
            if (outcome.PreflightFailed)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务未启动", outcome.Summary, isError: true, systemNotify: false, durationSeconds: 4.5);
            }
            else if (!outcome.Succeeded)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务失败", outcome.Summary, isError: true, systemNotify: true, durationSeconds: 0);
            }
            else
            {
                BannerIsError = false;
                BannerMessage = "";
                var summary = string.IsNullOrWhiteSpace(outcome.Summary) ? "全部任务执行完成。" : outcome.Summary;
                _dialogs.ShowToast("HAA 任务完成", summary, isError: false, systemNotify: true, durationSeconds: 0);
            }
        });
    }

    private void OnRunnerPhaseChanged(RunnerPhase phase)
    {
        _dispatcher.Invoke(() =>
        {
            _runnerPhase = phase;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(ShowTaskHoverActions));
            OnPropertyChanged(nameof(StartButtonText));
            RunSingleTaskCommand.RaiseCanExecuteChanged();
            RunFromHereCommand.RaiseCanExecuteChanged();
        });
    }

    private void OnRunnerTaskStateChanged(string taskName, TaskRunState state)
    {
        _dispatcher.Invoke(() =>
        {
            var hit = Tasks.FirstOrDefault(t => string.Equals(t.Name, taskName, StringComparison.Ordinal));
            if (hit is not null)
                hit.RunState = state;
        });
    }

    private readonly object _pendingLogLock = new();
    private List<HaaLogEntry> _pendingLogs = [];
    private bool _logFlushScheduled;

    /// <summary>
    /// Runner threads only enqueue; the UI thread drains the queue in one batch at Background priority.
    /// This keeps collection changes out of layout/measure passes and never blocks the run thread.
    /// </summary>
    private void OnRunnerLogEmitted(HaaLogEntry entry)
    {
        bool schedule;
        lock (_pendingLogLock)
        {
            _pendingLogs.Add(entry);
            schedule = !_logFlushScheduled;
            _logFlushScheduled = true;
        }

        if (schedule)
            _dispatcher.BeginInvoke(FlushPendingLogs, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void FlushPendingLogs()
    {
        List<HaaLogEntry> batch;
        lock (_pendingLogLock)
        {
            batch = _pendingLogs;
            _pendingLogs = [];
            _logFlushScheduled = false;
        }

        foreach (var entry in batch)
            AppendLogOnUiThread(entry);
    }

    private const int DefaultVisibleLogCap = 2000;
    private const int UnpinnedVisibleLogCeiling = 15000;
    private bool _isLogViewPinnedToBottom = true;

    /// <summary>
    /// Synchronized by TaskQueueView's ScrollViewer. While false (user scrolled up reading logs),
    /// top-trimming (RemoveAt(0)) and thumbnail eviction are deferred so the viewport never shifts.
    /// </summary>
    public bool IsLogViewPinnedToBottom
    {
        get => _isLogViewPinnedToBottom;
        set
        {
            if (_isLogViewPinnedToBottom == value)
                return;
            _isLogViewPinnedToBottom = value;
            if (value)
            {
                while (VisibleLogs.Count > DefaultVisibleLogCap)
                    VisibleLogs.RemoveAt(0);
                TrimOldThumbnails();
            }
        }
    }

    private bool ShouldDisplayLog(HaaLogEntry entry)
    {
        if (entry.IsSectionDivider) return true;
        if (entry.Level is LogLevel.Success or LogLevel.Warning or LogLevel.Error) return true;
        return ShowDetailedLogs && entry.Level == LogLevel.Info;
    }

    public void AppendLogOnUiThread(HaaLogEntry entry)
    {
        _rawLogs.Add(entry);
        const int maxRawLogs = 4000;
        if (_rawLogs.Count > maxRawLogs)
            _rawLogs.RemoveRange(0, _rawLogs.Count - maxRawLogs);

        if (!ShouldDisplayLog(entry))
            return;

        var fmt = _configStore.Current.Ui.LogDateFormat;
        if (CompactLogs && !entry.IsSectionDivider && VisibleLogs.Count > 0)
        {
            var last = VisibleLogs[^1];
            if (!last.IsSectionDivider && last.Level == entry.Level && string.Equals(last.Message, entry.Message, StringComparison.Ordinal))
            {
                last.IncrementRepeat(entry.Thumbnail);
                if (_isLogViewPinnedToBottom)
                    TrimOldThumbnails();
                return;
            }
        }

        VisibleLogs.Add(new LogItemViewModel(entry, fmt));
        var activeCap = _isLogViewPinnedToBottom ? DefaultVisibleLogCap : UnpinnedVisibleLogCeiling;
        while (VisibleLogs.Count > activeCap)
            VisibleLogs.RemoveAt(0);
        if (_isLogViewPinnedToBottom)
            TrimOldThumbnails();
    }

    private void RebuildVisibleLogs()
    {
        VisibleLogs.Clear();
        var fmt = _configStore.Current.Ui.LogDateFormat;
        foreach (var entry in _rawLogs)
        {
            if (!ShouldDisplayLog(entry))
                continue;
            if (CompactLogs && !entry.IsSectionDivider && VisibleLogs.Count > 0)
            {
                var last = VisibleLogs[^1];
                if (!last.IsSectionDivider && last.Level == entry.Level && string.Equals(last.Message, entry.Message, StringComparison.Ordinal))
                {
                    last.IncrementRepeat(entry.Thumbnail);
                    continue;
                }
            }
            VisibleLogs.Add(new LogItemViewModel(entry, fmt));
        }
        TrimOldThumbnails();
    }

    private void TrimOldThumbnails()
    {
        var maxThumbs = Math.Clamp(_configStore.Current.Ui.MaxLogThumbnails, 0, 500);
        var thumbIndices = new List<int>();
        for (int i = 0; i < VisibleLogs.Count; i++)
        {
            if (VisibleLogs[i].HasThumbnail)
                thumbIndices.Add(i);
        }

        var excess = thumbIndices.Count - maxThumbs;
        for (int i = 0; i < excess; i++)
            VisibleLogs[thumbIndices[i]].ClearThumbnails();
    }

    private void PreviewLogScreenshot(LogItemViewModel? item)
    {
        var full = item?.GetFullPreviewBitmap();
        if (full is null || item is null) return;
        _dialogs.ShowImagePreview(full, $"{item.TimeText} {item.Message}");
    }

    private void CopyLogs()
    {
        var sb = new StringBuilder();
        foreach (var item in VisibleLogs)
            sb.AppendLine(item.FormattedLine);
        _dialogs.CopyToClipboard(sb.ToString());
        _dialogs.ShowToast("HAA", "已复制运行日志", systemNotify: false);
    }

    private void ClearLogs()
    {
        lock (_pendingLogLock)
            _pendingLogs.Clear();
        _rawLogs.Clear();
        VisibleLogs.Clear();
        _dialogs.ShowToast("HAA", "已清空运行日志", systemNotify: false);
    }

    private void SyncProfileTasksOrder()
    {
        _profile.Tasks.Clear();
        foreach (var t in Tasks)
            _profile.Tasks.Add(t.Model);
        _configStore.ScheduleSave();
    }

    private static Dictionary<string, OptionValue> CloneOptions(Dictionary<string, OptionValue> src)
    {
        var copy = new Dictionary<string, OptionValue>(StringComparer.Ordinal);
        foreach (var (k, v) in src)
        {
            copy[k] = new OptionValue
            {
                Value = v.Value,
                SelectedCases = v.SelectedCases is null ? null : [.. v.SelectedCases],
                Inputs = v.Inputs is null ? null : new Dictionary<string, string>(v.Inputs, StringComparer.Ordinal),
                Children = v.Children is null ? null : CloneOptions(v.Children)
            };
        }
        return copy;
    }

    // ---- GongSolutions DragDrop ----

    public void DragOver(IDropInfo dropInfo)
    {
        if (dropInfo.Data is TaskItemViewModel)
        {
            dropInfo.DropTargetAdorner = DropTargetAdorners.Insert;
            dropInfo.Effects = DragDropEffects.Move;
        }
    }

    public void Drop(IDropInfo dropInfo)
    {
        if (dropInfo.Data is not TaskItemViewModel source) return;
        var oldIndex = Tasks.IndexOf(source);
        if (oldIndex < 0) return;

        var insertIndex = dropInfo.InsertIndex;
        if (oldIndex < insertIndex) insertIndex--;
        insertIndex = Math.Clamp(insertIndex, 0, Tasks.Count - 1);
        if (oldIndex == insertIndex) return;

        Tasks.Move(oldIndex, insertIndex);
        SyncProfileTasksOrder();
    }
}

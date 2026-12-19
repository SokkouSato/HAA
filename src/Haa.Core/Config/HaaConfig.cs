using System.Text.Json.Serialization;
using Haa.Core.Primitives;

namespace Haa.Core.Config;

public sealed class HaaConfig
{
    public int Version { get; set; } = 1;
    public string ActiveProfileId { get; set; } = "default";
    public UiPreferences Ui { get; set; } = new();
    public UpdatePreferences Update { get; set; } = new();
    public ScheduleConfig Schedule { get; set; } = new();
    public List<HaaProfile> Profiles { get; set; } = [];

    public HaaProfile GetActiveProfile()
    {
        if (Profiles.Count == 0)
            Profiles.Add(HaaProfile.CreateDefault());

        var active = Profiles.FirstOrDefault(p => string.Equals(p.Id, ActiveProfileId, StringComparison.OrdinalIgnoreCase));
        if (active is null)
        {
            active = Profiles[0];
            ActiveProfileId = active.Id;
        }
        return active;
    }
}

public sealed class UiPreferences
{
    public string Theme { get; set; } = "Light";
    public string AccentColor { get; set; } = "#F0A020";
    public string TransitionSpeed { get; set; } = "Normal";
    public string LastDismissedAnnouncementKey { get; set; } = "";
    public string Language { get; set; } = "zh_cn";
    public double WindowWidth { get; set; } = 980;
    public double WindowHeight { get; set; } = 660;
    public int LogRetentionDays { get; set; } = 1;
    public int MaxDebugImages { get; set; } = 200;
    public bool MinimizeToTray { get; set; } = false;
    public bool ShowTrayIcon { get; set; } = false;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    public bool AutoStartTasksOnLaunch { get; set; } = false;
    public bool SkipAutoRunAfterUpdateRestart { get; set; } = true;
    public bool UseCardLogStyle { get; set; } = true;
    public bool CompactLogs { get; set; } = true;
    public bool ShowDetailedLogs { get; set; } = false;
    public int MaxLogThumbnails { get; set; } = 40;
    public string LogDateFormat { get; set; } = "HH:mm:ss";
    public bool HideTaskHoverActions { get; set; } = false;
    public bool InvertTaskRightClick { get; set; } = false;
    public bool InverseInsteadOfClear { get; set; } = false;
    public string BackgroundImagePath { get; set; } = "";
    public double BackgroundOpacity { get; set; } = 0.35;
    public double BackgroundBlurRadius { get; set; } = 6.0;
    public string BackgroundStretch { get; set; } = "UniformToFill";
    public bool ShowTitleVersion { get; set; } = true;
    public bool ShowTitleResource { get; set; } = true;
    public bool ShowTitleAddress { get; set; } = true;
    public bool ShowTitleConnectionPreset { get; set; } = true;
    public bool PreventSleepWhileRunning { get; set; } = false;
    public bool ShowAdvancedSettings { get; set; } = false;
    public List<string> CollapsedSettingSections { get; set; } = [];
}

public sealed class UpdatePreferences
{
    public const string DefaultGitHubFeedUrl = "https://api.github.com/repos/SokkouSato/HAA/releases";

    public string Channel { get; set; } = "stable";
    public string FeedUrl { get; set; } = DefaultGitHubFeedUrl;
    public string ResourceFeedUrl { get; set; } = "";
    public string HttpProxy { get; set; } = "";
    public bool AutoCheck { get; set; } = true;
    public bool AutoDownload { get; set; } = false;
    public bool AutoInstall { get; set; } = true;
}

public sealed class HaaProfile
{
    public string Id { get; set; } = "default";
    public string Name { get; set; } = "默认配置";
    public ConnectionConfig Connection { get; set; } = new();
    public string Resource { get; set; } = "Official_CN";
    public List<TaskEntryConfig> Tasks { get; set; } = [];
    public PostActionConfig PostAction { get; set; } = new();
    public RuntimeConfig Runtime { get; set; } = new();

    public static HaaProfile CreateDefault(string id = "default", string name = "默认配置") => new()
    {
        Id = id,
        Name = name,
    };
}

public sealed class ConnectionConfig
{
    public string PresetName { get; set; } = "Auto";
    public string AdbPath { get; set; } = "";
    public string Address { get; set; } = "";
    public List<string> RecentAddresses { get; set; } = [];
    public string EmulatorPath { get; set; } = "";
    public string EmulatorArgs { get; set; } = "";
    public bool LdExtrasEnabled { get; set; } = false;
    public string LdInstallDir { get; set; } = "";
    public bool LdManualIndex { get; set; } = false;
    public int LdIndex { get; set; } = 0;
    public bool MumuExtrasEnabled { get; set; } = false;
    public string MumuInstallDir { get; set; } = "";
    public int MumuIndex { get; set; } = 0;
    public bool AvdExtrasEnabled { get; set; } = false;
    public bool ModAvdExtrasEnabled { get; set; } = false;
    public string ModAvdInstallDir { get; set; } = "";
    public bool AndrowsExtrasEnabled { get; set; } = false;
    /// <summary>Auto | MiniTouch | MaaTouch | AdbShell | EmulatorExtras</summary>
    public string TouchMode { get; set; } = "Auto";
    public bool LaunchEmulatorOnConnectFail { get; set; } = false;
    public bool RestartAdbServerOnFail { get; set; } = true;
    public bool KillAdbOnExit { get; set; } = false;
    public bool AutoLaunchEmulatorOnStart { get; set; } = false;
    /// <summary>0 = MaaFramework default lossless mask.</summary>
    public ulong ScreencapMethod { get; set; } = 0;
    /// <summary>0 = MaaFramework default input mask.</summary>
    public ulong InputMethod { get; set; } = 0;
    public int ConnectTimeoutSeconds { get; set; } = 15;
    public int EmulatorLaunchWaitSeconds { get; set; } = 30;
    public bool AutoDetectOnStart { get; set; } = true;
}

public sealed class TaskEntryConfig
{
    private string _instanceId = "";
    private string _taskTypeId = "";
    private string _displayName = "";
    private string _entry = "";

    /// <summary>Stable unique instance identifier distinguishing sibling copies of the same Entry.</summary>
    public string InstanceId
    {
        get => _instanceId;
        set => _instanceId = value ?? "";
    }

    /// <summary>Canonical interface.json template identity (Entry key, e.g. "Combat.Entry").</summary>
    public string TaskTypeId
    {
        get => _taskTypeId;
        set
        {
            _taskTypeId = value ?? "";
            if (string.IsNullOrWhiteSpace(_entry) && !string.IsNullOrWhiteSpace(_taskTypeId))
                _entry = _taskTypeId;
        }
    }

    /// <summary>User-facing, renamable task display name.</summary>
    public string DisplayName
    {
        get => _displayName;
        set => _displayName = value ?? "";
    }

    /// <summary>Pipeline entry point executed by MaaFramework (canonicalized from interface.json).</summary>
    public string Entry
    {
        get => !string.IsNullOrWhiteSpace(_entry) ? _entry : _taskTypeId;
        set
        {
            _entry = value ?? "";
            if (string.IsNullOrWhiteSpace(_taskTypeId) && !string.IsNullOrWhiteSpace(_entry))
                _taskTypeId = _entry;
        }
    }

    public bool Enabled { get; set; } = true;
    public Dictionary<string, OptionValue> Options { get; set; } = new(StringComparer.Ordinal);

    /// <summary>C# compatibility alias for DisplayName; new JSON serializes "displayName" instead of "name".</summary>
    [JsonIgnore]
    public string Name
    {
        get => _displayName;
        set => _displayName = value ?? "";
    }

    /// <summary>Backward-compatible JSON deserializer hook for legacy haa.json "name" property.</summary>
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyName
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(_displayName) && !string.IsNullOrWhiteSpace(value))
                _displayName = value;
        }
    }

    [JsonIgnore]
    public string EffectiveTaskTypeId => !string.IsNullOrWhiteSpace(_taskTypeId) ? _taskTypeId : _entry;

    /// <summary>
    /// Runtime-only indicator that this task's template entry is currently absent from the loaded interface.json.
    /// Never serialized to disk and never overwrites the user's persisted <see cref="Enabled"/> setting.
    /// </summary>
    [JsonIgnore]
    public bool IsTemplateMissing { get; set; }

    public static string CreateInstanceId() => Guid.NewGuid().ToString("D");

    public string EnsureInstanceId()
    {
        if (string.IsNullOrWhiteSpace(_instanceId))
            _instanceId = CreateInstanceId();
        return _instanceId;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PostActionExitMode
{
    None,
    RunOther,
    CloseSoftware,
    Shutdown
}

public sealed class PostActionConfig
{
    public bool CloseController { get; set; } = false;
    public bool RunProgram { get; set; } = false;
    public string ProgramPath { get; set; } = "";
    public string ProgramArgs { get; set; } = "";
    public PostActionExitMode ExitMode { get; set; } = PostActionExitMode.None;
    public string OtherProfileId { get; set; } = "";
    public bool SkipOnError { get; set; } = true;
}

public sealed class RuntimeConfig
{
    public bool SaveOnError { get; set; } = true;
    public bool DrawDebug { get; set; } = false;
    public string LogLevel { get; set; } = "Info";
    public int AgentTimeoutSeconds { get; set; } = 20;
    /// <summary>Auto | CPU | DirectML | WebGPU</summary>
    public string InferenceBackend { get; set; } = "Auto";
    public string PreRunScript { get; set; } = "";
    public string PostRunScript { get; set; } = "";
    public bool RunScriptsOnManualStop { get; set; } = false;
    public bool LimitRunDuration { get; set; } = false;
    public int MaxRunDurationMinutes { get; set; } = 60;
}

public sealed class ScheduleSlotConfig
{
    public bool Enabled { get; set; } = false;
    public int Hour { get; set; } = 4;
    public int Minute { get; set; } = 0;
    public string ProfileId { get; set; } = "default";
}

public sealed class ScheduleConfig
{
    public bool WakeComputerAndLaunch { get; set; } = false;
    public bool ForceStart { get; set; } = true;
    public bool ShowWindowBeforeForceStart { get; set; } = true;
    public bool NotifyBeforeRun { get; set; } = true;
    public bool UseCustomProfilePerSlot { get; set; } = false;
    public List<ScheduleSlotConfig> Slots { get; set; } = CreateDefaultSlots();

    public void EnsureSlotCount()
    {
        var defaults = CreateDefaultSlots();
        Slots ??= [];
        while (Slots.Count < defaults.Count)
            Slots.Add(defaults[Slots.Count]);
        if (Slots.Count > defaults.Count)
            Slots.RemoveRange(defaults.Count, Slots.Count - defaults.Count);
    }

    public static List<ScheduleSlotConfig> CreateDefaultSlots() =>
    [
        new() { Enabled = false, Hour = 4, Minute = 5, ProfileId = "default" },
        new() { Enabled = false, Hour = 3, Minute = 0, ProfileId = "default" },
        new() { Enabled = false, Hour = 6, Minute = 0, ProfileId = "default" },
        new() { Enabled = false, Hour = 9, Minute = 0, ProfileId = "default" },
        new() { Enabled = false, Hour = 12, Minute = 0, ProfileId = "default" },
        new() { Enabled = false, Hour = 15, Minute = 0, ProfileId = "default" },
        new() { Enabled = false, Hour = 18, Minute = 0, ProfileId = "default" },
        new() { Enabled = false, Hour = 21, Minute = 0, ProfileId = "default" },
    ];
}

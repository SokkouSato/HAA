using System.Text.Json.Nodes;

namespace Haa.Core.Interface;

public sealed record InterfaceAgentConfig(
    string ChildExec,
    IReadOnlyList<string> ChildArgs,
    string Identifier);

public sealed record InterfaceControllerConfig(
    string Name,
    string Description,
    string Type,
    int DisplayShortSide,
    bool DisplayRaw);

public sealed record InterfaceResourceConfig(
    string Name,
    string Label,
    string Description,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Controllers);

public sealed record InterfaceTaskConfig(
    string Name,
    string Label,
    string Entry,
    bool DefaultCheck,
    IReadOnlyList<string> Options);

public sealed record InterfaceOptionCase(
    string Name,
    string Label,
    string Description,
    IReadOnlyList<string> ChildOptions,
    JsonObject? PipelineOverride);

public sealed record InterfaceInputField(
    string Name,
    string Label,
    string Description,
    string Default,
    string PipelineType,
    string? Verify);

public sealed record InterfaceShowItem(
    string Name,
    string Label,
    string Description,
    string Path,
    string JsonPath,
    string Mode);

public sealed record InterfaceOptionConfig(
    string Name,
    string Type,
    string Label,
    string Description,
    string? DefaultCase,
    IReadOnlyList<string> DefaultCases,
    IReadOnlyList<string> Bindings,
    IReadOnlyList<InterfaceOptionCase> Cases,
    IReadOnlyList<InterfaceInputField> Inputs,
    IReadOnlyList<InterfaceShowItem> Shows,
    JsonObject? PipelineOverride);

public enum TaskCapabilityDiagnosticSeverity
{
    Warning,
    Error
}

public sealed record TaskCapabilityDiagnostic(
    string Code,
    TaskCapabilityDiagnosticSeverity Severity,
    string? TaskEntry,
    string? PropertyName,
    string Message);

public sealed record TaskCapabilitySpec(
    string Entry,
    bool IsStartupPanel = false,
    bool SupportsFormation = false,
    bool SupportsCombatScript = false,
    string? CombatScriptTargetNode = null,
    string? TeamOption = null,
    IReadOnlySet<string>? ReplacedHiddenOptions = null,
    IReadOnlySet<string>? AdvancedOptions = null)
{
    public static readonly IReadOnlySet<string> EmptyOptionSet =
        new HashSet<string>(StringComparer.Ordinal);

    public static readonly TaskCapabilitySpec None = new(
        Entry: "",
        IsStartupPanel: false,
        SupportsFormation: false,
        SupportsCombatScript: false,
        CombatScriptTargetNode: null,
        TeamOption: null,
        ReplacedHiddenOptions: EmptyOptionSet,
        AdvancedOptions: EmptyOptionSet);

    public IReadOnlySet<string> EffectiveReplacedHiddenOptions => ReplacedHiddenOptions ?? EmptyOptionSet;
    public IReadOnlySet<string> EffectiveAdvancedOptions => AdvancedOptions ?? EmptyOptionSet;
}

public sealed class TaskCapabilityCatalog
{
    public static readonly TaskCapabilityCatalog Empty = new(
        schemaVersion: 1,
        tasks: new Dictionary<string, TaskCapabilitySpec>(StringComparer.Ordinal),
        diagnostics: []);

    public int SchemaVersion { get; }
    public IReadOnlyDictionary<string, TaskCapabilitySpec> Tasks { get; }
    public IReadOnlyList<TaskCapabilityDiagnostic> Diagnostics { get; }
    public bool HasDiagnostics => Diagnostics.Count > 0;

    public TaskCapabilityCatalog(
        int schemaVersion,
        IReadOnlyDictionary<string, TaskCapabilitySpec> tasks,
        IReadOnlyList<TaskCapabilityDiagnostic> diagnostics)
    {
        SchemaVersion = schemaVersion;
        Tasks = tasks;
        Diagnostics = diagnostics;
    }

    public TaskCapabilitySpec GetForEntry(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return TaskCapabilitySpec.None;
        return Tasks.TryGetValue(entry, out var spec) ? spec : TaskCapabilitySpec.None;
    }

    public bool TryGetForEntry(string? entry, out TaskCapabilitySpec spec)
    {
        if (!string.IsNullOrWhiteSpace(entry) && Tasks.TryGetValue(entry, out var found))
        {
            spec = found;
            return true;
        }

        spec = TaskCapabilitySpec.None;
        return false;
    }
}

public sealed record InterfaceDocument(
    int InterfaceVersion,
    string Name,
    string Version,
    string Icon,
    string Contact,
    string License,
    string Welcome,
    string Description,
    IReadOnlyDictionary<string, string> Languages,
    InterfaceAgentConfig? Agent,
    IReadOnlyList<InterfaceControllerConfig> Controllers,
    IReadOnlyList<InterfaceResourceConfig> Resources,
    IReadOnlyList<InterfaceTaskConfig> Tasks,
    IReadOnlyDictionary<string, InterfaceOptionConfig> Options,
    string AssetsDirectory,
    string LanguageCode,
    TaskCapabilityCatalog? Capabilities = null)
{
    public TaskCapabilityCatalog EffectiveCapabilities => Capabilities ?? TaskCapabilityCatalog.Empty;
    public IReadOnlyList<TaskCapabilityDiagnostic> CapabilityDiagnostics => EffectiveCapabilities.Diagnostics;
    public TaskCapabilitySpec GetTaskCapabilities(string? entry) => EffectiveCapabilities.GetForEntry(entry);
}

public sealed record PresetSummary(
    string Id,
    string RelativePath,
    string FileName,
    string Category,
    string FullPath,
    bool IsUserCustom,
    int CharacterCount,
    int ActionStepCount,
    string SummaryText,
    string PreviewJson);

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
    string LanguageCode);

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

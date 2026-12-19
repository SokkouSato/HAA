using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haa.Core.Interface;

/// <summary>
/// Parses assets/interface.json (ProjectInterface V2) and expands $key localized strings.
/// Caches parsed documents by (assetsDir, languageCode) so disk I/O runs once.
/// </summary>
public sealed class InterfaceLoader
{
    public const int SupportedCapabilitySchemaVersion = 1;
    public static readonly string TaskCapabilitiesRelativePath = Path.Combine("data", "task_capabilities.json");

    private readonly ConcurrentDictionary<string, InterfaceDocument> _cache = new(StringComparer.OrdinalIgnoreCase);

    public InterfaceDocument Load(string assetsDirectory, string languageCode = "zh_cn", bool bypassCache = false)
    {
        var fullAssets = Path.GetFullPath(assetsDirectory);
        var lang = string.IsNullOrWhiteSpace(languageCode) ? "zh_cn" : languageCode.Trim().ToLowerInvariant();
        var cacheKey = $"{fullAssets}|{lang}";

        if (!bypassCache && _cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var interfacePath = Path.Combine(fullAssets, "interface.json");
        if (!File.Exists(interfacePath))
            throw new FileNotFoundException($"interface.json not found under '{fullAssets}'.", interfacePath);

        var root = JsonNode.Parse(File.ReadAllText(interfacePath))?.AsObject()
            ?? throw new InvalidDataException($"Invalid JSON object in '{interfacePath}'.");

        var languages = ParseStringDictionary(root["languages"] as JsonObject);
        var i18n = LoadLocalizationMap(fullAssets, languages, lang);

        string Tr(string? raw, string fallback = "")
        {
            if (string.IsNullOrEmpty(raw))
                return fallback;
            if (raw.StartsWith('$'))
            {
                var key = raw[1..];
                if (i18n.TryGetValue(key, out var translated))
                    return translated;
            }
            return raw;
        }

        var agentNode = root["agent"] as JsonObject;
        InterfaceAgentConfig? agent = null;
        if (agentNode is not null)
        {
            agent = new InterfaceAgentConfig(
                ChildExec: agentNode["child_exec"]?.GetValue<string>() ?? "python",
                ChildArgs: ParseStringArray(agentNode["child_args"] as JsonArray),
                Identifier: agentNode["identifier"]?.GetValue<string>() ?? "HAA");
        }

        var controllers = new List<InterfaceControllerConfig>();
        if (root["controller"] is JsonArray ctrlArr)
        {
            foreach (var item in ctrlArr.OfType<JsonObject>())
            {
                controllers.Add(new InterfaceControllerConfig(
                    Name: item["name"]?.GetValue<string>() ?? "Android",
                    Description: Tr(item["description"]?.GetValue<string>()),
                    Type: item["type"]?.GetValue<string>() ?? "Adb",
                    DisplayShortSide: item["display_short_side"]?.GetValue<int>() ?? 720,
                    DisplayRaw: item["display_raw"]?.GetValue<bool>() ?? false));
            }
        }

        var resources = new List<InterfaceResourceConfig>();
        if (root["resource"] is JsonArray resArr)
        {
            foreach (var item in resArr.OfType<JsonObject>())
            {
                var name = item["name"]?.GetValue<string>() ?? "";
                resources.Add(new InterfaceResourceConfig(
                    Name: name,
                    Label: Tr(item["label"]?.GetValue<string>(), name),
                    Description: Tr(item["description"]?.GetValue<string>()),
                    Paths: ParseStringArray(item["path"] as JsonArray),
                    Controllers: ParseStringArray(item["controller"] as JsonArray)));
            }
        }

        var tasks = new List<InterfaceTaskConfig>();
        if (root["task"] is JsonArray taskArr)
        {
            foreach (var item in taskArr.OfType<JsonObject>())
            {
                var name = item["name"]?.GetValue<string>() ?? "";
                tasks.Add(new InterfaceTaskConfig(
                    Name: name,
                    Label: Tr(item["label"]?.GetValue<string>(), name),
                    Entry: item["entry"]?.GetValue<string>() ?? "",
                    DefaultCheck: item["default_check"]?.GetValue<bool>() ?? false,
                    Options: ParseStringArray(item["option"] as JsonArray)));
            }
        }

        var options = new Dictionary<string, InterfaceOptionConfig>(StringComparer.Ordinal);
        if (root["option"] is JsonObject optObj)
        {
            foreach (var (optName, optNode) in optObj)
            {
                if (optNode is not JsonObject obj)
                    continue;

                var type = (obj["type"]?.GetValue<string>() ?? "select").Trim().ToLowerInvariant();
                var label = Tr(obj["label"]?.GetValue<string>(), optName);
                var desc = Tr(obj["description"]?.GetValue<string>());

                string? defaultCase = null;
                var defaultCases = new List<string>();
                if (obj["default_case"] is JsonValue dv && dv.TryGetValue<string>(out var dcStr))
                {
                    defaultCase = dcStr;
                    defaultCases.Add(dcStr);
                }
                else if (obj["default_case"] is JsonArray dcArr)
                {
                    defaultCases.AddRange(ParseStringArray(dcArr));
                    defaultCase = defaultCases.FirstOrDefault();
                }

                var cases = new List<InterfaceOptionCase>();
                if (obj["cases"] is JsonArray caseArr)
                {
                    foreach (var c in caseArr.OfType<JsonObject>())
                    {
                        var cName = c["name"]?.GetValue<string>() ?? "";
                        cases.Add(new InterfaceOptionCase(
                            Name: cName,
                            Label: Tr(c["label"]?.GetValue<string>(), cName),
                            Description: Tr(c["description"]?.GetValue<string>()),
                            ChildOptions: ParseStringArray(c["option"] as JsonArray),
                            PipelineOverride: c["pipeline_override"]?.AsObject()?.DeepClone() as JsonObject));
                    }
                }

                var inputs = new List<InterfaceInputField>();
                if (obj["inputs"] is JsonArray inArr)
                {
                    foreach (var inp in inArr.OfType<JsonObject>())
                    {
                        var iName = inp["name"]?.GetValue<string>() ?? "";
                        inputs.Add(new InterfaceInputField(
                            Name: iName,
                            Label: Tr(inp["label"]?.GetValue<string>(), iName),
                            Description: Tr(inp["description"]?.GetValue<string>()),
                            Default: inp["default"]?.ToString() ?? "",
                            PipelineType: (inp["pipeline_type"]?.GetValue<string>() ?? "string").Trim().ToLowerInvariant(),
                            Verify: inp["verify"]?.GetValue<string>()));
                    }
                }

                var shows = new List<InterfaceShowItem>();
                if (obj["shows"] is JsonArray showArr)
                {
                    foreach (var sh in showArr.OfType<JsonObject>())
                    {
                        var sName = sh["name"]?.GetValue<string>() ?? "";
                        shows.Add(new InterfaceShowItem(
                            Name: sName,
                            Label: Tr(sh["label"]?.GetValue<string>(), sName),
                            Description: Tr(sh["description"]?.GetValue<string>()),
                            Path: Tr(sh["path"]?.GetValue<string>()),
                            JsonPath: sh["json_path"]?.GetValue<string>() ?? "",
                            Mode: sh["mode"]?.GetValue<string>() ?? "auto"));
                    }
                }

                options[optName] = new InterfaceOptionConfig(
                    Name: optName,
                    Type: type,
                    Label: label,
                    Description: desc,
                    DefaultCase: defaultCase,
                    DefaultCases: defaultCases,
                    Bindings: ParseStringArray(obj["binding"] as JsonArray),
                    Cases: cases,
                    Inputs: inputs,
                    Shows: shows,
                    PipelineOverride: obj["pipeline_override"]?.AsObject()?.DeepClone() as JsonObject);
            }
        }

        var capabilities = LoadTaskCapabilities(fullAssets, tasks, options);

        var doc = new InterfaceDocument(
            InterfaceVersion: root["interface_version"]?.GetValue<int>() ?? 2,
            Name: root["name"]?.GetValue<string>() ?? "HAA",
            Version: root["version"]?.GetValue<string>() ?? "0.0.0",
            Icon: root["icon"]?.GetValue<string>() ?? "icon.png",
            Contact: Tr(root["contact"]?.GetValue<string>()),
            License: root["license"]?.GetValue<string>() ?? "LICENSE",
            Welcome: Tr(root["welcome"]?.GetValue<string>()),
            Description: Tr(root["description"]?.GetValue<string>()),
            Languages: languages,
            Agent: agent,
            Controllers: controllers,
            Resources: resources,
            Tasks: tasks,
            Options: options,
            AssetsDirectory: fullAssets,
            LanguageCode: lang,
            Capabilities: capabilities);

        _cache[cacheKey] = doc;
        return doc;
    }

    public void ClearCache() => _cache.Clear();

    private static Dictionary<string, string> LoadLocalizationMap(
        string assetsDir,
        IReadOnlyDictionary<string, string> languages,
        string lang)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? relPath = null;
        if (!languages.TryGetValue(lang, out relPath))
        {
            if (!languages.TryGetValue("zh_cn", out relPath))
                relPath = languages.Values.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(relPath))
            return map;

        var fullPath = Path.Combine(assetsDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
            return map;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(fullPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        map[prop.Name] = prop.Value.GetString() ?? "";
                }
            }
        }
        catch (Exception)
        {
            // Keep graceful fallback to raw keys if a locale file is malformed.
        }

        return map;
    }

    private static Dictionary<string, string> ParseStringDictionary(JsonObject? obj)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (obj is null) return result;
        foreach (var (k, v) in obj)
        {
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s))
                result[k] = s;
        }
        return result;
    }

    private static TaskCapabilityCatalog LoadTaskCapabilities(
        string assetsDir,
        IReadOnlyList<InterfaceTaskConfig> tasks,
        IReadOnlyDictionary<string, InterfaceOptionConfig> options)
    {
        var diagnostics = new List<TaskCapabilityDiagnostic>();
        var parsedTasks = new Dictionary<string, TaskCapabilitySpec>(StringComparer.Ordinal);
        var capPath = Path.Combine(assetsDir, TaskCapabilitiesRelativePath);

        if (!File.Exists(capPath))
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "CapabilityFileMissing",
                Severity: TaskCapabilityDiagnosticSeverity.Warning,
                TaskEntry: null,
                PropertyName: null,
                Message: $"Task capability metadata file not found: '{capPath}'."));
            return new TaskCapabilityCatalog(SupportedCapabilitySchemaVersion, parsedTasks, diagnostics);
        }

        JsonObject? root;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(capPath));
            root = node as JsonObject;
            if (root is null)
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "CapabilityJsonInvalid",
                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                    TaskEntry: null,
                    PropertyName: null,
                    Message: $"Root element of '{capPath}' must be a JSON object."));
                return new TaskCapabilityCatalog(SupportedCapabilitySchemaVersion, parsedTasks, diagnostics);
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "CapabilityJsonInvalid",
                Severity: TaskCapabilityDiagnosticSeverity.Error,
                TaskEntry: null,
                PropertyName: null,
                Message: $"Failed to parse '{capPath}': {ex.Message}"));
            return new TaskCapabilityCatalog(SupportedCapabilitySchemaVersion, parsedTasks, diagnostics);
        }

        var schemaVersion = SupportedCapabilitySchemaVersion;
        foreach (var (rootKey, rootVal) in root)
        {
            switch (rootKey)
            {
                case "schemaVersion":
                    if (rootVal is JsonValue sv && sv.GetValueKind() == JsonValueKind.Number && sv.TryGetValue<int>(out var parsedVer))
                    {
                        schemaVersion = parsedVer;
                        if (parsedVer <= 0)
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "InvalidSchemaVersion",
                                Severity: TaskCapabilityDiagnosticSeverity.Error,
                                TaskEntry: null,
                                PropertyName: "schemaVersion",
                                Message: $"Invalid schemaVersion '{parsedVer}'; expected {SupportedCapabilitySchemaVersion}."));
                        }
                        else if (parsedVer != SupportedCapabilitySchemaVersion)
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "UnsupportedSchemaVersion",
                                Severity: TaskCapabilityDiagnosticSeverity.Warning,
                                TaskEntry: null,
                                PropertyName: "schemaVersion",
                                Message: $"Unsupported task capability schemaVersion '{parsedVer}'; expected {SupportedCapabilitySchemaVersion}."));
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskCapabilityDiagnostic(
                            Code: "InvalidSchemaVersion",
                            Severity: TaskCapabilityDiagnosticSeverity.Error,
                            TaskEntry: null,
                            PropertyName: "schemaVersion",
                            Message: "Property 'schemaVersion' must be a positive integer."));
                    }
                    break;

                case "tasks":
                    break;

                default:
                    diagnostics.Add(new TaskCapabilityDiagnostic(
                        Code: "UnknownRootKey",
                        Severity: TaskCapabilityDiagnosticSeverity.Warning,
                        TaskEntry: null,
                        PropertyName: rootKey,
                        Message: $"Unknown root key '{rootKey}' in task_capabilities.json."));
                    break;
            }
        }

        if (root["tasks"] is not JsonObject tasksObj)
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "InvalidTasksSection",
                Severity: TaskCapabilityDiagnosticSeverity.Error,
                TaskEntry: null,
                PropertyName: "tasks",
                Message: "Property 'tasks' is required and must be a JSON object in task_capabilities.json."));
            return new TaskCapabilityCatalog(schemaVersion, parsedTasks, diagnostics);
        }

        var knownTaskEntries = new HashSet<string>(
            tasks.Select(t => t.Entry).Where(e => !string.IsNullOrWhiteSpace(e)),
            StringComparer.Ordinal);

        foreach (var (entryKey, entryNode) in tasksObj)
        {
            if (string.IsNullOrWhiteSpace(entryKey))
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "EmptyTaskEntryKey",
                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                    TaskEntry: entryKey,
                    PropertyName: null,
                    Message: "Task capability entry key must not be empty or whitespace."));
                continue;
            }

            if (entryNode is not JsonObject entryObj)
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "InvalidTaskCapabilityObject",
                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                    TaskEntry: entryKey,
                    PropertyName: null,
                    Message: $"Capability declaration for '{entryKey}' must be a JSON object."));
                continue;
            }

            if (knownTaskEntries.Count > 0 && !knownTaskEntries.Contains(entryKey))
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "UnknownTaskEntry",
                    Severity: TaskCapabilityDiagnosticSeverity.Warning,
                    TaskEntry: entryKey,
                    PropertyName: null,
                    Message: $"Task capability entry '{entryKey}' does not match any task entry declared in interface.json."));
            }

            var isStartupPanel = false;
            var supportsFormation = false;
            var supportsCombatScript = false;
            string? combatScriptTargetNode = null;
            string? teamOption = null;
            var replacedHiddenOptions = new HashSet<string>(StringComparer.Ordinal);
            var advancedOptions = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (propName, propVal) in entryObj)
            {
                switch (propName)
                {
                    case "isStartupPanel":
                        if (!TryReadBool(propVal, out isStartupPanel))
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "InvalidCapabilityValueType",
                                Severity: TaskCapabilityDiagnosticSeverity.Error,
                                TaskEntry: entryKey,
                                PropertyName: propName,
                                Message: $"Capability '{propName}' on task '{entryKey}' must be a boolean."));
                        }
                        break;

                    case "supportsFormation":
                        if (!TryReadBool(propVal, out supportsFormation))
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "InvalidCapabilityValueType",
                                Severity: TaskCapabilityDiagnosticSeverity.Error,
                                TaskEntry: entryKey,
                                PropertyName: propName,
                                Message: $"Capability '{propName}' on task '{entryKey}' must be a boolean."));
                        }
                        break;

                    case "supportsCombatScript":
                        if (!TryReadBool(propVal, out supportsCombatScript))
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "InvalidCapabilityValueType",
                                Severity: TaskCapabilityDiagnosticSeverity.Error,
                                TaskEntry: entryKey,
                                PropertyName: propName,
                                Message: $"Capability '{propName}' on task '{entryKey}' must be a boolean."));
                        }
                        break;

                    case "combatScriptTargetNode":
                        if (propVal is null || propVal.GetValueKind() == JsonValueKind.Null)
                        {
                            combatScriptTargetNode = null;
                        }
                        else if (propVal is JsonValue csn && csn.GetValueKind() == JsonValueKind.String && csn.TryGetValue<string>(out var targetStr))
                        {
                            if (string.IsNullOrWhiteSpace(targetStr))
                            {
                                diagnostics.Add(new TaskCapabilityDiagnostic(
                                    Code: "InvalidCapabilityValue",
                                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                                    TaskEntry: entryKey,
                                    PropertyName: propName,
                                    Message: $"Capability '{propName}' on task '{entryKey}' must not be empty or whitespace."));
                            }
                            else
                            {
                                combatScriptTargetNode = targetStr.Trim();
                            }
                        }
                        else
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "InvalidCapabilityValueType",
                                Severity: TaskCapabilityDiagnosticSeverity.Error,
                                TaskEntry: entryKey,
                                PropertyName: propName,
                                Message: $"Capability '{propName}' on task '{entryKey}' must be a string."));
                        }
                        break;

                    case "teamOption":
                        if (propVal is null || propVal.GetValueKind() == JsonValueKind.Null)
                        {
                            teamOption = null;
                        }
                        else if (propVal is JsonValue tov && tov.GetValueKind() == JsonValueKind.String && tov.TryGetValue<string>(out var teamOptStr))
                        {
                            if (string.IsNullOrWhiteSpace(teamOptStr))
                            {
                                diagnostics.Add(new TaskCapabilityDiagnostic(
                                    Code: "InvalidCapabilityValue",
                                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                                    TaskEntry: entryKey,
                                    PropertyName: propName,
                                    Message: $"Capability '{propName}' on task '{entryKey}' must not be empty or whitespace."));
                            }
                            else
                            {
                                teamOption = teamOptStr.Trim();
                            }
                        }
                        else
                        {
                            diagnostics.Add(new TaskCapabilityDiagnostic(
                                Code: "InvalidCapabilityValueType",
                                Severity: TaskCapabilityDiagnosticSeverity.Error,
                                TaskEntry: entryKey,
                                PropertyName: propName,
                                Message: $"Capability '{propName}' on task '{entryKey}' must be a string."));
                        }
                        break;

                    case "replacedHiddenOptions":
                        ReadOptionNameSet(propVal, entryKey, propName, replacedHiddenOptions, diagnostics);
                        break;

                    case "advancedOptions":
                        ReadOptionNameSet(propVal, entryKey, propName, advancedOptions, diagnostics);
                        break;

                    default:
                        diagnostics.Add(new TaskCapabilityDiagnostic(
                            Code: "UnknownCapabilityKey",
                            Severity: TaskCapabilityDiagnosticSeverity.Warning,
                            TaskEntry: entryKey,
                            PropertyName: propName,
                            Message: $"Unknown capability key '{propName}' on task '{entryKey}'."));
                        break;
                }
            }

            if (supportsCombatScript && string.IsNullOrWhiteSpace(combatScriptTargetNode))
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "MissingCombatScriptTargetNode",
                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                    TaskEntry: entryKey,
                    PropertyName: "combatScriptTargetNode",
                    Message: $"Task '{entryKey}' declares supportsCombatScript=true without a valid combatScriptTargetNode."));
            }
            else if (!supportsCombatScript && !string.IsNullOrWhiteSpace(combatScriptTargetNode))
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "UnusedCombatScriptTargetNode",
                    Severity: TaskCapabilityDiagnosticSeverity.Warning,
                    TaskEntry: entryKey,
                    PropertyName: "combatScriptTargetNode",
                    Message: $"Task '{entryKey}' sets combatScriptTargetNode='{combatScriptTargetNode}' while supportsCombatScript is false."));
            }

            if (options.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(teamOption) && !options.ContainsKey(teamOption))
                {
                    diagnostics.Add(new TaskCapabilityDiagnostic(
                        Code: "UnknownOptionReference",
                        Severity: TaskCapabilityDiagnosticSeverity.Warning,
                        TaskEntry: entryKey,
                        PropertyName: "teamOption",
                        Message: $"Task '{entryKey}' references unknown option '{teamOption}' in teamOption."));
                }

                foreach (var optName in replacedHiddenOptions)
                {
                    if (!options.ContainsKey(optName))
                    {
                        diagnostics.Add(new TaskCapabilityDiagnostic(
                            Code: "UnknownOptionReference",
                            Severity: TaskCapabilityDiagnosticSeverity.Warning,
                            TaskEntry: entryKey,
                            PropertyName: "replacedHiddenOptions",
                            Message: $"Task '{entryKey}' references unknown option '{optName}' in replacedHiddenOptions."));
                    }
                }

                foreach (var optName in advancedOptions)
                {
                    if (!options.ContainsKey(optName))
                    {
                        diagnostics.Add(new TaskCapabilityDiagnostic(
                            Code: "UnknownOptionReference",
                            Severity: TaskCapabilityDiagnosticSeverity.Warning,
                            TaskEntry: entryKey,
                            PropertyName: "advancedOptions",
                            Message: $"Task '{entryKey}' references unknown option '{optName}' in advancedOptions."));
                    }
                }
            }

            parsedTasks[entryKey] = new TaskCapabilitySpec(
                Entry: entryKey,
                IsStartupPanel: isStartupPanel,
                SupportsFormation: supportsFormation,
                SupportsCombatScript: supportsCombatScript,
                CombatScriptTargetNode: combatScriptTargetNode,
                TeamOption: teamOption,
                ReplacedHiddenOptions: replacedHiddenOptions,
                AdvancedOptions: advancedOptions);
        }

        return new TaskCapabilityCatalog(schemaVersion, parsedTasks, diagnostics);
    }

    private static bool TryReadBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue jv)
        {
            var kind = jv.GetValueKind();
            if (kind is JsonValueKind.True or JsonValueKind.False && jv.TryGetValue<bool>(out var b))
            {
                value = b;
                return true;
            }
        }
        value = false;
        return false;
    }

    private static void ReadOptionNameSet(
        JsonNode? node,
        string entryKey,
        string propName,
        HashSet<string> target,
        List<TaskCapabilityDiagnostic> diagnostics)
    {
        if (node is null || node.GetValueKind() == JsonValueKind.Null)
            return;

        if (node is not JsonArray arr)
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "InvalidCapabilityValueType",
                Severity: TaskCapabilityDiagnosticSeverity.Error,
                TaskEntry: entryKey,
                PropertyName: propName,
                Message: $"Capability '{propName}' on task '{entryKey}' must be an array of strings."));
            return;
        }

        for (int i = 0; i < arr.Count; i++)
        {
            var item = arr[i];
            if (item is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.TryGetValue<string>(out var optName))
            {
                if (string.IsNullOrWhiteSpace(optName))
                {
                    diagnostics.Add(new TaskCapabilityDiagnostic(
                        Code: "InvalidCapabilityValue",
                        Severity: TaskCapabilityDiagnosticSeverity.Error,
                        TaskEntry: entryKey,
                        PropertyName: propName,
                        Message: $"Capability '{propName}[{i}]' on task '{entryKey}' must not be empty or whitespace."));
                }
                else
                {
                    target.Add(optName.Trim());
                }
            }
            else
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "InvalidCapabilityValueType",
                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                    TaskEntry: entryKey,
                    PropertyName: propName,
                    Message: $"Capability '{propName}[{i}]' on task '{entryKey}' must be a string."));
            }
        }
    }

    private static List<string> ParseStringArray(JsonArray? arr)
    {
        var list = new List<string>();
        if (arr is null) return list;
        foreach (var item in arr)
        {
            if (item is JsonValue jv && jv.TryGetValue<string>(out var s))
                list.Add(s);
        }
        return list;
    }
}

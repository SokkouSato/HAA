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
            LanguageCode: lang);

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

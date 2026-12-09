using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Core.Interface;

namespace Haa.Core.Config;

/// <summary>
/// One-time migration from legacy MFW (config/multi_config.json, config/configs/c_*.json, config/ui-settings.json)
/// into the clean single-file HaaConfig model.
/// </summary>
public static class LegacyConfigMigrator
{
    public static HaaConfig? TryMigrate(string appRoot, InterfaceDocument? interfaceDoc = null)
    {
        var configDir = Path.Combine(appRoot, "config");
        var uiSettingsPath = Path.Combine(configDir, "ui-settings.json");
        var multiConfigPath = Path.Combine(configDir, "multi_config.json");
        var legacyConfigsDir = Path.Combine(configDir, "configs");

        var hasAnyLegacy = File.Exists(uiSettingsPath) || File.Exists(multiConfigPath) || Directory.Exists(legacyConfigsDir);
        if (!hasAnyLegacy)
            return null;

        var cfg = new HaaConfig();
        var profile = HaaProfile.CreateDefault();
        cfg.Profiles.Add(profile);

        // 1. Migrate UI preferences from config/ui-settings.json
        if (File.Exists(uiSettingsPath))
        {
            try
            {
                var uiObj = JsonNode.Parse(File.ReadAllText(uiSettingsPath)) as JsonObject;
                if (uiObj is not null)
                {
                    if (TryGetString(uiObj, "theme", out var theme) || TryGetString(uiObj, "Theme", out theme))
                        cfg.Ui.Theme = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
                    if (TryGetString(uiObj, "language", out var lang) || TryGetString(uiObj, "Language", out lang))
                        cfg.Ui.Language = lang;
                    if (TryGetBool(uiObj, "autoInstallUpdates", out var ai) || TryGetBool(uiObj, "AutoInstallUpdates", out ai))
                        cfg.Update.AutoInstall = ai;
                    if (TryGetString(uiObj, "updateChannel", out var ch) || TryGetString(uiObj, "UpdateChannel", out ch))
                        cfg.Update.Channel = ch;
                    if (TryGetString(uiObj, "updateFeedUrl", out var url) || TryGetString(uiObj, "UpdateFeedUrl", out url))
                        cfg.Update.FeedUrl = url;
                }
            }
            catch (Exception)
            {
                // Best-effort migration; ignore malformed legacy UI settings.
            }
        }

        // 2. Locate active legacy MFW config file (c_<uuid>.json)
        string? legacyProfilePath = null;
        if (File.Exists(multiConfigPath))
        {
            try
            {
                var multiObj = JsonNode.Parse(File.ReadAllText(multiConfigPath)) as JsonObject;
                if (multiObj is not null && TryGetString(multiObj, "current", out var currentId) && !string.IsNullOrWhiteSpace(currentId))
                {
                    var candidate = Path.Combine(legacyConfigsDir, $"{currentId}.json");
                    if (File.Exists(candidate))
                        legacyProfilePath = candidate;
                }
            }
            catch (Exception)
            {
            }
        }

        if (legacyProfilePath is null && Directory.Exists(legacyConfigsDir))
        {
            legacyProfilePath = Directory.EnumerateFiles(legacyConfigsDir, "c_*.json").OrderBy(p => p).FirstOrDefault();
        }

        if (legacyProfilePath is not null)
        {
            MigrateLegacyMfwProfile(legacyProfilePath, profile, interfaceDoc);
        }

        EnsureProfileTasksMatchInterface(profile, interfaceDoc);
        return cfg;
    }

    private static void MigrateLegacyMfwProfile(string legacyPath, HaaProfile profile, InterfaceDocument? doc)
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(legacyPath)) as JsonObject;
            if (root is null) return;

            // ADB path & address
            if (TryFindNestedString(root, "adb_path", out var adbPath))
                profile.Connection.AdbPath = adbPath;
            if (TryFindNestedString(root, "address", out var address))
                profile.Connection.Address = address;
            if (TryFindNestedString(root, "emulator_path", out var emuPath) || TryFindNestedString(root, "controller_path", out emuPath))
                profile.Connection.EmulatorPath = emuPath;
            if (TryFindNestedString(root, "resource", out var resName) && !string.IsNullOrWhiteSpace(resName))
                profile.Resource = resName;

            // Checked tasks
            var enabledNames = new HashSet<string>(StringComparer.Ordinal);
            if (root["tasks"] is JsonArray taskArr)
            {
                foreach (var item in taskArr.OfType<JsonObject>())
                {
                    if (TryGetString(item, "name", out var tName))
                    {
                        var enabled = !TryGetBool(item, "enabled", out var en) || en;
                        if (enabled)
                            enabledNames.Add(tName);
                    }
                }
            }

            if (doc is not null && enabledNames.Count > 0)
            {
                foreach (var t in doc.Tasks)
                {
                    profile.Tasks.Add(new TaskEntryConfig
                    {
                        Name = t.Name,
                        Entry = t.Entry,
                        Enabled = enabledNames.Contains(t.Name)
                    });
                }
            }
        }
        catch (Exception)
        {
            // Keep partial migration safe.
        }
    }

    public static void EnsureProfileTasksMatchInterface(HaaProfile profile, InterfaceDocument? doc)
    {
        if (doc is null) return;

        var existingByName = profile.Tasks
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var synced = new List<TaskEntryConfig>();
        // Keep user's existing task order for known interface tasks
        foreach (var existing in profile.Tasks)
        {
            var spec = doc.Tasks.FirstOrDefault(t => string.Equals(t.Name, existing.Name, StringComparison.Ordinal));
            if (spec is not null)
            {
                existing.Entry = spec.Entry;
                synced.Add(existing);
            }
        }

        // Append any newly added tasks from interface.json
        foreach (var spec in doc.Tasks)
        {
            if (!existingByName.ContainsKey(spec.Name))
            {
                synced.Add(new TaskEntryConfig
                {
                    Name = spec.Name,
                    Entry = spec.Entry,
                    Enabled = spec.DefaultCheck
                });
            }
        }

        profile.Tasks = synced;

        if (doc.Resources.Count > 0 &&
            !doc.Resources.Any(r => string.Equals(r.Name, profile.Resource, StringComparison.OrdinalIgnoreCase)))
        {
            profile.Resource = doc.Resources[0].Name;
        }
    }

    private static bool TryGetString(JsonObject obj, string key, out string value)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
        {
            value = s;
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryGetBool(JsonObject obj, string key, out bool value)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<bool>(out var b))
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryFindNestedString(JsonNode node, string targetKey, out string value)
    {
        if (node is JsonObject obj)
        {
            if (TryGetString(obj, targetKey, out value))
                return true;
            foreach (var (_, child) in obj)
            {
                if (child is not null && TryFindNestedString(child, targetKey, out value))
                    return true;
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not null && TryFindNestedString(item, targetKey, out value))
                    return true;
            }
        }

        value = "";
        return false;
    }
}

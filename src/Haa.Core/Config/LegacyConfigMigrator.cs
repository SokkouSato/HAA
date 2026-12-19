using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Core.Interface;
using Haa.Core.Primitives;

namespace Haa.Core.Config;

/// <summary>
/// One-time migration from legacy MFW (config/multi_config.json, config/configs/c_*.json, config/ui-settings.json)
/// into the clean single-file HaaConfig model.
/// </summary>
public static class LegacyConfigMigrator
{
    /// <summary>
    /// Default built-in migration map for deliberate upstream interface.json task Entry renames
    /// (<c>oldEntry -&gt; newEntry</c>). Callers may also pass an explicit override map to
    /// <see cref="EnsureProfileTasksMatchInterface"/>, <see cref="FindTaskSpec"/>, or <see cref="TryMigrate"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DefaultEntryRenameMap { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public static HaaConfig? TryMigrate(
        string appRoot,
        InterfaceDocument? interfaceDoc = null,
        IReadOnlyDictionary<string, string>? entryRenameMap = null)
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
            MigrateLegacyMfwProfile(legacyProfilePath, profile, interfaceDoc, entryRenameMap);
        }

        EnsureProfileTasksMatchInterface(profile, interfaceDoc, entryRenameMap);
        return cfg;
    }

    private static void MigrateLegacyMfwProfile(
        string legacyPath,
        HaaProfile profile,
        InterfaceDocument? doc,
        IReadOnlyDictionary<string, string>? entryRenameMap = null)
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

            // Checked tasks: prioritize Entry match, preserve custom names, order, options & duplicates
            if (root["tasks"] is JsonArray taskArr)
            {
                var migratedTasks = new List<TaskEntryConfig>();
                foreach (var item in taskArr.OfType<JsonObject>())
                {
                    TryGetString(item, "instanceId", out var tInstanceId);
                    TryGetString(item, "taskTypeId", out var tTypeId);
                    TryGetString(item, "entry", out var tEntry);
                    TryGetString(item, "displayName", out var tDisplayName);
                    if (string.IsNullOrWhiteSpace(tDisplayName))
                        TryGetString(item, "name", out tDisplayName);

                    if (string.IsNullOrWhiteSpace(tTypeId) && string.IsNullOrWhiteSpace(tEntry) && string.IsNullOrWhiteSpace(tDisplayName))
                        continue;

                    var enabled = !TryGetBool(item, "enabled", out var en) || en;
                    var spec = doc is not null ? FindTaskSpec(doc, tTypeId, tEntry, tDisplayName, entryRenameMap) : null;

                    var fallbackKey = !string.IsNullOrWhiteSpace(tTypeId)
                        ? tTypeId
                        : (!string.IsNullOrWhiteSpace(tEntry) ? tEntry : tDisplayName);
                    var resolvedTypeId = spec?.Entry ?? fallbackKey;
                    var resolvedEntry = spec?.Entry
                        ?? (!string.IsNullOrWhiteSpace(tEntry) ? tEntry : resolvedTypeId);
                    var resolvedDisplayName = !string.IsNullOrWhiteSpace(tDisplayName)
                        ? tDisplayName
                        : (spec?.Name ?? resolvedTypeId);

                    var migratedEntry = new TaskEntryConfig
                    {
                        InstanceId = tInstanceId,
                        TaskTypeId = resolvedTypeId,
                        Entry = resolvedEntry,
                        DisplayName = resolvedDisplayName,
                        Enabled = enabled,
                        IsTemplateMissing = doc is not null && spec is null
                    };

                    if (item["options"] is JsonObject optionsObj)
                    {
                        var parsedOpts = optionsObj.Deserialize<Dictionary<string, OptionValue>>(ConfigStore.SerializerOptions);
                        if (parsedOpts is not null)
                            migratedEntry.Options = new Dictionary<string, OptionValue>(parsedOpts, StringComparer.Ordinal);
                    }

                    migratedTasks.Add(migratedEntry);
                }

                if (migratedTasks.Count > 0)
                    profile.Tasks = migratedTasks;
            }
        }
        catch (Exception)
        {
            // Keep partial migration safe.
        }
    }

    /// <summary>
    /// Generates a deterministic internal SHA-256-derived 128-bit ID (formatted as a standard lowercase hyphenated
    /// GUID string <c>"D"</c>) from the UTF-8 seed
    /// <c>haa:task-instance:v1|{profileId}|{taskTypeKey}|{occurrenceIndex}</c>
    /// (with <c>|dup:{collisionSalt}</c> appended when <paramref name="collisionSalt"/> is non-zero).
    /// </summary>
    /// <remarks>
    /// This is a deterministic internal SHA-256-derived identifier rather than an RFC 4122 / RFC 9562 UUIDv5
    /// (which hashes with SHA-1 in big-endian network byte order). The first 16 bytes of the SHA-256 digest have
    /// version/variant bits stamped at offsets 6 and 8 and are passed directly to <see cref="Guid(ReadOnlySpan{byte})"/>
    /// (equivalent to .NET <c>new Guid(byte[])</c>), which interprets <c>Data1</c>/<c>Data2</c>/<c>Data3</c> in
    /// little-endian byte order. Never change this hash format or byte layout, and always preserve existing
    /// persisted <see cref="TaskEntryConfig.InstanceId"/> values unchanged across loads and upgrades.
    /// </remarks>
    public static string CreateDeterministicInstanceId(string? profileId, string taskTypeKey, int occurrenceIndex, int collisionSalt = 0)
    {
        var normProfile = string.IsNullOrWhiteSpace(profileId) ? "default" : profileId.Trim();
        var normType = string.IsNullOrWhiteSpace(taskTypeKey) ? "unknown" : taskTypeKey.Trim();
        var seed = collisionSalt == 0
            ? $"haa:task-instance:v1|{normProfile}|{normType}|{occurrenceIndex}"
            : $"haa:task-instance:v1|{normProfile}|{normType}|{occurrenceIndex}|dup:{collisionSalt}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        Span<byte> guidBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(guidBytes);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes).ToString("D");
    }

    private static string? ResolveRenamedEntry(string? entryKey, IReadOnlyDictionary<string, string>? entryRenameMap)
    {
        if (string.IsNullOrWhiteSpace(entryKey))
            return null;

        var current = entryKey.Trim();
        var visited = new HashSet<string>(StringComparer.Ordinal) { current };
        var mapped = false;

        for (int hop = 0; hop < 8; hop++)
        {
            string? next = null;
            if (entryRenameMap is not null &&
                entryRenameMap.TryGetValue(current, out var explicitTarget) &&
                !string.IsNullOrWhiteSpace(explicitTarget))
            {
                next = explicitTarget.Trim();
            }
            else if (DefaultEntryRenameMap.TryGetValue(current, out var defaultTarget) &&
                     !string.IsNullOrWhiteSpace(defaultTarget))
            {
                next = defaultTarget.Trim();
            }

            if (next is null || !visited.Add(next))
                break;

            current = next;
            mapped = true;
        }

        return mapped ? current : null;
    }

    public static InterfaceTaskConfig? FindTaskSpec(
        InterfaceDocument doc,
        string? taskTypeId,
        string? entry,
        string? displayName,
        IReadOnlyDictionary<string, string>? entryRenameMap = null)
    {
        if (!string.IsNullOrWhiteSpace(taskTypeId))
        {
            var byType = doc.Tasks.FirstOrDefault(t => string.Equals(t.Entry, taskTypeId, StringComparison.Ordinal));
            if (byType is not null) return byType;

            var renamedType = ResolveRenamedEntry(taskTypeId, entryRenameMap);
            if (renamedType is not null)
            {
                var byRenamedType = doc.Tasks.FirstOrDefault(t => string.Equals(t.Entry, renamedType, StringComparison.Ordinal));
                if (byRenamedType is not null) return byRenamedType;
            }
        }

        if (!string.IsNullOrWhiteSpace(entry))
        {
            var byEntry = doc.Tasks.FirstOrDefault(t => string.Equals(t.Entry, entry, StringComparison.Ordinal));
            if (byEntry is not null) return byEntry;

            var renamedEntry = ResolveRenamedEntry(entry, entryRenameMap);
            if (renamedEntry is not null)
            {
                var byRenamedEntry = doc.Tasks.FirstOrDefault(t => string.Equals(t.Entry, renamedEntry, StringComparison.Ordinal));
                if (byRenamedEntry is not null) return byRenamedEntry;
            }
        }

        if (string.IsNullOrWhiteSpace(entry) && !string.IsNullOrWhiteSpace(taskTypeId))
        {
            var byTypeName = doc.Tasks.FirstOrDefault(t => string.Equals(t.Name, taskTypeId, StringComparison.Ordinal));
            if (byTypeName is not null) return byTypeName;
        }

        // Fall back to DisplayName only for legacy records that did not record TaskTypeId/Entry;
        // never re-bind an explicit but temporarily missing Entry onto a different task sharing a user DisplayName.
        if (string.IsNullOrWhiteSpace(taskTypeId) && string.IsNullOrWhiteSpace(entry) && !string.IsNullOrWhiteSpace(displayName))
        {
            var byName = doc.Tasks.FirstOrDefault(t => string.Equals(t.Name, displayName, StringComparison.Ordinal));
            if (byName is not null) return byName;

            var byLabel = doc.Tasks.FirstOrDefault(t => string.Equals(t.Label, displayName, StringComparison.Ordinal));
            if (byLabel is not null) return byLabel;
        }

        return null;
    }

    public static void EnsureProfileTasksMatchInterface(
        HaaProfile profile,
        InterfaceDocument? doc,
        IReadOnlyDictionary<string, string>? entryRenameMap = null)
    {
        profile.Tasks ??= [];

        var seenInstanceIds = new HashSet<string>(StringComparer.Ordinal);
        var occurrenceByType = new Dictionary<string, int>(StringComparer.Ordinal);

        string AllocateUniqueInstanceId(string? existingId, string typeKey)
        {
            var occ = occurrenceByType.TryGetValue(typeKey, out var count) ? count : 0;
            occurrenceByType[typeKey] = occ + 1;

            if (!string.IsNullOrWhiteSpace(existingId) && seenInstanceIds.Add(existingId))
                return existingId;

            for (int salt = 0; ; salt++)
            {
                var candidate = CreateDeterministicInstanceId(profile.Id, typeKey, occ, salt);
                if (seenInstanceIds.Add(candidate))
                    return candidate;
            }
        }

        if (doc is null)
        {
            foreach (var existing in profile.Tasks)
            {
                existing.Options ??= new Dictionary<string, OptionValue>(StringComparer.Ordinal);
                var typeKey = !string.IsNullOrWhiteSpace(existing.EffectiveTaskTypeId)
                    ? existing.EffectiveTaskTypeId
                    : existing.DisplayName;
                if (string.IsNullOrWhiteSpace(existing.TaskTypeId) && !string.IsNullOrWhiteSpace(typeKey))
                    existing.TaskTypeId = typeKey;
                if (string.IsNullOrWhiteSpace(existing.Entry) && !string.IsNullOrWhiteSpace(existing.TaskTypeId))
                    existing.Entry = existing.TaskTypeId;
                if (string.IsNullOrWhiteSpace(existing.DisplayName))
                    existing.DisplayName = typeKey;
                existing.IsTemplateMissing = false;
                existing.InstanceId = AllocateUniqueInstanceId(existing.InstanceId, typeKey);
            }
            return;
        }

        var matchedTypeIds = new HashSet<string>(StringComparer.Ordinal);
        var synced = new List<TaskEntryConfig>(profile.Tasks.Count + doc.Tasks.Count);

        // Keep user's existing task order, InstanceId, DisplayName, Enabled state, Options, ALL duplicate same-Entry
        // copies, and any task whose template is temporarily absent from interface.json (marked IsTemplateMissing=true).
        foreach (var existing in profile.Tasks)
        {
            existing.Options ??= new Dictionary<string, OptionValue>(StringComparer.Ordinal);

            var spec = FindTaskSpec(doc, existing.TaskTypeId, existing.Entry, existing.DisplayName, entryRenameMap);
            if (spec is null)
            {
                var missingTypeKey = !string.IsNullOrWhiteSpace(existing.EffectiveTaskTypeId)
                    ? existing.EffectiveTaskTypeId
                    : existing.DisplayName;
                if (string.IsNullOrWhiteSpace(existing.TaskTypeId) && !string.IsNullOrWhiteSpace(missingTypeKey))
                    existing.TaskTypeId = missingTypeKey;
                if (string.IsNullOrWhiteSpace(existing.Entry) && !string.IsNullOrWhiteSpace(existing.TaskTypeId))
                    existing.Entry = existing.TaskTypeId;
                if (string.IsNullOrWhiteSpace(existing.DisplayName))
                    existing.DisplayName = missingTypeKey;
                existing.InstanceId = AllocateUniqueInstanceId(existing.InstanceId, missingTypeKey);
                existing.IsTemplateMissing = true;
                synced.Add(existing);
                continue;
            }

            existing.TaskTypeId = spec.Entry;
            existing.Entry = spec.Entry;
            if (string.IsNullOrWhiteSpace(existing.DisplayName))
                existing.DisplayName = spec.Name;
            existing.InstanceId = AllocateUniqueInstanceId(existing.InstanceId, spec.Entry);
            existing.IsTemplateMissing = false;

            matchedTypeIds.Add(spec.Entry);
            synced.Add(existing);
        }

        // Append any newly added tasks from interface.json that have no instance yet
        foreach (var spec in doc.Tasks)
        {
            if (!matchedTypeIds.Contains(spec.Entry))
            {
                synced.Add(new TaskEntryConfig
                {
                    InstanceId = AllocateUniqueInstanceId(null, spec.Entry),
                    TaskTypeId = spec.Entry,
                    Entry = spec.Entry,
                    DisplayName = spec.Name,
                    Enabled = spec.DefaultCheck,
                    IsTemplateMissing = false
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

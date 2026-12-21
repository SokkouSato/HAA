using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Haa.Core.Formation;

namespace Haa.Core.Tools.Heartpick;

public sealed class HeartpickCatalog
{
    public const string SidecarRelativePath = "data/tools/heartpick_catalog.json";

    private static readonly int[] DescendingStars = [5, 4, 3, 2, 1];

    public static readonly IReadOnlyDictionary<string, string> DefaultGuilds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["agents"] = "特工",
        ["berserkers"] = "狂战士",
        ["crafters"] = "工匠",
        ["creators"] = "创造者",
        ["entertainers"] = "艺人",
        ["exters"] = "异乡人",
        ["genociders"] = "灭绝者",
        ["gurus"] = "导师",
        ["invaders"] = "侵略者",
        ["missionaries"] = "传教士",
        ["outlaws"] = "法外之徒",
        ["summoners"] = "召唤师",
        ["wisemen"] = "贤者",
        ["tycoons"] = "大亨",
        ["wanderers"] = "流浪者",
        ["warmongers"] = "好战者",
        ["beast_tamers"] = "驯兽师",
        ["game_masters"] = "游戏管理员",
        ["rule_makers"] = "规则制定者",
        ["independent"] = "独立行动",
        ["no_guild"] = "无所属"
    };

    public static readonly IReadOnlyDictionary<string, string> DefaultSchools = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["shinjuku"] = "新宿",
        ["umamichi"] = "马道",
        ["bukuro"] = "池袋",
        ["roppongi"] = "六本木",
        ["toto"] = "东都",
        ["daikanyama"] = "代官山",
        ["ueno"] = "上野",
        ["yoyogi"] = "代代木",
        ["toyosu"] = "丰洲海洋",
        ["akihabara"] = "秋叶原",
        ["nakano"] = "中野演艺",
        ["santa"] = "东京圣诞",
        ["fujimi"] = "富士见",
        ["kiou"] = "警察学校",
        ["kamata"] = "蒲田工业",
        ["kabukicho"] = "歌舞伎町",
        ["ojimachi"] = "王子町",
        ["penitentia"] = "Penitentia",
        ["fire"] = "东京消防防灾大学",
        ["kudan"] = "九段武术",
        ["suidocho"] = "水道町商科",
        ["setagaya"] = "世田谷农林",
        ["ameyoko"] = "阿美横时装",
        ["nippori"] = "日暮里网络",
        ["satellite"] = "卫星学校",
        ["chuo"] = "中央公立",
        ["itabashi"] = "板桥医学",
        ["no_school"] = "未知"
    };

    public static readonly IReadOnlyDictionary<string, string> DefaultElements = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["fire"] = "火",
        ["water"] = "水",
        ["wood"] = "木",
        ["light"] = "天",
        ["dark"] = "冥",
        ["evil"] = "魔",
        ["hero"] = "英雄",
        ["world"] = "世界",
        ["all"] = "全",
        ["zero"] = "零",
        ["infinity"] = "无限",
        ["god"] = "神"
    };

    public static readonly IReadOnlyDictionary<string, string> DefaultWeapons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["slash"] = "斩击",
        ["thrust"] = "突击",
        ["knock"] = "打击",
        ["shoot"] = "射击",
        ["magic"] = "魔法",
        ["snipe"] = "狙击",
        ["longslash"] = "横一文字",
        ["none"] = "无"
    };

    private readonly Dictionary<string, HeartpickCharacterEntry> _byStableId;
    private readonly Dictionary<int, HeartpickCharacterEntry> _byLegacyV1Index;

    public int SchemaVersion { get; }
    public string CatalogRevision { get; }
    public int LegacyV1CatalogSize { get; }
    public bool IsDegraded { get; }
    public string? LoadWarning { get; }
    public IReadOnlyDictionary<string, string> Guilds { get; }
    public IReadOnlyDictionary<string, string> Schools { get; }
    public IReadOnlyDictionary<string, string> Elements { get; }
    public IReadOnlyDictionary<string, string> Weapons { get; }
    public IReadOnlyList<HeartpickCharacterEntry> Entries { get; }
    public IReadOnlyList<HeartpickCharacterEntry> NamedEntries { get; }
    public IReadOnlyDictionary<string, HeartpickCharacterEntry> ByStableId => _byStableId;
    public IReadOnlyDictionary<int, HeartpickCharacterEntry> ByLegacyV1Index => _byLegacyV1Index;

    private HeartpickCatalog(
        int schemaVersion,
        string catalogRevision,
        int legacyV1CatalogSize,
        bool isDegraded,
        string? loadWarning,
        IReadOnlyDictionary<string, string> guilds,
        IReadOnlyDictionary<string, string> schools,
        List<HeartpickCharacterEntry> entries)
    {
        SchemaVersion = schemaVersion;
        CatalogRevision = catalogRevision;
        LegacyV1CatalogSize = legacyV1CatalogSize;
        IsDegraded = isDegraded;
        LoadWarning = loadWarning;
        Guilds = guilds;
        Schools = schools;
        Elements = DefaultElements;
        Weapons = DefaultWeapons;
        Entries = entries;
        NamedEntries = entries.Where(static e => e.Named).ToList();

        _byStableId = new Dictionary<string, HeartpickCharacterEntry>(entries.Count, StringComparer.Ordinal);
        _byLegacyV1Index = new Dictionary<int, HeartpickCharacterEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.StableId))
                _byStableId[entry.StableId] = entry;
            if (entry.LegacyV1Index is int legacyIdx && legacyIdx >= 0)
                _byLegacyV1Index[legacyIdx] = entry;
        }
    }

    public bool TryGetByStableId(string stableId, [MaybeNullWhen(false)] out HeartpickCharacterEntry entry)
    {
        if (string.IsNullOrWhiteSpace(stableId))
        {
            entry = null;
            return false;
        }
        return _byStableId.TryGetValue(stableId, out entry);
    }

    public bool TryGetByLegacyV1Index(int legacyV1Index, [MaybeNullWhen(false)] out HeartpickCharacterEntry entry)
        => _byLegacyV1Index.TryGetValue(legacyV1Index, out entry);

    public string GetDisplayName(string stableId)
        => TryGetByStableId(stableId, out var entry) ? entry.DisplayName : stableId;

    public static HeartpickCatalog Load(string assetsDir, FormationCatalog? formationCatalog = null)
    {
        if (string.IsNullOrWhiteSpace(assetsDir))
            return CreateFallbackCatalog(formationCatalog, "Assets directory path was empty.");

        try
        {
            string primary = Path.Combine(assetsDir, "data", "tools", "heartpick_catalog.json");
            if (File.Exists(primary))
                return LoadFromFile(primary, formationCatalog);

            string secondary = Path.Combine(assetsDir, "assets", "data", "tools", "heartpick_catalog.json");
            if (File.Exists(secondary))
                return LoadFromFile(secondary, formationCatalog);

            return CreateFallbackCatalog(formationCatalog, $"Sidecar catalog not found under '{assetsDir}'.");
        }
        catch (Exception ex)
        {
            return CreateFallbackCatalog(formationCatalog, $"Failed to resolve sidecar catalog path: {ex.Message}");
        }
    }

    public static HeartpickCatalog LoadFromFile(string catalogFilePath, FormationCatalog? formationCatalog = null)
    {
        if (string.IsNullOrWhiteSpace(catalogFilePath) || !File.Exists(catalogFilePath))
            return CreateFallbackCatalog(formationCatalog, $"Catalog file does not exist: '{catalogFilePath}'.");

        try
        {
            string json = File.ReadAllText(catalogFilePath);
            return LoadFromJson(json, formationCatalog);
        }
        catch (Exception ex)
        {
            return CreateFallbackCatalog(formationCatalog, $"Failed to read catalog file: {ex.Message}");
        }
    }

    public static HeartpickCatalog LoadFromJson(string json, FormationCatalog? formationCatalog = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return CreateFallbackCatalog(formationCatalog, "Catalog JSON content was empty.");

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return CreateFallbackCatalog(formationCatalog, "Catalog JSON root must be an object.");

            int schemaVersion = root.TryGetProperty("schemaVersion", out var svEl) && svEl.TryGetInt32(out int sv)
                ? sv
                : 0;
            if (schemaVersion != HeartpickFormat.CatalogSchemaVersion)
                return CreateFallbackCatalog(formationCatalog, $"Unsupported catalog schemaVersion '{schemaVersion}'.");

            string revision = root.TryGetProperty("catalogRevision", out var revEl) && revEl.ValueKind == JsonValueKind.String
                ? revEl.GetString() ?? HeartpickFormat.DefaultCatalogRevision
                : HeartpickFormat.DefaultCatalogRevision;

            int legacySize = root.TryGetProperty("legacyV1CatalogSize", out var sizeEl) && sizeEl.TryGetInt32(out int ls)
                ? ls
                : 0;

            var guilds = ParseStringMap(root, "guilds", DefaultGuilds);
            var schools = ParseStringMap(root, "schools", DefaultSchools);

            if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
                return CreateFallbackCatalog(formationCatalog, "Catalog JSON is missing an 'entries' array.");

            var entries = new List<HeartpickCharacterEntry>(Math.Max(16, entriesEl.GetArrayLength()));
            foreach (var item in entriesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string? stableId = GetOptionalString(item, "stableId");
                if (string.IsNullOrWhiteSpace(stableId))
                    continue;

                int? legacyV1Index = null;
                if (item.TryGetProperty("legacyV1Index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out int parsedIdx))
                    legacyV1Index = parsedIdx;

                string group = GetOptionalString(item, "group") ?? "";
                string? haaKey = GetOptionalString(item, "haaKey");
                if (string.IsNullOrWhiteSpace(haaKey))
                    haaKey = null;

                bool named = item.TryGetProperty("named", out var namedEl) && namedEl.ValueKind == JsonValueKind.True;
                bool isBase = item.TryGetProperty("base", out var baseEl) && baseEl.ValueKind == JsonValueKind.True;
                string name = GetOptionalString(item, "name") ?? "";
                string cn = GetOptionalString(item, "cn") ?? "";
                string jp = GetOptionalString(item, "jp") ?? "";
                var aliases = ParseStringList(item, "aliases");
                var entryGuilds = ParseStringList(item, "guilds");
                var entrySchools = ParseStringList(item, "schools");
                var cards = ParseCards(item);

                string iconPath = ResolveIconPath(haaKey, formationCatalog);

                entries.Add(new HeartpickCharacterEntry(
                    StableId: stableId,
                    LegacyV1Index: legacyV1Index,
                    Group: group,
                    HaaKey: haaKey,
                    Named: named,
                    Base: isBase,
                    Name: name,
                    Cn: cn,
                    Jp: jp,
                    Aliases: aliases,
                    Guilds: entryGuilds,
                    Schools: entrySchools,
                    Cards: cards,
                    IconPath: iconPath));
            }

            if (entries.Count == 0)
                return CreateFallbackCatalog(formationCatalog, "Catalog JSON contained zero valid entries.");

            return new HeartpickCatalog(
                schemaVersion,
                revision,
                legacySize,
                isDegraded: false,
                loadWarning: null,
                guilds,
                schools,
                entries);
        }
        catch (Exception ex)
        {
            return CreateFallbackCatalog(formationCatalog, $"Failed to parse catalog JSON: {ex.Message}");
        }
    }

    public static HeartpickCatalog FromEntries(
        IEnumerable<HeartpickCharacterEntry> entries,
        string catalogRevision = HeartpickFormat.DefaultCatalogRevision,
        int legacyV1CatalogSize = HeartpickFormat.LegacyV1CatalogSize,
        IReadOnlyDictionary<string, string>? guilds = null,
        IReadOnlyDictionary<string, string>? schools = null,
        bool isDegraded = false,
        string? loadWarning = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return new HeartpickCatalog(
            HeartpickFormat.CatalogSchemaVersion,
            catalogRevision,
            legacyV1CatalogSize,
            isDegraded,
            loadWarning,
            guilds ?? DefaultGuilds,
            schools ?? DefaultSchools,
            [.. entries]);
    }

    public IReadOnlyList<HeartpickCharacterEntry> Filter(
        HeartpickFilterCriteria? criteria,
        HeartpickHistoryContext? history = null)
    {
        criteria ??= new HeartpickFilterCriteria();
        history ??= HeartpickHistoryContext.Empty;

        string? guild = string.IsNullOrWhiteSpace(criteria.Guild) ? null : criteria.Guild.Trim();
        string? school = string.IsNullOrWhiteSpace(criteria.School) ? null : criteria.School.Trim();
        string? element = string.IsNullOrWhiteSpace(criteria.Element) ? null : criteria.Element.Trim();
        string? weapon = string.IsNullOrWhiteSpace(criteria.Weapon) ? null : criteria.Weapon.Trim();
        string query = string.IsNullOrWhiteSpace(criteria.Query) ? "" : criteria.Query.Trim().ToLowerInvariant();
        var starSet = criteria.Stars is { Count: > 0 } ? new HashSet<int>(criteria.Stars) : null;
        bool hasCardConstraints = starSet is not null || element is not null || weapon is not null;

        var result = new List<HeartpickCharacterEntry>(Entries.Count);
        foreach (var entry in Entries)
        {
            if (guild is not null && !entry.Guilds.Contains(guild, StringComparer.OrdinalIgnoreCase))
                continue;
            if (school is not null && !entry.Schools.Contains(school, StringComparer.OrdinalIgnoreCase))
                continue;
            if (query.Length > 0 && !entry.SearchBlob.Contains(query, StringComparison.Ordinal))
                continue;

            // All card constraints must hold on the same card variant.
            if (hasCardConstraints)
            {
                bool matchedCard = false;
                foreach (var card in entry.Cards)
                {
                    if ((starSet is null || starSet.Contains(card.Rarity))
                        && (element is null || string.Equals(card.Element, element, StringComparison.OrdinalIgnoreCase))
                        && (weapon is null || string.Equals(card.Weapon, weapon, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedCard = true;
                        break;
                    }
                }
                if (!matchedCard)
                    continue;
            }

            if (criteria.History != HeartpickHistoryFilter.Any)
            {
                bool hasRank = history.RanksByStableId.TryGetValue(entry.StableId, out int rank);
                bool historyOk = criteria.History switch
                {
                    HeartpickHistoryFilter.Top5 => hasRank && rank <= 5,
                    HeartpickHistoryFilter.Top10 => hasRank && rank <= 10,
                    HeartpickHistoryFilter.Ranked => hasRank && rank > 0,
                    HeartpickHistoryFilter.Unseen => !history.SeenStableIds.Contains(entry.StableId),
                    _ => true
                };
                if (!historyOk)
                    continue;
            }

            result.Add(entry);
        }

        return result;
    }

    /// <summary>
    /// Builds a balanced quick-test pool (up to maxCount, default 50) combining last-round likes/rankings,
    /// unseen rotation, and round-robin sampling across selected rarity tiers.
    /// </summary>
    public IReadOnlyList<string> BuildQuickPool(
        IReadOnlyCollection<int>? stars,
        int seed,
        HeartpickRoundRecord? lastResult = null,
        IReadOnlyList<HeartpickStandingRow>? lastStandings = null,
        int maxCount = 50)
    {
        if (maxCount <= 0 || Entries.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (lastResult is not null)
        {
            var seenSource = lastResult.Light?.Source ?? lastResult.Pool;
            foreach (var id in seenSource)
                seen.Add(id);
        }

        var priority = new List<string>();
        if (lastResult is not null)
        {
            var liked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in lastResult.Log)
            {
                if (e.Feeling == HeartpickFeeling.Like)
                {
                    foreach (var id in e.Ids)
                        liked.Add(id);
                }
                else if (e.Best is not null)
                {
                    liked.Add(e.Best);
                }
            }

            if (lastResult.Pin is not null)
                priority.Add(lastResult.Pin);
            if (lastResult.Confirmed is not null)
                priority.AddRange(lastResult.Confirmed);
            if (lastResult.Light?.Kept is not null)
                priority.AddRange(lastResult.Light.Kept);

            var rows = lastStandings ?? HeartpickEngine.Standings(lastResult, this);
            foreach (var row in rows)
            {
                if (liked.Contains(row.StableId))
                    priority.Add(row.StableId);
            }
        }
        else
        {
            int take = Math.Min(32, NamedEntries.Count);
            for (int i = 0; i < take; i++)
                priority.Add(NamedEntries[i].StableId);
        }

        var starSet = stars is { Count: > 0 } ? new HashSet<int>(stars) : null;
        var tiers = new List<int?>();
        if (starSet is not null)
        {
            foreach (int star in DescendingStars)
            {
                if (starSet.Contains(star))
                    tiers.Add(star);
            }
        }
        if (tiers.Count == 0)
            tiers.Add(null);

        var namedIds = NamedEntries.Select(static e => e.StableId).ToList();
        var queues = new List<IEnumerator<string>>(tiers.Count);
        int keepCap = (int)Math.Ceiling(40.0 / tiers.Count);

        for (int i = 0; i < tiers.Count; i++)
        {
            int? star = tiers[i];
            List<string> tierPool;
            if (star is null)
            {
                tierPool = namedIds;
            }
            else
            {
                tierPool = [];
                foreach (var entry in Entries)
                {
                    if (entry.Base && entry.Cards.Any(c => c.Rarity == star.Value))
                        tierPool.Add(entry.StableId);
                }
            }

            if (tierPool.Count == 0)
                continue;

            var tierSet = new HashSet<string>(tierPool, StringComparer.Ordinal);
            var rounds = HeartpickEngine.Rounds(tierPool, unchecked(seed + i));
            int firstRoundGroups = (tierPool.Count + 3) / 4;
            var mix = new List<string>(tierPool.Count);
            for (int g = 0; g < firstRoundGroups && g < rounds.Count; g++)
                mix.AddRange(rounds[g]);

            var orderedUnique = new List<string>(tierPool.Count);
            var added = new HashSet<string>(StringComparer.Ordinal);

            int keptCount = 0;
            foreach (var id in priority)
            {
                if (!tierSet.Contains(id))
                    continue;
                if (added.Add(id))
                    orderedUnique.Add(id);
                keptCount++;
                if (keptCount >= keepCap)
                    break;
            }

            foreach (var id in mix)
            {
                if (!seen.Contains(id) && added.Add(id))
                    orderedUnique.Add(id);
            }

            foreach (var id in mix)
            {
                if (added.Add(id))
                    orderedUnique.Add(id);
            }

            queues.Add(orderedUnique.GetEnumerator());
        }

        var selected = new List<string>(Math.Min(maxCount, Entries.Count));
        var selectedSet = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            while (selected.Count < maxCount)
            {
                int before = selected.Count;
                foreach (var enumerator in queues)
                {
                    while (enumerator.MoveNext())
                    {
                        string candidate = enumerator.Current;
                        if (selectedSet.Add(candidate))
                        {
                            selected.Add(candidate);
                            break;
                        }
                    }
                    if (selected.Count == maxCount)
                        break;
                }
                if (selected.Count == before)
                    break;
            }
        }
        finally
        {
            foreach (var enumerator in queues)
                enumerator.Dispose();
        }

        return selected;
    }

    private static HeartpickCatalog CreateFallbackCatalog(FormationCatalog? formationCatalog, string warning)
    {
        var entries = new List<HeartpickCharacterEntry>();
        if (formationCatalog is not null)
        {
            var highStarGroups = new Dictionary<string, List<CharacterCardEntry>>(StringComparer.OrdinalIgnoreCase);
            var lowStarCards = new List<CharacterCardEntry>();

            foreach (var card in formationCatalog.Characters)
            {
                if (card.IsLowStar)
                {
                    lowStarCards.Add(card);
                }
                else
                {
                    if (!highStarGroups.TryGetValue(card.Key, out var list))
                    {
                        list = [];
                        highStarGroups[card.Key] = list;
                    }
                    list.Add(card);
                }
            }

            foreach (var (key, variants) in highStarGroups.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var primary = variants[0];
                var stableId = key.ToLowerInvariant();
                bool isNamed = !string.Equals(stableId, "player", StringComparison.OrdinalIgnoreCase);
                entries.Add(new HeartpickCharacterEntry(
                    StableId: stableId,
                    LegacyV1Index: null,
                    Group: isNamed ? "named" : "other_cards",
                    HaaKey: stableId,
                    Named: isNamed,
                    Base: isNamed,
                    Name: primary.DisplayNameEn,
                    Cn: primary.DisplayNameZh,
                    Jp: primary.DisplayNameJp,
                    Aliases: primary.Aliases,
                    Guilds: [],
                    Schools: [],
                    Cards: [.. variants.Select(static v => new HeartpickCardVariant(v.Rarity, v.Element, v.Weapon))],
                    IconPath: primary.IconPath));
            }

            foreach (var low in lowStarCards.OrderBy(static c => c.UniqueId, StringComparer.OrdinalIgnoreCase))
            {
                var stableId = low.UniqueId.ToLowerInvariant();
                entries.Add(new HeartpickCharacterEntry(
                    StableId: stableId,
                    LegacyV1Index: null,
                    Group: "other_cards",
                    HaaKey: stableId,
                    Named: false,
                    Base: true,
                    Name: low.DisplayNameEn,
                    Cn: low.DisplayTitle,
                    Jp: low.DisplayNameJp,
                    Aliases: low.Aliases,
                    Guilds: [],
                    Schools: [],
                    Cards: [new HeartpickCardVariant(low.Rarity, low.Element, low.Weapon)],
                    IconPath: low.IconPath));
            }
        }

        return new HeartpickCatalog(
            HeartpickFormat.CatalogSchemaVersion,
            catalogRevision: "fallback-formation",
            legacyV1CatalogSize: 0,
            isDegraded: true,
            loadWarning: warning,
            DefaultGuilds,
            DefaultSchools,
            entries);
    }

    private static string ResolveIconPath(string? haaKey, FormationCatalog? formationCatalog)
    {
        if (string.IsNullOrWhiteSpace(haaKey) || formationCatalog is null)
            return "";

        int colonIdx = haaKey.IndexOf(':');
        if (colonIdx > 0 && colonIdx < haaKey.Length - 1)
        {
            string key = haaKey[..colonIdx];
            string elem = haaKey[(colonIdx + 1)..];
            return formationCatalog.FindCharacter(key, lowStarElement: elem)?.IconPath ?? "";
        }

        return formationCatalog.FindCharacter(haaKey)?.IconPath ?? "";
    }

    private static Dictionary<string, string> ParseStringMap(
        JsonElement root,
        string propertyName,
        IReadOnlyDictionary<string, string> defaults)
    {
        if (!root.TryGetProperty(propertyName, out var obj) || obj.ValueKind != JsonValueKind.Object)
            return new Dictionary<string, string>(defaults, StringComparer.Ordinal);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
                map[prop.Name] = prop.Value.GetString() ?? prop.Name;
        }
        return map.Count > 0 ? map : new Dictionary<string, string>(defaults, StringComparer.Ordinal);
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
            return null;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    private static List<string> ParseStringList(JsonElement obj, string propertyName)
    {
        var list = new List<string>();
        if (!obj.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            }
        }
        return list;
    }

    private static List<HeartpickCardVariant> ParseCards(JsonElement obj)
    {
        var cards = new List<HeartpickCardVariant>();
        if (!obj.TryGetProperty("cards", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return cards;

        foreach (var cardEl in arr.EnumerateArray())
        {
            if (cardEl.ValueKind == JsonValueKind.Object)
            {
                int rarity = cardEl.TryGetProperty("rarity", out var rEl) && rEl.TryGetInt32(out int rv) ? rv : 0;
                string element = GetOptionalString(cardEl, "element") ?? "";
                string weapon = GetOptionalString(cardEl, "weapon") ?? "";
                cards.Add(new HeartpickCardVariant(rarity, element, weapon));
            }
            else if (cardEl.ValueKind == JsonValueKind.Array && cardEl.GetArrayLength() >= 3)
            {
                int rarity = cardEl[0].TryGetInt32(out int rv) ? rv : 0;
                string element = cardEl[1].ValueKind == JsonValueKind.String ? cardEl[1].GetString() ?? "" : "";
                string weapon = cardEl[2].ValueKind == JsonValueKind.String ? cardEl[2].GetString() ?? "" : "";
                cards.Add(new HeartpickCardVariant(rarity, element, weapon));
            }
        }
        return cards;
    }
}

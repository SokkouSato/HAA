using System.Diagnostics;
using System.Text.Json;

namespace Haa.Core.Formation;

public sealed record FormationCatalogLoadStats(
    bool UsedIconIndex,
    int IndexHits,
    int FallbackScans,
    double ElapsedMs);

public sealed record CharacterCardEntry(
    string Key,
    int VariantId,
    string LowStarElement,
    bool IsLowStar,
    int Rarity,
    string Element,
    string Weapon,
    string DisplayNameZh,
    string DisplayNameJp,
    string DisplayNameEn,
    IReadOnlyList<string> Aliases,
    string IconPath)
{
    public string UniqueId => IsLowStar ? $"{Key}:{LowStarElement}" : $"{Key}:{VariantId:D2}";

    public string DisplayTitle => IsLowStar
        ? $"{DisplayNameZh} ({FormationCatalog.GetElementLabelZh(LowStarElement)})"
        : $"{DisplayNameZh} #{VariantId:D2}";

    public string Subtitle => $"{Rarity}★ / {FormationCatalog.GetElementLabelZh(Element)} / {FormationCatalog.GetWeaponLabelZh(Weapon)}";

    private string? _searchBlob;
    public string SearchBlob => _searchBlob ??=
        $"{Key} {DisplayNameZh} {DisplayNameJp} {DisplayNameEn} {string.Join(' ', Aliases)} {Element} {FormationCatalog.GetElementLabelZh(Element)} {Weapon} {FormationCatalog.GetWeaponLabelZh(Weapon)} {Rarity}★".ToLowerInvariant();
}

public sealed record ArCardEntry(
    string Id,
    string DisplayNameJp,
    int Rarity,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> Effects,
    string IconPath)
{
    public string DisplayName => string.IsNullOrWhiteSpace(DisplayNameJp) ? Id : DisplayNameJp;

    public string EffectSummary => Effects.Count == 0
        ? ""
        : string.Join(" / ", Effects.Keys.Select(FormationCatalog.GetArEffectLabelZh));

    public bool HasDropBoost => Effects.Count > 0;

    private string? _searchBlob;
    public string SearchBlob => _searchBlob ??=
        $"{Id} {DisplayNameJp} {string.Join(' ', Tags)} {string.Join(' ', Effects.Keys)} {EffectSummary} {Rarity}★".ToLowerInvariant();
}

public sealed record CommunityEntry(
    string Id,
    string DisplayNameZh,
    string DisplayNameEn,
    string IconPath);

public sealed record ElementDescriptor(
    string Key,
    string LabelZh,
    string IconPath,
    string SupportTabIconPath);

public sealed class FormationCatalog
{
    public const string IconIndexFileName = "catalog_icons.json";
    private const int SupportedIconIndexSchemaVersion = 1;

    private static long _totalLoadCount;
    private static long _totalCardPathScanCount;

    public static long TotalLoadCount => Volatile.Read(ref _totalLoadCount);
    public static long TotalCardPathScanCount => Volatile.Read(ref _totalCardPathScanCount);

    private static readonly (string Key, string Zh)[] OrderedElements =
    [
        ("default", "FREE / 全自由"),
        ("fire", "火"),
        ("water", "水"),
        ("wood", "木"),
        ("light", "天"),
        ("dark", "冥"),
        ("evil", "魔"),
        ("hero", "英雄"),
        ("world", "世界"),
        ("all", "全"),
        ("zero", "零"),
        ("infinity", "无限"),
        ("god", "神"),
    ];

    private static readonly Dictionary<string, string> ElementZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["default"] = "FREE",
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
        ["god"] = "神",
        ["none"] = "无",
    };

    private static readonly Dictionary<string, string> WeaponZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["slash"] = "斩击",
        ["thrust"] = "突击",
        ["knock"] = "打击",
        ["shoot"] = "射击",
        ["magic"] = "魔法",
        ["snipe"] = "狙击",
        ["longslash"] = "横一文字",
        ["none"] = "无",
        ["all"] = "全域",
    };

    private static readonly Dictionary<string, string> DefaultArEffectZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["any_drop"] = "任意掉落/收益提升",
        ["coin"] = "金币掉落提升",
        ["flower"] = "花朵掉落提升",
        ["seed"] = "种子掉落提升",
        ["ar"] = "AR代币掉落提升",
        ["point"] = "战友点数提升",
        ["character_exp"] = "角色经验提升",
        ["user_exp"] = "玩家经验提升",
        ["community_change"] = "工会装饰掉落提升",
        ["community_update"] = "工会强化素材提升",
    };

    private static readonly Dictionary<string, string> DefaultCommunityZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["agents"] = "特工",
        ["beasttamers"] = "驯兽师",
        ["berserkers"] = "狂战士",
        ["crafters"] = "工匠",
        ["creators"] = "创造者",
        ["entertainers"] = "艺人",
        ["exters"] = "异乡人",
        ["gamemasters"] = "游戏管理员",
        ["genociders"] = "灭绝者",
        ["gurus"] = "导师",
        ["invaders"] = "侵略者",
        ["missionaries"] = "传教士",
        ["outlaws"] = "法外之徒",
        ["rulemakers"] = "规则制定者",
        ["summoners"] = "召唤师",
        ["thewisemen"] = "贤者",
        ["tycoons"] = "大亨",
        ["wanderers"] = "流浪者",
        ["warmongers"] = "好战者",
    };

    private readonly Dictionary<string, CharacterCardEntry> _charByUniqueId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CharacterCardEntry>> _charsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ArCardEntry> _arById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CommunityEntry> _communityById = new(StringComparer.OrdinalIgnoreCase);

    public string AppRoot { get; }
    public string ImageRoot { get; }
    public string IndexRoot { get; }

    public IReadOnlyList<CharacterCardEntry> Characters { get; }
    public IReadOnlyList<ArCardEntry> ArCards { get; }
    public IReadOnlyList<CommunityEntry> Communities { get; }
    public IReadOnlyList<ElementDescriptor> SupportElements { get; }
    public IReadOnlyDictionary<string, string> ArEffectLabels { get; }
    public FormationCatalogLoadStats LoadStats { get; }

    private FormationCatalog(
        string appRoot,
        string imageRoot,
        string indexRoot,
        List<CharacterCardEntry> characters,
        List<ArCardEntry> arCards,
        List<CommunityEntry> communities,
        List<ElementDescriptor> supportElements,
        Dictionary<string, string> arEffectLabels,
        FormationCatalogLoadStats loadStats)
    {
        AppRoot = appRoot;
        ImageRoot = imageRoot;
        IndexRoot = indexRoot;
        Characters = characters;
        ArCards = arCards;
        Communities = communities;
        SupportElements = supportElements;
        ArEffectLabels = arEffectLabels;
        LoadStats = loadStats;

        foreach (var c in characters)
        {
            _charByUniqueId[c.UniqueId] = c;
            if (!_charsByKey.TryGetValue(c.Key, out var list))
            {
                list = [];
                _charsByKey[c.Key] = list;
            }
            list.Add(c);
        }

        foreach (var ar in arCards)
            _arById[ar.Id] = ar;

        foreach (var comm in communities)
            _communityById[comm.Id] = comm;
    }

    public static string GetElementLabelZh(string? element)
        => string.IsNullOrWhiteSpace(element) ? "未知" : ElementZhMap.GetValueOrDefault(element.Trim(), element.Trim());

    public static string GetWeaponLabelZh(string? weapon)
        => string.IsNullOrWhiteSpace(weapon) ? "未知" : WeaponZhMap.GetValueOrDefault(weapon.Trim(), weapon.Trim());

    public static string GetArEffectLabelZh(string? effectKey)
        => string.IsNullOrWhiteSpace(effectKey) ? "" : DefaultArEffectZhMap.GetValueOrDefault(effectKey.Trim(), effectKey.Trim());

    public CharacterCardEntry? FindCharacter(string? key, int variantId = 0, string? lowStarElement = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        var normKey = key.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(lowStarElement))
        {
            var uid = $"{normKey}:{lowStarElement.Trim().ToLowerInvariant()}";
            if (_charByUniqueId.TryGetValue(uid, out var low))
                return low;
        }
        if (variantId > 0)
        {
            var uid = $"{normKey}:{variantId:D2}";
            if (_charByUniqueId.TryGetValue(uid, out var exact))
                return exact;
        }
        if (_charsByKey.TryGetValue(normKey, out var list) && list.Count > 0)
            return list[0];
        return null;
    }

    public IReadOnlyList<CharacterCardEntry> FindCharacterVariants(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return [];
        return _charsByKey.TryGetValue(key.Trim().ToLowerInvariant(), out var list) ? list : [];
    }

    public ArCardEntry? FindAr(string? arId)
    {
        if (string.IsNullOrWhiteSpace(arId))
            return null;
        var key = StripSupportedIconExtension(arId.Trim());
        return _arById.GetValueOrDefault(key);
    }

    public CommunityEntry? FindCommunity(string? communityId)
        => string.IsNullOrWhiteSpace(communityId) ? null : _communityById.GetValueOrDefault(communityId.Trim());

    public static FormationCatalog Load(string appRoot) => Load(appRoot, useIconIndex: true);

    public static FormationCatalog Load(string appRoot, bool useIconIndex)
    {
        Interlocked.Increment(ref _totalLoadCount);
        var sw = Stopwatch.StartNew();

        var fullRoot = Path.GetFullPath(appRoot);
        var imageRoot = PickExistingDir(
            Path.Combine(fullRoot, "assets", "resource", "base", "image"),
            Path.Combine(fullRoot, "resource", "base", "image"),
            Path.Combine(fullRoot, "assets", "resource", "image"));
        var indexRoot = PickIndexDir(
            Path.Combine(fullRoot, "assets", "index"),
            Path.Combine(fullRoot, "resource", "index"),
            Path.Combine(fullRoot, "assets", "resource", "index"));

        var iconIndex = useIconIndex
            ? TryLoadIconIndex(Path.Combine(indexRoot, IconIndexFileName))
            : null;
        int indexHits = 0;
        int fallbackScans = 0;

        var (nameMap, communityNameMap, effectLabels) = LoadNamesFile(Path.Combine(indexRoot, "character_names.json"));

        var characters = new List<CharacterCardEntry>(1100);
        LoadHighStarCharacters(Path.Combine(indexRoot, "characters.json"), imageRoot, nameMap, iconIndex, characters, ref indexHits, ref fallbackScans);
        LoadLowStarCharacters(Path.Combine(indexRoot, "characters_lowstar.json"), imageRoot, nameMap, iconIndex, characters, ref indexHits, ref fallbackScans);

        // Fallback if characters.json was absent: scan character folders
        if (characters.Count == 0)
            ScanCharactersFromDisk(imageRoot, nameMap, characters, ref fallbackScans);

        characters.Sort((a, b) =>
        {
            var cmp = string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
            if (a.IsLowStar != b.IsLowStar) return a.IsLowStar ? 1 : -1;
            if (!a.IsLowStar) return a.VariantId.CompareTo(b.VariantId);
            return string.Compare(a.LowStarElement, b.LowStarElement, StringComparison.OrdinalIgnoreCase);
        });

        var arCards = new List<ArCardEntry>(320);
        LoadArCards(Path.Combine(indexRoot, "ar.json"), imageRoot, iconIndex, arCards, ref indexHits, ref fallbackScans);
        if (arCards.Count == 0)
            ScanArCardsFromDisk(imageRoot, arCards, ref fallbackScans);
        arCards.Sort((a, b) =>
        {
            var boostCmp = b.HasDropBoost.CompareTo(a.HasDropBoost);
            if (boostCmp != 0) return boostCmp;
            var rarCmp = b.Rarity.CompareTo(a.Rarity);
            if (rarCmp != 0) return rarCmp;
            return string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        });

        var communities = LoadCommunities(Path.Combine(indexRoot, "ui.json"), imageRoot, communityNameMap, iconIndex, ref indexHits, ref fallbackScans);
        var supportElements = BuildSupportElements(imageRoot, iconIndex, ref indexHits, ref fallbackScans);

        sw.Stop();
        var stats = new FormationCatalogLoadStats(
            UsedIconIndex: iconIndex is not null,
            IndexHits: indexHits,
            FallbackScans: fallbackScans,
            ElapsedMs: sw.Elapsed.TotalMilliseconds);

        return new FormationCatalog(fullRoot, imageRoot, indexRoot, characters, arCards, communities, supportElements, effectLabels, stats);
    }

    private sealed class CatalogIconIndex
    {
        public Dictionary<string, string>? Characters { get; init; }
        public Dictionary<string, string>? ArCards { get; init; }
        public Dictionary<string, string>? Communities { get; init; }
        public Dictionary<string, (string Element, string Support)>? SupportElements { get; init; }
    }

    private static CatalogIconIndex? TryLoadIconIndex(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            using var fs = File.OpenRead(path);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("schema_version", out var verEl) &&
                (!verEl.TryGetInt32(out var ver) || ver != SupportedIconIndexSchemaVersion))
            {
                return null;
            }

            Dictionary<string, string>? chars = null;
            if (root.TryGetProperty("characters", out var charsEl) && charsEl.ValueKind == JsonValueKind.Object)
            {
                chars = new Dictionary<string, string>(1100, StringComparer.OrdinalIgnoreCase);
                foreach (var prop in charsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        chars[prop.Name] = prop.Value.GetString() ?? "";
                }
            }

            Dictionary<string, string>? ar = null;
            if (root.TryGetProperty("ar", out var arEl) && arEl.ValueKind == JsonValueKind.Object)
            {
                ar = new Dictionary<string, string>(320, StringComparer.OrdinalIgnoreCase);
                foreach (var prop in arEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        ar[prop.Name] = prop.Value.GetString() ?? "";
                }
            }

            Dictionary<string, string>? comms = null;
            if (root.TryGetProperty("communities", out var commsEl) && commsEl.ValueKind == JsonValueKind.Object)
            {
                comms = new Dictionary<string, string>(32, StringComparer.OrdinalIgnoreCase);
                foreach (var prop in commsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        comms[prop.Name] = prop.Value.GetString() ?? "";
                }
            }

            Dictionary<string, (string Element, string Support)>? support = null;
            if (root.TryGetProperty("support_elements", out var supEl) && supEl.ValueKind == JsonValueKind.Object)
            {
                support = new Dictionary<string, (string Element, string Support)>(16, StringComparer.OrdinalIgnoreCase);
                foreach (var prop in supEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!prop.Value.TryGetProperty("element", out var eEl) || eEl.ValueKind != JsonValueKind.String)
                        continue;
                    if (!prop.Value.TryGetProperty("support", out var sEl) || sEl.ValueKind != JsonValueKind.String)
                        continue;
                    support[prop.Name] = (eEl.GetString() ?? "", sEl.GetString() ?? "");
                }
            }

            if (chars is null && ar is null && comms is null && support is null)
                return null;

            return new CatalogIconIndex
            {
                Characters = chars,
                ArCards = ar,
                Communities = comms,
                SupportElements = support,
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool TryResolveIndexedIconPath(string imageRoot, string? relPath, out string fullPath)
    {
        fullPath = "";
        if (relPath is null)
            return false;
        if (relPath.Length == 0)
            return true;

        if (relPath.IndexOf('\\') >= 0 ||
            relPath.IndexOf(':') >= 0 ||
            relPath[0] == '/' ||
            Path.IsPathRooted(relPath))
        {
            return false;
        }

        int start = 0;
        while (start <= relPath.Length)
        {
            int slash = relPath.IndexOf('/', start);
            int len = (slash < 0 ? relPath.Length : slash) - start;
            if (len == 0 ||
                (len == 1 && relPath[start] == '.') ||
                (len == 2 && relPath[start] == '.' && relPath[start + 1] == '.'))
            {
                return false;
            }
            if (slash < 0)
                break;
            start = slash + 1;
        }

        fullPath = Path.Combine(
            imageRoot,
            Path.DirectorySeparatorChar == '/' ? relPath : relPath.Replace('/', Path.DirectorySeparatorChar));
        return true;
    }

    private static string PickExistingDir(params string[] candidates)
    {
        foreach (var c in candidates)
            if (Directory.Exists(c))
                return c;
        return candidates[0];
    }

    private static string PickIndexDir(params string[] candidates)
    {
        foreach (var c in candidates)
        {
            if (Directory.Exists(c) &&
                (File.Exists(Path.Combine(c, "characters.json")) || File.Exists(Path.Combine(c, "ar.json"))))
                return c;
        }
        return PickExistingDir(candidates);
    }

    private sealed record NameEntry(string Zh, string Jp, string En, List<string> Aliases);

    private static (Dictionary<string, NameEntry>, Dictionary<string, (string Zh, string En)>, Dictionary<string, string>) LoadNamesFile(string path)
    {
        var chars = new Dictionary<string, NameEntry>(StringComparer.OrdinalIgnoreCase);
        var comms = new Dictionary<string, (string Zh, string En)>(StringComparer.OrdinalIgnoreCase);
        var effects = new Dictionary<string, string>(DefaultArEffectZhMap, StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(path))
            return (chars, comms, effects);

        try
        {
            using var fs = File.OpenRead(path);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (root.TryGetProperty("characters", out var chObj) && chObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in chObj.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var zh = prop.Value.TryGetProperty("zh", out var z) ? z.GetString() ?? "" : "";
                    var jp = prop.Value.TryGetProperty("jp", out var j) ? j.GetString() ?? "" : "";
                    var en = prop.Value.TryGetProperty("en", out var e) ? e.GetString() ?? "" : "";
                    var aliases = new List<string>();
                    if (prop.Value.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in al.EnumerateArray())
                        {
                            var s = a.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) aliases.Add(s);
                        }
                    }
                    chars[prop.Name] = new NameEntry(zh, jp, en, aliases);
                }
            }
            if (root.TryGetProperty("communities", out var cmObj) && cmObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in cmObj.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var zh = prop.Value.TryGetProperty("zh", out var z) ? z.GetString() ?? prop.Name : prop.Name;
                    var en = prop.Value.TryGetProperty("en", out var e) ? e.GetString() ?? prop.Name : prop.Name;
                    comms[prop.Name] = (zh, en);
                }
            }
            if (root.TryGetProperty("ar_effects", out var efObj) && efObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in efObj.EnumerateObject())
                {
                    var label = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(label))
                        effects[prop.Name] = label;
                }
            }
        }
        catch
        {
            // Ignore malformed optional localization dictionary
        }

        return (chars, comms, effects);
    }

    private static string TitleCaseKey(string key)
        => string.IsNullOrEmpty(key) ? "" : char.ToUpperInvariant(key[0]) + key[1..];

    private static bool IsSupportedIconExtension(string path)
        => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);

    private static string StripSupportedIconExtension(string name)
        => IsSupportedIconExtension(name) ? name[..^4] : name;

    private static string ResolveImageFileWithFallback(string imageRoot, string normalizedRelPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedRelPath))
            return "";

        var fullPath = Path.Combine(imageRoot, normalizedRelPath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(fullPath))
            return fullPath;

        if (normalizedRelPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            var jpg = Path.ChangeExtension(fullPath, ".jpg");
            if (File.Exists(jpg))
                return jpg;
        }
        else if (normalizedRelPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            var png = Path.ChangeExtension(fullPath, ".png");
            if (File.Exists(png))
                return png;
        }
        else
        {
            var png = fullPath + ".png";
            if (File.Exists(png))
                return png;
            var jpg = fullPath + ".jpg";
            if (File.Exists(jpg))
                return jpg;
        }

        return "";
    }

    private static string ResolveCharacterIcon(string imageRoot, string? relDir)
    {
        if (string.IsNullOrWhiteSpace(relDir))
            return "";
        var normalized = NormalizeRelImagePath(relDir);
        var fullDir = Path.Combine(imageRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(fullDir))
            return fullDir;
        if (IsSupportedIconExtension(normalized))
            return ResolveImageFileWithFallback(imageRoot, normalized);
        if (!Directory.Exists(fullDir))
            return "";

        var defDir = Path.Combine(fullDir, "default");
        if (Directory.Exists(defDir))
        {
            var first = Directory.EnumerateFiles(defDir)
                .Where(IsSupportedIconExtension)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(first))
                return first;
        }

        return Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories)
            .Where(IsSupportedIconExtension)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() ?? "";
    }

    private static string NormalizeRelImagePath(string raw)
    {
        var s = raw.Replace('\\', '/').TrimStart('.', '/');
        string[] prefixes =
        [
            "assets/resource/base/image/",
            "assets/resource/image/",
            "resource/base/image/",
            "resource/image/",
        ];
        foreach (var p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                return s[p.Length..];
        }
        return s;
    }

    private static void LoadHighStarCharacters(
        string jsonPath,
        string imageRoot,
        Dictionary<string, NameEntry> names,
        CatalogIconIndex? iconIndex,
        List<CharacterCardEntry> target,
        ref int indexHits,
        ref int fallbackScans)
    {
        if (!File.Exists(jsonPath))
            return;

        try
        {
            using var fs = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var charIcons = iconIndex?.Characters;
            foreach (var charProp in doc.RootElement.EnumerateObject())
            {
                if (charProp.Value.ValueKind != JsonValueKind.Object) continue;
                var key = charProp.Name;
                names.TryGetValue(key, out var ne);
                var en = string.IsNullOrWhiteSpace(ne?.En) ? TitleCaseKey(key) : ne!.En;
                var zh = string.IsNullOrWhiteSpace(ne?.Zh) ? en : ne!.Zh;
                var jp = ne?.Jp ?? "";
                IReadOnlyList<string> aliases = ne?.Aliases ?? [];

                foreach (var varProp in charProp.Value.EnumerateObject())
                {
                    if (varProp.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!int.TryParse(varProp.Name, out var vid) || vid <= 0) continue;

                    var v = varProp.Value;
                    var rarity = v.TryGetProperty("rarity", out var r) && r.TryGetInt32(out var rv) ? rv : 3;
                    var element = v.TryGetProperty("element", out var e) ? e.GetString() ?? "" : "";
                    var weapon = v.TryGetProperty("weapon", out var w) ? w.GetString() ?? "" : "";
                    var uniqueId = $"{key}:{vid:D2}";
                    string icon;
                    if (charIcons is not null &&
                        charIcons.TryGetValue(uniqueId, out var indexedRel) &&
                        TryResolveIndexedIconPath(imageRoot, indexedRel, out var indexedIcon))
                    {
                        icon = indexedIcon;
                        indexHits++;
                    }
                    else
                    {
                        var relPath = v.TryGetProperty("path", out var p) ? p.GetString() ?? $"character/{key}/{vid:D2}" : $"character/{key}/{vid:D2}";
                        icon = ResolveCharacterIcon(imageRoot, relPath);
                        fallbackScans++;
                        Interlocked.Increment(ref _totalCardPathScanCount);
                    }

                    target.Add(new CharacterCardEntry(
                        Key: key,
                        VariantId: vid,
                        LowStarElement: "",
                        IsLowStar: false,
                        Rarity: rarity,
                        Element: element,
                        Weapon: weapon,
                        DisplayNameZh: zh,
                        DisplayNameJp: jp,
                        DisplayNameEn: en,
                        Aliases: aliases,
                        IconPath: icon));
                }
            }
        }
        catch
        {
            // Fallback handled by caller
        }
    }

    private static void LoadLowStarCharacters(
        string jsonPath,
        string imageRoot,
        Dictionary<string, NameEntry> names,
        CatalogIconIndex? iconIndex,
        List<CharacterCardEntry> target,
        ref int indexHits,
        ref int fallbackScans)
    {
        if (!File.Exists(jsonPath))
            return;

        try
        {
            using var fs = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var charIcons = iconIndex?.Characters;
            foreach (var charProp in doc.RootElement.EnumerateObject())
            {
                if (charProp.Value.ValueKind != JsonValueKind.Object) continue;
                var key = charProp.Name;
                names.TryGetValue(key, out var ne);
                var en = string.IsNullOrWhiteSpace(ne?.En) ? TitleCaseKey(key) : ne!.En;
                var zh = string.IsNullOrWhiteSpace(ne?.Zh) ? en : ne!.Zh;
                var jp = ne?.Jp ?? "";
                IReadOnlyList<string> aliases = ne?.Aliases ?? [];

                var baseRarity = charProp.Value.TryGetProperty("rarity", out var r) && r.TryGetInt32(out var rv) ? rv : 1;
                var baseWeapon = charProp.Value.TryGetProperty("weapon", out var w) ? w.GetString() ?? "" : "";

                foreach (var elemProp in charProp.Value.EnumerateObject())
                {
                    if (elemProp.Value.ValueKind != JsonValueKind.Object) continue;
                    var elemKey = elemProp.Name;
                    var v = elemProp.Value;
                    var weapon = string.Equals(baseWeapon, "varies", StringComparison.OrdinalIgnoreCase)
                        ? (v.TryGetProperty("weapon", out var vw) ? vw.GetString() ?? "" : "")
                        : baseWeapon;
                    var uniqueId = $"{key}:{elemKey}";
                    string icon;
                    if (charIcons is not null &&
                        charIcons.TryGetValue(uniqueId, out var indexedRel) &&
                        TryResolveIndexedIconPath(imageRoot, indexedRel, out var indexedIcon))
                    {
                        icon = indexedIcon;
                        indexHits++;
                    }
                    else
                    {
                        var relPath = v.TryGetProperty("path", out var p) ? p.GetString() ?? $"character/{key}/{elemKey}" : $"character/{key}/{elemKey}";
                        icon = ResolveCharacterIcon(imageRoot, relPath);
                        fallbackScans++;
                        Interlocked.Increment(ref _totalCardPathScanCount);
                    }

                    target.Add(new CharacterCardEntry(
                        Key: key,
                        VariantId: 0,
                        LowStarElement: elemKey,
                        IsLowStar: true,
                        Rarity: baseRarity,
                        Element: elemKey,
                        Weapon: weapon,
                        DisplayNameZh: zh,
                        DisplayNameJp: jp,
                        DisplayNameEn: en,
                        Aliases: aliases,
                        IconPath: icon));
                }
            }
        }
        catch
        {
            // Ignore malformed lowstar file
        }
    }

    private static void ScanCharactersFromDisk(
        string imageRoot,
        Dictionary<string, NameEntry> names,
        List<CharacterCardEntry> target,
        ref int fallbackScans)
    {
        var charRoot = Path.Combine(imageRoot, "character");
        if (!Directory.Exists(charRoot)) return;
        foreach (var charDir in Directory.EnumerateDirectories(charRoot))
        {
            var key = Path.GetFileName(charDir);
            names.TryGetValue(key, out var ne);
            var en = string.IsNullOrWhiteSpace(ne?.En) ? TitleCaseKey(key) : ne!.En;
            var zh = string.IsNullOrWhiteSpace(ne?.Zh) ? en : ne!.Zh;
            foreach (var sub in Directory.EnumerateDirectories(charDir))
            {
                var subName = Path.GetFileName(sub);
                var icon = ResolveCharacterIcon(imageRoot, $"character/{key}/{subName}");
                fallbackScans++;
                Interlocked.Increment(ref _totalCardPathScanCount);
                if (int.TryParse(subName, out var vid) && vid > 0)
                {
                    target.Add(new CharacterCardEntry(key, vid, "", false, 4, "", "", zh, ne?.Jp ?? "", en, ne?.Aliases ?? [], icon));
                }
                else
                {
                    target.Add(new CharacterCardEntry(key, 0, subName, true, 2, subName, "", zh, ne?.Jp ?? "", en, ne?.Aliases ?? [], icon));
                }
            }
        }
    }

    private static void LoadArCards(
        string jsonPath,
        string imageRoot,
        CatalogIconIndex? iconIndex,
        List<ArCardEntry> target,
        ref int indexHits,
        ref int fallbackScans)
    {
        if (!File.Exists(jsonPath))
            return;
        try
        {
            using var fs = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var arIcons = iconIndex?.ArCards;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var id = StripSupportedIconExtension(prop.Name);
                var v = prop.Value;
                var jp = v.TryGetProperty("jp_rawname", out var j) ? j.GetString() ?? "" : "";
                var rarity = v.TryGetProperty("rarity", out var r) && r.TryGetInt32(out var rv) ? rv : 3;
                var tags = new List<string>();
                if (v.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ti in t.EnumerateArray())
                    {
                        var ts = ti.GetString();
                        if (!string.IsNullOrWhiteSpace(ts)) tags.Add(ts);
                    }
                }
                var effects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (v.TryGetProperty("effect", out var eff) && eff.ValueKind == JsonValueKind.Object)
                {
                    foreach (var ep in eff.EnumerateObject())
                        effects[ep.Name] = ep.Value.GetString() ?? "self";
                }

                string iconPath;
                if (arIcons is not null &&
                    arIcons.TryGetValue(id, out var indexedRel) &&
                    TryResolveIndexedIconPath(imageRoot, indexedRel, out var indexedIcon))
                {
                    iconPath = indexedIcon;
                    indexHits++;
                }
                else
                {
                    var relPath = v.TryGetProperty("path", out var p) ? p.GetString() ?? $"ar/{id}.png" : $"ar/{id}.png";
                    var norm = NormalizeRelImagePath(relPath);
                    iconPath = ResolveImageFileWithFallback(imageRoot, norm);
                    fallbackScans++;
                    Interlocked.Increment(ref _totalCardPathScanCount);
                }

                target.Add(new ArCardEntry(id, jp, rarity, tags, effects, iconPath));
            }
        }
        catch
        {
            // Fallback handled by caller
        }
    }

    private static void ScanArCardsFromDisk(string imageRoot, List<ArCardEntry> target, ref int fallbackScans)
    {
        var arDir = Path.Combine(imageRoot, "ar");
        if (!Directory.Exists(arDir)) return;
        foreach (var file in Directory.EnumerateFiles(arDir).Where(IsSupportedIconExtension))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            target.Add(new ArCardEntry(id, "", 3, [], new Dictionary<string, string>(), file));
            fallbackScans++;
            Interlocked.Increment(ref _totalCardPathScanCount);
        }
    }

    private static List<CommunityEntry> LoadCommunities(
        string uiJsonPath,
        string imageRoot,
        Dictionary<string, (string Zh, string En)> commNames,
        CatalogIconIndex? iconIndex,
        ref int indexHits,
        ref int fallbackScans)
    {
        var list = new List<CommunityEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commIcons = iconIndex?.Communities;

        if (File.Exists(uiJsonPath))
        {
            try
            {
                using var fs = File.OpenRead(uiJsonPath);
                using var doc = JsonDocument.Parse(fs);
                if (doc.RootElement.TryGetProperty("community", out var cmObj) && cmObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in cmObj.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, "empty", StringComparison.OrdinalIgnoreCase)) continue;
                        string iconPath;
                        if (commIcons is not null &&
                            commIcons.TryGetValue(prop.Name, out var indexedRel) &&
                            TryResolveIndexedIconPath(imageRoot, indexedRel, out var indexedIcon))
                        {
                            iconPath = indexedIcon;
                            indexHits++;
                        }
                        else
                        {
                            var rel = NormalizeRelImagePath(prop.Value.GetString() ?? $"fight/community/community_{prop.Name}.png");
                            iconPath = ResolveImageFileWithFallback(imageRoot, rel);
                            fallbackScans++;
                            Interlocked.Increment(ref _totalCardPathScanCount);
                        }
                        var zh = commNames.TryGetValue(prop.Name, out var cn)
                            ? cn.Zh
                            : DefaultCommunityZhMap.GetValueOrDefault(prop.Name, TitleCaseKey(prop.Name));
                        var en = commNames.TryGetValue(prop.Name, out var cn2) ? cn2.En : TitleCaseKey(prop.Name);
                        list.Add(new CommunityEntry(prop.Name, zh, en, iconPath));
                        seen.Add(prop.Name);
                    }
                }
            }
            catch { }
        }

        if (commIcons is not null)
        {
            foreach (var kv in commIcons)
            {
                var id = kv.Key;
                if (string.Equals(id, "empty", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                    continue;
                if (!TryResolveIndexedIconPath(imageRoot, kv.Value, out var iconPath) || string.IsNullOrEmpty(iconPath))
                    continue;
                indexHits++;
                var zh = commNames.TryGetValue(id, out var cn)
                    ? cn.Zh
                    : DefaultCommunityZhMap.GetValueOrDefault(id, TitleCaseKey(id));
                var en = commNames.TryGetValue(id, out var cn2) ? cn2.En : TitleCaseKey(id);
                list.Add(new CommunityEntry(id, zh, en, iconPath));
            }
        }
        else
        {
            var commDir = Path.Combine(imageRoot, "fight", "community");
            if (Directory.Exists(commDir))
            {
                fallbackScans++;
                Interlocked.Increment(ref _totalCardPathScanCount);
                foreach (var f in Directory.EnumerateFiles(commDir, "community_*").Where(IsSupportedIconExtension))
                {
                    var id = Path.GetFileNameWithoutExtension(f)["community_".Length..];
                    if (string.Equals(id, "empty", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                        continue;
                    var zh = commNames.TryGetValue(id, out var cn)
                        ? cn.Zh
                        : DefaultCommunityZhMap.GetValueOrDefault(id, TitleCaseKey(id));
                    var en = commNames.TryGetValue(id, out var cn2) ? cn2.En : TitleCaseKey(id);
                    list.Add(new CommunityEntry(id, zh, en, f));
                }
            }
        }

        list.Sort((a, b) => string.Compare(a.DisplayNameZh, b.DisplayNameZh, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    private static List<ElementDescriptor> BuildSupportElements(
        string imageRoot,
        CatalogIconIndex? iconIndex,
        ref int indexHits,
        ref int fallbackScans)
    {
        var list = new List<ElementDescriptor>();
        var supportIcons = iconIndex?.SupportElements;
        foreach (var (key, zh) in OrderedElements)
        {
            if (key == "god") continue; // Support screen maps god to default/FREE tab
            string elemIcon;
            string tabIcon;
            if (supportIcons is not null &&
                supportIcons.TryGetValue(key, out var pair) &&
                TryResolveIndexedIconPath(imageRoot, pair.Element, out var idxElem) &&
                TryResolveIndexedIconPath(imageRoot, pair.Support, out var idxTab))
            {
                elemIcon = idxElem;
                tabIcon = idxTab;
                indexHits++;
            }
            else
            {
                var elemRel = $"fight/element/element_{(key == "default" ? "god" : key)}.png";
                var tabRel = $"fight/support/support_{key}.png";
                elemIcon = ResolveImageFileWithFallback(imageRoot, elemRel);
                tabIcon = ResolveImageFileWithFallback(imageRoot, tabRel);
                fallbackScans++;
                Interlocked.Increment(ref _totalCardPathScanCount);
            }
            list.Add(new ElementDescriptor(key, zh, elemIcon, tabIcon));
        }
        return list;
    }
}

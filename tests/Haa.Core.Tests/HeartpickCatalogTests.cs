using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Haa.Core.Tests;

public static partial class HeartpickCatalogTests
{
    private const string CatalogRelativePath = "assets/data/tools/heartpick_catalog.json";
    private const string CharactersRelativePath = "assets/index/characters.json";
    private const string LowstarRelativePath = "assets/index/characters_lowstar.json";
    private const string IconsRelativePath = "assets/index/catalog_icons.json";

    public static void Register(TestRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var repoRoot = ResolveRepoRoot();

        runner.Add("HeartpickCatalog.FileExists_AndNoForbiddenTokens", () =>
        {
            var path = CombinePath(repoRoot, CatalogRelativePath);
            Assert.True(File.Exists(path), $"Catalog file not found: {CatalogRelativePath}");

            var bytes = File.ReadAllBytes(path);
            Assert.False(
                bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "Catalog JSON must be UTF-8 without BOM.");

            var rawText = Encoding.UTF8.GetString(bytes);
            var lowerText = rawText.ToLowerInvariant();

            var forbiddenImagePrefix = string.Concat("data", ":", "image");
            var forbiddenEncodingMarker = string.Concat("base", "64");
            var forbiddenSourceDir = string.Concat("codex", "work");

            Assert.False(lowerText.Contains(forbiddenImagePrefix, StringComparison.Ordinal),
                "Catalog must not contain embedded image data URIs.");
            Assert.False(lowerText.Contains(forbiddenEncodingMarker, StringComparison.Ordinal),
                "Catalog must not contain inline binary encoding markers.");
            Assert.False(lowerText.Contains(forbiddenSourceDir, StringComparison.Ordinal),
                "Catalog must not contain external source workspace references.");
            Assert.False(DriveLetterAbsolutePathRegex().IsMatch(rawText),
                "Catalog must not contain Windows drive-letter absolute paths.");
        });

        runner.Add("HeartpickCatalog.SchemaAndIndices_AreCompleteAndConsistent", () =>
        {
            var catalogPath = CombinePath(repoRoot, CatalogRelativePath);
            using var catalogDoc = JsonDocument.Parse(File.ReadAllBytes(catalogPath));
            var root = catalogDoc.RootElement;

            Assert.Equal(JsonValueKind.Object, root.ValueKind);
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("v1-643", root.GetProperty("catalogRevision").GetString());
            Assert.Equal(643, root.GetProperty("legacyV1CatalogSize").GetInt32());

            var guildsObj = root.GetProperty("guilds");
            var schoolsObj = root.GetProperty("schools");
            var guilds = ReadStringSetFromObjectKeys(guildsObj);
            var schools = ReadStringSetFromObjectKeys(schoolsObj);
            Assert.Equal(21, guilds.Count, "Expected 21 guild definitions.");
            Assert.Equal(28, schools.Count, "Expected 28 school definitions.");

            using var charactersDoc = JsonDocument.Parse(File.ReadAllBytes(CombinePath(repoRoot, CharactersRelativePath)));
            using var lowstarDoc = JsonDocument.Parse(File.ReadAllBytes(CombinePath(repoRoot, LowstarRelativePath)));
            using var iconsDoc = JsonDocument.Parse(File.ReadAllBytes(CombinePath(repoRoot, IconsRelativePath)));

            var charactersRoot = charactersDoc.RootElement;
            var lowstarRoot = lowstarDoc.RootElement;
            var iconKeys = ReadStringSetFromObjectKeys(iconsDoc.RootElement.GetProperty("characters"));
            var iconPrefixes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var iconKey in iconKeys)
            {
                var colonIdx = iconKey.IndexOf(':', StringComparison.Ordinal);
                if (colonIdx > 0)
                    iconPrefixes.Add(iconKey[..colonIdx]);
            }

            var entries = root.GetProperty("entries");
            Assert.Equal(JsonValueKind.Array, entries.ValueKind);
            Assert.Equal(643, entries.GetArrayLength(), "Expected exactly 643 catalog entries.");

            var seenStableIds = new HashSet<string>(StringComparer.Ordinal);
            var seenHaaKeys = new HashSet<string>(StringComparer.Ordinal);
            var matchedCount = 0;
            var namedCount = 0;
            var unmappedCount = 0;
            var otherHighCount = 0;
            var otherLowCount = 0;

            JsonElement? entry317 = null;
            JsonElement? entry346 = null;

            for (var expectedIndex = 0; expectedIndex < 643; expectedIndex++)
            {
                var entry = entries[expectedIndex];
                var legacyIndex = entry.GetProperty("legacyV1Index").GetInt32();
                Assert.Equal(expectedIndex, legacyIndex, $"legacyV1Index gap/mismatch at {expectedIndex}.");

                var stableId = entry.GetProperty("stableId").GetString();
                Assert.True(!string.IsNullOrEmpty(stableId), $"stableId missing at {expectedIndex}.");
                Assert.True(seenStableIds.Add(stableId!), $"Duplicate stableId '{stableId}' at {expectedIndex}.");

                var group = entry.GetProperty("group").GetString();
                var named = entry.GetProperty("named").GetBoolean();
                Assert.True(entry.TryGetProperty("base", out var baseProp) &&
                            (baseProp.ValueKind == JsonValueKind.True || baseProp.ValueKind == JsonValueKind.False),
                    $"Invalid 'base' flag at {expectedIndex}.");
                Assert.True(entry.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String,
                    $"Invalid 'name' at {expectedIndex}.");
                Assert.True(entry.TryGetProperty("cn", out var cnProp) && cnProp.ValueKind == JsonValueKind.String,
                    $"Invalid 'cn' at {expectedIndex}.");
                Assert.True(entry.TryGetProperty("jp", out var jpProp) && jpProp.ValueKind == JsonValueKind.String,
                    $"Invalid 'jp' at {expectedIndex}.");
                Assert.True(entry.TryGetProperty("aliases", out var aliasesProp) && aliasesProp.ValueKind == JsonValueKind.Array,
                    $"Invalid 'aliases' at {expectedIndex}.");
                Assert.True(entry.TryGetProperty("cards", out var cardsProp) && cardsProp.ValueKind == JsonValueKind.Array,
                    $"Invalid 'cards' at {expectedIndex}.");

                foreach (var guildEl in entry.GetProperty("guilds").EnumerateArray())
                {
                    var guildId = guildEl.GetString();
                    Assert.True(guildId is not null && guilds.Contains(guildId),
                        $"Unknown guild '{guildId}' at index {expectedIndex}.");
                }

                foreach (var schoolEl in entry.GetProperty("schools").EnumerateArray())
                {
                    var schoolId = schoolEl.GetString();
                    Assert.True(schoolId is not null && schools.Contains(schoolId),
                        $"Unknown school '{schoolId}' at index {expectedIndex}.");
                }

                var haaKeyProp = entry.GetProperty("haaKey");
                if (haaKeyProp.ValueKind == JsonValueKind.Null)
                {
                    unmappedCount++;
                    Assert.False(named, $"Unmapped entry at {expectedIndex} must not be marked named.");
                    Assert.Equal($"legacy_v1:{legacyIndex}", stableId,
                        $"Unmapped entry at {expectedIndex} must use legacy_v1 stableId.");
                }
                else
                {
                    var haaKey = haaKeyProp.GetString();
                    Assert.True(!string.IsNullOrEmpty(haaKey), $"Empty haaKey at {expectedIndex}.");
                    Assert.True(seenHaaKeys.Add(haaKey!), $"Duplicate haaKey '{haaKey}' at {expectedIndex}.");
                    Assert.Equal(haaKey, stableId, $"Matched entry at {expectedIndex} must set stableId == haaKey.");

                    matchedCount++;
                    if (named)
                        namedCount++;

                    var inCharacters = charactersRoot.TryGetProperty(haaKey!, out _);
                    var inLowstar = TryMatchLowstar(lowstarRoot, haaKey!);
                    Assert.True(inCharacters || inLowstar,
                        $"haaKey '{haaKey}' at {expectedIndex} not found in characters.json or characters_lowstar.json.");

                    if (inCharacters)
                    {
                        Assert.True(iconPrefixes.Contains(haaKey!),
                            $"High-rarity haaKey '{haaKey}' missing variant icons in catalog_icons.json.");
                        if (!named && string.Equals(group, "other_cards", StringComparison.Ordinal))
                            otherHighCount++;
                    }
                    else
                    {
                        Assert.True(iconKeys.Contains(haaKey!),
                            $"Low-star haaKey '{haaKey}' missing exact icon key in catalog_icons.json.");
                        otherLowCount++;
                    }
                }

                if (legacyIndex == 317)
                    entry317 = entry;
                else if (legacyIndex == 346)
                    entry346 = entry;
            }

            Assert.Equal(558, matchedCount, "Expected exactly 558 matched entries.");
            Assert.Equal(287, namedCount, "Expected exactly 287 named entries.");
            Assert.Equal(3, otherHighCount, "Expected exactly 3 other_cards high-rarity entries.");
            Assert.Equal(268, otherLowCount, "Expected exactly 268 other_cards low-star entries.");
            Assert.Equal(85, unmappedCount, "Expected exactly 85 unmapped entries.");

            Assert.NotNull(entry317, "Entry 317 not found.");
            Assert.Equal("goblin:fire", entry317!.Value.GetProperty("haaKey").GetString());
            Assert.Equal("goblin:fire", entry317.Value.GetProperty("stableId").GetString());
            Assert.Equal("哥布林（火）", entry317.Value.GetProperty("cn").GetString());

            Assert.NotNull(entry346, "Entry 346 not found.");
            Assert.Equal("mermaid:dark", entry346!.Value.GetProperty("haaKey").GetString());
            Assert.Equal("mermaid:dark", entry346.Value.GetProperty("stableId").GetString());
            Assert.Equal("美人鱼（冥）", entry346.Value.GetProperty("cn").GetString());
        });
    }

    private static bool TryMatchLowstar(JsonElement lowstarRoot, string haaKey)
    {
        var colonIdx = haaKey.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx <= 0 || colonIdx >= haaKey.Length - 1)
            return false;

        var stem = haaKey[..colonIdx];
        var element = haaKey[(colonIdx + 1)..];
        return lowstarRoot.TryGetProperty(stem, out var entry) &&
               entry.ValueKind == JsonValueKind.Object &&
               entry.TryGetProperty(element, out _);
    }

    private static HashSet<string> ReadStringSetFromObjectKeys(JsonElement obj)
    {
        Assert.Equal(JsonValueKind.Object, obj.ValueKind);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
            set.Add(prop.Name);
        return set;
    }

    private static string ResolveRepoRoot()
    {
        var candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (Directory.Exists(Path.Combine(candidate, "assets")))
            return candidate;

        var cwd = Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "assets")))
            return cwd;

        return candidate;
    }

    private static string CombinePath(string root, string relativeUnixPath) =>
        Path.Combine(root, relativeUnixPath.Replace('/', Path.DirectorySeparatorChar));

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[/\\]")]
    private static partial Regex DriveLetterAbsolutePathRegex();
}

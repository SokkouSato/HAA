using System.Diagnostics;
using System.Text.Json;
using Haa.Core.Formation;

namespace Haa.Core.Tests;

internal static class FormationTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        runner.Add("Formation.CatalogLoadsRealCharactersAndAr", () => CatalogLoadsRealCharactersAndAr(repoRoot));
        runner.Add("Formation.FormulaEvaluatorValidAndInvalid", FormulaEvaluatorValidAndInvalid);
        runner.Add("Formation.TeamPresetLegacyRoundTripAndSupportSwap", () => TeamPresetLegacyRoundTripAndSupportSwap(repoRoot));
        runner.Add("Formation.ShareCodecEncodeDecodeRoundTrip", ShareCodecEncodeDecodeRoundTrip);
        runner.Add("Formation.FightActionValidatorAcceptsValidAndRejectsInvalid", FightActionValidatorAcceptsValidAndRejectsInvalid);
        runner.Add("Formation.IndentedRuleTreeEvaluatorMatchesPythonSemantics", IndentedRuleTreeEvaluatorMatchesPythonSemantics);
        runner.Add("Formation.CustomRegexFilterExpressionEvaluator", CustomRegexFilterExpressionEvaluator);
        runner.Add("Formation.FormulaEvaluatorGoldenSuiteMatchesPythonSemantics", () => FormulaEvaluatorGoldenSuiteMatchesPythonSemantics(repoRoot));
        runner.Add("Formation.CatalogIconIndexMatchesOriginalParserItemForItem", () => CatalogIconIndexMatchesOriginalParserItemForItem(repoRoot));
        runner.Add("Formation.CatalogIconIndexFallbackOnMissingOrPartialMiss", CatalogIconIndexFallbackOnMissingOrPartialMiss);
        runner.Add("Formation.CatalogLoadLatencyP95Under30Ms", () => CatalogLoadLatencyP95Under30Ms(repoRoot));
    }

    private static void CatalogLoadsRealCharactersAndAr(string repoRoot)
    {
        var catalog = FormationCatalog.Load(repoRoot);

        Assert.True(catalog.Characters.Count >= 700, $"Expected >= 700 character entries, got {catalog.Characters.Count}");
        Assert.True(catalog.ArCards.Count >= 250, $"Expected >= 250 AR entries, got {catalog.ArCards.Count}");
        Assert.True(catalog.Communities.Count >= 18, $"Expected >= 18 communities, got {catalog.Communities.Count}");
        Assert.Equal(12, catalog.SupportElements.Count);

        var masakado = catalog.FindCharacter("masakado", 2);
        Assert.NotNull(masakado);
        Assert.True(File.Exists(masakado!.IconPath), $"Expected masakado icon to exist: {masakado.IconPath}");

        var coinAr = catalog.FindAr("ar_andvari_alberich");
        Assert.NotNull(coinAr);
        Assert.True(coinAr!.HasDropBoost, "Expected ar_andvari_alberich to carry drop-boost effect");
        Assert.True(File.Exists(coinAr.IconPath), $"Expected AR icon to exist: {coinAr.IconPath}");
    }

    private static void FormulaEvaluatorValidAndInvalid()
    {
        var ok = SupportFormulaEvaluator.Evaluate("0.4 * HP + 0.6 * ATK");
        Assert.True(ok.IsValid, ok.Error);
        Assert.True(Math.Abs(ok.Score - 8400.0) < 0.001, $"Expected 8400, got {ok.Score}");
        Assert.True(ok.UsedVariables.Contains("HP") && ok.UsedVariables.Contains("ATK"));

        var abbrevFormula = SupportFormulaEvaluator.Evaluate("ATK + 500 * ARLV + LV + SKL + SA + FRD * 10");
        Assert.True(abbrevFormula.IsValid, abbrevFormula.Error);
        Assert.True(abbrevFormula.UsedVariables.Contains("AR_Lv"));
        Assert.True(abbrevFormula.UsedVariables.Contains("S.A.Lv"));
        Assert.True(abbrevFormula.UsedVariables.Contains("is_friend"));

        var badSpecialDot = SupportFormulaEvaluator.Evaluate("S.A.Lv + 10");
        Assert.False(badSpecialDot.IsValid, "Variable with dots must be rejected in favor of standard aliases");

        var underscoreAlias = SupportFormulaEvaluator.Evaluate("AR_Lv * 10");
        Assert.True(underscoreAlias.IsValid, underscoreAlias.Error);
        Assert.True(Math.Abs(underscoreAlias.Score - 500.0) < 0.001, $"Expected 500, got {underscoreAlias.Score}");
        Assert.True(underscoreAlias.UsedVariables.Contains("AR_Lv"));

        var bad = SupportFormulaEvaluator.Evaluate("0.4 * UNKNOWN + 1");
        Assert.False(bad.IsValid, "Unknown variable should fail validation");
    }

    private static void FormulaEvaluatorGoldenSuiteMatchesPythonSemantics(string repoRoot)
    {
        var goldenPath = Path.Combine(repoRoot, "tests", "shared", "support_formula_golden.json");
        Assert.True(File.Exists(goldenPath), $"Golden suite missing: {goldenPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(goldenPath));
        var root = doc.RootElement;
        var tolerance = root.GetProperty("tolerance").GetDouble();

        var defaultStats = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("defaultStats").EnumerateObject())
            defaultStats[prop.Name] = prop.Value.GetDouble();

        // 1. Verify exact alias table parity (23 entries).
        var expectedAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("expectedAliases").EnumerateObject())
            expectedAliases[prop.Name] = prop.Value.GetString() ?? "";

        Assert.Equal(expectedAliases.Count, SupportFormulaEvaluator.Aliases.Count);
        foreach (var (alias, canonical) in expectedAliases)
        {
            Assert.True(SupportFormulaEvaluator.Aliases.TryGetValue(alias, out var actualCanonical), $"Missing alias: {alias}");
            Assert.Equal(canonical, actualCanonical);
        }

        // 2. Verify every golden case.
        var cases = root.GetProperty("cases");
        int total = 0;
        int passed = 0;
        var failures = new List<string>();

        foreach (var c in cases.EnumerateArray())
        {
            total++;
            var id = c.GetProperty("id").GetString() ?? $"case_{total}";
            var expr = c.GetProperty("expr").GetString() ?? "";
            var expectValid = c.GetProperty("valid").GetBoolean();

            Dictionary<string, double> stats = defaultStats;
            if (c.TryGetProperty("stats", out var statsEl))
            {
                stats = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in statsEl.EnumerateObject())
                    stats[p.Name] = p.Value.GetDouble();
            }

            var res = SupportFormulaEvaluator.Evaluate(expr, stats);
            if (res.IsValid != expectValid)
            {
                failures.Add($"{id}: expr='{expr}' expected valid={expectValid}, got valid={res.IsValid} (err='{res.Error}', score={res.Score})");
                continue;
            }

            if (expectValid)
            {
                var expectedScore = c.GetProperty("expected").GetDouble();
                if (Math.Abs(res.Score - expectedScore) > tolerance)
                {
                    failures.Add($"{id}: expr='{expr}' expected score={expectedScore}, got {res.Score}");
                    continue;
                }
                if (expectedScore == 0.0 && double.IsNegative(res.Score))
                {
                    failures.Add($"{id}: expr='{expr}' produced negative zero -0.0");
                    continue;
                }
                if (c.TryGetProperty("usedVariables", out var usedEl))
                {
                    var expectedUsed = new HashSet<string>(
                        usedEl.EnumerateArray().Select(e => e.GetString() ?? ""),
                        StringComparer.OrdinalIgnoreCase);
                    if (!expectedUsed.SetEquals(res.UsedVariables))
                    {
                        failures.Add($"{id}: expr='{expr}' expected used=[{string.Join(",", expectedUsed)}], got [{string.Join(",", res.UsedVariables)}]");
                        continue;
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(res.Error))
            {
                failures.Add($"{id}: expr='{expr}' invalid result missing error message");
                continue;
            }

            passed++;
        }

        int mismatches = total - passed;
        Console.WriteLine($"[Metric 3.2/GoldenFormula] cases={total} passed={passed} mismatches={mismatches}");
        Assert.Equal(0, mismatches);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void TeamPresetLegacyRoundTripAndSupportSwap(string repoRoot)
    {
        const string legacyJson = """
        {
          "team": {
            "LEADER": { "name": "amduscias", "id": 3, "AR": "ar_kyouma_salomon" },
            "2": { "name": "sanzo", "id": 2 },
            "3": { "name": "moritaka", "id": 4 },
            "SUPPORT": { "name": "masakado", "id": 2 },
            "community": "summoners"
          },
          "fight": {
            "pos": { "1": [1, 2] },
            "action": { "0": { "char": 1, "action": ["S"] } }
          }
        }
        """;
        var doc = TeamPresetDocument.FromJson(legacyJson, "default");

        Assert.Equal(6, doc.Slots.Count);
        Assert.Equal("amduscias", doc.Slots[0].CharacterKey);
        Assert.Equal(3, doc.Slots[0].VariantId);
        Assert.Equal("ar_kyouma_salomon", doc.Slots[0].ArId);
        Assert.True(doc.Slots[3].IsSupport, "Slot 4 should be SUPPORT");
        Assert.Equal("summoners", doc.Community);
        Assert.NotNull(doc.FightNode);

        // Swap support from slot 4 to slot 2; slot 2's sanzo moves into slot 4
        doc.SetSupportPosition(2);
        Assert.True(doc.Slots[1].IsSupport);
        Assert.False(doc.Slots[3].IsSupport);
        Assert.Equal("sanzo", doc.Slots[3].CharacterKey);
        Assert.Equal("", doc.Slots[1].ArId);

        // Configure v2 rule with AR_Lv + HP/ATK formula + indented OR/NOT + fallback and verify Info1+Info2 detection
        doc.SupportRule.SearchLevel = "all";
        doc.SupportRule.Filters.Clear();
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 0, Field = "character", Op = "eq", Value = "masakado", VariantId = 2 });
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 1, IsOr = true, Field = "character", Op = "eq", Value = "horkeukamui" });
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 0, Field = "AR_Lv", Op = "gte", Value = "20" });
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 0, IsNot = true, Field = "element", Op = "eq", Value = "fire" });
        doc.SupportRule.SortMode = "expression";
        doc.SupportRule.SortExpression = "0.4 * HP + 0.6 * ATK";
        doc.SupportRule.FallbackMode = "best_score";
        var (info1, info2) = doc.SupportRule.GetRequiredInfoViews();
        Assert.True(info1 && info2, "Rule using both AR_Lv and HP/ATK should require both Info1 and Info2");

        var serialized = doc.ToJson();
        var reloaded = TeamPresetDocument.FromJson(serialized);
        Assert.True(reloaded.Slots[1].IsSupport);
        Assert.Equal(12, reloaded.SupportRule.SearchLevelCount);
        Assert.Equal("12", reloaded.SupportRule.SearchLevel);
        Assert.Equal(4, reloaded.SupportRule.Filters.Count);
        Assert.Equal(0, reloaded.SupportRule.Filters[0].Indent);
        Assert.Equal(1, reloaded.SupportRule.Filters[1].Indent);
        Assert.True(reloaded.SupportRule.Filters[1].IsOr);
        Assert.True(reloaded.SupportRule.Filters[3].IsNot);
        Assert.Equal("expression", reloaded.SupportRule.SortMode);
        Assert.Equal("best_score", reloaded.SupportRule.FallbackMode);
        Assert.NotNull(reloaded.FightNode);

        // Sparse bench slot test: empty slots 2 & 3, SUPPORT at slot 4, character in bench slot 5 ("替补位1")
        var sparse = TeamPresetDocument.CreateDefault("替补测试");
        sparse.Slots[0].CharacterKey = "moritaka";
        sparse.Slots[0].VariantId = 4;
        sparse.SetSupportPosition(4);
        sparse.Slots[4].CharacterKey = "horkeukamui";
        sparse.Slots[4].VariantId = 2;

        var sparseJson = sparse.ToJson();
        var sparseReloaded = TeamPresetDocument.FromJson(sparseJson);
        Assert.True(sparseReloaded.Slots[3].IsSupport, "SUPPORT position 4 must be preserved even when slots 2 & 3 are empty");
        Assert.Equal("", sparseReloaded.Slots[1].CharacterKey);
        Assert.Equal("", sparseReloaded.Slots[2].CharacterKey);
        Assert.Equal("horkeukamui", sparseReloaded.Slots[4].CharacterKey);
        Assert.Equal(2, sparseReloaded.Slots[4].VariantId);
    }

    private static void ShareCodecEncodeDecodeRoundTrip()
    {
        var doc = TeamPresetDocument.CreateDefault("平将门速刷");
        doc.Slots[0].CharacterKey = "sanzo";
        doc.Slots[0].VariantId = 2;
        doc.Slots[0].ArId = "ar_andvari_alberich";
        doc.SupportRule.SearchLevel = "all";
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Field = "character", Op = "eq", Value = "masakado", VariantId = 2 });

        var code = TeamShareCodec.Encode(doc);
        Assert.True(code.StartsWith(TeamShareCodec.Prefix, StringComparison.Ordinal));
        Assert.True(code.Length < 800, $"Expected compact share code, got len={code.Length}");

        var decoded = TeamShareCodec.Decode(code);
        Assert.Equal("平将门速刷", decoded.Name);
        Assert.Equal("sanzo", decoded.Slots[0].CharacterKey);
        Assert.Equal("ar_andvari_alberich", decoded.Slots[0].ArId);
        Assert.Equal("masakado", decoded.SupportRule.Filters[0].Value);
    }

    private static void FightActionValidatorAcceptsValidAndRejectsInvalid()
    {
        Assert.True(FightActionValidator.Validate("").IsValid);
        var ok = FightActionValidator.Validate(FightActionValidator.DefaultTemplate);
        Assert.True(ok.IsValid, ok.Error);
        Assert.NotNull(ok.ParsedNode);

        Assert.False(FightActionValidator.Validate("{ bad json").IsValid);
        Assert.False(FightActionValidator.Validate("""{"pos":{"1":[0,0]},"action":{"0":{"char":1,"action":["X"]}}}""").IsValid);
        Assert.False(FightActionValidator.Validate("""{"pos":{"1":[0,0]},"action":{"0":{"char":4,"action":["U"]}}}""").IsValid);
        Assert.False(FightActionValidator.Validate("""{"pos":{"1":[0,0]},"action":{"0":{"char":1,"action":["U"]}},"extra":1}""").IsValid);
    }

    private static void IndentedRuleTreeEvaluatorMatchesPythonSemantics()
    {
        // A OR (B AND C)
        var aOrBc = new List<SupportFilterBlock>
        {
            new() { Indent = 0, Field = "A" },
            new() { Indent = 0, IsOr = true, Field = "B" },
            new() { Indent = 1, Field = "C" },
        };
        Assert.True(SupportRuleConfig.EvaluateFilterTree(aOrBc, f => f.Field == "A"));
        Assert.False(SupportRuleConfig.EvaluateFilterTree(aOrBc, f => f.Field == "B"));
        Assert.True(SupportRuleConfig.EvaluateFilterTree(aOrBc, f => f.Field is "B" or "C"));

        // (A OR B) AND C
        var abAndC = new List<SupportFilterBlock>
        {
            new() { Indent = 0, Field = "A" },
            new() { Indent = 1, IsOr = true, Field = "B" },
            new() { Indent = 0, Field = "C" },
        };
        Assert.False(SupportRuleConfig.EvaluateFilterTree(abAndC, f => f.Field == "A"));
        Assert.True(SupportRuleConfig.EvaluateFilterTree(abAndC, f => f.Field is "B" or "C"));

        // (A OR B) AND (C OR D)
        var abAndCd = new List<SupportFilterBlock>
        {
            new() { Indent = 0, Field = "A" },
            new() { Indent = 1, IsOr = true, Field = "B" },
            new() { Indent = 0, Field = "C" },
            new() { Indent = 1, IsOr = true, Field = "D" },
        };
        Assert.True(SupportRuleConfig.EvaluateFilterTree(abAndCd, f => f.Field is "B" or "D"));
        Assert.False(SupportRuleConfig.EvaluateFilterTree(abAndCd, f => f.Field is "A" or "B"));

        // NOT (A OR B)
        var notGroup = new List<SupportFilterBlock>
        {
            new() { Indent = 0, IsNot = true, Field = "" },
            new() { Indent = 1, Field = "A" },
            new() { Indent = 1, IsOr = true, Field = "B" },
        };
        Assert.False(SupportRuleConfig.EvaluateFilterTree(notGroup, f => f.Field == "B"));
        Assert.True(SupportRuleConfig.EvaluateFilterTree(notGroup, _ => false));
    }

    private static void CustomRegexFilterExpressionEvaluator()
    {
        var cand = new Dictionary<string, object>
        {
            ["character"] = "horkeukamui",
            ["ar"] = "ar_andvari_alberich",
            ["ar_effect"] = "coin",
            ["element"] = "water",
            ["ATK"] = 8200.0,
            ["HP"] = 7500.0,
            ["Level"] = 70.0,
            ["AR_Lv"] = 25.0,
            ["is_friend"] = 1.0,
        };

        var r1 = SupportFilterExpressionEvaluator.Evaluate("(ATK >= 8000 && !(HP < 7000)) || LV >= 90", cand);
        Assert.True(r1.IsValid && r1.Matched, r1.Error);

        var r2 = SupportFilterExpressionEvaluator.Evaluate("CHAR ~= \"masakado|horkeukamui\" && AREFF ~= \"coin|flower\" && ARLV >= 20", cand);
        Assert.True(r2.IsValid && r2.Matched, r2.Error);
        Assert.True(r2.UsedVariables.Contains("AR_Lv"));

        var r3 = SupportFilterExpressionEvaluator.Evaluate("CHAR ~= \"^masakado$\" && ATK >= 8000", cand);
        Assert.True(r3.IsValid && !r3.Matched);

        // Reject invalid regex & special symbols in variable names
        var badRx = SupportFilterExpressionEvaluator.Evaluate("CHAR ~= \"[unclosed\"", cand);
        Assert.False(badRx.IsValid);
        var badVar = SupportFilterExpressionEvaluator.Evaluate("AR_Lv >= 10", cand);
        Assert.False(badVar.IsValid);

        // Round-trip custom_filter & filter_expression in TeamPresetDocument
        var doc = TeamPresetDocument.CreateDefault("正则测试");
        doc.SupportRule.UseCustomFilterExpression = true;
        doc.SupportRule.FilterExpression = "CHAR ~= \"masakado\" && ARLV >= 10";
        var (info1, info2) = doc.SupportRule.GetRequiredInfoViews();
        Assert.True(info1 && info2);

        var reloaded = TeamPresetDocument.FromJson(doc.ToJson());
        Assert.True(reloaded.SupportRule.UseCustomFilterExpression);
        Assert.Equal("CHAR ~= \"masakado\" && ARLV >= 10", reloaded.SupportRule.FilterExpression);
    }

    private static void AssertCatalogParity(FormationCatalog expected, FormationCatalog actual)
    {
        Assert.Equal(expected.Characters.Count, actual.Characters.Count);
        for (int i = 0; i < expected.Characters.Count; i++)
        {
            var e = expected.Characters[i];
            var a = actual.Characters[i];
            Assert.Equal(e.Key, a.Key);
            Assert.Equal(e.VariantId, a.VariantId);
            Assert.Equal(e.LowStarElement, a.LowStarElement);
            Assert.Equal(e.IsLowStar, a.IsLowStar);
            Assert.Equal(e.Rarity, a.Rarity);
            Assert.Equal(e.Element, a.Element);
            Assert.Equal(e.Weapon, a.Weapon);
            Assert.Equal(e.DisplayNameZh, a.DisplayNameZh);
            Assert.Equal(e.DisplayNameJp, a.DisplayNameJp);
            Assert.Equal(e.DisplayNameEn, a.DisplayNameEn);
            Assert.Equal(e.UniqueId, a.UniqueId);
            Assert.Equal(e.IconPath, a.IconPath);
            Assert.True(e.Aliases.SequenceEqual(a.Aliases), $"Aliases mismatch for {e.UniqueId}");
        }

        Assert.Equal(expected.ArCards.Count, actual.ArCards.Count);
        for (int i = 0; i < expected.ArCards.Count; i++)
        {
            var e = expected.ArCards[i];
            var a = actual.ArCards[i];
            Assert.Equal(e.Id, a.Id);
            Assert.Equal(e.DisplayNameJp, a.DisplayNameJp);
            Assert.Equal(e.Rarity, a.Rarity);
            Assert.Equal(e.IconPath, a.IconPath);
            Assert.True(e.Tags.SequenceEqual(a.Tags), $"Tags mismatch for AR {e.Id}");
            Assert.Equal(e.Effects.Count, a.Effects.Count);
            foreach (var kv in e.Effects)
            {
                Assert.True(a.Effects.TryGetValue(kv.Key, out var av), $"Missing AR effect {kv.Key} on {e.Id}");
                Assert.Equal(kv.Value, av);
            }
        }

        Assert.Equal(expected.Communities.Count, actual.Communities.Count);
        for (int i = 0; i < expected.Communities.Count; i++)
        {
            var e = expected.Communities[i];
            var a = actual.Communities[i];
            Assert.Equal(e.Id, a.Id);
            Assert.Equal(e.DisplayNameZh, a.DisplayNameZh);
            Assert.Equal(e.DisplayNameEn, a.DisplayNameEn);
            Assert.Equal(e.IconPath, a.IconPath);
        }

        Assert.Equal(expected.SupportElements.Count, actual.SupportElements.Count);
        for (int i = 0; i < expected.SupportElements.Count; i++)
        {
            var e = expected.SupportElements[i];
            var a = actual.SupportElements[i];
            Assert.Equal(e.Key, a.Key);
            Assert.Equal(e.LabelZh, a.LabelZh);
            Assert.Equal(e.IconPath, a.IconPath);
            Assert.Equal(e.SupportTabIconPath, a.SupportTabIconPath);
        }

        Assert.Equal(expected.ArEffectLabels.Count, actual.ArEffectLabels.Count);
        foreach (var kv in expected.ArEffectLabels)
        {
            Assert.True(actual.ArEffectLabels.TryGetValue(kv.Key, out var av));
            Assert.Equal(kv.Value, av);
        }
    }

    private static void CatalogIconIndexMatchesOriginalParserItemForItem(string repoRoot)
    {
        var indexPath = Path.Combine(repoRoot, "assets", "index", FormationCatalog.IconIndexFileName);
        Assert.True(File.Exists(indexPath), $"Expected prebuilt icon index at {indexPath}");

        // Verify zero absolute or traversal paths inside catalog_icons.json
        int absolutePaths = 0;
        using (var fs = File.OpenRead(indexPath))
        using (var doc = JsonDocument.Parse(fs))
        {
            void CheckRelPath(string? rel)
            {
                if (string.IsNullOrEmpty(rel)) return;
                if (rel.Contains('\\') || rel.Contains(':') || rel.StartsWith('/') || Path.IsPathRooted(rel) || rel.Split('/').Contains(".."))
                    absolutePaths++;
            }

            foreach (var sec in new[] { "characters", "ar", "communities" })
            {
                if (doc.RootElement.TryGetProperty(sec, out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in obj.EnumerateObject())
                        CheckRelPath(prop.Value.GetString());
                }
            }
            if (doc.RootElement.TryGetProperty("support_elements", out var supObj) && supObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in supObj.EnumerateObject())
                {
                    CheckRelPath(prop.Value.GetProperty("element").GetString());
                    CheckRelPath(prop.Value.GetProperty("support").GetString());
                }
            }
        }
        Assert.Equal(0, absolutePaths);

        var indexed = FormationCatalog.Load(repoRoot, useIconIndex: true);
        var legacy = FormationCatalog.Load(repoRoot, useIconIndex: false);

        Assert.True(indexed.LoadStats.UsedIconIndex, "Expected indexed load to use catalog_icons.json");
        Assert.Equal(0, indexed.LoadStats.FallbackScans);
        Assert.True(indexed.LoadStats.IndexHits >= 1300, $"Expected >= 1300 index hits, got {indexed.LoadStats.IndexHits}");
        Assert.False(legacy.LoadStats.UsedIconIndex);
        Assert.True(legacy.LoadStats.FallbackScans >= 1300);

        AssertCatalogParity(legacy, indexed);

        Console.WriteLine(
            $"    [Metric 3.1/CatalogParity] chars={indexed.Characters.Count} ar={indexed.ArCards.Count} " +
            $"communities={indexed.Communities.Count} supportElements={indexed.SupportElements.Count} " +
            $"mismatches=0 absolutePaths={absolutePaths}");
    }

    private static void CatalogIconIndexFallbackOnMissingOrPartialMiss()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-cat-fb-{Guid.NewGuid():N}");
        try
        {
            var idxDir = Path.Combine(tempRoot, "assets", "index");
            var imgDir = Path.Combine(tempRoot, "assets", "resource", "base", "image");
            Directory.CreateDirectory(idxDir);
            Directory.CreateDirectory(Path.Combine(imgDir, "character", "alpha", "01", "default"));
            Directory.CreateDirectory(Path.Combine(imgDir, "character", "beta", "02", "skin1"));
            Directory.CreateDirectory(Path.Combine(imgDir, "character", "gamma", "fire", "default"));
            Directory.CreateDirectory(Path.Combine(imgDir, "ar"));
            Directory.CreateDirectory(Path.Combine(imgDir, "fight", "community"));
            Directory.CreateDirectory(Path.Combine(imgDir, "fight", "element"));
            Directory.CreateDirectory(Path.Combine(imgDir, "fight", "support"));

            File.WriteAllBytes(Path.Combine(imgDir, "character", "alpha", "01", "default", "icon_alpha01.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "character", "beta", "02", "skin1", "icon_beta02.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "character", "gamma", "fire", "default", "icon_gamma_fire.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "ar", "ar_one.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "ar", "ar_two.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "fight", "community", "community_agents.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "fight", "element", "element_fire.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "fight", "support", "support_fire.png"), [1, 2, 3]);

            File.WriteAllText(Path.Combine(idxDir, "characters.json"), """
            {
              "alpha": { "01": { "rarity": 5, "element": "fire", "weapon": "slash", "path": "character/alpha/01" } },
              "beta":  { "02": { "rarity": 4, "element": "water", "weapon": "magic", "path": "character/beta/02" } }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "characters_lowstar.json"), """
            {
              "gamma": { "rarity": 2, "weapon": "shoot", "fire": { "path": "character/gamma/fire" } }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "ar.json"), """
            {
              "ar_one": { "jp_rawname": "One", "rarity": 4, "path": "ar/ar_one.png" },
              "ar_two": { "jp_rawname": "Two", "rarity": 3, "path": "ar/ar_two.png" }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "ui.json"), """
            {
              "community": { "agents": "fight/community/community_agents.png" }
            }
            """);

            var baseline = FormationCatalog.Load(tempRoot, useIconIndex: false);

            // 1. Missing index -> transparent fallback to original parser
            var missingIdx = FormationCatalog.Load(tempRoot, useIconIndex: true);
            Assert.False(missingIdx.LoadStats.UsedIconIndex);
            AssertCatalogParity(baseline, missingIdx);

            // 2. Corrupt index -> transparent fallback to original parser
            var iconIndexPath = Path.Combine(idxDir, FormationCatalog.IconIndexFileName);
            File.WriteAllText(iconIndexPath, "{ not valid json");
            var corruptIdx = FormationCatalog.Load(tempRoot, useIconIndex: true);
            Assert.False(corruptIdx.LoadStats.UsedIconIndex);
            AssertCatalogParity(baseline, corruptIdx);

            // 3. Partial index (beta:02 omitted, ar_two omitted, gamma:fire poisoned with absolute path) -> hits + per-item fallback
            File.WriteAllText(iconIndexPath, """
            {
              "schema_version": 1,
              "characters": {
                "alpha:01": "character/alpha/01/default/icon_alpha01.png",
                "gamma:fire": "C:/unsafe/absolute.png"
              },
              "ar": {
                "ar_one": "ar/ar_one.png"
              },
              "communities": {
                "agents": "fight/community/community_agents.png"
              },
              "support_elements": {
                "fire": { "element": "fight/element/element_fire.png", "support": "fight/support/support_fire.png" }
              }
            }
            """);
            var partialIdx = FormationCatalog.Load(tempRoot, useIconIndex: true);
            Assert.True(partialIdx.LoadStats.UsedIconIndex);
            Assert.True(partialIdx.LoadStats.IndexHits >= 4, $"Expected >= 4 index hits, got {partialIdx.LoadStats.IndexHits}");
            Assert.True(partialIdx.LoadStats.FallbackScans >= 3, $"Expected >= 3 fallback scans for misses/unsafe path, got {partialIdx.LoadStats.FallbackScans}");
            AssertCatalogParity(baseline, partialIdx);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void CatalogLoadLatencyP95Under30Ms(string repoRoot)
    {
        // Warm up JIT & OS file cache cleanly
        _ = FormationCatalog.Load(repoRoot);
        _ = FormationCatalog.Load(repoRoot);

        const int runs = 40;
        var samples = new List<double>(runs);
        FormationCatalog? last = null;
        for (int i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            last = FormationCatalog.Load(repoRoot);
            sw.Stop();
            Assert.True(last.LoadStats.UsedIconIndex, "Catalog load must use prebuilt icon index");
            Assert.Equal(0, last.LoadStats.FallbackScans);
            Assert.True(last.Characters.Count >= 1000);
            Assert.True(last.ArCards.Count >= 250);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        var p50 = samples[(int)Math.Ceiling(0.50 * runs) - 1];
        var p95 = samples[(int)Math.Ceiling(0.95 * runs) - 1];
        var max = samples[^1];

        Console.WriteLine(
            $"    [Metric 3.1/CatalogLoad] runs={runs} p50={p50:F2}ms p95={p95:F2}ms max={max:F2}ms " +
            $"chars={last!.Characters.Count} ar={last.ArCards.Count} indexHits={last.LoadStats.IndexHits} fallbackScans={last.LoadStats.FallbackScans}");

        Assert.True(p95 <= 30.0, $"Expected FormationCatalog.Load p95 <= 30.0 ms, got p95={p95:F2} ms (p50={p50:F2} ms, max={max:F2} ms)");
    }
}

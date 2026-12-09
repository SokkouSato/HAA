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
        Assert.False(badSpecialDot.IsValid, "Variable with dots must be rejected in favor of clean abbreviation SA");

        var badSpecialUnderscore = SupportFormulaEvaluator.Evaluate("AR_Lv * 10");
        Assert.False(badSpecialUnderscore.IsValid, "Variable with underscore must be rejected in favor of clean abbreviation ARLV");

        var bad = SupportFormulaEvaluator.Evaluate("0.4 * UNKNOWN + 1");
        Assert.False(bad.IsValid, "Unknown variable should fail validation");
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
}

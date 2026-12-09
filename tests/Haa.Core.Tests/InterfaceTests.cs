using System.Text.Json.Nodes;
using Haa.Core.Config;
using Haa.Core.Interface;

namespace Haa.Core.Tests;

public static class InterfaceTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        var assetsDir = Path.Combine(repoRoot, "assets");

        runner.Add("Interface.Load_RealInterfaceJson_HasExpectedSchemaAndI18n", () =>
        {
            var loader = new InterfaceLoader();
            var zh = loader.Load(assetsDir, "zh_cn");
            Assert.Equal(2, zh.InterfaceVersion);
            Assert.Equal("HAA", zh.Name);
            Assert.Equal(5, zh.Tasks.Count);
            Assert.Equal(4, zh.Resources.Count);
            Assert.Equal(42, zh.Options.Count);
            Assert.NotNull(zh.Agent);
            Assert.Equal("HAA", zh.Agent!.Identifier);
            // $start_game must expand via interface_zh.json
            Assert.False(zh.Tasks[0].Label.StartsWith('$'), $"Expected localized label, got {zh.Tasks[0].Label}");

            // Caching returns identical instance
            var zhCached = loader.Load(assetsDir, "zh_cn");
            Assert.True(ReferenceEquals(zh, zhCached));

            // All 4 upstream locales expand without unresolved $ placeholders
            foreach (var lang in new[] { "zh_cn", "zh_tw", "ja_jp", "en_us" })
            {
                var locDoc = loader.Load(assetsDir, lang);
                Assert.False(locDoc.Tasks[0].Label.StartsWith('$'), $"Unexpanded task label in {lang}");
                Assert.False(locDoc.Options["special_daily_experience_select_support"].Label.StartsWith('$'), $"Unexpanded special_daily label in {lang}");
            }

            var en = loader.Load(assetsDir, "en_us");
            Assert.False(zh.Tasks[0].Label == en.Tasks[0].Label);
        });

        runner.Add("Interface.OptionCompiler_SwitchSelectCheckboxInputAndNestedChildren", () =>
        {
            var loader = new InterfaceLoader();
            var doc = loader.Load(assetsDir, "zh_cn");

            // Compile 体力作战 with nested json_load -> 自定义选择组合 -> select_support -> 自定义选择组合 -> select_support_notlist -> 数值筛选 -> A
            // AND store an inactive branch value for B and select_json (must be ignored during compilation!)
            var saved = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
            {
                ["choose_stage_AP"] = new OptionValue { Value = "活动关卡" },
                ["custom_stage_Activity"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string> { ["兑换物种类"] = "花朵", ["难度"] = "高难" }
                },
                ["play_times"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string> { ["挑战次数"] = "12" }
                },
                ["use_AP_potion"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string> { ["全体力"] = "1", ["半体力"] = "2", ["小体力"] = "3" }
                },
                ["select_team"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string> { ["输入队伍ID"] = "5" }
                },
                ["select_support_fast"] = new OptionValue { Value = "No" },
                ["json_load"] = new OptionValue
                {
                    Value = "自定义选择组合",
                    Children = new Dictionary<string, OptionValue>
                    {
                        // Inactive branch value — should NOT pollute compiled override!
                        ["select_json"] = new OptionValue { Inputs = new Dictionary<string, string> { ["全部文件名"] = "should_not_appear.json" } },
                        ["select_support"] = new OptionValue
                        {
                            Value = "自定义选择组合",
                            Children = new Dictionary<string, OptionValue>
                            {
                                ["select_support_notlist_basic_info"] = new OptionValue
                                {
                                    Inputs = new Dictionary<string, string> { ["name"] = "Hero", ["id"] = "100", ["S.A.Lv"] = "10", ["AR"] = "TestAR" }
                                },
                                ["select_support_notlist"] = new OptionValue
                                {
                                    Value = "数值筛选",
                                    Children = new Dictionary<string, OptionValue>
                                    {
                                        ["A"] = new OptionValue
                                        {
                                            Inputs = new Dictionary<string, string> { ["Level"] = "80", ["Skill"] = "100", ["ATK"] = "5000", ["HP"] = "8000" }
                                        },
                                        // Inactive sibling branch B
                                        ["B"] = new OptionValue
                                        {
                                            Inputs = new Dictionary<string, string> { ["SLevel"] = "1000", ["SSkill"] = "1000", ["SATK"] = "1000", ["SHP"] = "1000" }
                                        }
                                    }
                                }
                            }
                        },
                        ["select_formation"] = new OptionValue { Inputs = new Dictionary<string, string> { ["编队文件名"] = "team.json" } },
                        ["select_combat_list"] = new OptionValue { Inputs = new Dictionary<string, string> { ["战斗列表文件名"] = "fight.json" } }
                    }
                }
            };

            var result = OptionCompiler.CompileTaskOverride(doc, "体力作战", saved);
            Assert.Equal(0, result.ValidationErrors.Count, string.Join("; ", result.ValidationErrors));

            var json = OptionCompiler.ToPipelineJson(result.PipelineOverride);
            Assert.Contains("Activity.Entry", json);
            Assert.Contains("花朵", json);

            // Verify 自定义每日任务 compiles Combat.Entry -> DailyRes.Entry & DailyRes.Go1 -> DailyRes.Custom.Entry
            var customDailySaved = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
            {
                ["choose_stage_AP"] = new OptionValue { Value = "自定义每日任务" },
                ["custom_stage_AP"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string> { ["关卡名称关键词"] = "金币", ["难度关键词"] = "n2" }
                },
            };
            var customDailyRes = OptionCompiler.CompileTaskOverride(doc, "体力作战", customDailySaved);
            Assert.Equal(0, customDailyRes.ValidationErrors.Count, string.Join("; ", customDailyRes.ValidationErrors));
            Assert.Equal("DailyRes.Entry", customDailyRes.PipelineOverride["Combat.Entry"]?["next"]?.GetValue<string>());
            Assert.Equal("DailyRes.Custom.Entry", customDailyRes.PipelineOverride["DailyRes.Go1"]?["next"]?.GetValue<string>());
            Assert.Equal("金币", customDailyRes.PipelineOverride["DailyRes.Custom.Entry"]?["action"]?["param"]?["custom_action_param"]?["name"]?.GetValue<string>());
            Assert.Equal("n2", customDailyRes.PipelineOverride["DailyRes.Custom.Entry"]?["action"]?["param"]?["custom_action_param"]?["difficulty"]?.GetValue<string>());
            Assert.Contains("team.json", json);
            Assert.Contains("fight.json", json);
            Assert.False(json.Contains("should_not_appear.json"), "Inactive branch select_json must be ignored.");
            Assert.False(json.Contains("SLevel"), "Inactive branch B must be ignored.");

            // Check int pipeline_type conversion (挑战次数=12 -> JSON number 12, not string "12")
            var countParam = result.PipelineOverride["Global.AutoCombat.Count"]?["action"]?["param"]?["custom_action_param"];
            Assert.NotNull(countParam);
            Assert.Equal(12, countParam!.GetValue<int>());

            // Check bool override from select_support_fast = No
            var fastParam = result.PipelineOverride["Global.AutoCombat.SelectSupportInfo"]?["action"]?["param"]?["custom_action_param"]?["select_support_fast"];
            Assert.Equal(false, fastParam!.GetValue<bool>());
        });

        runner.Add("Interface.OptionCompiler_InvalidRegexProducesValidationError", () =>
        {
            var loader = new InterfaceLoader();
            var doc = loader.Load(assetsDir, "zh_cn");

            // Default empty optional inputs (select_team="", select_formation="", select_combat_list="") MUST validate cleanly!
            var emptyDefaults = OptionCompiler.CompileTaskOverride(doc, "地城作战", null);
            Assert.Equal(0, emptyDefaults.ValidationErrors.Count, string.Join("; ", emptyDefaults.ValidationErrors));

            var saved = new Dictionary<string, OptionValue>
            {
                ["select_team"] = new OptionValue { Inputs = new Dictionary<string, string> { ["输入队伍ID"] = "99" } }
            };
            var res = OptionCompiler.CompileTaskOverride(doc, "地城作战", saved);
            Assert.True(res.ValidationErrors.Count > 0, "Team ID 99 must fail verify regex ^([1-9]|1[0-5])$");
        });

        runner.Add("Interface.OptionCompiler_EveryStageCaseCompilesWithoutErrors", () =>
        {
            var loader = new InterfaceLoader();
            var doc = loader.Load(assetsDir, "zh_cn");

            // Cases that legitimately need user-typed text (default "" must be rejected by validator).
            var needsUserInput = new HashSet<string> { "自定义地城", "自定义每日任务", "活动关卡" };

            foreach (var (task, optionKey) in new[] { ("地城作战", "choose_stage_dungeon"), ("体力作战", "choose_stage_AP") })
            {
                foreach (var c in doc.Options[optionKey].Cases)
                {
                    var saved = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        [optionKey] = new OptionValue { Value = c.Name }
                    };
                    var res = OptionCompiler.CompileTaskOverride(doc, task, saved);
                    if (needsUserInput.Contains(c.Name))
                    {
                        Assert.True(res.ValidationErrors.Count > 0, $"{task}/{c.Name} should reject empty required stage name");
                        continue;
                    }
                    Assert.Equal(0, res.ValidationErrors.Count, $"{task}/{c.Name}: {string.Join("; ", res.ValidationErrors)}");
                    var json = OptionCompiler.ToPipelineJson(res.PipelineOverride);
                    Assert.False(json.Contains("{挑战次数}") || json.Contains("{DP}") || json.Contains("{输入队伍ID}"),
                        $"{task}/{c.Name}: unresolved placeholder in {json}");
                }
            }

            // Renamed/duplicated task compiled by Entry must still compile all options cleanly.
            var byEntry = OptionCompiler.CompileTaskOverride(doc, "Combat.Entry", new Dictionary<string, OptionValue>
            {
                ["choose_stage_AP"] = new OptionValue { Value = "活动关卡" },
                ["custom_stage_Activity"] = new OptionValue { Inputs = new Dictionary<string, string> { ["兑换物种类"] = "活动币", ["难度"] = "" } }
            });
            Assert.Equal(0, byEntry.ValidationErrors.Count, string.Join("; ", byEntry.ValidationErrors));
            Assert.Contains("Activity.Entry", OptionCompiler.ToPipelineJson(byEntry.PipelineOverride));
        });

        runner.Add("Interface.OptionCompiler_ReadShowState_PrefersHAAOverMAH", () =>
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"haa-show-{Guid.NewGuid():N}.json");
            try
            {
                // Only MAH present -> fallback works
                File.WriteAllText(tmp, """{"MAH":{"weekly_missions":{"m1":3}}}""");
                var fallback = OptionCompiler.ReadShowState(tmp, "HAA.weekly_missions");
                Assert.NotNull(fallback);
                Assert.Equal(3, fallback!["m1"]!.GetValue<int>());

                // Both HAA and MAH present -> HAA wins
                File.WriteAllText(tmp, """{"MAH":{"weekly_missions":{"m1":3}},"HAA":{"weekly_missions":{"m1":9}}}""");
                var primary = OptionCompiler.ReadShowState(tmp, "HAA.weekly_missions");
                Assert.Equal(9, primary!["m1"]!.GetValue<int>());
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        });

        runner.Add("Interface.PresetRepository_NoBuiltInPresetsAndScansUserPresets", () =>
        {
            var builtInDir = Path.Combine(repoRoot, "assets", "data", "auto_combat");
            var builtInJsons = Directory.Exists(builtInDir)
                ? Directory.GetFiles(builtInDir, "*.json", SearchOption.AllDirectories)
                : [];
            Assert.Equal(0, builtInJsons.Length);

            var tmpRoot = Path.Combine(Path.GetTempPath(), $"haa-presets-{Guid.NewGuid():N}");
            try
            {
                var userDir = Path.Combine(tmpRoot, "data", "auto_combat");
                Directory.CreateDirectory(userDir);
                Assert.Equal(0, PresetRepository.ListPresets(tmpRoot).Count);

                File.WriteAllText(Path.Combine(userDir, "custom_team.json"), """{"team":{"LEADER":{"name":"moritaka","id":4}}}""");
                var found = PresetRepository.ListPresets(tmpRoot);
                Assert.Equal(1, found.Count);
                Assert.True(found[0].IsUserCustom);
                Assert.Equal("custom_team.json", found[0].FileName);
            }
            finally
            {
                if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
            }
        });
    }
}

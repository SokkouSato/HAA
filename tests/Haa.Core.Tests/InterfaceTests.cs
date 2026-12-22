using System.Reflection;
using System.Text.Json.Nodes;
using Haa.Core.Interface;
using Haa.Core.Primitives;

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
            Assert.Equal(24, zh.Options.Count);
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
                Assert.False(locDoc.Options["use_AP_potion"].Label.StartsWith('$'), $"Unexpanded use_AP_potion label in {lang}");
                Assert.False(locDoc.Options["claim_event_missions"].Label.StartsWith('$'), $"Unexpanded claim_event_missions label in {lang}");
                Assert.False(locDoc.Options.ContainsKey("check_special_daily"), $"Obsolete check_special_daily option must be removed in {lang}");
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
                    Inputs = new Dictionary<string, string> { ["目标补充体力"] = "120" }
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

            // Check target_ap int override from use_AP_potion
            var preDrinkTargetAp = result.PipelineOverride["Global.AutoCombat.PreDrink"]?["action"]?["param"]?["custom_action_param"]?["target_ap"];
            var drink1TargetAp = result.PipelineOverride["Global.AutoCombat.Drink1"]?["action"]?["param"]?["custom_action_param"]?["target_ap"];
            Assert.NotNull(preDrinkTargetAp);
            Assert.NotNull(drink1TargetAp);
            Assert.Equal(120, preDrinkTargetAp!.GetValue<int>());
            Assert.Equal(120, drink1TargetAp!.GetValue<int>());

            // Legacy saved AP potion keys (全体力/半体力/小体力) must safely fall back to target_ap=0 without errors
            var legacySaved = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
            {
                ["choose_stage_AP"] = new OptionValue { Value = "金币n3" },
                ["use_AP_potion"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string> { ["全体力"] = "1", ["半体力"] = "2", ["小体力"] = "3" }
                },
            };
            var legacyRes = OptionCompiler.CompileTaskOverride(doc, "体力作战", legacySaved);
            Assert.Equal(0, legacyRes.ValidationErrors.Count, string.Join("; ", legacyRes.ValidationErrors));
            var legacyTargetAp = legacyRes.PipelineOverride["Global.AutoCombat.Drink1"]?["action"]?["param"]?["custom_action_param"]?["target_ap"];
            Assert.NotNull(legacyTargetAp);
            Assert.Equal(0, legacyTargetAp!.GetValue<int>());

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

        runner.Add("Interface.TaskCapabilities_RealAssetsLoadCleanlyWithZeroDiagnostics", () =>
        {
            var loader = new InterfaceLoader();
            var doc = loader.Load(assetsDir, "zh_cn", bypassCache: true);

            Assert.Equal(0, doc.CapabilityDiagnostics.Count,
                $"Real assets/data/task_capabilities.json should load cleanly; got: {string.Join("; ", doc.CapabilityDiagnostics.Select(d => $"{d.Code}:{d.Message}"))}");

            var combatCap = doc.GetTaskCapabilities("Combat.Entry");
            Assert.True(combatCap.SupportsFormation);
            Assert.True(combatCap.SupportsCombatScript);
            Assert.Equal("Global.AutoCombat", combatCap.CombatScriptTargetNode);
            Assert.Equal("select_team", combatCap.TeamOption);
            Assert.True(combatCap.EffectiveReplacedHiddenOptions.Contains("json_load"));
            Assert.True(combatCap.EffectiveReplacedHiddenOptions.Contains("select_combat_list"));

            var dungeonCap = doc.GetTaskCapabilities("Dungeon.Entry");
            Assert.True(dungeonCap.SupportsFormation);
            Assert.True(dungeonCap.SupportsCombatScript);
            Assert.Equal("Global.AutoCombat", dungeonCap.CombatScriptTargetNode);
            Assert.Equal("select_team", dungeonCap.TeamOption);

            var startupCap = doc.GetTaskCapabilities("Startup.Entry");
            Assert.True(startupCap.IsStartupPanel);
            Assert.False(startupCap.SupportsFormation);
            Assert.False(startupCap.SupportsCombatScript);

            var weeklyCap = doc.GetTaskCapabilities("CheckWeeklyMissions.Entry");
            Assert.True(weeklyCap.EffectiveAdvancedOptions.Contains("force_open_support"));
            Assert.False(weeklyCap.SupportsCombatScript);

            var rewardCap = doc.GetTaskCapabilities("Reward.Entry");
            Assert.False(rewardCap.SupportsFormation);
            Assert.False(rewardCap.SupportsCombatScript);

            var scriptOpt = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
            {
                ["haa_combat_script"] = new OptionValue { Value = "custom_fight.json" }
            };
            var combatCompiled = OptionCompiler.CompileTaskOverride(doc, "Combat.Entry", scriptOpt);
            Assert.Equal("custom_fight.json",
                combatCompiled.PipelineOverride["Global.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());

            var rewardCompiled = OptionCompiler.CompileTaskOverride(doc, "Reward.Entry", scriptOpt);
            Assert.True(rewardCompiled.PipelineOverride["Global.AutoCombat"] is null,
                "Tasks without supportsCombatScript must not emit combat script overrides.");
        });

        runner.Add("Interface.TaskCapabilities_ExampleEntryActivatesCombatScriptWithoutCSharpChanges", () =>
        {
            var tmpAssets = Path.Combine(Path.GetTempPath(), $"haa-cap-example-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(Path.Combine(tmpAssets, "data"));
                File.WriteAllText(Path.Combine(tmpAssets, "interface.json"), """
                {
                  "interface_version": 2,
                  "name": "HAA-Test",
                  "version": "1.0.0",
                  "task": [
                    {
                      "name": "示例作战任务",
                      "label": "示例作战任务",
                      "entry": "Example.Entry",
                      "default_check": true,
                      "option": ["example_mode"]
                    },
                    {
                      "name": "普通任务",
                      "label": "普通任务",
                      "entry": "Passive.Entry",
                      "default_check": false,
                      "option": []
                    }
                  ],
                  "option": {
                    "example_mode": {
                      "type": "select",
                      "label": "模式",
                      "default_case": "Normal",
                      "cases": [
                        { "name": "Normal", "label": "普通" }
                      ]
                    }
                  }
                }
                """);

                File.WriteAllText(Path.Combine(tmpAssets, "data", "task_capabilities.json"), """
                {
                  "schemaVersion": 1,
                  "tasks": {
                    "Example.Entry": {
                      "supportsFormation": true,
                      "supportsCombatScript": true,
                      "combatScriptTargetNode": "Example.AutoCombat"
                    },
                    "Passive.Entry": {
                      "supportsFormation": false,
                      "supportsCombatScript": false
                    }
                  }
                }
                """);

                var doc = new InterfaceLoader().Load(tmpAssets, "zh_cn", bypassCache: true);
                Assert.Equal(0, doc.CapabilityDiagnostics.Count,
                    $"Unexpected capability diagnostics: {string.Join("; ", doc.CapabilityDiagnostics.Select(d => d.Message))}");

                var scriptCompiled = OptionCompiler.CompileTaskOverride(doc, "Example.Entry", new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                {
                    ["haa_combat_script"] = new OptionValue { Value = "example_boss.json" }
                });
                Assert.Equal(0, scriptCompiled.ValidationErrors.Count);
                Assert.Equal("example_boss.json",
                    scriptCompiled.PipelineOverride["Example.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
                Assert.True(scriptCompiled.PipelineOverride["Global.AutoCombat"] is null,
                    "Example.Entry must target its declared combatScriptTargetNode rather than Global.AutoCombat.");

                var officialCompiled = OptionCompiler.CompileTaskOverride(doc, "Example.Entry", new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                {
                    ["haa_combat_script"] = new OptionValue { Value = "__official__" }
                });
                Assert.Equal("",
                    officialCompiled.PipelineOverride["Example.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());

                var passiveCompiled = OptionCompiler.CompileTaskOverride(doc, "Passive.Entry", new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                {
                    ["haa_combat_script"] = new OptionValue { Value = "example_boss.json" }
                });
                Assert.True(passiveCompiled.PipelineOverride["Example.AutoCombat"] is null);
                Assert.True(passiveCompiled.PipelineOverride["Global.AutoCombat"] is null);
            }
            finally
            {
                if (Directory.Exists(tmpAssets)) Directory.Delete(tmpAssets, true);
            }
        });

        runner.Add("Interface.TaskCapabilities_UnknownKeysAndInvalidEntriesEmitStructuredDiagnostics", () =>
        {
            var tmpAssets = Path.Combine(Path.GetTempPath(), $"haa-cap-diag-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(Path.Combine(tmpAssets, "data"));
                File.WriteAllText(Path.Combine(tmpAssets, "interface.json"), """
                {
                  "interface_version": 2,
                  "name": "HAA-Diag",
                  "version": "1.0.0",
                  "task": [
                    { "name": "示例任务", "entry": "Example.Entry", "option": [] },
                    { "name": "缺失目标任务", "entry": "Broken.Entry", "option": [] }
                  ],
                  "option": {}
                }
                """);

                // 1. Unknown root key, unknown capability key, wrong type, missing target node, unknown task entry
                File.WriteAllText(Path.Combine(tmpAssets, "data", "task_capabilities.json"), """
                {
                  "schemaVersion": 1,
                  "unknownRootField": true,
                  "tasks": {
                    "Example.Entry": {
                      "supportsFormation": "yes",
                      "supportsCombatScript": true,
                      "combatScriptTargetNode": "Example.AutoCombat",
                      "mysteryCapabilityFlag": 42
                    },
                    "Broken.Entry": {
                      "supportsCombatScript": true
                    },
                    "Ghost.Entry": {
                      "supportsFormation": true
                    }
                  }
                }
                """);

                var loader = new InterfaceLoader();
                var doc = loader.Load(tmpAssets, "zh_cn", bypassCache: true);
                var diags = doc.CapabilityDiagnostics;

                Assert.True(diags.Any(d => d.Code == "UnknownRootKey" && d.PropertyName == "unknownRootField"),
                    "Unknown root key must emit UnknownRootKey diagnostic.");
                Assert.True(diags.Any(d => d.Code == "UnknownCapabilityKey" && d.TaskEntry == "Example.Entry" && d.PropertyName == "mysteryCapabilityFlag"),
                    "Unknown capability key must emit UnknownCapabilityKey diagnostic instead of being silently ignored.");
                Assert.True(diags.Any(d => d.Code == "InvalidCapabilityValueType" && d.TaskEntry == "Example.Entry" && d.PropertyName == "supportsFormation"),
                    "Non-boolean supportsFormation must emit InvalidCapabilityValueType diagnostic.");
                Assert.True(diags.Any(d => d.Code == "MissingCombatScriptTargetNode" && d.TaskEntry == "Broken.Entry" && d.PropertyName == "combatScriptTargetNode"),
                    "supportsCombatScript=true without combatScriptTargetNode must emit MissingCombatScriptTargetNode diagnostic.");
                Assert.True(diags.Any(d => d.Code == "UnknownTaskEntry" && d.TaskEntry == "Ghost.Entry"),
                    "Capability declaration for non-existent task entry must emit UnknownTaskEntry diagnostic.");

                // 2. Malformed JSON emits CapabilityJsonInvalid without crashing upstream interface.json loading
                File.WriteAllText(Path.Combine(tmpAssets, "data", "task_capabilities.json"), "{ invalid json");
                var malformedDoc = loader.Load(tmpAssets, "zh_cn", bypassCache: true);
                Assert.True(malformedDoc.CapabilityDiagnostics.Any(d => d.Code == "CapabilityJsonInvalid" && d.Severity == TaskCapabilityDiagnosticSeverity.Error),
                    "Malformed task_capabilities.json must emit CapabilityJsonInvalid error diagnostic.");

                // 3. Missing task_capabilities.json emits CapabilityFileMissing warning and preserves upstream interface.json compatibility
                File.Delete(Path.Combine(tmpAssets, "data", "task_capabilities.json"));
                var missingDoc = loader.Load(tmpAssets, "zh_cn", bypassCache: true);
                Assert.Equal(2, missingDoc.Tasks.Count);
                Assert.True(missingDoc.CapabilityDiagnostics.Any(d => d.Code == "CapabilityFileMissing" && d.Severity == TaskCapabilityDiagnosticSeverity.Warning),
                    "Missing task_capabilities.json must emit CapabilityFileMissing warning diagnostic.");
            }
            finally
            {
                if (Directory.Exists(tmpAssets)) Directory.Delete(tmpAssets, true);
            }
        });

        runner.Add("Interface.TaskCapabilities_ZeroHardcodedCombatOrDungeonEntryChecks", () =>
        {
            var optionCompilerPath = Path.Combine(repoRoot, "src", "Haa.Core", "Interface", "OptionCompiler.cs");
            var taskQueueVmPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "ViewModels", "TaskQueueViewModel.cs");

            var optionCompilerSrc = File.ReadAllText(optionCompilerPath);
            var taskQueueVmSrc = File.ReadAllText(taskQueueVmPath);

            Assert.False(optionCompilerSrc.Contains("Combat.Entry", StringComparison.Ordinal),
                "OptionCompiler.cs must not hardcode Combat.Entry.");
            Assert.False(optionCompilerSrc.Contains("Dungeon.Entry", StringComparison.Ordinal),
                "OptionCompiler.cs must not hardcode Dungeon.Entry.");
            Assert.False(taskQueueVmSrc.Contains("Combat.Entry", StringComparison.Ordinal),
                "TaskQueueViewModel.cs must not hardcode Combat.Entry.");
            Assert.False(taskQueueVmSrc.Contains("Dungeon.Entry", StringComparison.Ordinal),
                "TaskQueueViewModel.cs must not hardcode Dungeon.Entry.");
        });

        runner.Add("Interface.Architecture_ZeroConfigInterfaceNamespaceCycle", () =>
        {
            Assert.Equal("Haa.Core.Primitives", typeof(OptionValue).Namespace);

            static void CollectReferencedTypes(Type? type, HashSet<Type> seen)
            {
                if (type is null || !seen.Add(type))
                    return;

                if (type.HasElementType)
                    CollectReferencedTypes(type.GetElementType(), seen);

                if (type.IsGenericType)
                {
                    CollectReferencedTypes(type.GetGenericTypeDefinition(), seen);
                    foreach (var arg in type.GetGenericArguments())
                        CollectReferencedTypes(arg, seen);
                }
            }

            static List<string> FindForbiddenNamespaceRefs(Assembly asm, string sourceNamespace, params string[] forbiddenNamespaces)
            {
                var hits = new List<string>();
                const BindingFlags allMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

                foreach (var type in asm.GetTypes().Where(t => string.Equals(t.Namespace, sourceNamespace, StringComparison.Ordinal)))
                {
                    var referenced = new HashSet<Type>();
                    CollectReferencedTypes(type.BaseType, referenced);
                    foreach (var iface in type.GetInterfaces())
                        CollectReferencedTypes(iface, referenced);

                    foreach (var field in type.GetFields(allMembers))
                        CollectReferencedTypes(field.FieldType, referenced);

                    foreach (var prop in type.GetProperties(allMembers))
                        CollectReferencedTypes(prop.PropertyType, referenced);

                    foreach (var ctor in type.GetConstructors(allMembers))
                    {
                        foreach (var p in ctor.GetParameters())
                            CollectReferencedTypes(p.ParameterType, referenced);
                        var body = ctor.GetMethodBody();
                        if (body is not null)
                        {
                            foreach (var local in body.LocalVariables)
                                CollectReferencedTypes(local.LocalType, referenced);
                        }
                    }

                    foreach (var method in type.GetMethods(allMembers))
                    {
                        CollectReferencedTypes(method.ReturnType, referenced);
                        foreach (var p in method.GetParameters())
                            CollectReferencedTypes(p.ParameterType, referenced);
                        var body = method.GetMethodBody();
                        if (body is not null)
                        {
                            foreach (var local in body.LocalVariables)
                                CollectReferencedTypes(local.LocalType, referenced);
                        }
                    }

                    foreach (var refType in referenced)
                    {
                        if (refType.Namespace is not null &&
                            forbiddenNamespaces.Any(f => string.Equals(refType.Namespace, f, StringComparison.Ordinal)))
                        {
                            hits.Add($"{type.FullName} -> {refType.FullName}");
                        }
                    }
                }

                return hits;
            }

            var coreAsm = typeof(OptionCompiler).Assembly;
            var interfaceToConfig = FindForbiddenNamespaceRefs(coreAsm, "Haa.Core.Interface", "Haa.Core.Config");
            Assert.Equal(0, interfaceToConfig.Count,
                $"Haa.Core.Interface must have 0 references to Haa.Core.Config; found: {string.Join(", ", interfaceToConfig)}");

            var primitivesToCore = FindForbiddenNamespaceRefs(coreAsm, "Haa.Core.Primitives", "Haa.Core.Config", "Haa.Core.Interface");
            Assert.Equal(0, primitivesToCore.Count,
                $"Haa.Core.Primitives must be a leaf namespace; found: {string.Join(", ", primitivesToCore)}");

            var interfaceSrcFiles = Directory.GetFiles(Path.Combine(repoRoot, "src", "Haa.Core", "Interface"), "*.cs", SearchOption.AllDirectories);
            foreach (var file in interfaceSrcFiles)
            {
                var text = File.ReadAllText(file);
                Assert.False(text.Contains("Haa.Core.Config", StringComparison.Ordinal),
                    $"{Path.GetFileName(file)} must not reference Haa.Core.Config.");
            }

            var primitivesSrcFiles = Directory.GetFiles(Path.Combine(repoRoot, "src", "Haa.Core", "Primitives"), "*.cs", SearchOption.AllDirectories);
            foreach (var file in primitivesSrcFiles)
            {
                var text = File.ReadAllText(file);
                Assert.False(text.Contains("Haa.Core.Config", StringComparison.Ordinal) || text.Contains("Haa.Core.Interface", StringComparison.Ordinal),
                    $"{Path.GetFileName(file)} must remain a leaf namespace without Config/Interface references.");
            }

            Console.WriteLine($"    [Metric 3.3/NamespaceCycle] interfaceToConfigRefs={interfaceToConfig.Count} primitivesToCoreRefs={primitivesToCore.Count} optionValueNamespace={typeof(OptionValue).Namespace}");
        });
    }
}

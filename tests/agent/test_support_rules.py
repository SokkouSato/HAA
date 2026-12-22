"""Tests for v2 visual-programming support rules, safe expression scoring, and Info1/Info2 planning."""

from __future__ import annotations

import importlib.util
from pathlib import Path
import unittest

from agent_modules import ROOT


def _load_support_rules():
    spec = importlib.util.spec_from_file_location(
        "haa_test_support_rules", ROOT / "src/agent/utils/support_rules.py"
    )
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


sr = _load_support_rules()


class SupportRuleEngineTests(unittest.TestCase):
    def test_search_level_tab_planning(self):
        char_data = {"masakado": {"02": {"element": "world", "rarity": 5, "weapon": "slash"}}}

        r_free = sr.normalize_support_rule({"rule": {"search_level": "free"}})
        self.assertEqual(sr.plan_search_tabs(r_free, char_data), ["default"])

        r_pref = sr.normalize_support_rule({
            "rule": {
                "search_level": "preferred",
                "filters": [{"field": "character", "op": "eq", "value": "masakado", "variant_id": 2}],
            }
        })
        self.assertEqual(sr.plan_search_tabs(r_pref, char_data), ["default", "world"])

        r_all = sr.normalize_support_rule({
            "rule": {
                "search_level": "all",
                "filters": [{"field": "character", "op": "eq", "value": "masakado", "variant_id": 2}],
            }
        })
        tabs = sr.plan_search_tabs(r_all, char_data)
        self.assertEqual(len(tabs), 12)
        self.assertEqual(tabs[0], "default")
        self.assertEqual(tabs[1], "world")

    def test_required_info_views_detects_info1_and_info2(self):
        # HP + ATK only -> Info2 only
        r_hp_atk = sr.normalize_support_rule({
            "rule": {
                "filters": [
                    {"field": "HP", "op": "gte", "value": 8000},
                    {"field": "ATK", "op": "gte", "value": 7000},
                ],
                "sort": {"mode": "expression", "expression": "0.4 * HP + 0.6 * ATK"},
            }
        })
        self.assertEqual(sr.required_info_views(r_hp_atk), (False, True, False))

        # AR_Lv only + fail fallback -> Info1 only
        r_ar_only = sr.normalize_support_rule({
            "rule": {
                "filters": [{"field": "AR_Lv", "op": "gte", "value": 50}],
                "sort": {"mode": "ar_lv"},
                "fallback": "fail",
            }
        })
        self.assertEqual(sr.required_info_views(r_ar_only), (True, False, False))

        # Both AR_Lv and ATK -> both Info1 and Info2
        r_both = sr.normalize_support_rule({
            "rule": {
                "filters": [{"field": "AR_Lv", "op": "gte", "value": 10}],
                "sort": {"mode": "expression", "expression": "ATK + 500 * AR_Lv"},
            }
        })
        self.assertEqual(sr.required_info_views(r_both), (True, True, False))

    def test_safe_expression_evaluator_rejects_unsafe_code(self):
        cand = {"HP": 9000, "ATK": 8000, "Level": 80, "AR_Lv": 5, "is_friend": True}
        self.assertAlmostEqual(sr.eval_score_expression("0.4 * HP + 0.6 * ATK", cand), 8400.0)
        self.assertAlmostEqual(sr.eval_score_expression("max(HP, ATK) + AR_Lv * 100", cand), 9500.0)

        for bad in ("__import__('os').system('echo 1')", "open('x')", "unknown_var + 1"):
            with self.assertRaises(ValueError):
                sr.eval_score_expression(bad, cand)

    def test_select_masakado_highest_atk_and_weighted_hp_atk(self):
        cands = [
            {"character_name": "kyouma", "character_id": 2, "HP": 10000, "ATK": 9500, "Level": 80, "AR_Lv": 1, "is_friend": True},
            {"character_name": "masakado", "character_id": 2, "HP": 8200, "ATK": 7600, "Level": 80, "AR_Lv": 20, "is_friend": False},
            {"character_name": "masakado", "character_id": 2, "HP": 7500, "ATK": 8800, "Level": 85, "AR_Lv": 1, "is_friend": True},
        ]

        r1 = sr.normalize_support_rule({
            "rule": {
                "search_level": "all",
                "filters": [{"field": "character", "op": "eq", "value": "masakado", "variant_id": 2}],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        best1, _ = sr.select_best_by_rule(cands, r1)
        self.assertEqual(best1["ATK"], 8800)

        r2 = sr.normalize_support_rule({
            "rule": {
                "search_level": "all",
                "filters": [
                    {"field": "HP", "op": "gte", "value": 8000},
                    {"field": "ATK", "op": "gte", "value": 7000},
                ],
                "sort": {"mode": "expression", "expression": "0.4 * HP + 0.6 * ATK"},
                "fallback": "fail",
            }
        })
        best2, _ = sr.select_best_by_rule(cands, r2)
        self.assertEqual(best2["character_name"], "kyouma")

    def test_select_drop_ar_effect_and_fallback_modes(self):
        ar_data = {
            "ar_andvari_alberich": {"effect": {"coin": "self"}, "rarity": 4},
            "ar_other": {"effect": {}, "rarity": 3},
        }
        cands = [
            {"character_name": "masakado", "character_id": 2, "ATK": 9000, "HP": 8000, "ar_name": "ar_other", "AR": {"name": "ar_other", "matched": True}},
            {"character_name": "masakado", "character_id": 2, "ATK": 7200, "HP": 8100, "ar_name": "ar_andvari_alberich", "AR": {"name": "ar_andvari_alberich", "matched": True}},
        ]
        rule_coin = sr.normalize_support_rule({
            "rule": {
                "filters": [
                    {"field": "character", "op": "eq", "value": "masakado"},
                    {"field": "ar_effect", "op": "eq", "value": "coin"},
                ],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        best, _ = sr.select_best_by_rule(cands, rule_coin, ar_data)
        self.assertEqual(best["ar_name"], "ar_andvari_alberich")

        # No match + fallback=fail returns None; fallback=highest_atk picks 9000 ATK
        rule_impossible = sr.normalize_support_rule({
            "rule": {
                "filters": [{"field": "ATK", "op": "gte", "value": 99999}],
                "fallback": "fail",
            }
        })
        none_res, _ = sr.select_best_by_rule(cands, rule_impossible, ar_data)
        self.assertIsNone(none_res)

        rule_fallback = sr.normalize_support_rule({
            "rule": {
                "filters": [{"field": "ATK", "op": "gte", "value": 99999}],
                "fallback": "highest_atk",
            }
        })
        fb_res, _ = sr.select_best_by_rule(cands, rule_fallback, ar_data)
        self.assertEqual(fb_res["ATK"], 9000)

    def test_per_entry_is_and_or_not_logic(self):
        cands = [
            {"character_name": "masakado", "character_id": 2, "element": "world", "ATK": 9000, "HP": 8000},
            {"character_name": "kyouma", "character_id": 2, "element": "fire", "ATK": 9500, "HP": 8500},
            {"character_name": "sanzo", "character_id": 2, "element": "water", "ATK": 7000, "HP": 9200},
        ]
        # (is kyouma OR masakado) AND (not element=fire) -> must select masakado
        rule = sr.normalize_support_rule({
            "rule": {
                "filters": [
                    {"logic": "is", "field": "character", "op": "eq", "value": "kyouma"},
                    {"logic": "or", "field": "character", "op": "eq", "value": "masakado"},
                    {"logic": "not", "field": "element", "op": "eq", "value": "fire"},
                ],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        best, _ = sr.select_best_by_rule(cands, rule)
        self.assertIsNotNone(best)
        self.assertEqual(best["character_name"], "masakado")

        # Negated element should not be added to preferred search tabs
        rule_not_fire = sr.normalize_support_rule({
            "rule": {
                "search_level": "preferred",
                "filters": [{"logic": "not", "field": "element", "op": "eq", "value": "fire"}],
            }
        })
        self.assertEqual(sr.plan_search_tabs(rule_not_fire), ["default"])

    def test_numeric_search_level_1_to_12(self):
        r1 = sr.normalize_support_rule({"rule": {"search_level": 1}})
        self.assertEqual(sr.plan_search_tabs(r1), ["default"])

        r2 = sr.normalize_support_rule({"rule": {"search_level": 2}})
        self.assertEqual(sr.plan_search_tabs(r2), ["default", "fire"])

        r5 = sr.normalize_support_rule({"rule": {"search_level": "5"}})
        self.assertEqual(sr.plan_search_tabs(r5), ["default", "fire", "water", "wood", "light"])

        r12 = sr.normalize_support_rule({"rule": {"search_level": 99}})
        self.assertEqual(len(sr.plan_search_tabs(r12)), 12)
        self.assertEqual(sr.plan_search_tabs(r12)[-1], "infinity")

    def test_python_indented_rule_tree_and_new_fallbacks_and_abbrevs(self):
        # Clean English abbreviation variables (no dots/underscores)
        cand_full = {"HP": 9000, "ATK": 8000, "Level": 80, "Skill": 100, "S.A.Lv": 21, "AR_Lv": 50, "is_friend": True}
        self.assertAlmostEqual(
            sr.eval_score_expression("HP + ATK + LV + SKL + SA + ARLV + FRD * 10", cand_full),
            9000 + 8000 + 80 + 100 + 21 + 50 + 10,
        )

        # Indented tree test candidates
        cands = [
            {"character_name": "masakado", "ATK": 6000, "HP": 6000, "element": "world"},
            {"character_name": "horkeukamui", "ATK": 9000, "HP": 8500, "element": "water"},
            {"character_name": "other", "ATK": 8500, "HP": 7500, "element": "fire"},
            {"character_name": "weak", "ATK": 5000, "HP": 5000, "element": "wood"},
        ]

        # 1) A OR (B AND C):
        #    character=masakado (indent 0)
        #    OR ATK >= 8000 (indent 0)
        #      HP >= 8000 (indent 1)
        rule_a_or_bc = sr.normalize_support_rule({
            "rule": {
                "filters": [
                    {"indent": 0, "or": False, "not": False, "field": "character", "op": "eq", "value": "masakado"},
                    {"indent": 0, "or": True, "not": False, "field": "ATK", "op": "gte", "value": 8000},
                    {"indent": 1, "or": False, "not": False, "field": "HP", "op": "gte", "value": 8000},
                ],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        # masakado matches A; horkeukamui matches B&C (higher ATK=9000); other fails HP>=8000
        ok_flags = [sr.evaluate_filter_tree(c, rule_a_or_bc["filters"])[0] for c in cands]
        self.assertEqual(ok_flags, [True, True, False, False])

        # 2) (A OR B) AND C:
        #    character=masakado (indent 0)
        #      OR character=horkeukamui (indent 1)
        #    ATK >= 8000 (indent 0)
        rule_ab_and_c = sr.normalize_support_rule({
            "rule": {
                "filters": [
                    {"indent": 0, "or": False, "not": False, "field": "character", "op": "eq", "value": "masakado"},
                    {"indent": 1, "or": True, "not": False, "field": "character", "op": "eq", "value": "horkeukamui"},
                    {"indent": 0, "or": False, "not": False, "field": "ATK", "op": "gte", "value": 8000},
                ],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        ok_flags2 = [sr.evaluate_filter_tree(c, rule_ab_and_c["filters"])[0] for c in cands]
        self.assertEqual(ok_flags2, [False, True, False, False])

        # 3) NOT (A OR B) using pure group header:
        #    NOT (indent 0, field="")
        #      character=masakado (indent 1)
        #      OR element=fire (indent 1)
        rule_not_group = sr.normalize_support_rule({
            "rule": {
                "filters": [
                    {"indent": 0, "or": False, "not": True, "field": ""},
                    {"indent": 1, "or": False, "not": False, "field": "character", "op": "eq", "value": "masakado"},
                    {"indent": 1, "or": True, "not": False, "field": "element", "op": "eq", "value": "fire"},
                ],
                "fallback": "fail",
            }
        })
        ok_flags3 = [sr.evaluate_filter_tree(c, rule_not_group["filters"])[0] for c in cands]
        self.assertEqual(ok_flags3, [False, True, False, True])

        # 4) New fallbacks: best_score & first
        r_best_score = sr.normalize_support_rule({
            "rule": {
                "filters": [{"indent": 0, "field": "ATK", "op": "gte", "value": 99999}],
                "sort": {"mode": "hp"},
                "fallback": "best_score",
            }
        })
        best_s, _ = sr.select_best_by_rule(cands, r_best_score)
        self.assertEqual(best_s["character_name"], "horkeukamui")

        r_first = sr.normalize_support_rule({
            "rule": {
                "filters": [{"indent": 0, "field": "ATK", "op": "gte", "value": 99999}],
                "fallback": "first",
            }
        })
        best_f, _ = sr.select_best_by_rule(cands, r_first)
        self.assertEqual(best_f["character_name"], "masakado")

    def test_custom_regex_filter_expression_end_to_end(self):
        char_data = {
            "masakado": {"02": {"element": "world"}},
            "horkeukamui": {"01": {"element": "water"}},
            "kimunkamui": {"02": {"element": "fire"}},
        }
        ar_data = {
            "ar_andvari_alberich": {"effect": {"coin": "self"}},
            "ar_flower_boost": {"effect": {"flower": "self"}},
            "ar_plain": {"effect": {}},
        }
        cands = [
            {"character_name": "masakado", "ATK": 8500, "HP": 6500, "Level": 80, "AR_Lv": 10, "ar_name": "ar_plain"},
            {"character_name": "horkeukamui", "ATK": 8100, "HP": 7800, "Level": 70, "AR_Lv": 30, "ar_name": "ar_andvari_alberich"},
            {"character_name": "kimunkamui", "ATK": 5000, "HP": 5000, "Level": 65, "AR_Lv": 1, "ar_name": "ar_flower_boost"},
        ]

        # Regex on CHAR + AR effect + ARLV
        rule_rx = sr.normalize_support_rule({
            "rule": {
                "custom_filter": True,
                "filter_expression": 'CHAR ~= "masakado|horkeukamui" && AREFF ~= "coin|flower" && ARLV >= 20',
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        self.assertEqual(sr.required_info_views(rule_rx), (True, True, False))
        targets = sr.extract_target_characters(rule_rx, char_data)
        self.assertEqual({t["name"] for t in targets}, {"masakado", "horkeukamui"})
        ar_targets = sr.resolve_ar_filter_names(rule_rx, ar_data)
        self.assertEqual(ar_targets, {"ar_andvari_alberich", "ar_flower_boost"})

        best, _ = sr.select_best_by_rule(cands, rule_rx, ar_data)
        self.assertIsNotNone(best)
        self.assertEqual(best["character_name"], "horkeukamui")

        # Exact boolean expression from user's 3-image example: (ATK >= 8000 && !(HP < 7000)) || LV >= 75
        rule_bool = sr.normalize_support_rule({
            "rule": {
                "custom_filter": True,
                "filter_expression": "(ATK >= 8000 && !(HP < 7000)) || LV >= 75",
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        flags = [sr.eval_filter_expression(rule_bool["filter_expression"], c, ar_data) for c in cands]
        self.assertEqual(flags, [True, True, False])

    def test_fast_filter_override_and_support_log_formatting(self):
        import sys
        from types import SimpleNamespace as NS
        import numpy as np
        from unittest.mock import MagicMock, patch
        from agent_modules import load_agent_module

        sys.path.insert(0, str(ROOT / "src/agent"))
        from utils import avatar_identifier as ai

        # 1. Clean formatted log with Chinese character name (no 任意(-) / AR=- / AR_Lv=0 noise)
        best = {
            "character_name": "masakado",
            "character_id": 2,
            "tab": "wood",
            "_scan_page": 1,
            "Level": 82,
            "HP": 10097,
            "ATK": 8153,
            "AR_Lv": 0,
            "ar_name": "",
        }
        is_fb, msg = ai.format_support_selection_log(best, "命中规则（评分=8930.6，共 28/44 个符合）")
        self.assertFalse(is_fb)
        self.assertIn("已选助战：平将门 #02（木 / 第2页）", msg)
        self.assertIn("Lv.82 / HP 10097 / ATK 8153（评分 8930.6 / 命中 28/44）", msg)
        self.assertNotIn("AR_Lv", msg)
        self.assertNotIn("任意", msg)

        # Fallback formatting with AR card
        fb_best = {
            "character_name": "horkeukamui",
            "character_id": 1,
            "tab": "default",
            "_scan_page": 0,
            "Level": 70,
            "HP": 8499,
            "ATK": 5148,
            "AR_Lv": 25,
            "ar_name": "ar_coin",
        }
        is_fb2, msg2 = ai.format_support_selection_log(
            fb_best,
            "无完全匹配，已按排序规则兜底选取最优（评分=6488.4）",
            ar_data={"ar_coin": {"jp_rawname": "金币AR"}},
        )
        self.assertTrue(is_fb2)
        self.assertIn("兜底助战：狼神神威 #01（FREE / 第1页 / 按排序最优兜底）", msg2)
        self.assertIn("AR 金币AR Lv.25", msg2)

        # 2. select_support_fast=True overrides JSON search_level=6 & max_pages=4 to ONLY page 1 FREE
        shared = NS(select_support_fast=True)
        mod = load_agent_module(
            "agent/custom/action/select_support.py",
            info_share=shared,
            act_mgr=NS(if_bottom=lambda last, cur: bool(cur) and cur != last, normalize_template_path=lambda p: p),
            proj_path=NS(AUTO_COMBAT_DIR=ROOT / "assets/data/auto_combat", UI_FILE="ui.json", CHAR_FILE="char.json"),
            data_io=NS(read_data=lambda _: {}),
        )
        action = mod.SelectSupport()
        ctx = MagicMock()
        ctx.tasker.stopping = False
        fake_frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx.tasker.controller.cached_image = fake_frame
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = None
        ctx.tasker.controller.post_click.return_value.wait.return_value = None

        clicked_tabs: list[str] = []
        swipes: list[bool] = []
        sample_card = {
            "Level": 80, "Skill": 100, "S.A.Lv": 10, "HP": 9000, "ATK": 8500, "AR_Lv": 0,
            "character_name": "masakado", "character_id": 2, "ar_name": "",
            "box": [730, 210, 220, 90], "_band": [190, 320], "_identity": {"player": "p1", "HP": 9000, "ATK": 8500, "Level": 80},
        }
        rule = sr.normalize_support_rule({
            "rule": {
                "search_level": 6,
                "max_pages_per_tab": 4,
                "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                "sort": {"mode": "atk"},
            }
        })
        with (
            patch.object(action, "_click_support_tab", side_effect=lambda c, t, element=None: (clicked_tabs.append(element or ""), True)[1]),
            patch.object(action, "_ensure_info_view", return_value=True),
            patch.object(action, "_scan_live_page_cards", return_value=([dict(sample_card)], ["p1"])),
            patch.object(action, "_swipe_support_list", side_effect=lambda c, down=True: swipes.append(down)),
            patch.object(action, "_identify_winner_card_if_needed"),
        ):
            ok = action._run_v2_rule(ctx, rule, {})
        self.assertTrue(ok)
        self.assertEqual(clicked_tabs, ["default"])
        self.assertEqual(swipes, [])

    def test_golden_formula_suite_matches_csharp_semantics(self):
        import json
        import math

        golden_path = ROOT / "tests" / "shared" / "support_formula_golden.json"
        self.assertTrue(golden_path.exists(), f"Golden suite missing: {golden_path}")
        data = json.loads(golden_path.read_text(encoding="utf-8"))
        tolerance = float(data["tolerance"])
        default_stats = dict(data["defaultStats"])
        expected_aliases = dict(data["expectedAliases"])

        # 1. Verify exact alias table parity (23 entries).
        self.assertEqual(sr._VAR_ALIASES, expected_aliases)

        # 2. Verify every golden case.
        total = 0
        passed = 0
        failures: list[str] = []
        for case in data["cases"]:
            total += 1
            cid = case["id"]
            expr = case["expr"]
            expect_valid = bool(case["valid"])
            stats = dict(case.get("stats", default_stats))

            try:
                score = sr.eval_score_expression(expr, stats)
                actual_valid = True
                err = ""
            except ValueError as exc:
                score = 0.0
                actual_valid = False
                err = str(exc)
            except Exception as exc:  # Must never leak TypeError/SyntaxError/ZeroDivisionError
                failures.append(f"{cid}: expr={expr!r} raised {type(exc).__name__}: {exc}")
                continue

            if actual_valid != expect_valid:
                failures.append(
                    f"{cid}: expr={expr!r} expected valid={expect_valid}, got valid={actual_valid} (err={err!r}, score={score})"
                )
                continue

            if expect_valid:
                expected_score = float(case["expected"])
                if abs(score - expected_score) > tolerance:
                    failures.append(f"{cid}: expr={expr!r} expected score={expected_score}, got {score}")
                    continue
                if expected_score == 0.0 and math.copysign(1.0, score) < 0:
                    failures.append(f"{cid}: expr={expr!r} produced negative zero -0.0")
                    continue
                if "usedVariables" in case:
                    expected_used = {v.lower() for v in case["usedVariables"]}
                    try:
                        actual_used = {v.lower() for v in sr.extract_expression_variables(expr)}
                    except Exception as exc:
                        failures.append(f"{cid}: extract_expression_variables({expr!r}) raised {type(exc).__name__}: {exc}")
                        continue
                    if actual_used != expected_used:
                        failures.append(f"{cid}: expr={expr!r} expected used={sorted(expected_used)}, got {sorted(actual_used)}")
                        continue
            elif not err.strip():
                failures.append(f"{cid}: expr={expr!r} invalid result missing error message")
                continue

            passed += 1

        mismatches = total - passed
        print(f"[Metric 3.2/GoldenFormula] cases={total} passed={passed} mismatches={mismatches}")
        self.assertEqual(mismatches, 0, "\n".join(failures))

    def test_extract_referenced_fields_ast_and_aliases(self):
        # P0-3: AST-level field extraction must resolve all S.A.Lv / Skill / is_friend aliases accurately
        r_sa_expr = sr.normalize_support_rule({
            "rule": {
                "custom_filter": True,
                "filter_expression": "sa >= 50 && atk >= 7000",
                "sort": {"mode": "atk"},
            }
        })
        self.assertEqual(sr.extract_referenced_fields(r_sa_expr), {"S.A.Lv", "ATK"})

        r_salv_score = sr.normalize_support_rule({
            "rule": {
                "filters": [{"field": "ATK", "op": "gte", "value": 5000}],
                "sort": {"mode": "expression", "expression": "salv * 100 + atk"},
                "fallback": "fail",
            }
        })
        self.assertEqual(sr.extract_referenced_fields(r_salv_score), {"S.A.Lv", "ATK"})

        r_weighted = sr.normalize_support_rule({
            "rule": {
                "sort": {"mode": "weighted", "weights": {"sa_lv": 5, "skl": 2, "hp": 0}},
                "fallback": "fail",
            }
        })
        self.assertEqual(sr.extract_referenced_fields(r_weighted), {"S.A.Lv", "Skill"})

        r_raw_aliases = {
            "filters": [
                {"field": "sal", "op": "gte", "value": 10},
                {"field": "s_a_lv", "op": "lte", "value": 100},
                {"field": "skl", "op": "gte", "value": 80},
            ],
            "sort": {"mode": "atk"},
            "fallback": "fail",
        }
        self.assertEqual(sr.extract_referenced_fields(r_raw_aliases), {"S.A.Lv", "Skill", "ATK"})

        # Default friend_mode='prefer_friend' must NOT force is_friend full-OCR
        r_default_atk = sr.normalize_support_rule({
            "rule": {
                "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                "sort": {"mode": "atk"},
            }
        })
        self.assertEqual(sr.extract_referenced_fields(r_default_atk), {"ATK"})
        self.assertNotIn("is_friend", sr.extract_referenced_fields(r_default_atk))

        # Explicit only_friend / frd expression / is_friend filter MUST include is_friend
        r_only_friend = sr.normalize_support_rule({"rule": {"friend_mode": "only_friend", "sort": {"mode": "atk"}}})
        self.assertIn("is_friend", sr.extract_referenced_fields(r_only_friend))

        r_frd_expr = sr.normalize_support_rule({
            "rule": {
                "custom_filter": True,
                "filter_expression": "frd && lv >= 70",
                "sort": {"mode": "atk"},
            }
        })
        self.assertEqual(sr.extract_referenced_fields(r_frd_expr), {"is_friend", "Level", "ATK"})

        r_frd_score = sr.normalize_support_rule({
            "rule": {
                "sort": {"mode": "expression", "expression": "ATK + FRD * 1000"},
                "fallback": "fail",
            }
        })
        self.assertEqual(sr.extract_referenced_fields(r_frd_score), {"ATK", "is_friend"})


if __name__ == "__main__":
    unittest.main()

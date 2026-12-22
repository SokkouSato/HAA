"""Issue #4: no-match selection must not poison later action invocations."""

import importlib.util
import json
from pathlib import Path
import sys
from types import ModuleType, SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

from agent_modules import ROOT, load_agent_module


def load_timeout():
    # Use the real shared timer without importing the runtime logger/config.
    logger_module = ModuleType("support_test_utils.logger")
    logger_module.logger = Mock()
    spec = importlib.util.spec_from_file_location(
        "support_test_utils.timeout", ROOT / "src/agent/utils/timeout.py")
    module = importlib.util.module_from_spec(spec)
    with patch.dict(sys.modules, {"support_test_utils.logger": logger_module}):
        spec.loader.exec_module(module)
    return module


class SelectSupportTests(unittest.TestCase):
    def setUp(self):
        self.timeout = load_timeout()
        self.shared = NS(select_support_fast=True)
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=self.shared)
        self.module = load_agent_module(
            "agent/custom/action/select_support.py", info_share=self.shared,
            act_mgr=helper.act_mgr, timeout_mgr=self.timeout.timeout_mgr,
            proj_path=NS(AUTO_COMBAT_DIR="unused", UI_FILE="unused",
                         CHAR_FILE="unused", IMAGE_DIR=Path("unused")))
        self.module.match_mgr.group_info.return_value = (["first"], [[45, 190, 400, 150]])
        self.module.match_mgr.merge_res_dicts.side_effect = lambda old, new: {**old, **new}
        self.action = self.module.SelectSupport()
        self.ctx = Mock()
        self.miss = NS(box=None, best_result=None)
        self.ctx.run_recognition.return_value = self.miss
        self.argv = NS(node_name="Global.AutoCombat.SelectSupport", custom_action_param=json.dumps({
            "ATK": "", "HP": "", "Level": "", "Skill": "", "name": "", "id": 0}))

    def run_at(self, now):
        with patch.object(self.timeout.time, "time", return_value=now):
            return self.action.run(self.ctx, self.argv)

    def assert_clean(self):
        self.assertNotIn(self.argv.node_name, self.timeout.timeout_mgr._monitoring_tasks)

    def set_match(self):
        box = [100, 200, 40, 40]
        detail = {"kyouma": {"02": {"res_1": {"box": box, "Level": "70", "ATK": "9000"}}}}
        result = NS(box=box, best_result=NS(detail=detail))
        self.argv.custom_action_param = json.dumps({"name": "kyouma", "id": 2})
        self.ctx.run_recognition.return_value = result
        return result

    def test_no_match_retries_after_timeout_window_in_both_modes(self):
        # Same action instance and real timer, as in the Android Agent process.
        for fast, now in [(True, 1000), (True, 1843.868), (False, 2046.395)]:
            with self.subTest(fast=fast, now=now):
                self.shared.select_support_fast = fast
                before = self.ctx.run_recognition.call_count
                self.assertFalse(self.run_at(now))
                self.assertGreater(self.ctx.run_recognition.call_count, before)
                self.assert_clean()
        self.module.logger.exception.assert_not_called()
        self.ctx.tasker.controller.post_click.assert_not_called()

    def test_success_after_previous_no_match(self):
        self.assertFalse(self.run_at(1000))
        self.set_match()
        self.assertTrue(self.run_at(1843.868))
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def test_normal_matching_still_clicks_in_both_modes(self):
        self.set_match()
        for fast in (True, False):
            with self.subTest(fast=fast):
                self.shared.select_support_fast = fast
                self.ctx.tasker.controller.post_click.reset_mock()
                self.assertTrue(self.run_at(1000))
                self.ctx.tasker.controller.post_click.assert_called_once()
                self.assert_clean()

    def test_json_support_configuration_still_works(self):
        self.set_match()
        self.argv.custom_action_param = json.dumps("default.json")
        self.module.data_io.find_target_files.return_value = {
            "team": {"SUPPORT": {"name": "kyouma", "id": 2}}}
        self.assertTrue(self.run_at(1000))
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def set_element_filter(self):
        self.argv.custom_action_param = json.dumps({"name": "kyouma", "id": 2})
        self.action.CHAR_DATA = {"kyouma": {"02": {"element": "fire"}}}
        self.action.UI_DATA = {"support": {"fire": "fight/support/support_fire.png"}}

    def test_element_fallback_no_match_is_clean(self):
        self.set_element_filter()
        for fast in (True, False):
            with self.subTest(fast=fast):
                self.shared.select_support_fast = fast
                self.assertFalse(self.run_at(1000))
                self.assert_clean()
        self.module.logger.exception.assert_not_called()
        self.ctx.tasker.controller.post_click.assert_not_called()

    def test_element_fallback_match_still_clicks(self):
        hit = self.set_match()
        self.set_element_filter()
        self.ctx.run_recognition.side_effect = [self.miss, self.miss, hit]
        self.module.match_mgr.group_info.side_effect = [
            (["first"], []), (["first"], []), (["filtered"], [[45, 190, 400, 150]])]
        self.assertTrue(self.run_at(1000))
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def test_recognition_exception_returns_failure_and_allows_retry(self):
        self.ctx.run_recognition.side_effect = RuntimeError("recognition failed")
        self.assertFalse(self.run_at(1000))
        self.assert_clean()
        self.module.logger.exception.assert_called_once()
        self.ctx.tasker.controller.post_click.assert_not_called()
        self.ctx.run_recognition.side_effect = None
        self.set_match()
        self.assertTrue(self.run_at(1843.868))
        self.assert_clean()

    def test_invalid_json_returns_failure_and_cleans_timer(self):
        self.argv.custom_action_param = "{invalid"
        self.assertFalse(self.run_at(1000))
        self.assert_clean()
        self.ctx.tasker.controller.post_click.assert_not_called()

    def test_expired_timer_is_cleared_on_failure(self):
        self.timeout.timeout_mgr._monitoring_tasks[self.argv.node_name] = 1000
        self.assertFalse(self.run_at(1843.868))
        self.assert_clean()
        self.ctx.run_recognition.assert_not_called()
        self.set_match()
        self.assertTrue(self.run_at(1850))
        self.assert_clean()

    def test_empty_filter_fields_are_skipped_and_multi_page_composite_scoring_picks_best(self):
        # 用户只填 ATK，其余字段留空；开启 fast 模式仍会扫多页并按属性克制 + 战力择优
        self.action.UI_DATA = {
            "support": {
                "default": "fight/support/support_default.png",
                "water": "fight/support/support_water.png",
            }
        }
        self.shared.select_support_fast = True
        self.shared.current_quest_name = "突破界限的试炼·火 (3)"
        self.argv.custom_action_param = json.dumps({
            "name": "", "id": "", "AR": "", "Level": "", "Skill": "", "HP": "", "ATK": "2000"
        })

        def ocr_card(level, atk, y):
            return NS(
                box=[730, y, 250, 140],
                best_result=NS(text=atk),
                all_results=[
                    NS(text="Level", box=[740, y + 10, 50, 20]),
                    NS(text="Skill/S.A.Lv", box=[740, y + 40, 80, 20]),
                    NS(text="HP", box=[740, y + 70, 30, 20]),
                    NS(text="ATK", box=[740, y + 100, 40, 20]),
                ],
                filtered_results=[
                    NS(text=f"{level}/{level}", box=[850, y + 10, 45, 20]),
                    NS(text="100/1", box=[850, y + 40, 45, 20]),
                    NS(text="8000", box=[850, y + 70, 45, 20]),
                    NS(text=atk, box=[855, y + 100, 50, 20]),
                ],
            )

        self.action._relocate_selected_box = lambda ctx: [730, 175, 250, 140]
        self.module.match_mgr.group_info.side_effect = [
            (["p0"], [[45, 175, 400, 150]]),
            (["p1"], [[45, 175, 400, 150]]),
            (["p2"], [[45, 175, 400, 150]]),
        ]
        self.ctx.run_recognition.side_effect = [
            self.miss, ocr_card("35", "1800", 175),
            self.miss, ocr_card("80", "4500", 175),
            self.miss, ocr_card("65", "3200", 175),
        ]
        self.assertTrue(self.run_at(1000))
        # 验证优中选优选中了第1页的80级4500攻水属性助战，且优先切到了 water 克制属性页
        templates = [
            c.kwargs["pipeline_override"]["UtilsTemplateMatch"]["recognition"]["param"]["template"]
            for c in self.ctx.run_task.call_args_list
        ]
        self.assertEqual(templates[0], "fight/support/support_water.png")
        self.assertEqual(self.action.swipe_time, 1)
        self.ctx.tasker.controller.post_click.assert_called_once()
        self.assert_clean()

    def test_choose_best_prefers_counter_element_and_skips_blank_limits(self):
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=self.shared)
        results = {
            "_any": {
                "00": {
                    "res_0": {"Level": 70, "ATK": 3000, "HP": 9000, "Skill": 100, "S.A.Lv": 1, "element": "wood"},
                    "res_1": {"Level": 70, "ATK": 3000, "HP": 9000, "Skill": 100, "S.A.Lv": 1, "element": "water"},
                }
            }
        }
        picked = helper.act_mgr.choose_best(
            results,
            {"ATK": 2000, "Level": "", "AR": ""},
            ["ATK"],
            mode="best",
            preferred_element="water",
        )
        self.assertEqual(picked, "res_1")

    def test_choose_best_highest_atk_prefers_max_atk_over_level_and_element(self):
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=self.shared)
        results = {
            "_any": {
                "00": {
                    "res_0": {"Level": 90, "ATK": 5100, "HP": 12000, "Skill": 100, "S.A.Lv": 10, "element": "water"},
                    "res_1": {"Level": 70, "ATK": 7221, "HP": 6862, "Skill": 100, "S.A.Lv": 1, "element": "fire"},
                }
            }
        }
        picked = helper.act_mgr.choose_best(
            results,
            {"ATK": "", "Level": ""},
            [],
            mode="highest_atk",
            preferred_element="water",
        )
        self.assertEqual(picked, "res_1")

    def test_choose_best_highest_atk_does_not_use_composite_tiebreakers(self):
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=self.shared)
        results = {
            "_any": {
                "00": {
                    # 先扫描到的同 ATK 卡片应保持优先，不能因等级/属性综合分更高而换成 res_1。
                    "res_0": {"Level": 60, "ATK": 7000, "HP": 6000, "Skill": 80, "S.A.Lv": 1, "element": "fire"},
                    "res_1": {"Level": 90, "ATK": 7000, "HP": 12000, "Skill": 100, "S.A.Lv": 10, "element": "water"},
                }
            }
        }
        picked = helper.act_mgr.choose_best(
            results,
            {},
            [],
            mode="highest_atk",
            preferred_element="water",
        )
        self.assertEqual(picked, "res_0")

    def test_default_fast_selection_uses_highest_atk_end_to_end(self):
        class _FakeArray:
            shape = (720, 1280, 3)

        self.ctx.tasker.controller.cached_image = _FakeArray()
        candidates = [
            {"box": [730, 175, 220, 140], "Level": 90, "ATK": 5100,
             "HP": 12000, "Skill": 100, "S.A.Lv": 10, "element": "water"},
            {"box": [730, 335, 220, 140], "Level": 70, "ATK": 7221,
             "HP": 6862, "Skill": 100, "S.A.Lv": 1, "element": "fire"},
        ]

        def fake_page_scan(_context, _image, _support, _element, page, _global_idx):
            page_index = page // 3
            if page_index >= len(candidates):
                return [], [f"p{page_index}"]
            return [dict(candidates[page_index])], [f"p{page_index}"]

        # 默认参数 select_mode=best + fast=True，实际必须进入 highest_atk，而非综合评分。
        self.shared.select_support_fast = True
        with patch.object(self.action, "_scan_live_page_cards", side_effect=fake_page_scan):
            selected = self.action._scan_and_select_support(
                self.ctx, {}, [], "best", [45, 190, 400, 530],
                preferred_element="water",
            )
        self.assertTrue(selected)
        self.assertEqual(self.action.raw_box, candidates[1]["box"])
        self.assertEqual(self.action.swipe_time, 1)

    def test_live_page_scan_skips_no_member_keeps_no_equipment_and_targets_card_body(self):
        class _FakeArray:
            shape = (720, 1280, 3)

        fake_img = _FakeArray()
        self.ctx.tasker.controller.cached_image = fake_img
        ocr_items = [
            # Card 1 (y=170..325): NO MEMBER -> must be skipped
            NS(text="ひろ", box=[45, 195, 81, 43]),
            NS(text="RANK", box=[62, 250, 47, 20]),
            NS(text="55", box=[58, 270, 58, 42]),
            NS(text="NO", box=[518, 222, 39, 20]),
            NS(text="MEMBER", box=[492, 251, 89, 19]),
            NS(text="Level", box=[730, 197, 59, 24]),
            # Card 2 (y=335..495): NO EQUIPMENT -> valid card with Skill OCR typo Skil/.A.Lv
            NS(text="渡渡鳥", box=[45, 360, 120, 45]),
            NS(text="RANK", box=[62, 413, 47, 20]),
            NS(text="103", box=[58, 435, 60, 40]),
            NS(text="EQUIPMENT", box=[609, 411, 107, 21]),
            NS(text="NO", box=[645, 389, 37, 23]),
            NS(text="Level", box=[730, 360, 60, 25]),
            NS(text="80/90", box=[827, 360, 59, 26]),
            NS(text="Skil/.A.Lv", box=[730, 390, 82, 24]),
            NS(text="100/1", box=[829, 390, 58, 26]),
            NS(text="HP", box=[730, 419, 38, 27]),
            NS(text="12136", box=[825, 419, 62, 26]),
            NS(text="ATK", box=[730, 450, 47, 26]),
            NS(text="6540", box=[834, 450, 53, 27]),
        ]
        self.ctx.run_recognition.return_value = NS(all_results=ocr_items, filtered_results=ocr_items)
        cards, fps = self.action._scan_live_page_cards(self.ctx, fake_img, None, "water", 0, 0)
        self.assertEqual(fps, ["ひろ", "渡渡鳥"])
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0]["Level"], 80)
        self.assertEqual(cards[0]["Skill"], 100)
        self.assertEqual(cards[0]["S.A.Lv"], 1)
        self.assertEqual(cards[0]["HP"], 12136)
        self.assertEqual(cards[0]["ATK"], 6540)
        # Click box must target the card body [730..950], never the SUPPORT inspect button [1120+]
        self.assertEqual(cards[0]["box"][0], 730)
        self.assertLess(cards[0]["box"][0] + cards[0]["box"][2], 1000)

    def test_live_support_tab_skips_when_active_or_clicks_exact_element_x(self):
        class _FakeArray:
            shape = (720, 1280, 3)

        fake_img = _FakeArray()
        self.ctx.tasker.controller.cached_image = fake_img
        self.ctx.run_recognition.return_value = NS(all_results=[NS(text="选择属性 水", box=[18, 100, 80, 30])])
        self.assertTrue(self.action._click_support_tab(self.ctx, "fight/support/support_water.png", element="water"))
        self.ctx.tasker.controller.post_click.assert_not_called()

        self.ctx.run_recognition.return_value = NS(all_results=[NS(text="FREE", box=[38, 125, 40, 35])])
        with patch.object(self.action, "_wait_support_ready"):
            self.assertTrue(self.action._click_support_tab(self.ctx, "fight/support/support_water.png", element="water"))
        self.ctx.tasker.controller.post_click.assert_called_once_with(278, 131)

    def test_group_avatar_info_skips_default_kyouma_when_param_empty(self):
        recutils_helper = load_agent_module(
            "agent/custom/reco/recutils.py",
            info_share=self.shared,
            proj_path=NS(
                AUTO_COMBAT_DIR="unused",
                UI_FILE="unused",
                CHAR_FILE="unused",
                CHAR_LOWSTAR_FILE="unused",
                AR_FILE="unused",
                IMAGE_DIR=Path("unused"),
            ),
        )
        reco = recutils_helper.GroupAvatarInfo()
        res_none = reco.analyze(self.ctx, NS(image=object(), custom_recognition_param="null"))
        res_empty = reco.analyze(self.ctx, NS(image=object(), custom_recognition_param="{}"))
        self.assertIsNone(res_none.box)
        self.assertIsNone(res_empty.box)
        self.ctx.run_recognition.assert_not_called()

    def test_v2_rule_p03_sa_aliases_require_ocr_while_plain_atk_stays_fast(self):
        import numpy as np

        sr = self.module.support_rules
        fake_frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.ctx.tasker.stopping = False
        self.ctx.tasker.controller.cached_image = fake_frame
        self.ctx.tasker.controller.post_screencap.return_value.wait.return_value = None
        self.ctx.tasker.controller.post_click.return_value.wait.return_value = None
        self.shared.select_support_fast = True

        sample_card = {
            "Level": 80, "Skill": 100, "S.A.Lv": 80, "HP": 9000, "ATK": 8500, "AR_Lv": 0,
            "box": [730, 210, 220, 90], "_band": [190, 320],
            "_identity": {"player": "p1", "HP": 9000, "ATK": 8500, "Level": 80},
        }

        for label, raw_rule, expect_require_ocr in [
            ("sa_filter", {"custom_filter": True, "filter_expression": "sa >= 50", "sort": {"mode": "atk"}}, True),
            ("salv_score", {"sort": {"mode": "expression", "expression": "salv * 100 + atk"}}, True),
            ("plain_atk", {"filters": [{"field": "ATK", "op": "gte", "value": 8000}], "sort": {"mode": "atk"}}, False),
        ]:
            with self.subTest(case=label):
                seen_hints = []

                def fake_scan(_ctx, _img, hint, _tab, _poff, _gidx):
                    seen_hints.append(hint)
                    return [dict(sample_card)], ["p1"]

                rule = sr.normalize_support_rule({"rule": raw_rule})
                with (
                    patch.object(self.action, "_click_support_tab", return_value=True),
                    patch.object(self.action, "_ensure_info_view", return_value=True),
                    patch.object(self.action, "_scan_live_page_cards", side_effect=fake_scan),
                    patch.object(self.action, "_identify_winner_card_if_needed"),
                ):
                    self.assertTrue(self.action._run_v2_rule(self.ctx, rule, {}))
                self.assertEqual(len(seen_hints), 1)
                if expect_require_ocr:
                    self.assertEqual(seen_hints[0], {"_require_ocr": True})
                else:
                    self.assertIsNone(seen_hints[0])

    def test_relocate_selected_box_routes_by_info_view_mode(self):
        import numpy as np

        fake_frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        self.ctx.tasker.controller.cached_image = fake_frame
        self.ctx.tasker.controller.post_screencap.return_value.wait.return_value = None

        # info1 mode must call _scan_info1_fields (NEVER _scan_live_page_cards) and match by Level + AR_Lv
        self.action._best_identity = {"player": "", "Level": 85, "AR_Lv": 50}
        info1_card = {
            "box": [730, 350, 220, 90],
            "_identity": {"player": "I1_85_50_10", "Level": 85, "AR_Lv": 50},
        }
        with (
            patch.object(self.action, "_scan_info1_fields", return_value=([info1_card], ["I1_85_50_10"])) as m_i1,
            patch.object(self.action, "_scan_live_page_cards") as m_i2,
        ):
            box1 = self.action._relocate_selected_box(self.ctx, view_mode=1)
        self.assertEqual(box1, [730, 350, 220, 90])
        m_i1.assert_called_once()
        m_i2.assert_not_called()

        # info2 mode must call _scan_live_page_cards and match by HP + ATK + Level
        self.action._best_identity = {"player": "", "Level": 85, "HP": 11240, "ATK": 12568}
        info2_card = {
            "box": [730, 198, 220, 90],
            "_identity": {"player": "F85_11240_12568_10", "Level": 85, "HP": 11240, "ATK": 12568},
        }
        with (
            patch.object(self.action, "_scan_info1_fields") as m_i1b,
            patch.object(self.action, "_scan_live_page_cards", return_value=([info2_card], ["F85_11240_12568_10"])) as m_i2b,
        ):
            box2 = self.action._relocate_selected_box(self.ctx, view_mode=2)
        self.assertEqual(box2, [730, 198, 220, 90])
        m_i2b.assert_called_once()
        m_i1b.assert_not_called()


if __name__ == "__main__":
    unittest.main()

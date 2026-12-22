"""Tests for target-AP stamina potion OCR parsing, Mini->Half->All priority, and safety guards."""

import json
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock

import numpy as np
from maa.define import Rect
from agent_modules import load_agent_module


def _ocr_box(text, box):
    return NS(text=text, box=box)


def _dialog_ocr_results(mini=0, half=7, full=8, stone=89, mini_ap=10, half_ap=36, full_ap=72):
    items = [
        _ocr_box("体力不足。是否要使用道具恢复体力？", [420, 165, 440, 34]),
        _ocr_box(f"使用转光石，体力+{full_ap}（剩余{stone}个）", [455, 255, 360, 32]),
        _ocr_box(f"使用全体力补充液，体力+{full_ap}（剩余{full}个）", [445, 342, 410, 32]),
        _ocr_box(f"使用半体力补充液，体力+{half_ap}（剩余{half}个）", [445, 428, 410, 32]),
        _ocr_box(f"使用1个微体力补充液，体力+{mini_ap}（剩余{mini}个）", [440, 514, 430, 32]),
    ]
    return NS(best_result=items[0], filtered_results=items, all_results=items)


class CombatDrinkTargetApTests(unittest.TestCase):
    def setUp(self):
        self.shared = NS(
            current_lang="cn",
            IGNORE_LIST=[],
            drink_times=dict(All=0, Half=0, Mini=0, Ranpoil=0),
        )
        self.module = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
        )
        self.action = self.module.CombatDrink()
        self.context = Mock()
        self.context.tasker.stopping = False
        self.context.run_action.return_value = NS(success=True)
        self.context.run_task.return_value = NS(status=NS(succeeded=True))

    def test_parse_figure3_cn_dialog_excludes_stone_and_computes_inventory(self):
        ocr_res = _dialog_ocr_results(mini=0, half=7, full=8, stone=89)
        inv = self.module.parse_stamina_dialog(ocr_res.filtered_results)

        self.assertEqual(set(inv.keys()), {"Mini", "Half", "All"})
        self.assertEqual(inv["Mini"]["remaining"], 0)
        self.assertEqual(inv["Mini"]["restore_ap"], 10)
        self.assertEqual(inv["Half"]["remaining"], 7)
        self.assertEqual(inv["Half"]["restore_ap"], 36)
        self.assertEqual(inv["All"]["remaining"], 8)
        self.assertEqual(inv["All"]["restore_ap"], 72)
        total_ap = sum(v["remaining"] * v["restore_ap"] for v in inv.values())
        self.assertEqual(total_ap, 828)

    def test_parse_merged_horizontal_ocr_fragments_and_four_languages(self):
        # Simulate PaddleOCR splitting one CN row into 3 boxes on the same Y line
        split_cn = [
            _ocr_box("使用转光石，", [455, 255, 130, 30]),
            _ocr_box("体力+72（剩余89个）", [590, 256, 200, 30]),
            _ocr_box("使用半体力补充液，", [445, 428, 210, 30]),
            _ocr_box("体力+36", [660, 429, 90, 30]),
            _ocr_box("（剩余7个）", [755, 430, 100, 30]),
        ]
        inv_cn = self.module.parse_stamina_dialog(split_cn)
        self.assertEqual(inv_cn["Half"]["remaining"], 7)
        self.assertEqual(inv_cn["Half"]["restore_ap"], 36)
        self.assertEqual(inv_cn["Half"]["box"], [445, 428, 410, 32])
        self.assertEqual(inv_cn["All"]["remaining"], 0)

        samples = {
            "tw": [
                _ocr_box("使用轉光石，體力+72（剩餘50個）", [450, 255, 360, 32]),
                _ocr_box("使用全體力補充液，體力+72（剩餘3個）", [445, 342, 400, 32]),
                _ocr_box("使用半體力補充液，體力+36（剩餘4個）", [445, 428, 400, 32]),
                _ocr_box("使用1個微體力補充液，體力+10（剩餘5個）", [440, 514, 420, 32]),
            ],
            "jp": [
                _ocr_box("転光石を使用してスタミナを+72回復(残り50個)", [450, 255, 400, 32]),
                _ocr_box("スタミナドリンクを使用してスタミナを+72回復(残り3個)", [445, 342, 420, 32]),
                _ocr_box("スタミナハーフを使用してスタミナを+36回復(残り4個)", [445, 428, 420, 32]),
                _ocr_box("スタミナドリンクミニを1個使用してスタミナを+10回復(残り5個)", [440, 514, 440, 32]),
            ],
            "en": [
                _ocr_box("Use 1 Transient Stone to recover +72 Stamina (50 left)", [450, 255, 400, 32]),
                _ocr_box("Use 1 Stamina Drink to recover +72 Stamina (3 left)", [445, 342, 420, 32]),
                _ocr_box("Use 1 Stamina Major to recover +36 Stamina (4 left)", [445, 428, 420, 32]),
                _ocr_box("Use 1 Stamina Minor to recover +10 Stamina (5 left)", [440, 514, 420, 32]),
            ],
        }
        for lang, rows in samples.items():
            with self.subTest(lang=lang):
                inv = self.module.parse_stamina_dialog(rows)
                self.assertEqual(inv["Mini"]["remaining"], 5)
                self.assertEqual(inv["Mini"]["restore_ap"], 10)
                self.assertEqual(inv["Half"]["remaining"], 4)
                self.assertEqual(inv["Half"]["restore_ap"], 36)
                self.assertEqual(inv["All"]["remaining"], 3)
                self.assertEqual(inv["All"]["restore_ap"], 72)

    def test_priority_mini_then_half_then_all_and_skips_zero_stock(self):
        # Inventory starts with Mini=1, Half=1, All=2, Stone=89; target_ap=110
        stock = {"mini": 1, "half": 1, "full": 2}
        clicked_boxes = []

        def fake_recognition(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"].get("expected")
            if expected == [""]:
                return _dialog_ocr_results(**stock)
            if expected == "确定":
                return NS(best_result=_ocr_box("确定", Rect(540, 400, 100, 40)))
            return NS(best_result=None, filtered_results=[])

        def fake_action(entry, box, pipeline_override):
            json.dumps(pipeline_override)
            clicked_boxes.append(list(box))
            # Deduct from simulated stock when potion row is clicked
            if list(box) == [440, 514, 430, 32]:
                stock["mini"] -= 1
            elif list(box) == [445, 428, 410, 32]:
                stock["half"] -= 1
            elif list(box) == [445, 342, 410, 32]:
                stock["full"] -= 1
            return NS(success=True)

        self.context.run_recognition.side_effect = fake_recognition
        self.context.run_action.side_effect = fake_action
        argv = NS(node_name="Global.AutoCombat.Drink1", custom_action_param=json.dumps({"target_ap": 110}))

        # 1st drink: Mini (+10 -> total 10/110)
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Mini"], 1)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 10)

        # 2nd drink: Mini=0 skipped -> Half (+36 -> total 46/110)
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Half"], 1)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 46)

        # 3rd drink: Mini=0, Half=0 skipped -> All (+72 -> total 118/110 >= 110)
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["All"], 1)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 118)

        # 4th popup: target already reached (118 >= 110) -> stops drinking & clicks 返回
        self.context.run_task.reset_mock()
        self.assertFalse(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["All"], 1)
        back_param = self.context.run_task.call_args.kwargs["pipeline_override"]["UtilsOCR"]["recognition"]["param"]
        self.assertEqual(back_param["expected"], "返回")

        # Never clicked Transient Stone row [455, 255, 360, 32]
        self.assertNotIn([455, 255, 360, 32], clicked_boxes)

    def test_figure3_stock_skips_zero_mini_logs_828_and_uses_half(self):
        self.module.logger.info.reset_mock()

        def fake_recognition(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"].get("expected")
            if expected == [""]:
                return _dialog_ocr_results(mini=0, half=7, full=8, stone=89)
            if expected == "确定":
                return NS(best_result=_ocr_box("确定", [540, 400, 100, 40]))
            return NS(best_result=None, filtered_results=[])

        self.context.run_recognition.side_effect = fake_recognition
        argv = NS(node_name="Global.AutoCombat.Drink1", custom_action_param=json.dumps({"target_ap": 100}))

        self.assertTrue(self.action.run(self.context, argv))
        # Clicked Half row [445, 428, 410, 32], NOT Mini or Stone
        first_click_box = self.context.run_action.call_args_list[0].args[1]
        self.assertEqual(first_click_box, [445, 428, 410, 32])
        self.assertEqual(self.shared.drink_times["Half"], 1)
        self.assertEqual(self.shared.drink_times["Mini"], 0)
        self.assertEqual(self.shared.drink_times["RestoredAP"], 36)

        info_logs = [str(c.args[0]) for c in self.module.logger.info.call_args_list if c.args]
        self.assertTrue(any("总计可补充 828 体力" in m and "剩余需补充 100 体力" in m for m in info_logs), info_logs)
        self.assertTrue(any("+36" in m and "36/100" in m for m in info_logs), info_logs)

    def test_all_potions_exhausted_exits_gracefully_without_clicking_stone(self):
        self.context.run_recognition.return_value = _dialog_ocr_results(mini=0, half=0, full=0, stone=89)
        argv = NS(node_name="Global.AutoCombat.Drink1", custom_action_param=json.dumps({"target_ap": 100}))

        self.assertFalse(self.action.run(self.context, argv))
        self.context.run_action.assert_not_called()
        self.assertEqual(self.shared.drink_times["Mini"], 0)
        self.assertEqual(self.shared.drink_times["Half"], 0)
        self.assertEqual(self.shared.drink_times["All"], 0)
        back_param = self.context.run_task.call_args.kwargs["pipeline_override"]["UtilsOCR"]["recognition"]["param"]
        self.assertEqual(back_param["expected"], "返回")

    def test_zero_or_invalid_or_legacy_unparseable_params_fallback_to_zero_without_crash(self):
        for raw in (
            "{}",
            "",
            "{invalid json",
            json.dumps({"target_ap": 0}),
            json.dumps({"target_ap": ""}),
            json.dumps({"target_ap": "not_a_number"}),
            json.dumps({"target_ap": -50}),
            json.dumps({"All": "", "Half": "bad", "Mini": None}),
        ):
            with self.subTest(raw=raw):
                self.context.run_action.reset_mock()
                self.context.run_task.reset_mock()
                ok = self.action.run(self.context, NS(node_name="Global.AutoCombat.Drink1", custom_action_param=raw))
                self.assertFalse(ok)
                self.context.run_action.assert_not_called()

    def test_native_boxes_and_unconfirmed_use_stop_after_first_attempt(self):
        def dispatch(entry, box, pipeline_override):
            json.dumps(pipeline_override)
            return NS(success=True)

        self.context.run_action.side_effect = dispatch
        self.context.run_recognition.side_effect = [
            _dialog_ocr_results(mini=2, half=3, full=4, stone=89),
            NS(best_result=NS(box=Rect(540, 400, 100, 40), text="确定")),
        ]
        self.context.run_task.return_value = NS(status=NS(succeeded=False))
        self.assertFalse(self.action.run(self.context, NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps({"target_ap": 100}),
        )))
        self.assertEqual(self.shared.drink_times["Mini"], 1)
        self.assertEqual(self.shared.drink_times["Half"], 0)
        self.assertEqual(self.context.run_action.call_count, 2)

    def test_cancelled_task_does_not_attempt_potion_use(self):
        self.context.tasker.stopping = True
        self.action.drink = Mock(return_value=True)
        self.assertFalse(self.action.run(self.context, NS(
            node_name="Global.AutoCombat.Drink1",
            custom_action_param=json.dumps({"target_ap": 100}),
        )))
        self.action.drink.assert_not_called()

    def test_dp_ranpoil_mode_still_works_for_dungeon(self):
        self.context.run_recognition.side_effect = [
            NS(best_result=_ocr_box("DP", [400, 200, 120, 40])),
            NS(best_result=_ocr_box("确定", [540, 400, 100, 40])),
        ]
        argv = NS(node_name="Global.AutoCombat.Drink1", custom_action_param=json.dumps({"Ranpoil": 2}))
        self.assertTrue(self.action.run(self.context, argv))
        self.assertEqual(self.shared.drink_times["Ranpoil"], 1)

    def test_tiny_dll_cn_fast_path_skips_utils_ocr_and_excludes_stone(self):
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("使用转光石，体力+72（剩余89个）", 0.96),
            ("使用全体力补充液，体力+72（剩余8个）", 0.97),
            ("使用半体力补充液，体力+36（剩余7个）", 0.96),
            ("使用1个微体力补充液，体力+10（剩余0个）", 0.97),
        ]
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
            tiny_ocr_ctypes=fake_tiny,
        )
        action = mod.CombatDrink()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)

        inv = action._scan_stamina_dialog(ctx, lang="cn")
        ctx.run_recognition.assert_not_called()
        fake_engine.recognize_batch_bgr.assert_called_once()
        self.assertEqual(set(inv.keys()), {"Mini", "Half", "All"})
        self.assertEqual(inv["Mini"]["remaining"], 0)
        self.assertEqual(inv["Mini"]["restore_ap"], 10)
        self.assertEqual(inv["Half"]["remaining"], 7)
        self.assertEqual(inv["Half"]["restore_ap"], 36)
        self.assertEqual(inv["Half"]["box"], [470, 412, 440, 38])
        self.assertEqual(inv["All"]["remaining"], 8)
        self.assertEqual(inv["All"]["restore_ap"], 72)

    def test_tiny_dll_non_cn_and_parse_anomaly_fallback_to_utils_ocr(self):
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("garbled text", 0.40),
            ("使用全体力补充液", 0.95),
            ("使用半体力补充液", 0.95),
            ("使用微体力补充液", 0.95),
        ]
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=self.shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(
                detect_lang=Mock(return_value="cn"),
                task_succeeded=lambda task: task.status.succeeded,
            ),
            tiny_ocr_ctypes=fake_tiny,
        )
        action = mod.CombatDrink()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx.run_recognition.return_value = _dialog_ocr_results(mini=1, half=2, full=3, stone=89)

        # 1) Non-CN skips Tiny DLL completely and uses UtilsOCR
        inv_jp = action._scan_stamina_dialog(ctx, lang="jp")
        fake_engine.recognize_batch_bgr.assert_not_called()
        self.assertEqual(ctx.run_recognition.call_count, 1)
        self.assertEqual(inv_jp["Mini"]["remaining"], 1)

        # 2) CN with garbled/low-conf Tiny output falls back cleanly to UtilsOCR
        inv_cn = action._scan_stamina_dialog(ctx, lang="cn")
        fake_engine.recognize_batch_bgr.assert_called_once()
        self.assertEqual(ctx.run_recognition.call_count, 2)
        self.assertEqual(inv_cn["Half"]["remaining"], 2)


if __name__ == "__main__":
    unittest.main()

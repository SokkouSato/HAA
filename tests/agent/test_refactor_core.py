"""Regression tests for MAH core state isolation, safety guards, and hot-path optimizations."""

import json
from pathlib import Path
import tempfile
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock

from agent_modules import load_agent_module


class DataIOStateIsolationTests(unittest.TestCase):
    def test_app_state_writes_to_state_file_without_touching_config_file(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            config_file = root / "config" / "config.json"
            state_file = root / "data" / "state.json"
            config_file.parent.mkdir(parents=True, exist_ok=True)
            config_file.write_text('{"Theme": "Dark", "MAH": {"weekly_missions": {"m1": 1}}}', encoding="utf-8")

            fake_proj = NS(
                DATA_DIR=root / "data",
                CONFIG_FILE=str(config_file),
                STATE_FILE=str(state_file),
                CHAR_FILE=str(root / "characters.json"),
            )
            mod = load_agent_module("agent/utils/data_io.py", proj_path=fake_proj)

            # Migrates legacy read-only value, then writes strictly to state_file.
            self.assertEqual(mod.IOUtils.read_app_state("weekly_missions"), {"m1": 1})
            self.assertTrue(mod.IOUtils.write_app_state("resources", {"Stone": 42}))
            self.assertTrue(state_file.is_file())
            self.assertEqual(
                json.loads(state_file.read_text(encoding="utf-8"))["HAA"]["resources"]["Stone"],
                42,
            )
            # config.json must remain untouched.
            self.assertEqual(
                json.loads(config_file.read_text(encoding="utf-8")),
                {"Theme": "Dark", "MAH": {"weekly_missions": {"m1": 1}}},
            )

    def test_legacy_mah_state_is_preserved_while_new_writes_use_haa(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            state_file = root / "data" / "state.json"
            state_file.parent.mkdir(parents=True, exist_ok=True)
            state_file.write_text(json.dumps({
                "Theme": "Dark",
                "MAH": {"weekly_missions": {"legacy": 1}},
            }), encoding="utf-8")
            fake_proj = NS(
                DATA_DIR=root / "data",
                CONFIG_FILE=str(root / "config" / "config.json"),
                STATE_FILE=str(state_file),
                CHAR_FILE=str(root / "characters.json"),
            )
            mod = load_agent_module("agent/utils/data_io.py", proj_path=fake_proj)

            self.assertEqual(mod.IOUtils.read_app_state("weekly_missions"), {"legacy": 1})
            self.assertTrue(mod.IOUtils.write_app_state("resources", {"Stone": 42}))
            saved = json.loads(state_file.read_text(encoding="utf-8"))
            self.assertEqual(saved["Theme"], "Dark")
            self.assertEqual(saved["MAH"], {"weekly_missions": {"legacy": 1}})
            self.assertEqual(saved["HAA"]["weekly_missions"], {"legacy": 1})
            self.assertEqual(saved["HAA"]["resources"], {"Stone": 42})

            # 新旧节同时存在时以 HAA 为准，避免继续读取遗留副本。
            saved["HAA"]["weekly_missions"] = {"current": 2}
            state_file.write_text(json.dumps(saved), encoding="utf-8")
            self.assertEqual(mod.IOUtils.read_app_state("weekly_missions"), {"current": 2})

    def test_corrupted_json_is_never_silently_wiped(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            config_file = root / "config" / "config.json"
            config_file.parent.mkdir(parents=True, exist_ok=True)
            config_file.write_text("{corrupt", encoding="utf-8")

            fake_proj = NS(
                DATA_DIR=root / "data",
                CONFIG_FILE=str(config_file),
                STATE_FILE=str(root / "data" / "state.json"),
                CHAR_FILE=str(root / "characters.json"),
            )
            mod = load_agent_module("agent/utils/data_io.py", proj_path=fake_proj)
            self.assertEqual(mod.IOUtils.read_data(str(config_file)), {})
            self.assertEqual(config_file.read_text(encoding="utf-8"), "{corrupt")


class ActionSafetyAndPerformanceTests(unittest.TestCase):
    def test_resource_record_guards_partial_ocr_and_stops_timer(self):
        timeout_mgr = Mock(check_timeout=Mock(return_value=False))
        data_io = Mock(read_app_state=Mock(return_value={}))
        mod = load_agent_module("agent/custom/action/resource_record.py", timeout_mgr=timeout_mgr, data_io=data_io)
        action = mod.ResourceRecord()
        argv = NS(
            node_name="ResourceRecord.AP",
            reco_detail=NS(filtered_results=[NS(text="15")]),
        )
        self.assertTrue(action.run(Mock(), argv))
        timeout_mgr.stop_monitoring.assert_called_once_with("ResourceRecord.AP")
        data_io.write_app_state.assert_not_called()

    def test_mission_logic_stops_monitoring_when_returning_false(self):
        timeout_mgr = Mock(check_timeout=Mock(return_value=False))
        shared = NS(is_first_run=False, show_support=False)
        mod = load_agent_module("agent/custom/action/missions_logic.py", timeout_mgr=timeout_mgr, info_share=shared)
        self.assertFalse(mod.MissionLogic().run(Mock(), NS(node_name="CheckWeeklyMissions.Stop")))
        timeout_mgr.stop_monitoring.assert_called_once_with("CheckWeeklyMissions.Stop")

    def test_quest_select_early_hit_avoids_blind_startup_swipes(self):
        timeout_mgr = Mock(check_timeout=Mock(return_value=False))
        mod = load_agent_module("agent/custom/action/quest_select.py", timeout_mgr=timeout_mgr)
        ctx = Mock()
        ctx.tasker.stopping = False
        hit = NS(box=[600, 200, 200, 40], text="Test Quest [上級]")
        ctx.run_recognition.return_value = NS(best_result=hit, filtered_results=[hit], all_results=[hit])
        ctx.run_action.return_value = NS(success=True)

        ok = mod.QuestSelect().run(
            ctx,
            NS(node_name="DailyRes.Test", custom_action_param=json.dumps({"name": "Test Quest", "difficulty": "上級"})),
        )
        self.assertTrue(ok)
        # Only the click action should have run; zero blind UtilsSwipe calls!
        self.assertEqual(ctx.run_action.call_count, 1)
        self.assertEqual(ctx.run_action.call_args.args[0], "UtilsClick")
        timeout_mgr.stop_monitoring.assert_called_once_with("DailyRes.Test")

    def test_combat_drink_observes_session_reset_without_stale_init_cache(self):
        shared = NS(IGNORE_LIST=[], drink_times={"All": 0, "Half": 0, "Mini": 0, "Ranpoil": 0})
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(detect_lang=Mock(return_value="cn"), task_succeeded=lambda r: True),
        )
        action = mod.CombatDrink()
        shared.drink_times["All"] = 1
        self.assertEqual(action.drink_times["All"], 1)
        shared.drink_times = {"All": 0, "Half": 0, "Mini": 0, "Ranpoil": 0}
        self.assertEqual(action.drink_times["All"], 0)

    def test_auto_combat_checks_completion_once_per_step(self):
        shared = NS(combat_set=True, auto_combat_mode=False, leader_pos=[])
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
        mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            info_share=shared,
            act_mgr=helper.act_mgr,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
        )
        action = mod.AutoCombat()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.run_recognition.return_value = NS(best_result=None, filtered_results=[], all_results=[])
        ctx.run_action.return_value = NS(success=True)
        action._detect_complete = Mock(return_value=False)

        action_data = {
            "0": {"char": 1, "action": ["up"]},
            "1": {"char": 1, "action": ["down"]},
        }
        pos_data = {"1": [0, 0]}
        action._combat(ctx, action_data, [100, 100], pos_data)
        # 1 initial check before step 0 + 1 check after step 0 + 1 check after step 1 = 3 (previously 4).
        self.assertEqual(action._detect_complete.call_count, 3)

    def test_session_state_isolates_multiple_taskers(self):
        mod = load_agent_module("agent/utils/info_share.py")
        ctx_a = NS(tasker=NS(id="tasker-a"))
        ctx_b = NS(tasker=NS(id="tasker-b"))

        sess_a = mod.get_session_state(ctx_a)
        sess_b = mod.get_session_state(ctx_b)
        self.assertIsNot(sess_a, sess_b)

        sess_a.drink_times["All"] = 3
        sess_a.counter = 4
        sess_a.current_lang = "jp"
        self.assertEqual(sess_b.drink_times["All"], 0)
        self.assertEqual(sess_b.counter, 1)
        self.assertEqual(sess_b.current_lang, "")

    def test_declarative_action_params_work_without_node_name_coupling(self):
        info_mod = load_agent_module("agent/utils/info_share.py")
        counter_mod = load_agent_module("agent/custom/action/counter.py", info_share=info_mod.info_share)
        ctx = NS(tasker=NS(id="t1"))
        argv = NS(node_name="Arbitrary.CustomNode", custom_action_param=json.dumps({"target": 2}))
        self.assertTrue(counter_mod.Counter().run(ctx, argv))
        self.assertEqual(info_mod.get_session_state(ctx).counter, 2)
        reset_argv = NS(node_name="Arbitrary.ResetNode", custom_action_param=json.dumps({"target": 2, "reset": True}))
        self.assertTrue(counter_mod.Counter().run(ctx, reset_argv))
        self.assertEqual(info_mod.get_session_state(ctx).counter, 1)

        mission_mod = load_agent_module("agent/custom/action/missions_logic.py", info_share=info_mod.info_share)
        info_mod.get_session_state(ctx).combat_set = True
        ok = mission_mod.MissionLogic().run(
            ctx, NS(node_name="Unrelated.Node", custom_action_param=json.dumps({"op": "reset_battle"}))
        )
        self.assertTrue(ok)
        self.assertFalse(info_mod.get_session_state(ctx).combat_set)

    def test_select_support_navigates_with_minimal_delta_swipes(self):
        shared = NS(select_support_fast=False)
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
        mod = load_agent_module(
            "agent/custom/action/select_support.py",
            info_share=shared,
            act_mgr=helper.act_mgr,
            proj_path=NS(AUTO_COMBAT_DIR="unused", UI_FILE="unused", CHAR_FILE="unused"),
        )
        action = mod.SelectSupport()
        # Simulate scan stopping on page=9 while target card is at page index 2 (swipe_time=2) -> delta = -1
        def fake_scan(context, *args):
            action.raw_box = [100, 200, 40, 40]
            action.swipe_time = 2
            action.page = 9
            return True

        action._scan_and_select_support = fake_scan
        ctx = Mock()
        ctx.run_action.return_value = NS(success=True)
        ok = action._run(ctx, NS(node_name="Global.AutoCombat.SelectSupport", custom_action_param=json.dumps({"name": "k", "id": 1})))
        self.assertTrue(ok)
        # Only 1 backward swipe instead of 3 up + 2 down = 5 swipes.
        self.assertEqual(ctx.run_action.call_count, 1)
        ctx.tasker.controller.post_click.assert_called_once()

    def test_action_context_respects_stopping_flag(self):
        mod = load_agent_module("agent/utils/action_ctx.py")
        stopping_ctx = Mock()
        stopping_ctx.tasker.stopping = True
        self.assertIsNone(mod.ActionContext.screencap(stopping_ctx))
        self.assertFalse(mod.ActionContext.click(stopping_ctx, [1, 2, 3, 4]))
        stopping_ctx.tasker.controller.post_screencap.assert_not_called()
        stopping_ctx.run_action.assert_not_called()

    def test_android_archive_excludes_base_ocr_model_by_default(self):
        import importlib.util
        import zipfile
        from unittest.mock import patch

        build_path = Path(__file__).resolve().parents[2] / "MAH" / "tools" / "build_android.py"
        spec = importlib.util.spec_from_file_location("mah_build_android_test", build_path)
        build_android = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(build_android)

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "mah"
            resources = Path(directory) / "mah_res"
            for name, text in {
                "assets/interface.json": '{"interface_version":2}',
                "assets/icon.png": "icon",
                "LICENSE": "license",
                "config/maa_option.json": "{}",
                "agent/main.py": "# agent",
                "data/default.json": "{}",
                **{f"assets/resource/base/model/ocr/{n}": "model" for n in ("rec.onnx", "det.onnx", "keys.txt")},
                **{f"docs/{lang}/welcome.md": "welcome" for lang in ("zh_cn", "en_us", "ja_jp", "zh_tw")},
            }.items():
                p = root / name
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_text(text, encoding="utf-8")
            for name, text in {
                "image/character/a.png": "char",
                "image/ar/b.png": "ar",
                **{f"index/{n}.json": "{}" for n in ("ui", "characters", "ar")},
            }.items():
                p = resources / name
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_text(text, encoding="utf-8")

            output = root / "build/android/pi"
            with patch.object(build_android, "ROOT", root):
                archive = build_android.stage(output, resources, "v-ota", "res-1")
            self.assertTrue((output / "resource/base/model/ocr/rec.onnx").is_file())
            with zipfile.ZipFile(archive) as zf:
                names = set(zf.namelist())
                self.assertIn("agent/main.py", names)
                self.assertNotIn("resource/base/model/ocr/rec.onnx", names)

    def test_quest_select_rechecks_after_expanding_folder_and_exits_on_bottom_stall(self):
        from types import SimpleNamespace

        mod = load_agent_module("agent/custom/action/quest_select.py")
        qs = mod.QuestSelect()
        ctx = Mock()
        ctx.tasker.stopping = False
        header = SimpleNamespace(text="赚取金币的打工", box=[676, 163, 284, 40])
        child1 = SimpleNamespace(text="赚取金币的打工（1）", box=[708, 297, 343, 38])
        qs._scroll_to_top_smart = Mock(return_value=None)
        qs._recognize_quests = Mock(
            side_effect=[
                SimpleNamespace(filtered_results=[header]),
                SimpleNamespace(filtered_results=[header, child1]),
            ]
        )
        qs._click_box = Mock()
        qs._swipe_list = Mock()
        argv = SimpleNamespace(node_name="DailyRes.Coin.Entry", custom_action_param='{"name":"金币","difficulty":["（1）"]}')
        self.assertTrue(qs.run(ctx, argv))
        qs._swipe_list.assert_not_called()
        self.assertEqual(qs._click_box.call_args_list[0].args[1], header.box)
        self.assertEqual(qs._click_box.call_args_list[1].args[1], child1.box)

        qs2 = mod.QuestSelect()
        qs2._scroll_to_top_smart = Mock(return_value=None)
        empty = SimpleNamespace(filtered_results=[], all_results=[SimpleNamespace(text="到底了")])
        qs2._recognize_quests = Mock(return_value=empty)
        qs2._swipe_list = Mock()
        self.assertFalse(qs2.run(ctx, argv))
        self.assertLessEqual(qs2._swipe_list.call_count, 3)

    def test_stage_d_pipeline_navigation_and_settlement_contracts(self):
        root = Path(__file__).resolve().parents[2] / "assets" / "resource" / "base" / "pipeline" / "combat"
        daily = json.loads((root / "daily_resources.json").read_text(encoding="utf-8"))
        self.assertEqual(daily["DailyRes.Go0"]["action"]["param"]["target"], [1190, 635, 24, 20])
        self.assertIn("DailyRes.Recover", daily["DailyRes.Go0"]["on_error"])
        gcombat = json.loads((root / "global_combat.json").read_text(encoding="utf-8"))
        self.assertEqual(gcombat["Global.AutoCombat.BackSupport"]["recognition"]["param"]["roi"], [680, 476, 355, 125])
        self.assertGreaterEqual(gcombat["Global.AutoCombat.BackSupport"]["recognition"]["param"]["count"], 500)
        self.assertIn("[JumpBack]Global.AutoCombat.FirstClearExit", gcombat["Global.AutoCombat.Back0"]["next"])

    def test_action_context_stepped_probe_schedule_and_early_exit(self):
        from types import SimpleNamespace
        from unittest.mock import patch

        mod = load_agent_module("agent/utils/action_ctx.py")
        ActionContext = mod.ActionContext

        expected = (0.1,) * 5 + (0.5,) * 4 + (1.0,) * 3
        self.assertEqual(ActionContext.DEFAULT_PROBE_SCHEDULE, expected)
        observed = [ActionContext.probe_delay(i) for i in range(14)]
        self.assertEqual(observed, list(expected) + [1.0, 1.0])

        ctx = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(
            status=SimpleNamespace(succeeded=True)
        )
        ctx.tasker.controller.cached_image = "frame"

        calls = []

        def probe(img):
            calls.append(img)
            return "ready" if len(calls) == 6 else None

        with patch.object(mod.time, "sleep") as sleep_mock:
            res = ActionContext.probe_until(ctx, probe)
        self.assertEqual(res, "ready")
        self.assertEqual([c.args[0] for c in sleep_mock.call_args_list], [0.1, 0.1, 0.1, 0.1, 0.1, 0.5])

        ctx_stopping = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))

        def stop_on_sleep(_sec):
            ctx_stopping.tasker.stopping = True

        with patch.object(mod.time, "sleep", side_effect=stop_on_sleep):
            self.assertIsNone(ActionContext.probe_until(ctx_stopping, lambda _img: "never"))

    def test_stage_e_consumer_stepped_probe_and_stopping(self):
        from types import SimpleNamespace
        from unittest.mock import patch

        go_back_mod = load_agent_module("agent/custom/action/go_back.py")
        gb = go_back_mod.GoBack()
        ctx_gb = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))
        ctx_gb.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(status=SimpleNamespace(succeeded=True))
        ctx_gb.tasker.controller.cached_image = "img"
        # Frame 1-2: LOADING x2 (sleeps 0.1, 0.1) -> Frame 3: Back clickable (resets attempt) -> Frame 4: LOADING (sleeps 0.1) -> Frame 5: done
        empty_res = SimpleNamespace(best_result=None)
        back_hit = SimpleNamespace(best_result=SimpleNamespace(box=[10, 10, 40, 40]))
        loading_hit = SimpleNamespace(best_result=SimpleNamespace(box=[10, 580, 100, 40]))
        ctx_gb.run_recognition = Mock(
            side_effect=[
                empty_res, loading_hit,
                empty_res, loading_hit,
                back_hit,
                empty_res, loading_hit,
                empty_res, empty_res,
            ]
        )
        ctx_gb.run_action = Mock(return_value=SimpleNamespace(success=True))
        argv = SimpleNamespace(node_name="Global.GoBackToHomePage", custom_action_param='["返回"]')
        with patch.object(go_back_mod.time, "sleep") as gb_sleep:
            self.assertTrue(gb.run(ctx_gb, argv))
        self.assertEqual([c.args[0] for c in gb_sleep.call_args_list], [0.1, 0.1, 0.1])

        helper_mod = load_agent_module("agent/utils/action_helpers.py")
        combat_mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            act_mgr=helper_mod.act_mgr,
            proj_path=SimpleNamespace(AUTO_COMBAT_DIR="unused"),
        )
        ac = combat_mod.AutoCombat()
        ctx_ac = SimpleNamespace(tasker=SimpleNamespace(stopping=False))
        polls = [0]

        def fake_detect(_ctx):
            polls[0] += 1
            if polls[0] >= 7:
                ac.if_complete = True

        ac._detect_complete = fake_detect
        with patch.object(combat_mod.time, "sleep") as ac_sleep:
            self.assertTrue(ac._wait_for_complete(ctx_ac, max_wait=30))
        self.assertEqual([c.args[0] for c in ac_sleep.call_args_list], [0.1, 0.1, 0.1, 0.1, 0.1, 0.5])

    def test_stage_e_pipeline_wait_freezes_and_rate_limit_contract(self):
        base = Path(__file__).resolve().parents[2] / "assets" / "resource" / "base" / "pipeline"
        utils_data = json.loads((base / "Utils.json").read_text(encoding="utf-8"))
        for key in ("UtilsClick", "UtilsSwipe"):
            wf = utils_data[key]["pre_wait_freezes"]
            self.assertIsInstance(wf, dict, f"{key}.pre_wait_freezes must be dict")
            self.assertLessEqual(wf["time"], 200)
            self.assertLessEqual(wf["rate_limit"], 200)
        self.assertGreaterEqual(utils_data["UtilsSwipe"]["action"]["param"]["end_hold"], 200)

        for rel in ("global.json", "combat/global_combat.json", "combat/daily_resources.json", "combat/flower.json", "combat/dungeon.json"):
            data = json.loads((base / rel).read_text(encoding="utf-8"))
            for node_name, node in data.items():
                if not isinstance(node, dict):
                    continue
                for wf_key in ("pre_wait_freezes", "post_wait_freezes"):
                    if wf_key in node:
                        wf = node[wf_key]
                        self.assertIsInstance(wf, dict, f"{rel}:{node_name}.{wf_key} should specify rate_limit dict")
                        self.assertIn("rate_limit", wf, f"{rel}:{node_name}.{wf_key} missing explicit rate_limit")
                        self.assertLessEqual(wf["rate_limit"], 250)

    def test_auto_combat_and_quest_select_live_regression_fixes(self):
        from types import SimpleNamespace

        helper_mod = load_agent_module("agent/utils/action_helpers.py")
        combat_mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            act_mgr=helper_mod.act_mgr,
            proj_path=SimpleNamespace(AUTO_COMBAT_DIR="unused"),
        )
        ac = combat_mod.AutoCombat()
        ctx_ac = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))
        ctx_ac.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(succeeded=True)
        ctx_ac.tasker.controller.cached_image = "img"
        empty = SimpleNamespace(filtered_results=[], all_results=[], best_result=None)
        continue_hit = SimpleNamespace(
            filtered_results=[SimpleNamespace(box=[1026, 617, 217, 68], text="继续")],
            all_results=[SimpleNamespace(box=[1026, 617, 217, 68], text="继续")],
            best_result=SimpleNamespace(box=[1026, 617, 217, 68], text="继续"),
        )
        # settings, back, menu -> empty; then _detect_complete -> TOUCH(empty), back_res("继续") hit
        ctx_ac.run_recognition = Mock(side_effect=[empty, empty, empty, empty, continue_hit])
        self.assertTrue(ac._enable_options(ctx_ac, "Global.AutoCombat"))
        self.assertTrue(ac.if_complete)

        qs_mod = load_agent_module("agent/custom/action/quest_select.py")
        qs = qs_mod.QuestSelect()
        ctx_qs = SimpleNamespace(
            tasker=SimpleNamespace(stopping=False, controller=Mock()),
            run_action=Mock(),
        )
        argv_qs = SimpleNamespace(
            node_name="Activity.Select",
            custom_action_param=json.dumps({"name": "", "difficulty": "", "label": ""}),
        )
        self.assertFalse(qs.run(ctx_qs, argv_qs))
        ctx_qs.run_action.assert_not_called()

    def test_auto_combat_detects_defeat_and_manual_exit_without_looping(self):
        from types import SimpleNamespace
        from unittest.mock import patch

        helper_mod = load_agent_module("agent/utils/action_helpers.py")
        combat_mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            act_mgr=helper_mod.act_mgr,
            proj_path=SimpleNamespace(AUTO_COMBAT_DIR="unused"),
        )
        empty = SimpleNamespace(filtered_results=[], all_results=[], best_result=None)
        defeat_hit = SimpleNamespace(
            filtered_results=[SimpleNamespace(box=[400, 200, 400, 80], text="GAME OVER")],
            all_results=[SimpleNamespace(box=[400, 200, 400, 80], text="GAME OVER")],
            best_result=SimpleNamespace(box=[400, 200, 400, 80], text="GAME OVER"),
        )

        # Case 1: 战败/复活弹窗 -> 立即识别失败并向上返回 False，禁止判定为胜利结算
        ac_defeat = combat_mod.AutoCombat()
        ctx_defeat = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))
        ctx_defeat.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(succeeded=True)
        ctx_defeat.tasker.controller.cached_image = "img"
        ctx_defeat.run_recognition = Mock(side_effect=[empty, empty, defeat_hit])
        self.assertTrue(ac_defeat._detect_complete(ctx_defeat))
        self.assertFalse(ac_defeat.if_complete)
        self.assertTrue(ac_defeat.if_failed)
        self.assertFalse(ac_defeat._wait_for_complete(ctx_defeat, max_wait=5))

        # Case 2: 手动撤退返回至含顶部「返回」的选关界面 -> 连续确认2帧后返回 False 终止
        ac_exit = combat_mod.AutoCombat()
        ctx_exit = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))
        ctx_exit.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(succeeded=True)
        ctx_exit.tasker.controller.cached_image = "img"
        back_top_hit = SimpleNamespace(
            filtered_results=[SimpleNamespace(box=[20, 20, 70, 40], text="返回")],
            all_results=[SimpleNamespace(box=[20, 20, 70, 40], text="返回")],
            best_result=SimpleNamespace(box=[20, 20, 70, 40], text="返回"),
        )
        # frame 1: complete, back, defeat, menu(empty), quest_return(empty), top_back(hit) -> confirm 1
        # frame 2: complete, back, defeat, menu(empty), quest_return(empty), top_back(hit) -> confirm 2 -> if_failed
        ctx_exit.run_recognition = Mock(side_effect=[
            empty, empty, empty, empty, empty, back_top_hit,
            empty, empty, empty, empty, empty, back_top_hit,
        ])
        with patch.object(combat_mod.time, "sleep"):
            self.assertFalse(ac_exit._wait_for_complete(ctx_exit, max_wait=5))
        self.assertTrue(ac_exit.if_failed)
        self.assertFalse(ac_exit.if_complete)

    def test_auto_combat_defeat_retreat_clicks_retreat_never_revive(self):
        from types import SimpleNamespace
        from unittest.mock import patch

        helper_mod = load_agent_module("agent/utils/action_helpers.py")
        combat_mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            act_mgr=helper_mod.act_mgr,
            proj_path=SimpleNamespace(AUTO_COMBAT_DIR="unused"),
        )
        ac = combat_mod.AutoCombat()
        empty = SimpleNamespace(filtered_results=[], all_results=[], best_result=None)
        retreat_hit = SimpleNamespace(
            best_result=SimpleNamespace(box=[300, 430, 680, 88], text="撤退（将失去AP）")
        )
        back_top_hit = SimpleNamespace(
            best_result=SimpleNamespace(box=[20, 20, 80, 40], text="返回")
        )
        clicked = []
        ctx = SimpleNamespace(
            tasker=SimpleNamespace(stopping=False, controller=Mock()),
            run_recognition=Mock(side_effect=[
                retreat_hit,      # step 0: sees retreat button on defeat revive dialog -> clicks it
                empty, back_top_hit,  # step 1: no retreat button -> top Back visible -> done!
            ]),
            run_action=Mock(side_effect=lambda name, box=None, **kw: clicked.append((name, box))),
        )
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(succeeded=True)
        ctx.tasker.controller.cached_image = "img"

        with patch.object(combat_mod.time, "sleep"):
            ok = ac._handle_defeat_retreat(ctx, max_steps=4)
        self.assertTrue(ok)
        self.assertEqual(len(clicked), 1)
        self.assertEqual(clicked[0][1], [300, 430, 680, 88])

    def test_non_startup_entries_auto_recover_home_quickly_without_long_timeouts(self):
        base = Path(__file__).resolve().parents[2] / "assets" / "resource" / "base" / "pipeline"
        gl = json.loads((base / "global.json").read_text(encoding="utf-8"))
        self.assertLessEqual(gl["Global.HomePage"]["timeout"], 5000)
        self.assertIn("Global.GoBackToHomePage", gl["Global.GoBackToHomePage"]["next"])
        self.assertIn("Global.GoHomePage", gl["Global.GoBackToHomePage"]["next"])
        self.assertIn("Global.HomePage", gl["Global.GoBackToHomePage"]["next"])
        self.assertLess(
            gl["Global.Entry"]["next"].index("Global.GoHomePage"),
            gl["Global.Entry"]["next"].index("Global.GoBackToHomePage"),
        )

        daily = json.loads((base / "combat" / "daily_resources.json").read_text(encoding="utf-8"))
        flower = json.loads((base / "combat" / "flower.json").read_text(encoding="utf-8"))
        activity = json.loads((base / "combat" / "activity.json").read_text(encoding="utf-8"))
        dungeon = json.loads((base / "combat" / "dungeon.json").read_text(encoding="utf-8"))
        freeq = json.loads((base / "combat" / "free_quests.json").read_text(encoding="utf-8"))

        self.assertIn("[JumpBack]DailyRes.RecoverHome", daily["DailyRes.Entry"]["next"])
        self.assertLessEqual(daily["DailyRes.Go0.1"]["timeout"], 5000)
        self.assertIn("[JumpBack]Flower.RecoverHome", flower["Flower.Entry"]["next"])
        self.assertLessEqual(flower["Flower.Go0.1"]["timeout"], 5000)
        self.assertIn("[JumpBack]Activity.RecoverHome", activity["Activity.Entry"]["next"])
        self.assertIn("[JumpBack]Dungeon.RecoverHome", dungeon["Dungeon.Entry"]["next"])
        self.assertLessEqual(dungeon["Dungeon.Change2"]["timeout"], 4000)
        self.assertLessEqual(dungeon["Dungeon.OpenMap"]["timeout"], 4000)
        self.assertIn("Global.Entry", freeq["FreeQuest.SelectMeteorShards"]["on_error"])

    def test_auto_combat_poll_does_not_spam_info_logs_when_empty(self):
        from types import SimpleNamespace
        from unittest.mock import patch

        shared = SimpleNamespace(auto_combat_mode=True, combat_set=True, speed=4, if_first_battle=False, combat_mode=0, current_lang="cn")
        combat_mod = load_agent_module(
            "agent/custom/action/auto_combat.py",
            info_share=shared,
            act_mgr=SimpleNamespace(detect_lang=Mock(return_value="cn")),
            proj_path=SimpleNamespace(AUTO_COMBAT_DIR="unused", UI_FILE="unused"),
        )
        ac = combat_mod.AutoCombat()
        ctx = SimpleNamespace(tasker=SimpleNamespace(stopping=False, controller=Mock()))
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = SimpleNamespace(succeeded=True)
        ctx.tasker.controller.cached_image = "img"
        empty = SimpleNamespace(filtered_results=[], all_results=[], best_result=None)
        ctx.run_recognition = Mock(return_value=empty)
        ac._detect_defeat_or_exit = Mock(return_value=False)

        combat_mod.logger.info.reset_mock()
        self.assertFalse(ac._detect_complete(ctx))
        combat_mod.logger.info.assert_not_called()

        # Verify main auto-combat loop sleeps 1.0s per poll and only logs entry + 20s heartbeat, not per poll
        call_count = 0

        def fake_complete(_ctx):
            nonlocal call_count
            call_count += 1
            if call_count >= 3:
                ac.if_complete = True
                return True
            return False

        ac._detect_complete = fake_complete
        ac._enable_options = Mock(return_value=True)
        combat_mod.logger.info.reset_mock()
        with patch.object(combat_mod.time, "sleep") as sleep_mock:
            argv = SimpleNamespace(node_name="Global.AutoCombat", custom_action_param="")
            self.assertTrue(ac.run(ctx, argv))
        self.assertEqual([c.args[0] for c in sleep_mock.call_args_list], [1.0, 1.0, 1.0])
        info_msgs = [str(c.args[0]) for c in combat_mod.logger.info.call_args_list if c.args]
        self.assertEqual(sum("自动战斗模式运行中" in m for m in info_msgs), 1)


if __name__ == "__main__":
    unittest.main()

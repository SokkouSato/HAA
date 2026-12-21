"""Regression tests for Formation disband errors and GoBack homepage announcement misclicks."""

from contextlib import redirect_stdout
import io
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

import numpy as np
from maa.define import MaaStatusEnum, Status, TaskDetail

from agent_modules import load_agent_module


def _task_result(success: bool) -> TaskDetail:
    return TaskDetail(
        1,
        "UtilsOCR",
        [],
        Status(MaaStatusEnum.succeeded if success else MaaStatusEnum.failed),
    )


def _ocr(*items):
    results = []
    for item in items:
        if isinstance(item, tuple):
            text, box = item
        else:
            text, box = item, [50, 30, 80, 36]
        results.append(NS(text=text, box=box, score=0.98))
    return NS(
        best_result=results[0] if results else None,
        all_results=results,
        filtered_results=results,
    )


def _make_bgr_frame(*, homepage: bool = False) -> np.ndarray:
    """Create a 1280x720 BGR image, optionally painting the bright yellow HomePage icon."""
    img = np.zeros((720, 1280, 3), dtype=np.uint8)
    if homepage:
        # Global.HomePage ColorMatch ROI [757, 604, 92, 83], RGB [244..255, 237..255, 0..11] -> BGR [0..11, 237..255, 244..255]
        img[620:670, 770:830] = (4, 248, 252)
    return img


class FormationFixesTests(unittest.TestCase):
    def setUp(self):
        self.shared = NS(current_lang="cn", IGNORE_LIST=[], auto_combat_mode=False)
        self.helper = load_agent_module("agent/utils/action_helpers.py", info_share=self.shared)
        self.module = load_agent_module(
            "agent/custom/action/formation.py",
            info_share=self.shared,
            act_mgr=self.helper.act_mgr,
            proj_path=NS(
                AUTO_COMBAT_DIR="unused",
                CHAR_FILE="unused",
                CHAR_LOWSTAR_FILE="unused",
                AR_FILE="unused",
                UI_FILE="unused",
            ),
        )
        self.action = self.module.Formation()
        self.action.CHAR_DATA = {
            "moritaka": {
                "04": {
                    "element": "hero",
                    "rarity": 5,
                    "weapon": "shot",
                    "path": "character/moritaka/04",
                }
            }
        }
        self.action.UI_DATA = {
            "element": {"hero": "e.png"},
            "rarity": {"5": "r.png"},
            "weapon": {"shot": "w.png"},
        }
        self.action._template_path_exists = Mock(return_value=True)

    def _make_ctx(self):
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = _make_bgr_frame(homepage=False)
        ctx.run_action.return_value = NS(success=True)
        ctx.run_task.return_value = _task_result(True)
        return ctx

    def test_empty_null_and_whitespace_params_skip_disband(self):
        for raw in ("", '""', "   ", "null", "{}", None):
            with self.subTest(raw=raw):
                ctx = self._make_ctx()
                ok = self.action.run(
                    ctx,
                    NS(node_name="Global.AutoCombat.Formation", custom_action_param=raw),
                )
                self.assertTrue(ok)
                ctx.run_task.assert_not_called()
                ctx.run_action.assert_not_called()

    def test_support_only_preset_skips_disband(self):
        ctx = self._make_ctx()
        payload = {"team": {"SUPPORT": {"position": 4, "rule": {"fallback": "highest_atk"}}}}
        with patch.object(self.module.data_io, "find_target_files", return_value=payload):
            ok = self.action.run(
                ctx,
                NS(node_name="Global.AutoCombat.Formation", custom_action_param="support_only.json"),
            )
        self.assertTrue(ok)
        ctx.run_task.assert_not_called()

    def test_stuck_on_support_screen_fails_fast_without_disband_button_error(self):
        """Reproduces Fig 3: no team ID -> TeamSelect skips -> Formation invoked on Support screen."""
        ctx = self._make_ctx()

        def recognize(entry, image, pipeline_override=None):
            param = (pipeline_override or {}).get(entry, {}).get("recognition", {}).get("param", {})
            roi = param.get("roi")
            if roi == self.action.TEAM_COST_ROI:
                return _ocr()  # Support screen has no TOTAL COST
            if roi == self.action.LOADING_ROI:
                return _ocr()
            if roi == self.action.SUPPORT_RANK_ROI:
                return _ocr(("RANK", [55, 220, 45, 20]))
            if roi == self.action.TITLE_ROI:
                return _ocr()
            return _ocr()

        ctx.run_recognition.side_effect = recognize
        payload = {"team": {"LEADER": {"name": "moritaka", "id": 4}, "SUPPORT": {"position": 4}}}
        self.module.logger.error.reset_mock()

        with patch.object(self.module.data_io, "find_target_files", return_value=payload), \
             patch.object(self.module.ActionContext, "sleep_probe", return_value=True):
            ok = self.action.run(
                ctx,
                NS(node_name="Global.AutoCombat.Formation", custom_action_param="preset.json"),
            )

        self.assertFalse(ok)
        # Only Global.GoBackToHomePage should be invoked via run_task (never UtilsOCR for disband)
        disband_calls = [c for c in ctx.run_task.call_args_list if c.args and c.args[0] == "UtilsOCR"]
        self.assertEqual(disband_calls, [])
        ctx.run_task.assert_called_once_with("Global.GoBackToHomePage")
        err_msgs = [str(c.args[0]) for c in self.module.logger.error.call_args_list if c.args]
        self.assertTrue(any("助战选择界面" in m for m in err_msgs), err_msgs)
        self.assertFalse(any("未找到解散按钮" in m for m in err_msgs), err_msgs)

    def test_already_empty_team_skips_disband_clicks(self):
        """When TOTAL COST is 0/98, skip clicking Disband completely and proceed to title scan."""
        ctx = self._make_ctx()
        payload = {"team": {"LEADER": {"name": "moritaka", "id": 4}, "SUPPORT": {"position": 4}}}
        titles = [
            NS(text="LEADER", box=[50, 105, 110, 30], score=0.98),
            NS(text="SUPPORT", box=[566, 105, 110, 30], score=0.98),
        ]
        self.module.match_mgr.fuzzy_match.side_effect = (
            lambda text, target, *a, **kw: str(target).upper() in str(text).upper()
        )
        self.helper.act_mgr.choose_filter = Mock(return_value=True)
        # Return empty on TraverseMatch so we stop cleanly after proving disband was skipped
        ctx.run_recognition.side_effect = [
            _ocr(("0/98", [1130, 510, 80, 30])),  # pre_cost read -> 0/98
            NS(filtered_results=titles, all_results=titles, best_result=titles[0]),  # TITLE_ROI
            NS(filtered_results=[], all_results=[], best_result=None),
            NS(filtered_results=[], all_results=[], best_result=None),
            NS(filtered_results=[], all_results=[], best_result=None),
        ]

        with patch.object(self.module.data_io, "find_target_files", return_value=payload):
            ok = self.action.run(
                ctx,
                NS(node_name="Global.AutoCombat.Formation", custom_action_param="preset.json"),
            )

        self.assertFalse(ok)
        disband_calls = [c for c in ctx.run_task.call_args_list if c.args and c.args[0] == "UtilsOCR"]
        self.assertEqual(disband_calls, [], "Empty team (0/98) must NOT click Disband")

    def test_non_empty_team_disbands_and_uses_widened_roi_and_fallback_tokens(self):
        ctx = self._make_ctx()
        payload = {"team": {"LEADER": {"name": "moritaka", "id": 4}, "SUPPORT": {"position": 4}}}
        # pre_cost = 24/98 -> must disband -> after disband cost = 0/98 -> title scan returns empty so stops cleanly
        ctx.run_recognition.side_effect = [
            _ocr(("24/98", [1130, 510, 80, 30])),  # pre_cost
            _ocr(("0/98", [1130, 510, 80, 30])),   # post-disband cost
            None,                                   # TITLE_ROI -> exit cleanly
        ]

        with patch.object(self.module.data_io, "find_target_files", return_value=payload):
            ok = self.action.run(
                ctx,
                NS(node_name="Global.AutoCombat.Formation", custom_action_param="preset.json"),
            )

        self.assertFalse(ok)
        disband_calls = [c for c in ctx.run_task.call_args_list if c.args and c.args[0] == "UtilsOCR"]
        self.assertEqual(len(disband_calls), 3)
        step1_cfg = disband_calls[0].kwargs["pipeline_override"]["UtilsOCR"]
        self.assertEqual(step1_cfg["recognition"]["param"]["roi"], self.action.DISBAND_ROI)
        self.assertEqual(step1_cfg["recognition"]["param"]["expected"], ["解散队伍", "解散"])
        self.assertEqual(step1_cfg["timeout"], 5000)

    def test_disband_missing_recovers_when_recheck_cost_is_zero(self):
        ctx = self._make_ctx()
        payload = {"team": {"LEADER": {"name": "moritaka", "id": 4}, "SUPPORT": {"position": 4}}}
        # Simulate pre_cost read as non-zero or None via title hit, disband step 1 fails, recheck cost is 0/98
        ctx.run_recognition.side_effect = [
            _ocr(("16/98", [1130, 510, 80, 30])),  # pre_cost
            _ocr(("0/98", [1130, 510, 80, 30])),   # recheck_cost after disband step 1 failed
            None,                                   # TITLE_ROI -> exit cleanly
        ]
        # First run_task (disband step 1) fails; second is _safe_go_back_home
        ctx.run_task.side_effect = [_task_result(False), _task_result(True)]
        self.module.logger.error.reset_mock()

        with patch.object(self.module.data_io, "find_target_files", return_value=payload):
            self.action.run(
                ctx,
                NS(node_name="Global.AutoCombat.Formation", custom_action_param="preset.json"),
            )

        err_msgs = [str(c.args[0]) for c in self.module.logger.error.call_args_list if c.args]
        self.assertFalse(any("未找到解散按钮" in m for m in err_msgs), err_msgs)

    def test_loading_before_formation_waits_and_recovers(self):
        ctx = self._make_ctx()
        calls = {"cost": 0}

        def recognize(entry, image, pipeline_override=None):
            param = (pipeline_override or {}).get(entry, {}).get("recognition", {}).get("param", {})
            roi = param.get("roi")
            if roi == self.action.TEAM_COST_ROI:
                calls["cost"] += 1
                # First 2 initial retries fail (screen still loading), 3rd succeeds with 0/98
                return _ocr(("0/98", [1130, 510, 80, 30])) if calls["cost"] >= 3 else _ocr()
            if roi == self.action.LOADING_ROI:
                return _ocr(("LOADING", [30, 620, 120, 30]))
            return _ocr()

        ctx.run_recognition.side_effect = recognize
        with patch.object(self.module.ActionContext, "sleep_probe", return_value=True):
            ready, cost = self.action._wait_for_formation_ready(ctx)

        self.assertTrue(ready)
        self.assertEqual(cost, (0, 98))


class TeamSelectFixesTests(unittest.TestCase):
    def setUp(self):
        self.module = load_agent_module("agent/custom/action/team_select.py")
        self.action = self.module.TeamSelect()

    def test_blank_and_invalid_team_id_skips_cleanly(self):
        for raw in ("", '""', "null", "{}", "0"):
            with self.subTest(raw=raw):
                ctx = Mock()
                ctx.tasker.stopping = False
                ok = self.action.run(
                    ctx,
                    NS(node_name="Global.AutoCombat.TeamSelect", custom_action_param=raw),
                )
                self.assertTrue(ok)
                ctx.run_task.assert_not_called()

    def test_open_team_modal_fails_fast_when_stuck_on_support_screen(self):
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = NS(status=NS(succeeded=True))
        ctx.tasker.controller.cached_image = _make_bgr_frame(homepage=False)
        ctx.run_task.side_effect = [_task_result(False), _task_result(True)]

        def recognize(entry, image, pipeline_override=None):
            if entry == "Global.TeamSelectClose":
                return NS(hit=False)
            param = (pipeline_override or {}).get(entry, {}).get("recognition", {}).get("param", {})
            if param.get("roi") == self.action.SUPPORT_RANK_ROI:
                return _ocr(("RANK", [55, 220, 45, 20]))
            return NS(hit=False, best_result=None, filtered_results=[])

        ctx.run_recognition.side_effect = recognize
        with patch.object(self.module.ActionContext, "sleep_probe", return_value=True):
            ok = self.action.run(
                ctx,
                NS(node_name="Global.AutoCombat.TeamSelect", custom_action_param="3"),
            )

        self.assertFalse(ok)
        # Only 1 UtilsOCR attempt before detecting support screen + 1 GoBackToHomePage
        ocr_calls = [c for c in ctx.run_task.call_args_list if c.args and c.args[0] == "UtilsOCR"]
        self.assertEqual(len(ocr_calls), 1)


class GoBackAnnouncementGuardTests(unittest.TestCase):
    def setUp(self):
        self.module = load_agent_module("agent/custom/action/go_back.py")
        self.argv = NS(node_name="Global.GoBackToHomePage", custom_action_param='"返回"')

    def _run(self, ctx):
        with patch.object(self.module.time, "sleep") as sleep_mock, redirect_stdout(io.StringIO()):
            ok = self.module.GoBack().run(ctx, self.argv)
        return ok, [c.args[0] for c in sleep_mock.call_args_list]

    def test_homepage_frame_stops_immediately_and_never_clicks_top_left_announcement(self):
        """Reproduces Fig 5: on Homepage, GoBack must never click top-left announcement banner."""
        home_img = _make_bgr_frame(homepage=True)
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = home_img
        # Even if OCR were buggy and would match "返回" on homepage, _is_homepage_frame stops before OCR!
        ctx.run_recognition.return_value = _ocr(("返回", [40, 35, 80, 36]))
        ctx.run_action.return_value = NS(success=True)

        ok, _ = self._run(ctx)

        self.assertTrue(ok)
        ctx.run_action.assert_not_called()
        ctx.run_recognition.assert_not_called()

    def test_fading_back_button_toctou_aborts_second_click_when_homepage_appears(self):
        """Reproduces Fig 3 + Fig 5 race: Click 1 transitions Mission -> Homepage, fading frame still shows '返回'."""
        sub_img = _make_bgr_frame(homepage=False)
        home_img = _make_bgr_frame(homepage=True)
        # Frame sequence:
        # 1. initial capture (subscreen)
        # 2. reconfirm capture before click 1 (still subscreen -> click 1 executes)
        # 3. capture after post-click settle (fading subscreen still shows '返回'!)
        # 4. reconfirm capture before click 2 (now Homepage! -> MUST ABORT click 2!)
        frames = [sub_img, sub_img, sub_img, home_img]
        idx = {"i": 0}

        ctx = Mock()
        ctx.tasker.stopping = False

        def capture():
            cur = frames[min(idx["i"], len(frames) - 1)]
            idx["i"] += 1
            ctx.tasker.controller.cached_image = cur
            return Mock()

        ctx.tasker.controller.post_screencap.side_effect = capture

        def recognize(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"]["expected"]
            if expected == "LOADING":
                return _ocr()
            # Subscreen (including fading frame #3) returns '返回'
            if image is sub_img:
                return _ocr(("返回", [32, 40, 72, 36]))
            return _ocr()

        ctx.run_recognition.side_effect = recognize
        ctx.run_action.return_value = NS(success=True)

        ok, sleeps = self._run(ctx)

        self.assertTrue(ok)
        # Must click ONLY ONCE (never the 2nd stale click onto Homepage announcement banner!)
        self.assertEqual(ctx.run_action.call_count, 1)
        # Verify post-click settle + reconfirm sleeps ran
        self.assertIn(self.module.GoBack.POST_CLICK_SETTLE_SECONDS, sleeps)
        self.assertIn(self.module.GoBack.RECONFIRM_SETTLE_SECONDS, sleeps)

    def test_loading_checked_before_back_on_real_frames(self):
        """Never click a residual fading '返回' button while LOADING is displayed."""
        sub_img = _make_bgr_frame(homepage=False)
        home_img = _make_bgr_frame(homepage=True)
        frames = [sub_img, sub_img, home_img]
        idx = {"i": 0}

        ctx = Mock()
        ctx.tasker.stopping = False

        def capture():
            cur = frames[min(idx["i"], len(frames) - 1)]
            idx["i"] += 1
            ctx.tasker.controller.cached_image = cur
            return Mock()

        ctx.tasker.controller.post_screencap.side_effect = capture

        def recognize(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"]["expected"]
            if expected == "LOADING":
                return _ocr(("LOADING", [30, 620, 120, 30])) if image is sub_img else _ocr()
            # Even if '返回' would also match on loading frames, LOADING must win and prevent clicks
            return _ocr(("返回", [32, 40, 72, 36]))

        ctx.run_recognition.side_effect = recognize
        ctx.run_action.return_value = NS(success=True)

        ok, _ = self._run(ctx)

        self.assertTrue(ok)
        ctx.run_action.assert_not_called()

    def test_back_hit_validator_rejects_announcement_banner_and_wide_x_boxes(self):
        gb = self.module.GoBack
        # Genuine top-left back button
        self.assertTrue(gb._is_valid_back_hit(_ocr(("返回", [24, 20, 90, 46]))))
        # Announcement banner text must be rejected
        self.assertFalse(gb._is_valid_back_hit(_ocr(("公告", [28, 22, 60, 30]))))
        self.assertFalse(gb._is_valid_back_hit(_ocr(("お知らせ", [28, 22, 80, 30]))))
        # Box in right side of announcement banner (cx > 200) must be rejected
        self.assertFalse(gb._is_valid_back_hit(_ocr(("返回", [210, 30, 70, 36]))))
        # Empty / invalid box rejected
        self.assertFalse(gb._is_valid_back_hit(_ocr()))

    def test_multi_level_real_subscreens_clicks_twice_then_stops_at_homepage(self):
        s1 = _make_bgr_frame(homepage=False)
        s2 = _make_bgr_frame(homepage=False)
        home = _make_bgr_frame(homepage=True)
        state = {"screen": s1}

        ctx = Mock()
        ctx.tasker.stopping = False

        def capture():
            ctx.tasker.controller.cached_image = state["screen"]
            return Mock()

        def click(*args, **kwargs):
            state["screen"] = s2 if state["screen"] is s1 else home
            return NS(success=True)

        def recognize(entry, image, pipeline_override):
            expected = pipeline_override[entry]["recognition"]["param"]["expected"]
            if expected == "LOADING":
                return _ocr()
            if image is s1 or image is s2:
                return _ocr(("返回", [30, 35, 80, 36]))
            return _ocr()

        ctx.tasker.controller.post_screencap.side_effect = capture
        ctx.run_action.side_effect = click
        ctx.run_recognition.side_effect = recognize

        ok, _ = self._run(ctx)

        self.assertTrue(ok)
        self.assertEqual(ctx.run_action.call_count, 2)
        self.assertIs(state["screen"], home)


if __name__ == "__main__":
    unittest.main()

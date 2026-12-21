"""Regression tests for startup login reward OK modal (beginner sprint) and daily login reward flows.

Covers all 4 resource bundles (base/CN, resource_en, resource_jp, resource_tw):
- JSON validity, MaaFramework bundle loading, and node reference closure
- Reachability & priority order from Startup.Entry / Global.Entry
- Click target safety against bottom-left greeting button and top-left homepage announcement banner
- Native MaaFramework scheduler replay of 图 1 (OK modal over dimmed GET!) and 图 4 (daily reward)
"""

import json
from pathlib import Path
import re
import tempfile
import threading
import unittest

import numpy as np
from maa.controller import CustomController
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.resource import Resource
from maa.tasker import Tasker


REPO_ROOT = Path(__file__).resolve().parents[2]
RESOURCE_ROOT = REPO_ROOT / "assets" / "resource"
BUNDLES = ("base", "resource_en", "resource_jp", "resource_tw")

# Danger zones in canonical 1280x720 coordinates:
# - Bottom-left "问候设定" button on login reward screen: x=[20..399], y=[600..680]
# - Top-left announcement banner on HomePage: x=[0..300], y=[0..170]
# - Bottom navigation bar on HomePage: x=[0..1280], y=[600..720]
GREETING_BUTTON_ZONE = (0, 595, 405, 125)
TOP_LEFT_ANNOUNCEMENT_ZONE = (0, 0, 310, 175)
BOTTOM_NAV_ZONE = (0, 600, 1280, 120)

# Real 1280x720 bounding boxes measured from user screenshots (图 1 & 图 4):
IMG1_MODAL_TITLE_BOX = (304, 135, 233, 64)
IMG1_OK_BUTTON_BOX = (527, 355, 225, 107)
IMG4_HEADER_TITLE_BOX = (337, 85, 180, 36)
IMG4_DAY1_GET_BOX = (332, 299, 167, 100)
IMG4_DAY7_GET_BOX = (1100, 280, 160, 100)

LOCALE_SAMPLES = {
    "base": {
        "modal_title": "【登录奖励】",
        "modal_body": "新手冲刺登录奖励第7天",
        "header_title": "登录奖励!",
        "announcement_close": "关闭",
        "canonical_ok_token": "登录奖励",
        "canonical_header_token": "登录奖励",
    },
    "resource_en": {
        "modal_title": "[Login Bonus]",
        "modal_body": "Start Dash Login Bonus Day 7",
        "header_title": "Login Bonus!",
        "announcement_close": "Close",
        "canonical_ok_token": "Login Bonus",
        "canonical_header_token": "Login Bonus",
    },
    "resource_jp": {
        "modal_title": "【ログインボーナス】",
        "modal_body": "スタートダッシュログインボーナス7日目",
        "header_title": "ログインボーナス!",
        "announcement_close": "閉じる",
        "canonical_ok_token": "ログインボーナス",
        "canonical_header_token": "ログインボーナス",
    },
    "resource_tw": {
        "modal_title": "【登入獎勵】",
        "modal_body": "新手衝刺登入獎勵第7天",
        "header_title": "登入獎勵!",
        "announcement_close": "關閉",
        "canonical_ok_token": "登入獎勵",
        "canonical_header_token": "登入獎勵",
    },
}


def _reject_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key!r}")
        result[key] = value
    return result


def _rects_overlap(a, b) -> bool:
    ax, ay, aw, ah = a
    bx, by, bw, bh = b
    return ax < bx + bw and ax + aw > bx and ay < by + bh and ay + ah > by


def _rect_contains(outer, inner) -> bool:
    ox, oy, ow, oh = outer
    ix, iy, iw, ih = inner
    return ix >= ox and iy >= oy and (ix + iw) <= (ox + ow) and (iy + ih) <= (oy + oh)


def _strip_edge_prefix(edge: str) -> str:
    return re.sub(r"^\[[^]]+\]", "", edge)


def _load_bundle_resource(bundle: str) -> Resource:
    resource = Resource()
    job = resource.post_bundle(RESOURCE_ROOT / "base").wait()
    if not job.succeeded:
        raise AssertionError("Failed to load base resource bundle")
    if bundle != "base":
        job = resource.post_bundle(RESOURCE_ROOT / bundle).wait()
        if not job.succeeded:
            raise AssertionError(f"Failed to load overlay bundle {bundle}")
    return resource


def _load_startup_global_raw(bundle: str) -> dict:
    """Load merged startup + global JSON dicts with deep recognition/action param merge."""
    merged = {}

    def deep_merge(dst: dict, src: dict) -> dict:
        out = dict(dst)
        for k, v in src.items():
            if k in out and isinstance(out[k], dict) and isinstance(v, dict):
                out[k] = deep_merge(out[k], v)
            else:
                out[k] = v
        return out

    for rel in (
        RESOURCE_ROOT / "base" / "pipeline" / "startup.json",
        RESOURCE_ROOT / "base" / "pipeline" / "global.json",
    ):
        data = json.loads(rel.read_text(encoding="utf-8-sig"), object_pairs_hook=_reject_duplicate_keys)
        merged = deep_merge(merged, data)

    if bundle != "base":
        for name in ("startup.json", "global.json"):
            overlay = RESOURCE_ROOT / bundle / "pipeline" / name
            if overlay.is_file():
                data = json.loads(
                    overlay.read_text(encoding="utf-8-sig"),
                    object_pairs_hook=_reject_duplicate_keys,
                )
                merged = deep_merge(merged, data)
    return merged


class _LoginReplayController(CustomController):
    def __init__(self, state):
        super().__init__()
        self.state = state

    def connect(self):
        return True

    def request_uuid(self):
        return "startup-login-reward-regression"

    def get_features(self):
        return 0

    def start_app(self, intent):
        self.state["starts"] += 1
        return True

    def screencap(self):
        return np.zeros((720, 1280, 3), dtype=np.uint8)

    def click(self, x, y):
        state = self.state
        node_name = state["matched"]
        state["clicks"].append((node_name, x, y))
        screen = state["screen"]

        if node_name == "Global.LoginReward.Ok":
            # Must click inside the OK button area
            if screen == "sprint_ok_modal":
                state["ok_popups_remaining"] -= 1
                if state["ok_popups_remaining"] <= 0:
                    state["screen"] = state["after_ok"]
        elif node_name in ("Global.LoginReward", "Global.LoginReward.Header"):
            # Clicking background GET! while OK modal is open does nothing (reproduces bug!)
            if screen == "sprint_ok_modal":
                return True
            if screen in ("daily_reward", "daily_reward_header_only"):
                state["screen"] = state["after_daily"]
        elif node_name == "Global.AnnouncementShutdown":
            if screen == "announcement":
                state["screen"] = "home"
        elif node_name == "Startup.OpenGame.Title":
            if screen == "title":
                state["screen"] = state["after_title"]
        return True


class _LoginReplayRecognition(CustomRecognition):
    def __init__(self, state, locale_sample):
        super().__init__()
        self.state = state
        self.sample = locale_sample

    def _screen_items(self, screen: str):
        """Return list of (text, (x, y, w, h)) visible on the simulated 1280x720 screen."""
        if screen == "sprint_ok_modal":
            # 图 1: modal title + body + OK button + dimmed day 6/7 GET! still visible behind modal!
            return [
                (self.sample["modal_title"], IMG1_MODAL_TITLE_BOX),
                (self.sample["modal_body"], (304, 210, 520, 48)),
                ("OK", IMG1_OK_BUTTON_BOX),
                ("GET!", IMG4_DAY7_GET_BOX),
            ]
        if screen == "daily_reward":
            # 图 4: header + Day 1 GET!
            return [
                (self.sample["header_title"], IMG4_HEADER_TITLE_BOX),
                ("GET!", IMG4_DAY1_GET_BOX),
            ]
        if screen == "daily_reward_header_only":
            # 图 4 when stylized GET! badge fails OCR, only header is readable
            return [
                (self.sample["header_title"], IMG4_HEADER_TITLE_BOX),
            ]
        if screen == "announcement":
            return [
                (self.sample["announcement_close"], (560, 550, 160, 50)),
            ]
        return []

    def _match_ocr(self, params, screen):
        roi = params.get("roi", [0, 0, 1280, 720])
        if roi == [0, 0, 0, 0]:
            roi = [0, 0, 1280, 720]
        patterns = params.get("expected", [])
        if isinstance(patterns, str):
            patterns = [patterns]
        for text, box in self._screen_items(screen):
            if not _rects_overlap(roi, box):
                continue
            if any(re.search(pat, text) for pat in patterns):
                return list(box)
        return None

    def _eval_sub(self, sub, screen):
        kind = sub.get("recognition") or sub.get("type")
        params = sub.get("param", sub)
        if kind == "OCR":
            return self._match_ocr(params, screen)
        return None

    def analyze(self, context, argv):
        screen = self.state["screen"]
        recognition = json.loads(argv.custom_recognition_param)
        kind = recognition["type"]
        params = recognition.get("param", {})
        box = None

        if kind == "ColorMatch":
            if screen == "home" and params.get("lower") == [[244, 237, 0]]:
                box = [757, 604, 92, 83]
        elif kind in ("FeatureMatch", "TemplateMatch"):
            templates = params.get("template", [])
            if isinstance(templates, str):
                templates = [templates]
            if "titlelogo.png" in templates and screen == "title":
                box = [500, 300, 200, 100]
        elif kind == "OCR":
            box = self._match_ocr(params, screen)
        elif kind == "And":
            boxes = []
            for sub in params.get("all_of", []):
                sub_box = self._eval_sub(sub, screen)
                if sub_box is None:
                    boxes = None
                    break
                boxes.append(sub_box)
            if boxes is not None:
                box = boxes[params.get("box_index", 0)]
        elif kind == "Or":
            for sub in params.get("any_of", []):
                sub_box = self._eval_sub(sub, screen)
                if sub_box is not None:
                    box = sub_box
                    break

        if box is not None:
            self.state["matched"] = argv.node_name
            return box
        return None


class _NoopAction(CustomAction):
    def run(self, context, argv):
        return False


class StartupLoginRewardTests(unittest.TestCase):
    def _replay(
        self,
        bundle: str,
        *,
        entry: str = "Startup.Entry",
        screen: str = "sprint_ok_modal",
        ok_popups: int = 1,
        after_title: str = "sprint_ok_modal",
        after_ok: str = "daily_reward",
        after_daily: str = "home",
    ):
        state = {
            "screen": screen,
            "ok_popups_remaining": ok_popups,
            "after_title": after_title,
            "after_ok": after_ok,
            "after_daily": after_daily,
            "starts": 0,
            "clicks": [],
            "matched": None,
        }
        pipeline = _load_startup_global_raw(bundle)
        for node in pipeline.values():
            if "recognition" in node:
                node["recognition"] = {
                    "type": "Custom",
                    "param": {
                        "custom_recognition": "LoginReplayRecognition",
                        "custom_recognition_param": node["recognition"],
                    },
                }
            node.update(
                pre_delay=0,
                post_delay=0,
                pre_wait_freezes=0,
                post_wait_freezes=0,
                timeout=40,
                rate_limit=1,
            )

        with tempfile.TemporaryDirectory() as tmpdir:
            bundle_dir = Path(tmpdir)
            (bundle_dir / "pipeline").mkdir()
            (bundle_dir / "pipeline" / "startup.json").write_text(
                json.dumps(pipeline, ensure_ascii=False), encoding="utf-8"
            )
            resource = Resource()
            resource.register_custom_recognition(
                "LoginReplayRecognition",
                _LoginReplayRecognition(state, LOCALE_SAMPLES[bundle]),
            )
            resource.register_custom_action("GoBack", _NoopAction())
            resource.register_custom_action("CloseTeamSelect", _NoopAction())
            self.assertTrue(resource.post_bundle(bundle_dir).wait().status.succeeded)

            controller = _LoginReplayController(state)
            self.assertTrue(controller.post_connection().wait().status.succeeded)
            tasker = Tasker()
            self.assertTrue(tasker.bind(resource, controller))

            timed_out = threading.Event()

            def stop_loop():
                timed_out.set()
                tasker.post_stop()

            watchdog = threading.Timer(4, stop_loop)
            watchdog.start()
            try:
                succeeded = tasker.post_task(entry).wait().status.succeeded
            finally:
                watchdog.cancel()

            self.assertFalse(timed_out.is_set(), f"{bundle}: timed out: {state}")

        self.assertTrue(succeeded, f"{bundle}: task failed: {state}")
        self.assertEqual(state["screen"], "home", f"{bundle}: did not reach home: {state}")
        return state

    def test_all_four_bundles_load_cleanly_in_maaframework(self):
        for bundle in BUNDLES:
            with self.subTest(bundle=bundle):
                resource = _load_bundle_resource(bundle)
                for node_name in (
                    "Startup.Entry",
                    "Global.Entry",
                    "Global.LoginReward.Ok",
                    "Global.LoginReward",
                    "Global.LoginReward.Header",
                    "Global.HomePage",
                ):
                    data = resource.get_node_data(node_name)
                    self.assertIsNotNone(data, f"{bundle}: missing node {node_name}")

                ok_node = resource.get_node_data("Global.LoginReward.Ok")
                self.assertEqual(ok_node["recognition"]["type"], "And")
                self.assertEqual(ok_node["recognition"]["param"]["box_index"], 1)
                all_of = ok_node["recognition"]["param"]["all_of"]
                self.assertEqual(len(all_of), 2)
                title_expected = all_of[0]["recognition"]["param"]["expected"]
                ok_expected = all_of[1]["recognition"]["param"]["expected"]
                self.assertIn(LOCALE_SAMPLES[bundle]["canonical_ok_token"], title_expected)
                self.assertIn("OK", ok_expected)

                header_node = resource.get_node_data("Global.LoginReward.Header")
                header_expected = header_node["recognition"]["param"]["expected"]
                self.assertIn(LOCALE_SAMPLES[bundle]["canonical_header_token"], header_expected)

    def test_node_reference_closure_and_reachability_from_startup_entry(self):
        for bundle in BUNDLES:
            with self.subTest(bundle=bundle):
                nodes = _load_startup_global_raw(bundle)
                for node_name, node_def in nodes.items():
                    for field in ("next", "on_error"):
                        for edge in node_def.get(field, []):
                            target = _strip_edge_prefix(edge)
                            self.assertIn(
                                target,
                                nodes,
                                f"{bundle}:{node_name}.{field} references unknown node {edge}",
                            )

                # BFS reachability from Startup.Entry
                visited = set()
                queue = ["Startup.Entry"]
                while queue:
                    cur = queue.pop(0)
                    if cur in visited:
                        continue
                    visited.add(cur)
                    for field in ("next", "on_error"):
                        for edge in nodes[cur].get(field, []):
                            queue.append(_strip_edge_prefix(edge))

                for required in (
                    "Global.Entry",
                    "Global.LoginReward.Ok",
                    "Global.LoginReward",
                    "Global.LoginReward.Header",
                    "Global.HomePage",
                ):
                    self.assertIn(required, visited, f"{bundle}: {required} unreachable from Startup.Entry")

    def test_login_reward_ok_precedes_daily_reward_and_closes_loop(self):
        for bundle in BUNDLES:
            with self.subTest(bundle=bundle):
                nodes = _load_startup_global_raw(bundle)
                for router in (
                    "Global.Entry",
                    "Global.GoBackToHomePage",
                    "Global.LoginReward.Ok",
                    "Global.LoginReward",
                    "Global.LoginReward.Header",
                ):
                    next_names = [_strip_edge_prefix(e) for e in nodes[router].get("next", [])]
                    self.assertIn("Global.LoginReward.Ok", next_names, f"{bundle}:{router}")
                    self.assertIn("Global.LoginReward", next_names, f"{bundle}:{router}")
                    self.assertIn("Global.LoginReward.Header", next_names, f"{bundle}:{router}")
                    idx_ok = next_names.index("Global.LoginReward.Ok")
                    idx_get = next_names.index("Global.LoginReward")
                    idx_hdr = next_names.index("Global.LoginReward.Header")
                    self.assertLess(idx_ok, idx_get, f"{bundle}:{router} must check OK modal before GET!")
                    self.assertLess(idx_ok, idx_hdr, f"{bundle}:{router} must check OK modal before Header!")

                for reward_node in (
                    "Global.LoginReward.Ok",
                    "Global.LoginReward",
                    "Global.LoginReward.Header",
                ):
                    next_names = [_strip_edge_prefix(e) for e in nodes[reward_node]["next"]]
                    on_error_names = [_strip_edge_prefix(e) for e in nodes[reward_node]["on_error"]]
                    self.assertIn("Global.HomePage", next_names, f"{bundle}:{reward_node}")
                    self.assertIn("Global.AnnouncementShutdown", next_names, f"{bundle}:{reward_node}")
                    self.assertIn("Global.AnnouncementWebClose", next_names, f"{bundle}:{reward_node}")
                    self.assertIn("Global.Entry", on_error_names, f"{bundle}:{reward_node}")

    def test_click_targets_and_rois_avoid_greeting_and_announcement_danger_zones(self):
        for bundle in BUNDLES:
            with self.subTest(bundle=bundle):
                nodes = _load_startup_global_raw(bundle)

                # 1. Global.LoginReward.Ok ROIs & click box (box_index=1 -> OK button ROI)
                ok_param = nodes["Global.LoginReward.Ok"]["recognition"]["param"]
                title_roi = tuple(ok_param["all_of"][0]["roi"])
                ok_btn_roi = tuple(ok_param["all_of"][1]["roi"])
                self.assertTrue(_rect_contains(title_roi, IMG1_MODAL_TITLE_BOX))
                self.assertTrue(_rect_contains(ok_btn_roi, IMG1_OK_BUTTON_BOX))
                self.assertFalse(_rects_overlap(ok_btn_roi, GREETING_BUTTON_ZONE))
                self.assertFalse(_rects_overlap(ok_btn_roi, TOP_LEFT_ANNOUNCEMENT_ZONE))
                self.assertFalse(_rects_overlap(ok_btn_roi, BOTTOM_NAV_ZONE))

                # 2. Global.LoginReward GET! ROI & explicit safe click target
                daily_node = nodes["Global.LoginReward"]
                get_roi = tuple(daily_node["recognition"]["param"]["roi"])
                self.assertTrue(_rect_contains(get_roi, IMG4_DAY1_GET_BOX))
                self.assertTrue(_rect_contains(get_roi, IMG4_DAY7_GET_BOX))
                daily_target = tuple(daily_node["action"]["param"]["target"])
                self.assertFalse(_rects_overlap(daily_target, GREETING_BUTTON_ZONE))
                self.assertFalse(_rects_overlap(daily_target, TOP_LEFT_ANNOUNCEMENT_ZONE))
                self.assertFalse(_rects_overlap(daily_target, BOTTOM_NAV_ZONE))

                # 3. Global.LoginReward.Header ROI (must stay above 图 1 modal title y>=135) & safe click target
                hdr_node = nodes["Global.LoginReward.Header"]
                hdr_roi = tuple(hdr_node["recognition"]["param"]["roi"])
                self.assertTrue(_rect_contains(hdr_roi, IMG4_HEADER_TITLE_BOX))
                self.assertLessEqual(
                    hdr_roi[1] + hdr_roi[3],
                    IMG1_MODAL_TITLE_BOX[1],
                    "Header ROI should not overlap 图 1 modal title area",
                )
                hdr_target = tuple(hdr_node["action"]["param"]["target"])
                self.assertFalse(_rects_overlap(hdr_target, GREETING_BUTTON_ZONE))
                self.assertFalse(_rects_overlap(hdr_target, TOP_LEFT_ANNOUNCEMENT_ZONE))
                self.assertFalse(_rects_overlap(hdr_target, BOTTOM_NAV_ZONE))

    def test_replay_sprint_ok_modal_over_dimmed_get_then_daily_reward_all_locales(self):
        for bundle in BUNDLES:
            with self.subTest(bundle=bundle):
                state = self._replay(
                    bundle,
                    entry="Startup.Entry",
                    screen="sprint_ok_modal",
                    ok_popups=1,
                    after_ok="daily_reward",
                    after_daily="announcement",
                )
                clicked_nodes = [name for name, _, _ in state["clicks"]]
                self.assertEqual(
                    clicked_nodes,
                    ["Global.LoginReward.Ok", "Global.LoginReward", "Global.AnnouncementShutdown"],
                )
                self.assertEqual(state["starts"], 0)
                # Verify every click coordinate avoids greeting button and top-left announcement
                for name, cx, cy in state["clicks"]:
                    pt = (cx, cy, 1, 1)
                    self.assertFalse(_rects_overlap(pt, GREETING_BUTTON_ZONE), (bundle, name, cx, cy))
                    self.assertFalse(_rects_overlap(pt, TOP_LEFT_ANNOUNCEMENT_ZONE), (bundle, name, cx, cy))

    def test_replay_global_entry_recovers_from_sprint_ok_modal_directly_to_home(self):
        """Reproduces 图 2 where Dungeon/next task enters Global.Entry while 图 1 modal is on screen."""
        state = self._replay(
            "base",
            entry="Global.Entry",
            screen="sprint_ok_modal",
            ok_popups=2,
            after_ok="daily_reward",
            after_daily="home",
        )
        clicked_nodes = [name for name, _, _ in state["clicks"]]
        self.assertEqual(
            clicked_nodes,
            ["Global.LoginReward.Ok", "Global.LoginReward.Ok", "Global.LoginReward"],
        )
        self.assertEqual(state["starts"], 0)

    def test_replay_daily_reward_header_fallback_without_get_all_locales(self):
        """图 4 when stylized GET! badge fails OCR: localized header node must dismiss safely to HomePage."""
        for bundle in BUNDLES:
            with self.subTest(bundle=bundle):
                state = self._replay(
                    bundle,
                    entry="Startup.Entry",
                    screen="daily_reward_header_only",
                    after_daily="home",
                )
                clicked_nodes = [name for name, _, _ in state["clicks"]]
                self.assertEqual(clicked_nodes, ["Global.LoginReward.Header"])
                _, cx, cy = state["clicks"][0]
                self.assertFalse(_rects_overlap((cx, cy, 1, 1), GREETING_BUTTON_ZONE))
                self.assertFalse(_rects_overlap((cx, cy, 1, 1), TOP_LEFT_ANNOUNCEMENT_ZONE))


if __name__ == "__main__":
    unittest.main()

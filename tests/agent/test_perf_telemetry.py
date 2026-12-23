"""Unit and integration tests for lightweight structured telemetry (perf_telemetry)."""

from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import stat
import sys
import tempfile
import time
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

import numpy as np

from agent_modules import ROOT, load_agent_module


def _load_perf_telemetry():
    existing = sys.modules.get("utils.perf_telemetry")
    if existing is not None:
        return existing
    pt_path = ROOT / "src" / "agent" / "utils" / "perf_telemetry.py"
    spec = importlib.util.spec_from_file_location("utils.perf_telemetry", pt_path)
    mod = importlib.util.module_from_spec(spec)
    sys.modules["utils.perf_telemetry"] = mod
    spec.loader.exec_module(mod)
    return mod


perf_telemetry = _load_perf_telemetry()


class PerfTelemetryCoreTests(unittest.TestCase):
    def setUp(self) -> None:
        perf_telemetry.reset()
        self._orig_trace = os.environ.pop(perf_telemetry.TRACE_ENV_VAR, None)

    def tearDown(self) -> None:
        perf_telemetry.reset()
        if self._orig_trace is not None:
            os.environ[perf_telemetry.TRACE_ENV_VAR] = self._orig_trace
        else:
            os.environ.pop(perf_telemetry.TRACE_ENV_VAR, None)

    def test_ring_buffer_bounded_at_512_without_leak(self) -> None:
        self.assertEqual(perf_telemetry.MAX_EVENTS, 512)
        for i in range(1000):
            perf_telemetry.record("ring_test", float(i), backend="mem", seq=i)

        events = perf_telemetry.get_recent_events()
        self.assertEqual(len(events), 512)
        self.assertEqual(events[0]["meta"]["seq"], 488)
        self.assertEqual(events[-1]["meta"]["seq"], 999)

        summary = perf_telemetry.summarize()
        self.assertIn("ring_test/mem", summary)
        stats = summary["ring_test/mem"]
        self.assertEqual(stats["count"], 512)
        self.assertAlmostEqual(stats["max_ms"], 999.0, places=3)
        self.assertAlmostEqual(stats["p50_ms"], 743.5, places=2)
        self.assertGreater(stats["p95_ms"], 950.0)
        self.assertEqual(stats["fallback_count"], 0)
        self.assertGreaterEqual(stats["last_private_mb"], 0.0)

        perf_telemetry.reset()
        self.assertEqual(perf_telemetry.get_recent_events(), [])
        self.assertEqual(perf_telemetry.summarize(), {})

    def test_jsonl_trace_output_and_schema_validation(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            trace_file = Path(tmpdir) / "nested" / "perf_trace.jsonl"

            # Unset env var must perform zero disk I/O
            perf_telemetry.record("no_io", 1.25, backend="tiny_dll", fallback=False)
            self.assertFalse(trace_file.exists())

            with patch.dict(os.environ, {perf_telemetry.TRACE_ENV_VAR: str(trace_file)}):
                with perf_telemetry.span("select_support_page_scan", backend="tiny_dll") as sp:
                    sp.set(cards_found=3, fallback=False)
                perf_telemetry.record(
                    "select_support_page_scan",
                    42.5,
                    backend="utils_ocr",
                    ok=True,
                    cards_found=2,
                    fallback=True,
                )

            self.assertTrue(trace_file.is_file())
            lines = trace_file.read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(lines), 2)

            expected_keys = {"ts", "stage", "backend", "elapsed_ms", "private_mb", "ok", "meta"}
            parsed = [json.loads(line) for line in lines]
            for ev in parsed:
                self.assertEqual(set(ev.keys()), expected_keys)
                self.assertIsInstance(ev["ts"], (int, float))
                self.assertIsInstance(ev["stage"], str)
                self.assertIsInstance(ev["backend"], str)
                self.assertIsInstance(ev["elapsed_ms"], (int, float))
                self.assertGreaterEqual(ev["elapsed_ms"], 0.0)
                self.assertIsInstance(ev["private_mb"], (int, float))
                self.assertGreaterEqual(ev["private_mb"], 0.0)
                self.assertIsInstance(ev["ok"], bool)
                self.assertIsInstance(ev["meta"], dict)

            self.assertEqual(parsed[0]["stage"], "select_support_page_scan")
            self.assertEqual(parsed[0]["backend"], "tiny_dll")
            self.assertEqual(parsed[0]["meta"]["cards_found"], 3)
            self.assertFalse(parsed[0]["meta"]["fallback"])
            self.assertEqual(parsed[1]["backend"], "utils_ocr")
            self.assertTrue(parsed[1]["meta"]["fallback"])

            summary = perf_telemetry.summarize()
            self.assertEqual(summary["select_support_page_scan/tiny_dll"]["fallback_count"], 0)
            self.assertEqual(summary["select_support_page_scan/utils_ocr"]["fallback_count"], 1)
            # Summary itself must be JSON-serializable for AI Agent consumption
            json.dumps(summary)

    def test_windows_private_memory_real_readout_and_non_windows_degradation(self) -> None:
        mem_info = perf_telemetry.get_process_memory_info()
        if os.name == "nt":
            self.assertGreater(mem_info["private_mb"], 0.0)
            self.assertGreater(mem_info["working_set_mb"], 0.0)
            self.assertGreater(perf_telemetry.get_process_memory_mb(), 0.0)
            ev = perf_telemetry.record("mem_probe", 0.5, backend="win32")
            self.assertIsNotNone(ev)
            self.assertGreater(ev["private_mb"], 0.0)

        # Simulate non-Windows / reader unavailable: must degrade safely without raising
        with patch.object(perf_telemetry, "_WIN32_MEM_READER", None):
            val = perf_telemetry.get_process_memory_mb()
            self.assertIsInstance(val, float)
            self.assertGreaterEqual(val, 0.0)

    def test_1000_span_overhead_benchmark_p50_under_0_1_ms(self) -> None:
        # Warm up once
        with perf_telemetry.span("warmup", backend="noop"):
            pass
        perf_telemetry.reset()

        samples_ms: list[float] = []
        for _ in range(1000):
            t0 = time.perf_counter()
            with perf_telemetry.span("bench_span", backend="noop", fallback=False):
                pass
            samples_ms.append((time.perf_counter() - t0) * 1000.0)

        samples_ms.sort()
        p50_ms = samples_ms[len(samples_ms) // 2]
        p95_ms = samples_ms[int(len(samples_ms) * 0.95)]
        self.assertLess(
            p50_ms,
            0.1,
            f"span() overhead p50={p50_ms:.5f} ms exceeded 0.1 ms (p95={p95_ms:.5f} ms)",
        )
        self.assertEqual(len(perf_telemetry.get_recent_events()), perf_telemetry.MAX_EVENTS)

    def test_telemetry_exceptions_never_break_business_flow(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            # 1) Directory path as HAA_PERF_TRACE (invalid file target)
            with patch.dict(os.environ, {perf_telemetry.TRACE_ENV_VAR: tmpdir}):
                with perf_telemetry.span("invalid_dir_trace", backend="tiny_dll"):
                    result = 42
                self.assertEqual(result, 42)

            # 2) Read-only file path as HAA_PERF_TRACE
            ro_file = Path(tmpdir) / "readonly.jsonl"
            ro_file.write_text("", encoding="utf-8")
            os.chmod(ro_file, stat.S_IREAD)
            try:
                with patch.dict(os.environ, {perf_telemetry.TRACE_ENV_VAR: str(ro_file)}):
                    with perf_telemetry.span("readonly_trace", backend="tiny_dll"):
                        ok_val = "still_running"
                    self.assertEqual(ok_val, "still_running")
            finally:
                os.chmod(ro_file, stat.S_IWRITE | stat.S_IREAD)

            # 3) Illegal filename characters in HAA_PERF_TRACE
            bad_path = str(Path(tmpdir) / "bad<>|?:*name.jsonl")
            with patch.dict(os.environ, {perf_telemetry.TRACE_ENV_VAR: bad_path}):
                ev = perf_telemetry.record("bad_path_trace", 1.0, backend="tiny_dll")
                self.assertIsNotNone(ev)

        # 4) Internal memory reader raising must not break span()
        with patch.object(perf_telemetry, "_read_process_memory_pair_mb", side_effect=RuntimeError("mem fail")):
            with perf_telemetry.span("mem_fail_span", backend="noop"):
                business_ok = True
            self.assertTrue(business_ok)

        # 5) Business exception inside span must propagate normally and record ok=False
        perf_telemetry.reset()
        with self.assertRaisesRegex(ValueError, "business error"):
            with perf_telemetry.span("user_error_span", backend="utils_ocr"):
                raise ValueError("business error")
        evs = perf_telemetry.get_recent_events(stage="user_error_span")
        self.assertEqual(len(evs), 1)
        self.assertFalse(evs[0]["ok"])
        self.assertEqual(evs[0]["meta"].get("error"), "ValueError")


class ActionTelemetryIntegrationTests(unittest.TestCase):
    def setUp(self) -> None:
        perf_telemetry.reset()
        self._orig_trace = os.environ.pop(perf_telemetry.TRACE_ENV_VAR, None)

    def tearDown(self) -> None:
        perf_telemetry.reset()
        if self._orig_trace is not None:
            os.environ[perf_telemetry.TRACE_ENV_VAR] = self._orig_trace
        else:
            os.environ.pop(perf_telemetry.TRACE_ENV_VAR, None)

    def test_resource_record_emits_tiny_and_fallback_telemetry(self) -> None:
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("120", 0.96),
            ("45", 0.95),
            ("98000", 0.94),
            ("60/72", 0.97),
        ]
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))
        app_state = {}
        fake_data_io = Mock(
            read_app_state=Mock(side_effect=lambda _k, default=None: dict(app_state) if app_state else (default or {})),
            write_app_state=Mock(side_effect=lambda _k, val: app_state.update(val)),
        )
        mod = load_agent_module(
            "agent/custom/action/resource_record.py",
            data_io=fake_data_io,
            tiny_ocr_ctypes=fake_tiny,
            perf_telemetry=perf_telemetry,
        )
        action = mod.ResourceRecord()
        frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx = NS(tasker=NS(controller=NS(cached_image=frame)))
        argv = NS(
            node_name="ResourceRecord.Stone",
            custom_action_param=json.dumps({"metric": "Stone"}),
            reco_detail=NS(filtered_results=[NS(text="120")]),
        )

        # 1) Tiny DLL fast path
        self.assertTrue(action.run(ctx, argv))
        events = perf_telemetry.get_recent_events(stage="resource_record")
        self.assertEqual(len(events), 1)
        self.assertEqual(events[0]["backend"], "tiny_dll")
        self.assertFalse(events[0]["meta"]["fallback"])
        self.assertTrue(events[0]["ok"])

        # 2) Tiny DLL failure -> UtilsOCR fallback
        fake_engine.recognize_batch_bgr.return_value = []
        self.assertTrue(action.run(ctx, argv))
        events = perf_telemetry.get_recent_events(stage="resource_record")
        self.assertEqual(len(events), 2)
        self.assertEqual(events[1]["backend"], "utils_ocr")
        self.assertTrue(events[1]["meta"]["fallback"])

    def test_combat_drink_emits_tiny_and_fallback_telemetry(self) -> None:
        shared = NS(current_lang="cn", IGNORE_LIST=[], drink_times=dict(All=0, Half=0, Mini=0, Ranpoil=0))
        fake_engine = Mock()
        fake_engine.recognize_batch_bgr.return_value = [
            ("使用转光石，体力+72（剩余89个）", 0.96),
            ("使用全体力补充液，体力+72（剩余8个）", 0.97),
            ("使用半体力补充液，体力+36（剩余7个）", 0.96),
            ("使用1个微体力补充液，体力+10（剩余1个）", 0.97),
        ]
        fake_tiny = NS(try_get_engine=Mock(return_value=fake_engine))
        mod = load_agent_module(
            "agent/custom/action/combat_drink.py",
            info_share=shared,
            proj_path=NS(AUTO_COMBAT_DIR="unused"),
            act_mgr=Mock(detect_lang=Mock(return_value="cn"), task_succeeded=lambda t: True),
            tiny_ocr_ctypes=fake_tiny,
            perf_telemetry=perf_telemetry,
        )
        action = mod.CombatDrink()
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)
        ocr_items = [
            NS(text="使用半体力补充液，体力+36（剩余5个）", box=[445, 428, 410, 32]),
        ]
        ctx.run_recognition.return_value = NS(filtered_results=ocr_items, all_results=ocr_items)

        # 1) CN Tiny DLL fast path
        inv_tiny = action._scan_stamina_dialog(ctx, lang="cn")
        self.assertEqual(inv_tiny["Half"]["remaining"], 7)

        # 2) CN Tiny DLL anomaly -> fallback to UtilsOCR
        fake_engine.recognize_batch_bgr.return_value = [("bad", 0.1)] * 4
        inv_fb = action._scan_stamina_dialog(ctx, lang="cn")
        self.assertEqual(inv_fb["Half"]["remaining"], 5)

        # 3) Non-CN -> direct UtilsOCR without fallback
        action._scan_stamina_dialog(ctx, lang="jp")

        events = perf_telemetry.get_recent_events(stage="combat_drink_parse")
        self.assertEqual(len(events), 3)
        self.assertEqual(events[0]["backend"], "tiny_dll")
        self.assertFalse(events[0]["meta"]["fallback"])
        self.assertEqual(events[1]["backend"], "utils_ocr")
        self.assertTrue(events[1]["meta"]["fallback"])
        self.assertEqual(events[2]["backend"], "utils_ocr")
        self.assertFalse(events[2]["meta"]["fallback"])

    def test_select_support_emits_page_scan_avatar_and_full_run_telemetry(self) -> None:
        shared = NS(select_support_fast=True)
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
        mod = load_agent_module(
            "agent/custom/action/select_support.py",
            info_share=shared,
            act_mgr=helper.act_mgr,
            proj_path=NS(AUTO_COMBAT_DIR="unused", UI_FILE="unused", CHAR_FILE="unused", IMAGE_DIR=Path("unused")),
            perf_telemetry=perf_telemetry,
        )
        action = mod.SelectSupport()
        frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = frame
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = None
        ctx.tasker.controller.post_click.return_value.wait.return_value = None

        # 1) Page scan: tiny_dll fast path vs utils_ocr fallback
        fake_fast = NS(
            is_tiny_ocr_available=Mock(return_value=True),
            scan_page_numbers_fast=Mock(return_value={
                "fallback_required": False,
                "cards": [
                    {"Level": 80, "HP": 12000, "ATK": 9500, "band_y": [180, 315], "box": [730, 202, 220, 90], "fingerprint": "F0"},
                    {"Level": 75, "HP": 10000, "ATK": 8200, "band_y": [340, 475], "box": [730, 362, 220, 90], "fingerprint": "F1"},
                ],
                "timings_ms": {"total": 4.2},
            }),
        )
        with patch.object(mod, "support_fast_scan", fake_fast):
            cards, _ = action._scan_live_page_cards(ctx, frame, None, "water", 0, 0)
        self.assertEqual(len(cards), 2)

        # Fallback path when tiny_dll requests fallback
        fake_fast.scan_page_numbers_fast.return_value = {"fallback_required": True, "cards": [], "reason": "low_conf"}
        ctx.run_recognition.return_value = NS(
            all_results=[
                NS(text="P1", box=[50, 195, 60, 24]),
                NS(text="RANK", box=[62, 250, 47, 20]),
                NS(text="Level", box=[730, 197, 59, 24]),
                NS(text="80/80", box=[827, 197, 59, 24]),
                NS(text="HP", box=[730, 255, 38, 24]),
                NS(text="11000", box=[825, 255, 62, 24]),
                NS(text="ATK", box=[730, 285, 47, 24]),
                NS(text="7600", box=[834, 285, 53, 24]),
            ]
        )
        with patch.object(mod, "support_fast_scan", fake_fast):
            fb_cards, _ = action._scan_live_page_cards(ctx, frame, None, "water", 0, 0)
        self.assertEqual(len(fb_cards), 1)

        page_events = perf_telemetry.get_recent_events(stage="select_support_page_scan")
        self.assertEqual(len(page_events), 2)
        self.assertEqual(page_events[0]["backend"], "tiny_dll")
        self.assertEqual(page_events[0]["meta"]["cards_found"], 2)
        self.assertFalse(page_events[0]["meta"]["fallback"])
        self.assertEqual(page_events[1]["backend"], "utils_ocr")
        self.assertEqual(page_events[1]["meta"]["cards_found"], 1)
        self.assertTrue(page_events[1]["meta"]["fallback"])

        # 2) Avatar / AR enrichment: v2_avatar vs sift_fallback
        fake_avatar = NS(
            load_v2_index=Mock(return_value={"ready": True}),
            identify_support_card=Mock(return_value={
                "character_name": "kyouma",
                "character_id": 2,
                "character_element": "fire",
                "ar_name": "",
                "element_unknown": False,
            }),
        )
        cards_v2 = [{"_band": [180, 315], "character_name": "", "ar_name": "", "element": ""}]
        with patch.object(mod, "avatar_identifier", fake_avatar):
            action._enrich_cards_with_character_and_ar(
                ctx, frame, cards_v2, [{"name": "kyouma", "variant_id": 2}], set(), "AND"
            )

        # SIFT fallback when v2 index unavailable
        fake_avatar.load_v2_index.return_value = None
        ctx.run_recognition.return_value = NS(hit=True, box=[500, 220, 80, 80], best_result=NS(detail={}))
        cards_sift = [{"_band": [180, 315], "character_name": "", "ar_name": "", "element": ""}]
        with patch.object(mod, "avatar_identifier", fake_avatar):
            action._enrich_cards_with_character_and_ar(
                ctx, frame, cards_sift, [{"name": "kyouma", "variant_id": 2}], set(), "AND"
            )

        avatar_events = perf_telemetry.get_recent_events(stage="select_support_avatar_ar")
        self.assertEqual(len(avatar_events), 2)
        self.assertEqual(avatar_events[0]["backend"], "v2_avatar")
        self.assertEqual(avatar_events[0]["meta"]["cards_found"], 1)
        self.assertFalse(avatar_events[0]["meta"]["fallback"])
        self.assertEqual(avatar_events[1]["backend"], "sift_fallback")
        self.assertEqual(avatar_events[1]["meta"]["cards_found"], 1)
        self.assertTrue(avatar_events[1]["meta"]["fallback"])

        # 3) Full SelectSupport.run() span
        fake_fast.scan_page_numbers_fast.return_value = {
            "fallback_required": False,
            "cards": [
                {"Level": 85, "HP": 13000, "ATK": 9900, "band_y": [180, 315], "box": [730, 202, 220, 90], "fingerprint": "WIN"},
            ],
            "timings_ms": {"total": 3.5},
        }
        rule_param = json.dumps({
            "rule": {
                "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                "sort": {"mode": "atk"},
            }
        })
        argv = NS(node_name="Global.AutoCombat.SelectSupport", custom_action_param=rule_param)
        with (
            patch.object(mod, "support_fast_scan", fake_fast),
            patch.object(action, "_click_support_tab", return_value=True),
            patch.object(action, "_ensure_info_view", return_value=True),
            patch.object(action, "_identify_winner_card_if_needed"),
        ):
            self.assertTrue(action.run(ctx, argv))

        run_events = perf_telemetry.get_recent_events(stage="select_support")
        self.assertEqual(len(run_events), 1)
        self.assertTrue(run_events[0]["ok"])
        self.assertEqual(run_events[0]["backend"], "v2_rule")
        self.assertEqual(run_events[0]["meta"]["cards_found"], 1)

        summary = perf_telemetry.summarize()
        self.assertIn("select_support/v2_rule", summary)
        self.assertIn("select_support_page_scan/tiny_dll", summary)
        self.assertIn("select_support_page_scan/utils_ocr", summary)
        self.assertIn("select_support_avatar_ar/v2_avatar", summary)
        self.assertIn("select_support_avatar_ar/sift_fallback", summary)


if __name__ == "__main__":
    unittest.main()

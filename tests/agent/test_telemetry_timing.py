"""Unit tests for lightweight stage telemetry in src/agent/utils/action_ctx.py."""

from __future__ import annotations

import os
import re
import sys
import time
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
AGENT_DIR = ROOT / "src" / "agent"
if str(AGENT_DIR) not in sys.path:
    sys.path.insert(0, str(AGENT_DIR))

from utils.action_ctx import (  # noqa: E402
    ActionContext,
    MAX_STAGE_TIMINGS,
    StageTimingRecord,
    clear_stage_timings,
    get_recent_stage_timings,
    record_stage_timing,
    resolve_run_id,
    set_stage_timing_callback,
)


def _make_context(
    *,
    stopping: bool = False,
    screencap_ok: bool = True,
    cached_image: object = "FRAME",
    ocr_result: object = "OCR_RES",
    sleep_sec: float = 0.0,
):
    def _wait():
        if sleep_sec > 0:
            time.sleep(sleep_sec)
        return SimpleNamespace(status=SimpleNamespace(succeeded=screencap_ok))

    controller = SimpleNamespace(
        post_screencap=lambda: SimpleNamespace(wait=_wait),
        cached_image=cached_image,
    )

    def _run_recognition(name, image, pipeline_override=None):
        if sleep_sec > 0:
            time.sleep(sleep_sec)
        return ocr_result

    return SimpleNamespace(
        tasker=SimpleNamespace(stopping=stopping, controller=controller),
        run_recognition=_run_recognition,
    )


class TelemetryTimingTests(unittest.TestCase):
    def setUp(self) -> None:
        clear_stage_timings()
        set_stage_timing_callback(None)

    def tearDown(self) -> None:
        clear_stage_timings()
        set_stage_timing_callback(None)

    def test_correlates_run_id_from_env_and_explicit_arg(self) -> None:
        emitted: list[StageTimingRecord] = []
        set_stage_timing_callback(emitted.append)

        with mock.patch.dict(os.environ, {"HAA_RUN_ID": "envrun123456"}, clear=False):
            ctx = _make_context(cached_image="IMG-1", ocr_result={"text": "OK"})
            img = ActionContext.screencap(ctx)
            res = ActionContext.ocr(ctx, img, [0, 0, 100, 50], expected=["OK"])
            self.assertEqual(img, "IMG-1")
            self.assertEqual(res, {"text": "OK"})

            # Explicit run_id overrides env var
            ActionContext.screencap(ctx, run_id="explicit-99")
            ActionContext.ocr(ctx, img, [1, 2, 3, 4], run_id="explicit-99")

        timings = get_recent_stage_timings()
        self.assertEqual(len(timings), 4)
        self.assertEqual(len(emitted), 4)

        self.assertEqual(timings[0].run_id, "envrun123456")
        self.assertEqual(timings[0].stage, "screenshot")
        self.assertTrue(timings[0].ok)
        self.assertGreaterEqual(timings[0].duration_ms, 0.0)

        self.assertEqual(timings[1].run_id, "envrun123456")
        self.assertEqual(timings[1].stage, "ocr")
        self.assertTrue(timings[1].ok)
        self.assertGreaterEqual(timings[1].duration_ms, 0.0)

        self.assertEqual(timings[2].run_id, "explicit-99")
        self.assertEqual(timings[2].stage, "screenshot")
        self.assertEqual(timings[3].run_id, "explicit-99")
        self.assertEqual(timings[3].stage, "ocr")

        pattern = re.compile(r"^\[Telemetry\] runId=\S+ stage=(screenshot|ocr) durationMs=\d+\.\d{2} ok=(true|false)( detail=\S+)?$")
        for rec in timings:
            self.assertRegex(rec.format_line(), pattern)

    def test_standalone_fallback_when_env_missing(self) -> None:
        env = {k: v for k, v in os.environ.items() if k != "HAA_RUN_ID"}
        with mock.patch.dict(os.environ, env, clear=True):
            self.assertEqual(resolve_run_id(), "standalone")
            self.assertEqual(resolve_run_id("   "), "standalone")
            self.assertEqual(resolve_run_id("custom-1"), "custom-1")
            ctx = _make_context()
            ActionContext.ocr(ctx, "IMG", [0, 0, 10, 10])
        timings = get_recent_stage_timings()
        self.assertEqual(len(timings), 1)
        self.assertEqual(timings[0].run_id, "standalone")
        self.assertEqual(timings[0].stage, "ocr")

    def test_measures_non_negative_real_elapsed_duration(self) -> None:
        ctx = _make_context(sleep_sec=0.015)
        ActionContext.screencap(ctx, run_id="dur-check")
        ActionContext.ocr(ctx, "IMG", [0, 0, 10, 10], run_id="dur-check")
        timings = get_recent_stage_timings()
        self.assertEqual(len(timings), 2)
        for rec in timings:
            self.assertGreaterEqual(rec.duration_ms, 8.0)

    def test_ring_buffer_is_strictly_bounded(self) -> None:
        total = MAX_STAGE_TIMINGS + 80
        for i in range(total):
            record_stage_timing("ocr", time.perf_counter(), True, run_id=f"r{i}", detail=f"i={i}")
        timings = get_recent_stage_timings()
        self.assertEqual(len(timings), MAX_STAGE_TIMINGS)
        self.assertEqual(timings[0].run_id, "r80")
        self.assertEqual(timings[-1].run_id, f"r{total - 1}")
        clear_stage_timings()
        self.assertEqual(get_recent_stage_timings(), [])

    def test_preserves_stopping_failure_and_exception_semantics(self) -> None:
        # Stopping short-circuits cleanly with zero telemetry calls
        stop_ctx = _make_context(stopping=True)
        self.assertIsNone(ActionContext.screencap(stop_ctx))
        self.assertIsNone(ActionContext.ocr(stop_ctx, "IMG", [0, 0, 1, 1]))
        self.assertEqual(get_recent_stage_timings(), [])

        # Failed screencap returns None and records ok=False
        fail_ctx = _make_context(screencap_ok=False)
        self.assertIsNone(ActionContext.screencap(fail_ctx, run_id="fail-1"))
        rec = get_recent_stage_timings()[-1]
        self.assertFalse(rec.ok)
        self.assertEqual(rec.stage, "screenshot")
        self.assertEqual(rec.detail, "post_screencap_failed")

        # Raising OCR propagates original exception and still records ok=False
        def _boom(*_args, **_kwargs):
            raise RuntimeError("ocr boom")

        err_ctx = _make_context()
        err_ctx.run_recognition = _boom
        with self.assertRaisesRegex(RuntimeError, "ocr boom"):
            ActionContext.ocr(err_ctx, "IMG", [0, 0, 5, 5], run_id="err-1")
        err_rec = get_recent_stage_timings()[-1]
        self.assertFalse(err_rec.ok)
        self.assertEqual(err_rec.stage, "ocr")
        self.assertEqual(err_rec.detail, "UtilsOCR_error")

        # Callback exceptions never break ActionContext behavior
        def _bad_cb(_rec):
            raise ValueError("cb fail")

        set_stage_timing_callback(_bad_cb)
        ok_ctx = _make_context(cached_image="SAFE_IMG")
        self.assertEqual(ActionContext.screencap(ok_ctx, run_id="safe-1"), "SAFE_IMG")


if __name__ == "__main__":
    unittest.main()

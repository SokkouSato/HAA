"""Exp-5B / Round 4: Real game screenshot dual-comparison & Hack-1 integration tests.

Tests read-only against 4 real LDPlayer screenshots captured from the live game
(auto-skipped on CI / machines unless HAA_EXP_REAL_SCREENS_DIR is provided):
  1. Homepage (Stone=89, RF=1,100, Coin=10,841,081, AP=72/72, Rank=59)
  2. Stamina shortage popup (4 potion tiers +72/+72/+36/+10, remaining 89/8/7/0)
  3. Newcomer login reward popup (【登录奖励】 / OK)
  4. 7-day login reward fullscreen (1500天 / 1550天)

Environment variables (empty default -> cleanly skipped):
  - HAA_EXP_REAL_SCREENS_DIR: directory containing the 4 real screenshots
  - HAA_EXP_V6_SMALL_OCR_DIR: directory containing PP-OCRv6 Small (det.onnx, rec.onnx, keys.txt)

Measures:
  (a) MaaFw OCR: PP-OCRv6 Small vs Legacy PP-OCRv5 (zh_cn) accuracy & latency
      (executed inside a clean subprocess so prior AgentServer imports cannot pollute MaaFw).
  (b) haa_ocr_tiny.dll (zero-det FP16) replacing ResourceRecord 5 homepage
      numbers (including fixed RF left edge) + stamina popup numbers.
  (c) End-to-end Hack-1 ResourceRecord & CombatDrink actions on real screenshots.
"""

from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace as NS
from unittest.mock import Mock

import numpy as np
from PIL import Image
import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
_UPLOAD_ENV = os.environ.get("HAA_EXP_REAL_SCREENS_DIR", "").strip()
UPLOAD_DIR = Path(_UPLOAD_ENV) if _UPLOAD_ENV else None

SCREENSHOT_FILES = {
    "home": "media_1797850760005_675bb5c9.jpg",
    "stamina": "media_1797855289762_7707160e.jpg",
    "login_popup": "media_1797849728923_a56e474b.jpg",
    "login_7day": "media_1797850387588_f632a885.jpg",
}
# Exact viewport crops (removing LDPlayer / Windows window chrome) -> 16:9
VIEWPORT_CROPS = {
    "home": (0, 51, 1919, 1131),
    "stamina": (48, 59, 1134, 670),
    "login_popup": (48, 58, 1134, 669),
    "login_7day": (200, 0, 1800, 900),
}

LEGACY_V5_OCR_DIR = REPO_ROOT / "assets" / "MaaCommonAssets" / "OCR" / "ppocr_v5" / "zh_cn"
_V6_SMALL_ENV = os.environ.get("HAA_EXP_V6_SMALL_OCR_DIR", "").strip()
V6_SMALL_OCR_DIR = Path(_V6_SMALL_ENV) if _V6_SMALL_ENV else None
TINY_OCR_PATH = REPO_ROOT / "src" / "agent" / "utils" / "tiny_ocr_ctypes.py"


def _screenshot_map(upload_dir: Path) -> dict[str, Path]:
    return {k: upload_dir / fname for k, fname in SCREENSHOT_FILES.items()}


def _load_screen_bgr(key: str, upload_dir: Path | None = None) -> np.ndarray:
    base = upload_dir or UPLOAD_DIR
    assert base is not None
    path = base / SCREENSHOT_FILES[key]
    with Image.open(path) as im:
        rgb = im.convert("RGB").crop(VIEWPORT_CROPS[key]).resize((1280, 720), Image.Resampling.LANCZOS)
    return np.ascontiguousarray(np.asarray(rgb)[:, :, ::-1])


def _require_all_screenshots() -> Path:
    if UPLOAD_DIR is None:
        pytest.skip("Set HAA_EXP_REAL_SCREENS_DIR to run real-screen tests")
    screens = _screenshot_map(UPLOAD_DIR)
    missing = [f"{k}: {p}" for k, p in screens.items() if not p.is_file()]
    if missing:
        pytest.skip("Real game screenshots not present: " + "; ".join(missing))
    return UPLOAD_DIR


def _load_tiny_module():
    spec = importlib.util.spec_from_file_location("tiny_ocr_ctypes_exp5b", TINY_OCR_PATH)
    mod = importlib.util.module_from_spec(spec)
    sys.modules["tiny_ocr_ctypes_exp5b"] = mod
    spec.loader.exec_module(mod)
    return mod


def _run_maafw_v6_vs_v5_worker(upload_dir: Path, v5_dir: Path, v6_dir: Path) -> dict:
    """Subprocess worker: instantiates MaaFw CustomController/Resource/Tasker cleanly."""
    from maa.controller import CustomController
    from maa.pipeline import JOCR
    from maa.resource import Resource
    from maa.tasker import Tasker
    from maa.toolkit import Toolkit

    screens = {k: _load_screen_bgr(k, upload_dir) for k in SCREENSHOT_FILES}

    cases: list[tuple[str, str, tuple[int, int, int, int], tuple[str, ...]]] = [
        ("home_stone", "home", (140, 592, 100, 28), ("89",)),
        ("home_rf", "home", (260, 594, 69, 24), ("1,100",)),
        ("home_coin", "home", (330, 592, 135, 28), ("10,841,081",)),
        ("home_ap", "home", (320, 626, 76, 30), ("72/72",)),
        ("home_rank", "home", (140, 645, 58, 36), ("59",)),
        ("home_nav", "home", (700, 640, 560, 65), ("首页", "召唤", "商店", "任务")),
        ("stamina_title", "stamina", (400, 175, 480, 55), ("体力不足",)),
        ("stamina_tier1", "stamina", (410, 232, 470, 48), ("+72", "89")),
        ("stamina_tier2", "stamina", (410, 318, 470, 48), ("+72", "8")),
        ("stamina_tier3", "stamina", (410, 408, 470, 48), ("+36", "7")),
        ("stamina_tier4", "stamina", (410, 496, 470, 48), ("+10", "0")),
        ("popup_title", "login_popup", (310, 125, 240, 60), ("登录奖励",)),
        ("popup_body", "login_popup", (310, 185, 440, 120), ("新手", "7", "20")),
        ("popup_ok", "login_popup", (520, 380, 240, 95), ("OK",)),
        ("login7_title", "login_7day", (320, 45, 340, 75), ("登录奖励",)),
        ("login7_days", "login_7day", (320, 575, 780, 90), ("1500", "1550")),
    ]

    class _OfflineController(CustomController):
        def connect(self):
            return True

        def request_uuid(self):
            return "exp5b-real-ocr"

        def screencap(self):
            return np.zeros((720, 1280, 3), np.uint8)

        def _deny(self, *args):
            return False

        start_app = stop_app = swipe = click = touch_down = touch_move = touch_up = click_key = input_text = key_down = key_up = _deny

    results: dict[str, list[list]] = {}
    with tempfile.TemporaryDirectory(prefix="haa_exp_real_ocr_") as td:
        tmp = Path(td)
        log_dir = tmp / "log"
        log_dir.mkdir()
        Toolkit.init_option(log_dir, {"logging": False, "show_hit_draw": False, "stdout_level": 2})
        ctrl = _OfflineController()
        assert ctrl.post_connection().wait().succeeded

        for model_name, src_dir in (("legacy_v5", v5_dir), ("v6_small", v6_dir)):
            bundle = tmp / model_name
            ocr_dst = bundle / "model" / "ocr"
            ocr_dst.mkdir(parents=True, exist_ok=True)
            (bundle / "pipeline").mkdir(parents=True, exist_ok=True)
            (bundle / "pipeline" / "dummy.json").write_text("{}", encoding="utf-8")
            for fname in ("det.onnx", "rec.onnx", "keys.txt"):
                shutil.copy2(src_dir / fname, ocr_dst / fname)

            res = Resource()
            assert res.use_cpu()
            assert res.post_bundle(bundle).wait().succeeded
            tasker = Tasker()
            assert tasker.bind(res, ctrl)

            _ = tasker.post_recognition(
                "OCR",
                JOCR(roi=(140, 592, 100, 28), only_rec=False, threshold=0.3),
                screens["home"],
            ).wait()

            rows: list[list] = []
            for label, skey, roi, expected in cases:
                img = screens[skey]
                t0 = time.perf_counter()
                job = tasker.post_recognition(
                    "OCR",
                    JOCR(roi=roi, only_rec=False, threshold=0.3),
                    img,
                ).wait()
                elapsed_ms = (time.perf_counter() - t0) * 1000.0
                assert job.succeeded, f"{model_name} OCR failed on {label}"
                detail = job.get()
                rec = detail.nodes[0].recognition if (detail and detail.nodes) else None
                txt = "".join(item.text for item in rec.filtered_results) if (rec and rec.filtered_results) else ""
                ok = all(sub in txt for sub in expected)
                rows.append([label, ok, txt, elapsed_ms])
            results[model_name] = rows
    return results


def test_real_screens_v6_small_vs_legacy_v5():
    """Compare PP-OCRv6 Small vs Legacy PP-OCRv5 on 4 real game screenshots via isolated MaaFw subprocess."""
    upload_dir = _require_all_screenshots()
    if V6_SMALL_OCR_DIR is None or not V6_SMALL_OCR_DIR.is_dir():
        pytest.skip("Set HAA_EXP_V6_SMALL_OCR_DIR to run PP-OCRv6 Small vs v5 comparison")
    if not LEGACY_V5_OCR_DIR.is_dir():
        pytest.skip("Legacy PP-OCRv5 directory not present")

    proc = subprocess.run(
        [
            sys.executable,
            str(Path(__file__).resolve()),
            "--maafw-compare",
            str(upload_dir),
            str(LEGACY_V5_OCR_DIR),
            str(V6_SMALL_OCR_DIR),
        ],
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=180,
    )
    assert proc.returncode == 0, f"MaaFw subprocess failed (rc={proc.returncode}):\nSTDOUT:\n{proc.stdout}\nSTDERR:\n{proc.stderr}"

    marker = "__MAAFW_COMPARE_JSON__="
    payload_line = next((ln for ln in reversed(proc.stdout.splitlines()) if ln.startswith(marker)), None)
    assert payload_line is not None, f"Missing JSON payload in subprocess output:\n{proc.stdout}"
    results = json.loads(payload_line[len(marker):])

    print("\n=== Real 4-Screen OCR (isolated subprocess): Legacy PP-OCRv5 vs PP-OCRv6 Small ===")
    v5_ok = v6_ok = 0
    v5_ms = v6_ms = 0.0
    for r5, r6 in zip(results["legacy_v5"], results["v6_small"]):
        label, ok5, txt5, ms5 = r5
        _, ok6, txt6, ms6 = r6
        v5_ok += int(ok5)
        v6_ok += int(ok6)
        v5_ms += ms5
        v6_ms += ms6
        print(
            f"  {label:14s} | v5={'OK' if ok5 else 'XX'} ({ms5:5.1f}ms) {txt5!r:28s} | "
            f"v6={'OK' if ok6 else 'XX'} ({ms6:5.1f}ms) {txt6!r}"
        )
    total = len(results["v6_small"])
    print(
        f"  TOTAL: legacy_v5={v5_ok}/{total} ({v5_ms:.1f}ms total, {v5_ms/total:.1f}ms avg) | "
        f"v6_small={v6_ok}/{total} ({v6_ms:.1f}ms total, {v6_ms/total:.1f}ms avg)"
    )
    assert v6_ok >= v5_ok, f"v6 Small regressed vs legacy v5: {v6_ok}/{total} < {v5_ok}/{total}"


def test_real_screens_tiny_dll_homepage_and_stamina():
    """Verify haa_ocr_tiny.dll (zero-det FP16) reads 5/5 ResourceRecord numbers & stamina popup."""
    upload_dir = _require_all_screenshots()
    tiny = _load_tiny_module()
    if not tiny.is_available():
        pytest.skip("haa_ocr_tiny.dll runtime bundle not available")

    home_bgr = _load_screen_bgr("home", upload_dir)
    stam_bgr = _load_screen_bgr("stamina", upload_dir)

    rf_orig_roi = (230, 594, 99, 24)
    homepage_fields = [
        ("Stone", (140, 592, 100, 28), "89", 96),
        ("RF", (260, 594, 69, 24), "1,100", 96),
        ("Coin", (355, 592, 110, 28), "10,841,081", 160),
        ("AP", (320, 626, 76, 30), "72/72", 96),
        ("Rank", (140, 645, 58, 36), "59", 96),
    ]

    dll, weights, keys = tiny.resolve_tiny_ocr_paths()
    with tiny.TinyOcrEngine(dll, weights, keys, max_w=560) as eng:
        _ = eng.recognize(home_bgr[592:620, 140:240], width=96)

        ox, oy, ow, oh = rf_orig_roi
        orig_rf_txt, orig_rf_conf = eng.recognize(home_bgr[oy : oy + oh, ox : ox + ow], width=96)
        print("\n=== haa_ocr_tiny.dll Homepage ResourceRecord (zero-det FP16) ===")
        print(f"  [buggy orig RF roi={rf_orig_roi}] got={orig_rf_txt!r} (conf={orig_rf_conf:.4f})  <-- icon intrusion")

        per_field_times: dict[str, list[float]] = {name: [] for name, *_ in homepage_fields}
        hits = 0
        for run_idx in range(5):
            round_hits = 0
            for name, (x, y, rw, rh), expected, w in homepage_fields:
                crop = home_bgr[y : y + rh, x : x + rw]
                t0 = time.perf_counter()
                txt, conf = eng.recognize(crop, width=w)
                ms = (time.perf_counter() - t0) * 1000.0
                per_field_times[name].append(ms)
                cleaned = txt.strip()
                if run_idx == 0:
                    ok = cleaned == expected
                    round_hits += int(ok)
                    print(f"  {name:6s} roi={(x,y,rw,rh)} exp={expected!r:12s} got={txt!r:14s} conf={conf:.4f} {ms:.2f}ms {'OK' if ok else 'XX'}")
            if run_idx == 0:
                hits = round_hits

        median_total_ms = sum(float(np.median(v)) for v in per_field_times.values())
        print(f"  SUMMARY: {hits}/5 exact hits | median total 5-field time = {median_total_ms:.2f} ms (target < 15 ms)")
        assert hits == 5, f"Expected 5/5 homepage ResourceRecord hits, got {hits}/5"
        assert median_total_ms < 15.0, f"Expected total < 15 ms, got {median_total_ms:.2f} ms"

        # Batched 4-field ResourceRecord read (< 10 ms)
        rr_crops = [home_bgr[y : y + rh, x : x + rw] for _n, (x, y, rw, rh), _e, _w in homepage_fields[:4]]
        batch_times = []
        batch_out = []
        for _ in range(5):
            t0 = time.perf_counter()
            batch_out = eng.recognize_batch_bgr(rr_crops, width=160, digit_only=False)
            batch_times.append((time.perf_counter() - t0) * 1000.0)
        batch_med_ms = float(np.median(batch_times))
        print(f"  BATCH 4-field ResourceRecord (Stone/RF/Coin/AP): {batch_out} | median={batch_med_ms:.2f} ms")
        assert [t.strip() for t, _ in batch_out] == ["89", "1,100", "10,841,081", "72/72"]
        assert batch_med_ms < 10.0, f"Expected 4-field batch < 10 ms, got {batch_med_ms:.2f} ms"

        print("\n=== haa_ocr_tiny.dll Stamina Popup Tiers (zero-det FP16 batch) ===")
        stamina_lines = [
            ("tier1_stone", (470, 236, 440, 38), ("+72", "剩余89个")),
            ("tier2_full", (470, 324, 440, 38), ("+72", "剩余8个")),
            ("tier3_half", (470, 412, 440, 38), ("+36", "剩余7个")),
            ("tier4_mini", (470, 500, 440, 38), ("+10", "剩余0个")),
        ]
        stam_crops = [stam_bgr[y : y + rh, x : x + rw] for _l, (x, y, rw, rh), _e in stamina_lines]
        t0 = time.perf_counter()
        stam_batch = eng.recognize_batch_bgr(stam_crops, width=480, digit_only=False)
        stam_ms = (time.perf_counter() - t0) * 1000.0
        stam_ok = 0
        for (label, roi, expected), (txt, conf) in zip(stamina_lines, stam_batch):
            ok = all(sub in txt for sub in expected)
            stam_ok += int(ok)
            print(f"  {label:12s} roi={roi} exp={expected} got={txt!r:30s} conf={conf:.4f} {'OK' if ok else 'XX'}")
        print(f"  STAMINA TIERS (4-row batch): {stam_ok}/4 matched | total={stam_ms:.2f} ms")
        assert stam_ok == 4, f"Expected 4/4 stamina popup full-line hits, got {stam_ok}/4"


def test_real_screens_hack1_actions_end_to_end():
    """Verify ResourceRecord & CombatDrink Hack-1 fast paths directly on real screenshots."""
    upload_dir = _require_all_screenshots()
    tiny = _load_tiny_module()
    if not tiny.is_available():
        pytest.skip("haa_ocr_tiny.dll runtime bundle not available")

    from agent_modules import load_agent_module

    home_bgr = _load_screen_bgr("home", upload_dir)
    stam_bgr = _load_screen_bgr("stamina", upload_dir)

    # 1) ResourceRecord single-batch Tiny DLL on real homepage
    saved: dict = {}
    data_io = Mock(
        read_app_state=Mock(return_value={}),
        write_app_state=Mock(side_effect=lambda k, v: saved.update({k: v})),
    )
    rr_mod = load_agent_module("agent/custom/action/resource_record.py", data_io=data_io, tiny_ocr_ctypes=tiny)
    rr_ctx = Mock()
    rr_ctx.tasker.controller.cached_image = home_bgr

    # Warmup engine once
    _ = tiny.try_get_engine(max_w=560)
    t0 = time.perf_counter()
    assert rr_mod.ResourceRecord().run(rr_ctx, NS(node_name="ResourceRecord.Stone", reco_detail=NS(filtered_results=[])))
    rr_ms = (time.perf_counter() - t0) * 1000.0
    print(f"\n=== Hack-1 ResourceRecord real home: {saved['resources']} ({rr_ms:.2f} ms) ===")
    assert saved["resources"]["Stone"] == 89
    assert saved["resources"]["RF"] == 1100
    assert saved["resources"]["Coin"] == 10841081
    assert saved["resources"]["AP"]["value"] == 72
    assert saved["resources"]["AP"]["upper_limit"] == 72
    assert rr_ms < 15.0

    # 2) CombatDrink single-batch Tiny DLL on real stamina popup (0 UtilsOCR calls)
    shared = NS(current_lang="cn", IGNORE_LIST=[], drink_times={"All": 0, "Half": 0, "Mini": 0, "Ranpoil": 0})
    cd_mod = load_agent_module(
        "agent/custom/action/combat_drink.py",
        info_share=shared,
        proj_path=NS(AUTO_COMBAT_DIR="unused"),
        act_mgr=Mock(detect_lang=Mock(return_value="cn"), task_succeeded=lambda t: True),
        tiny_ocr_ctypes=tiny,
    )
    cd_ctx = Mock()
    cd_ctx.tasker.stopping = False
    cd_ctx.tasker.controller.cached_image = stam_bgr

    t0 = time.perf_counter()
    inv = cd_mod.CombatDrink()._scan_stamina_dialog(cd_ctx, lang="cn")
    cd_ms = (time.perf_counter() - t0) * 1000.0
    print(f"=== Hack-1 CombatDrink real stamina: {inv} ({cd_ms:.2f} ms) ===")
    cd_ctx.run_recognition.assert_not_called()
    assert inv["All"]["remaining"] == 8 and inv["All"]["restore_ap"] == 72
    assert inv["Half"]["remaining"] == 7 and inv["Half"]["restore_ap"] == 36
    assert inv["Mini"]["remaining"] == 0 and inv["Mini"]["restore_ap"] == 10


if __name__ == "__main__" and len(sys.argv) >= 5 and sys.argv[1] == "--maafw-compare":
    out = _run_maafw_v6_vs_v5_worker(Path(sys.argv[2]), Path(sys.argv[3]), Path(sys.argv[4]))
    print("__MAAFW_COMPARE_JSON__=" + json.dumps(out, ensure_ascii=False))

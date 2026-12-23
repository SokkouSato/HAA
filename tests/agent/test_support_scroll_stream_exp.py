"""Round 8 R8-1 tests: high-speed scroll stream tracker, deduplication, brake & fail-closed sentinel."""
from __future__ import annotations

import ast
import importlib.util
import os
from pathlib import Path
import sys
import time

import numpy as np
from PIL import Image, ImageDraw, ImageFont
import pytest

from agent_modules import ROOT

STREAM_PATH = ROOT / "src" / "agent" / "utils" / "support_scroll_stream.py"
FAST_SCAN_PATH = ROOT / "src" / "agent" / "utils" / "support_fast_scan.py"
TINY_OCR_PATH = ROOT / "src" / "agent" / "utils" / "tiny_ocr_ctypes.py"
_REAL_SCROLL_ENV = os.environ.get("HAA_R8_SCROLL_FRAMES_DIR", "").strip()
REAL_SCROLL_DIR = Path(_REAL_SCROLL_ENV) if _REAL_SCROLL_ENV else None


def _load_mod(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


sss = _load_mod("haa_r8_support_scroll_stream", STREAM_PATH)
sfs = _load_mod("haa_r8_support_fast_scan", FAST_SCAN_PATH)
tiny = _load_mod("haa_r8_tiny_ocr_ctypes", TINY_OCR_PATH)


def _load_font(size: int) -> ImageFont.FreeTypeFont | ImageFont.ImageFont:
    for name in ("arialbd.ttf", "segoeuib.ttf", "arial.ttf"):
        p = Path("C:/Windows/Fonts") / name
        if p.is_file():
            try:
                return ImageFont.truetype(str(p), size)
            except OSError:
                continue
    return ImageFont.load_default()


def _make_card_specs(n: int = 8) -> list[dict]:
    rng = np.random.default_rng(202608)
    specs = []
    for i in range(n):
        pat = rng.integers(30, 235, size=(16, 16, 3), dtype=np.uint8)
        specs.append({
            "id": i,
            "player": f"Friend{i + 1:02d}",
            "rank": 70 + i * 9,
            "Level": 60 + i * 4,
            "HP": 6500 + i * 913,
            "ATK": 4200 + i * 1125,
            "pattern": pat,
        })
    return specs


def _render_scrolled_page(specs: list[dict], scroll_y: float) -> np.ndarray:
    """Render a 1280x720 Housamo support list scrolled by scroll_y px (positive = scrolled down)."""
    img = Image.new("RGB", (1280, 720), (19, 27, 40))
    draw = ImageDraw.Draw(img)
    f_lbl, f_val, f_small, f_rank = _load_font(20), _load_font(23), _load_font(18), _load_font(28)

    for i, sp in enumerate(specs):
        ctop = int(round(176 + i * 166 - scroll_y))
        cbot = ctop + 146
        if cbot <= 165 or ctop >= 715:
            continue
        draw.rectangle([32, max(165, ctop), 1246, min(715, cbot)], fill=(38, 55, 78), outline=(74, 102, 138), width=2)
        draw.text((48, ctop + 14), sp["player"], font=f_small, fill=(242, 246, 255))
        draw.text((62, ctop + 64), "RANK", font=f_small, fill=(185, 205, 230))
        draw.text((58, ctop + 86), str(sp["rank"]), font=f_rank, fill=(248, 251, 255))

        # Distinct textured 104x104 avatar & AR patch for tracking/NCC
        av_im = Image.fromarray(sp["pattern"]).resize((104, 104), Image.Resampling.NEAREST)
        img.paste(av_im, (488, ctop + 21))
        ar_im = Image.fromarray(np.rot90(sp["pattern"], 1)).resize((104, 104), Image.Resampling.NEAREST)
        img.paste(ar_im, (611, ctop + 21))

        sy0, sy1 = max(165, ctop + 8), min(714, ctop + 136)
        if sy1 > sy0:
            draw.rectangle([731, sy0, 888, sy1], fill=(20, 26, 36))
        rows = (
            (12, "Level", f"{sp['Level']}/{sp['Level']}"),
            (42, "Skill/S.A.Lv", "100/1"),
            (72, "HP", str(sp["HP"])),
            (102, "ATK", str(sp["ATK"])),
        )
        for dy, lbl, val in rows:
            ly = ctop + dy
            if ly < 166 or ly + 26 > 714:
                continue
            draw.text((736, ly), lbl, font=f_lbl, fill=(186, 212, 240))
            draw.text((883, ly), val, font=f_val, anchor="ra", fill=(249, 250, 252))
            if dy < 102 and ly + 28 < 714:
                draw.rectangle([731, ly + 25, 888, ly + 28], fill=(120, 128, 138))

        draw.rectangle([1030, ctop + 24, 1225, ctop + 66], fill=(54, 78, 110), outline=(110, 145, 185))
        draw.rectangle([1030, ctop + 78, 1225, ctop + 120], fill=(54, 78, 110), outline=(110, 145, 185))

    # Re-mask fixed header & bottom viewport borders
    draw.rectangle([0, 0, 1280, 165], fill=(28, 39, 58))
    draw.rectangle([0, 162, 1280, 165], fill=(70, 95, 130))
    draw.rectangle([0, 715, 1280, 720], fill=(15, 20, 30))
    return np.ascontiguousarray(np.asarray(img, dtype=np.uint8)[:, :, ::-1])


def _make_oracle_scanner(specs: list[dict], scroll_by_frame: list[float]):
    """Deterministic row scanner mapping a detected row band_y back to its ground-truth card."""
    state = {"idx": 0}

    def _scan(_bgr: np.ndarray, row: dict) -> dict | None:
        sy = scroll_by_frame[state["idx"]]
        yc = 0.5 * (row["band_y"][0] + row["band_y"][1])
        best = min(specs, key=lambda sp: abs((176 + sp["id"] * 166 + 73 - sy) - yc))
        if abs((176 + best["id"] * 166 + 73 - sy) - yc) > 35.0:
            return None
        return {
            "id": best["id"],
            "Level": best["Level"],
            "HP": best["HP"],
            "ATK": best["ATK"],
            "fingerprint": f"S{best['id']}_{best['ATK']}",
        }

    return _scan, state


def test_module_hygiene_pure_numpy_line_budget_and_no_forbidden_chars():
    src = STREAM_PATH.read_text(encoding="utf-8")
    lines = src.splitlines()
    assert len(lines) < 260, f"support_scroll_stream.py exceeded 260 lines: {len(lines)}"
    assert "\u00b7" not in src, "Middle dot character is forbidden"
    for ch in src:
        assert ord(ch) < 0x1F300, f"Emoji/symbol forbidden: {ch!r}"
    tree = ast.parse(src)
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            names = {a.name.split(".")[0] for a in node.names}
            assert not (names & {"PIL", "cv2"}), f"Disallowed import: {names}"
        elif isinstance(node, ast.ImportFrom) and node.module:
            assert node.module.split(".")[0] not in {"PIL", "cv2"}, f"Disallowed from-import: {node.module}"
    print(f"[R8-1/Hygiene] support_scroll_stream.py lines={len(lines)} (<260), pure NumPy OK")


def test_estimate_scroll_dy_accuracy_static_skip_and_speed():
    specs = _make_card_specs(8)
    f0 = _render_scrolled_page(specs, 0.0)
    f_same = f0.copy()
    f_down = _render_scrolled_page(specs, 76.0)
    f_up = _render_scrolled_page(specs, 22.0)

    # Warmup
    for _ in range(10):
        sss.estimate_scroll_dy(f0, f_down)

    # Static detection speed & result
    t_sta = []
    for _ in range(30):
        t0 = time.perf_counter()
        dy0, c0 = sss.estimate_scroll_dy(f0, f_same)
        t_sta.append((time.perf_counter() - t0) * 1e3)
    assert dy0 == 0.0 and c0 == 1.0

    # Moving estimation accuracy (both scroll-down positive and scroll-up negative) & speed
    t_mov = []
    for _ in range(30):
        t0 = time.perf_counter()
        dy_dn, c_dn = sss.estimate_scroll_dy(f0, f_down)
        t_mov.append((time.perf_counter() - t0) * 1e3)
    dy_up, c_up = sss.estimate_scroll_dy(f_down, f_up)

    assert abs(dy_dn - 76.0) <= 1.5 and c_dn >= 0.95, f"Downward dy mismatch: {(dy_dn, c_dn)}"
    assert abs(dy_up - (-54.0)) <= 1.5 and c_up >= 0.95, f"Upward dy mismatch: {(dy_up, c_up)}"
    assert sss.estimate_scroll_dy(f0, f0[:100, :100]) == (0.0, 0.0)

    mov_p50, sta_p50 = float(np.median(t_mov)), float(np.median(t_sta))
    print(f"[R8-1/dy] moving_p50={mov_p50:.3f}ms (<0.3ms) static_p50={sta_p50:.3f}ms | dn={dy_dn:.2f} up={dy_up:.2f}")
    assert mov_p50 < 0.35, f"estimate_scroll_dy moving p50 too slow: {mov_p50:.3f}ms"
    assert sta_p50 < 0.10, f"estimate_scroll_dy static p50 too slow: {sta_p50:.3f}ms"


@pytest.mark.parametrize("fps,step_px", [(30, 18.0), (10, 54.0)])
def test_synthetic_smooth_scroll_30fps_and_10fps_100pct_recall_low_dup_and_static_skip(fps: int, step_px: float):
    specs = _make_card_specs(8)
    # 4 static frames at start -> smooth scroll across all 8 cards -> 5 static frames at end
    offsets = [0.0] * 4
    cur = 0.0
    while cur < 860.0:
        cur = min(860.0, cur + step_px)
        offsets.append(cur)
    offsets.extend([860.0] * 5)

    frames = [_render_scrolled_page(specs, y) for y in offsets]
    scan_fn, st = _make_oracle_scanner(specs, offsets)
    col = sss.ScrollStreamCollector()
    dt_ms = 1000.0 / float(fps)

    for i, bgr in enumerate(frames):
        st["idx"] = i
        res = col.ingest(bgr, i * dt_ms, scan_fn=scan_fn)
        assert not res["needs_fallback"], f"Unexpected fallback at frame {i}: {res['fallback_reason']}"

    sm = col.summary()
    found_ids = {c["id"] for c in col.cards}
    assert found_ids == set(range(8)), f"Recall mismatch at {fps}fps: got {found_ids}"
    assert sm["duplicate_rate"] < 0.05, f"Duplicate scan rate >= 5%: {sm}"
    assert sm["static_skipped"] >= 6, f"Expected static frames skipped: {sm}"
    print(
        f"[R8-1/Synth {fps}fps] recall=8/8 (100%) scans={sm['scan_calls']} dup={sm['duplicate_rate']*100:.1f}% "
        f"static_skip={sm['static_skipped']} dy_p50={sm['dy_ms_p50']:.3f}ms"
    )


def test_duplicate_character_friends_in_adjacent_slots_never_merged():
    """Two different friends sharing the exact same character portrait in adjacent slots must both be recalled."""
    specs = _make_card_specs(5)
    specs[2]["pattern"] = specs[1]["pattern"].copy()  # identical portrait on friend 2 and friend 3
    offsets = [0.0] + [float(y) for y in range(24, 360, 24)] + [360.0, 360.0]
    frames = [_render_scrolled_page(specs, y) for y in offsets]
    scan_fn, st = _make_oracle_scanner(specs, offsets)
    col = sss.ScrollStreamCollector()
    for i, bgr in enumerate(frames):
        st["idx"] = i
        col.ingest(bgr, i * 33.33, scan_fn=scan_fn)
    assert {c["id"] for c in col.cards} == set(range(5))
    assert col.summary()["duplicate_rate"] == 0.0


def test_fail_closed_sentinel_dt_dy_and_tearing_100pct_trigger():
    specs = _make_card_specs(8)
    f0 = _render_scrolled_page(specs, 0.0)
    f1_small = _render_scrolled_page(specs, 24.0)
    f1_huge = _render_scrolled_page(specs, 344.0)  # |dy| = 344 > 320px

    # 1. Weak network / ADB slow capture: dt > 180 ms
    c_dt = sss.ScrollStreamCollector()
    c_dt.ingest(f0, 0.0, scan_fn=lambda _b, _r: {"ATK": 5000})
    r_dt = c_dt.ingest(f1_small, 220.0, scan_fn=lambda _b, _r: {"ATK": 5000})
    assert r_dt["needs_fallback"] is True
    assert r_dt["fallback_reason"] is not None and r_dt["fallback_reason"].startswith("dt_exceeded:")

    # 2. Extreme scroll jump: |dy| > 320 px
    c_dy = sss.ScrollStreamCollector()
    c_dy.ingest(f0, 0.0, scan_fn=lambda _b, _r: {"ATK": 5000})
    r_dy = c_dy.ingest(f1_huge, 50.0, scan_fn=lambda _b, _r: {"ATK": 5000})
    assert r_dy["needs_fallback"] is True
    assert r_dy["fallback_reason"] is not None and r_dy["fallback_reason"].startswith("dy_exceeded:")

    # 3. Screen tearing / loading screen / page switch: corr < 0.75
    torn = f0.copy()
    torn[170:440, :, :] = 12  # black loading/tear upper half
    torn[440:710, :, :] = 240 - torn[440:710, :, :]  # inverted lower half
    c_tear = sss.ScrollStreamCollector()
    c_tear.ingest(f0, 0.0, scan_fn=lambda _b, _r: {"ATK": 5000})
    r_tear = c_tear.ingest(torn, 33.3, scan_fn=lambda _b, _r: {"ATK": 5000})
    assert r_tear["needs_fallback"] is True
    assert r_tear["fallback_reason"] is not None and r_tear["fallback_reason"].startswith("low_corr:")
    assert r_tear["new_cards"] == []

    # Page switch to completely unrelated screen
    other = np.full((720, 1280, 3), 200, dtype=np.uint8)
    other[200:600, 200:1000] = (40, 180, 90)
    c_sw = sss.ScrollStreamCollector()
    c_sw.ingest(f0, 0.0, scan_fn=lambda _b, _r: {"ATK": 5000})
    r_sw = c_sw.ingest(other, 33.3, scan_fn=lambda _b, _r: {"ATK": 5000})
    assert r_sw["needs_fallback"] is True and r_sw["fallback_reason"].startswith("low_corr:")
    print(f"[R8-1/Sentinel] dt={r_dt['fallback_reason']} | dy={r_dy['fallback_reason']} | tear={r_tear['fallback_reason']}")


def test_flat_black_solid_and_noisy_frames_fail_closed():
    rng = np.random.default_rng(20260808)
    black = np.zeros((720, 1280, 3), dtype=np.uint8)
    black_noisy = rng.integers(0, 2, size=(720, 1280, 3), dtype=np.uint8)
    white = np.full((720, 1280, 3), 255, dtype=np.uint8)
    gray = np.full((720, 1280, 3), 128, dtype=np.uint8)
    f0 = _render_scrolled_page(_make_card_specs(2), 0.0)

    for a, b in ((black, black.copy()), (black, black_noisy), (gray, gray.copy()), (black, white), (white, black), (f0, black)):
        dy, corr = sss.estimate_scroll_dy(a, b)
        assert np.isfinite(dy) and np.isfinite(corr)
        assert (dy, corr) == (0.0, 0.0), f"Expected (0.0, 0.0) for flat/black pair, got {(dy, corr)}"

    for seq in ([black, black.copy()], [black, black_noisy], [gray, gray.copy()], [black, white]):
        col = sss.ScrollStreamCollector()
        r0 = col.ingest(seq[0], 0.0, scan_fn=lambda _b, _r: {"ATK": 5000})
        r1 = col.ingest(seq[1], 33.3, scan_fn=lambda _b, _r: {"ATK": 5000})
        assert r0["needs_fallback"] is False and r0["static_skipped"] is False
        assert r1["needs_fallback"] is True and r1["static_skipped"] is False
        assert r1["dy_px"] == 0.0 and r1["corr"] == 0.0
        assert r1["fallback_reason"] is not None and r1["fallback_reason"].startswith("low_corr:")


def test_early_stop_brake_hits_immediately_with_live_click_coords():
    specs = _make_card_specs(8)
    offsets = [0.0] + [float(y) for y in range(25, 900, 25)]
    frames = [_render_scrolled_page(specs, y) for y in offsets]
    scan_fn, st = _make_oracle_scanner(specs, offsets)

    col = sss.ScrollStreamCollector()
    target_atk = specs[5]["ATK"]  # 6th card (not visible on frame 0)
    braked = None
    for i, bgr in enumerate(frames):
        st["idx"] = i
        res = col.ingest(bgr, i * 33.33, scan_fn=scan_fn, brake_predicate=lambda c: c["ATK"] >= target_atk)
        if res["should_brake"]:
            braked = (i, res)
            break

    assert braked is not None, "Expected Early-Stop Brake to trigger on target card"
    bi, bres = braked
    assert bi < len(frames) - 5, f"Brake triggered too late: frame {bi}/{len(frames)}"
    assert bres["brake_card"]["ATK"] == target_atk
    assert bres["brake_box"] is not None and len(bres["brake_box"]) == 4
    bx, by, bw, bh = bres["brake_box"]
    cx, cy = bres["brake_center"]
    assert bx <= cx <= bx + bw and by <= cy <= by + bh
    # Live coordinates must match the card's actual screen band on the brake frame
    expected_yc = 176 + 5 * 166 + 73 - offsets[bi]
    assert abs(cy - expected_yc) <= 30.0, f"Brake click Y={cy} does not match live card center {expected_yc}"
    assert col.summary()["scan_calls"] <= 6, "Brake must stop scanning remaining cards"
    print(f"[R8-1/Brake] hit at frame={bi}/{len(frames)} ATK={target_atk} center={bres['brake_center']} scans={col.summary()['scan_calls']}")


def _load_real_bgr(path: Path) -> np.ndarray:
    im = Image.open(path).convert("RGB")
    if im.size != (1280, 720):
        im = im.resize((1280, 720), Image.Resampling.BILINEAR)
    return np.ascontiguousarray(np.asarray(im, dtype=np.uint8)[:, :, ::-1])


def test_real_video18_scroll_stream_regression_optional():
    """Optional real video18 scroll stream regression driven by HAA_R8_SCROLL_FRAMES_DIR (skips when unset)."""
    if REAL_SCROLL_DIR is None or not REAL_SCROLL_DIR.is_dir():
        pytest.skip("Set HAA_R8_SCROLL_FRAMES_DIR to run real video18 scroll stream regression")
    if not sfs.is_tiny_ocr_available():
        pytest.skip("Tiny OCR DLL unavailable")

    seg1_dir = REAL_SCROLL_DIR / "seg1_30fps"
    if not seg1_dir.is_dir():
        pytest.skip(f"Expected seg1_30fps inside {REAL_SCROLL_DIR}")
    files = sorted(seg1_dir.glob("*.png"))
    assert len(files) >= 480, f"Expected >=480 frames in seg1_30fps, got {len(files)}"

    gt_tab_b = {(70, 8499, 5148), (83, 14290, 3123), (90, 12590, 7473), (14, 1903, 913), (70, 5454, 7225), (74, 8876, 5777)}
    gt_tab_a = {(65, 8369, 3825), (70, 9086, 4001), (70, 7104, 5576), (70, 8775, 4667), (22, 3246, 1232)}

    with tiny.TinyOcrEngine() as eng:
        for label, s_idx, e_idx, step, dt_ms, gt, expect_fb in (
            ("TabB_30fps", 255, 475, 1, 33.33, gt_tab_b, False),
            ("TabB_10fps", 255, 475, 3, 100.0, gt_tab_b, False),
            ("TabB_3fps", 255, 475, 10, 333.33, gt_tab_b, True),
            ("TabA_30fps", 55, 195, 1, 33.33, gt_tab_a, False),
            ("TabA_10fps", 55, 195, 3, 100.0, gt_tab_a, False),
            ("TabA_3fps", 55, 195, 10, 333.33, gt_tab_a, True),
        ):
            imgs = [_load_real_bgr(f) for f in files[s_idx:e_idx:step]]
            col = sss.ScrollStreamCollector(engine=eng)
            for i, bgr in enumerate(imgs):
                col.ingest(bgr, i * dt_ms)
            sm = col.summary()
            got = {(c["Level"], c["HP"], c["ATK"]) for c in col.cards}
            assert gt.issubset(got), f"{label} missed cards: {gt - got}"
            assert sm["needs_fallback"] is expect_fb, f"{label} fallback mismatch: {sm}"
            if not expect_fb:
                assert sm["duplicate_rate"] < 0.05, f"{label} dup rate >= 5%: {sm}"
            print(
                f"[R8-1/Real {label}] recall={len(got & gt)}/{len(gt)} (100%) scans={sm['scan_calls']} "
                f"dup={sm['duplicate_rate']*100:.1f}% dy_p50={sm['dy_ms_p50']:.3f}ms fb={sm['needs_fallback']}"
            )

        # Tab switch & page exit must trigger low_corr fail-closed sentinel
        for name, s_idx, e_idx in (("TabSwitch", 238, 255), ("PageExit", 470, 488)):
            col = sss.ScrollStreamCollector(engine=eng)
            for i, f in enumerate(files[s_idx:e_idx]):
                col.ingest(_load_real_bgr(f), i * 33.33)
            assert col.needs_fallback and col.fallback_reason and col.fallback_reason.startswith("low_corr:")

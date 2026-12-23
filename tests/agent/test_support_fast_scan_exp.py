"""Exp-3 adversarial & end-to-end tests: zero-det row locate, 48-sample ink truncation guard,
Tiny DLL direct read, v2 avatar direct connect, and isolated-process latency/memory benchmarks.
"""
from __future__ import annotations

import ast
from contextlib import ExitStack
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
from types import SimpleNamespace as NS
from unittest.mock import MagicMock, patch

import numpy as np
from PIL import Image, ImageDraw, ImageFont
import pytest

from agent_modules import ROOT, load_agent_module

FAST_SCAN_PATH = ROOT / "src" / "agent" / "utils" / "support_fast_scan.py"
TINY_OCR_PATH = ROOT / "src" / "agent" / "utils" / "tiny_ocr_ctypes.py"
IMAGE_DIR = ROOT / "assets" / "resource" / "base" / "image"
_REAL_SUPPORT_DENSE_ENV = os.environ.get("HAA_VIDEO18_DENSE_DIR", "").strip()
REAL_SUPPORT_DENSE_DIR = Path(_REAL_SUPPORT_DENSE_ENV) if _REAL_SUPPORT_DENSE_ENV else None


def _load_mod(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


sfs = _load_mod("haa_exp3_support_fast_scan", FAST_SCAN_PATH)
tiny = _load_mod("haa_exp3_tiny_ocr_ctypes", TINY_OCR_PATH)


_LATIN_FONT_FALLBACKS = (
    "arialbd.ttf",
    "segoeuib.ttf",
    "tahomabd.ttf",
    "verdanab.ttf",
    "arial.ttf",
    "segoeui.ttf",
)


def _load_font(font_name: str, size: int) -> ImageFont.FreeTypeFont | ImageFont.ImageFont:
    fonts_dir = Path("C:/Windows/Fonts")
    candidates = [font_name, *_LATIN_FONT_FALLBACKS]
    seen: set[str] = set()
    for name in candidates:
        low = name.lower()
        if low in seen:
            continue
        seen.add(low)
        path = fonts_dir / name
        if path.is_file():
            try:
                return ImageFont.truetype(str(path), size)
            except OSError:
                continue
    return ImageFont.load_default()


def _paste_portrait(canvas: Image.Image, rel_path: str, x: int, y: int, size: int = 104) -> bool:
    p = IMAGE_DIR / rel_path
    if not p.is_file():
        return False
    im = Image.open(p).convert("RGB").resize((size, size), Image.Resampling.BILINEAR)
    canvas.paste(im, (x, y))
    return True


def _has_font(font_name: str) -> bool:
    return (Path("C:/Windows/Fonts") / font_name).is_file()


def _build_support_page(
    cards_spec: list[dict],
    *,
    y_offset: int = 0,
    font_name: str = "arialbd.ttf",
    info_mode: int = 2,
    atk_label: str = "ATK",
    ar_label: str = "AR Lv",
    label_font_name: str | None = None,
) -> np.ndarray:
    """Render a high-fidelity 1280x720 Housamo Info-1 or Info-2 support list page (BGR uint8)."""
    img = Image.new("RGB", (1280, 720), (19, 27, 40))
    draw = ImageDraw.Draw(img)
    # Top header & 12 attribute tabs (y=0..164)
    draw.rectangle([0, 0, 1280, 162], fill=(28, 39, 58))
    draw.rectangle([0, 162, 1280, 165], fill=(70, 95, 130))

    f_lbl = _load_font(label_font_name or font_name, 19 if label_font_name else 20)
    f_val = _load_font(font_name, 23)
    f_small = _load_font("arialbd.ttf", 18)
    f_rank = _load_font("arialbd.ttf", 28)

    for i, spec in enumerate(cards_spec):
        ctop = 176 + i * 166 + y_offset
        cbot = ctop + 146
        if cbot <= 165 or ctop >= 715:
            continue
        vis_top = max(165, ctop)
        vis_bot = min(715, cbot)
        # Card panel + border
        draw.rectangle([32, vis_top, 1246, vis_bot], fill=(38, 55, 78), outline=(74, 102, 138), width=2)
        # Left player info
        draw.text((48, ctop + 14), spec.get("player", f"Player{i + 1}"), font=f_small, fill=(242, 246, 255))
        draw.text((62, ctop + 64), "RANK", font=f_small, fill=(185, 205, 230))
        draw.text((58, ctop + 86), str(spec.get("rank", 80 + i * 7)), font=f_rank, fill=(248, 251, 255))

        if spec.get("no_member"):
            draw.rectangle([488, ctop + 21, 592, ctop + 125], fill=(24, 34, 48), outline=(60, 78, 102))
            draw.text((524, ctop + 52), "NO", font=f_small, fill=(160, 175, 195))
            draw.text((502, ctop + 78), "MEMBER", font=f_small, fill=(160, 175, 195))
            draw.rectangle([731, ctop + 8, 888, ctop + 136], fill=(20, 26, 36))
            draw.text((736, ctop + 14), "Level", font=f_lbl, fill=(180, 200, 224))
            # Draw seed water-drop icon outside VAL_X1=887 (x=896..924) to verify zero NO MEMBER pollution
            for dy in (14, 44, 74, 104):
                draw.ellipse([898, ctop + dy, 922, ctop + dy + 18], fill=(245, 225, 120))
            continue

        # Character portrait (real-screen calibrated inner frame x=488..592, 104x104)
        char_rel = spec.get("char_img")
        if char_rel:
            _paste_portrait(img, char_rel, 488, ctop + 21, 104)
        else:
            draw.rectangle([488, ctop + 21, 592, ctop + 125], fill=(90 + i * 35, 115, 155))

        # AR slot (real-screen calibrated inner frame x=611..715, 104x104) or NO EQUIPMENT
        ar_rel = spec.get("ar_img")
        if ar_rel:
            _paste_portrait(img, ar_rel, 611, ctop + 21, 104)
        else:
            draw.rectangle([611, ctop + 21, 715, ctop + 125], fill=(26, 37, 52), outline=(60, 78, 102))
            draw.text((646, ctop + 48), "NO", font=f_small, fill=(155, 172, 194))
            draw.text((618, ctop + 72), "EQUIPMENT", font=_load_font("arialbd.ttf", 14), fill=(155, 172, 194))

        # Dark stat panel [731..888] + 4 stat rows (Info-1: Level/Skill Lv/S.A. Lv/AR Lv; Info-2: Level/Skill/S.A.Lv/HP/ATK)
        draw.rectangle([731, max(165, ctop + 8), 888, min(714, ctop + 136)], fill=(20, 26, 36))
        lv_str = str(spec.get("lv_text", f"{spec['Level']}/{spec['Level']}"))
        val_x_right = int(spec.get("val_x_right", 883))
        if info_mode == 1:
            row_defs = (
                (12, "Level", lv_str),
                (42, "Skill Lv", str(spec.get("skill_text", "100"))),
                (72, "S.A. Lv", str(spec.get("sa_text", spec.get("S.A.Lv", 100)))),
                (102, ar_label, str(spec.get("ar_lv_text", spec.get("AR_Lv", 100)))),
            )
        else:
            sk_str = str(spec.get("skill_text", "100/1"))
            hp_str = str(spec["HP"])
            atk_str = str(spec["ATK"])
            row_defs = (
                (12, "Level", lv_str),
                (42, "Skill/S.A.Lv", sk_str),
                (72, "HP", hp_str),
                (102, atk_label, atk_str),
            )
        for dy, lbl, val in row_defs:
            ly = ctop + dy
            if ly < 166 or ly + 26 > 714:
                continue
            draw.text((736, ly), lbl, font=f_lbl, fill=(186, 212, 240))
            draw.text((val_x_right, ly), val, font=f_val, anchor="ra", fill=(249, 250, 252))
            # 4px horizontal UI separator below first 3 rows + seed icon at x=898..922
            if dy < 102 and ly + 28 < 714:
                draw.rectangle([731, ly + 25, 888, ly + 28], fill=(120, 128, 138))
            draw.ellipse([898, ly + 2, 922, ly + 20], fill=(245, 225, 120))

        # Optional colorful icon intrusion on left edge of ATK value box (simulating RF '81,100')
        if spec.get("intrude_atk_icon"):
            ix = int(spec.get("intrude_x", 804))
            iy = ctop + 100
            draw.ellipse([ix, iy, ix + 18, iy + 22], fill=(255, 64, 180), outline=(255, 220, 40), width=2)

        # Right-side PROFILE / SUPPORT buttons
        draw.rectangle([1030, ctop + 24, 1225, ctop + 66], fill=(54, 78, 110), outline=(110, 145, 185))
        draw.rectangle([1030, ctop + 78, 1225, ctop + 120], fill=(54, 78, 110), outline=(110, 145, 185))

    # Re-mask top header & bottom border to simulate list viewport clipping on scrolled frames
    draw.rectangle([0, 0, 1280, 164], fill=(28, 39, 58))
    draw.rectangle([0, 715, 1280, 720], fill=(15, 20, 30))
    return np.ascontiguousarray(np.asarray(img)[:, :, ::-1])


def test_module_hygiene_pure_numpy_and_line_budget():
    src = FAST_SCAN_PATH.read_text(encoding="utf-8")
    lines = src.splitlines()
    assert len(lines) < 250, f"support_fast_scan.py exceeded 250 lines: {len(lines)}"
    tree = ast.parse(src)
    # Only allow lazy PIL import inside `if __name__ == "__main__":`
    for node in tree.body:
        if isinstance(node, ast.If):
            continue
        for sub in ast.walk(node):
            if isinstance(sub, ast.Import):
                names = {a.name.split(".")[0] for a in sub.names}
                assert not (names & {"PIL", "cv2"}), f"Disallowed top-level import: {names}"
            elif isinstance(sub, ast.ImportFrom) and sub.module:
                top = sub.module.split(".")[0]
                assert top not in {"PIL", "cv2"}, f"Disallowed top-level from-import: {top}"
    print(f"[Exp-3/Hygiene] support_fast_scan.py lines={len(lines)} (<250), pure NumPy OK")


def _require_tiny_ocr() -> None:
    if not sfs.is_tiny_ocr_available():
        pytest.skip("haa_ocr_tiny.dll / weights unavailable")


def _build_mock_fast_scan(page_specs: list[dict], *, truncated: bool = False):
    """Build a scan_page_numbers_fast stub using pure-NumPy row localization when Tiny DLL is absent."""
    def _stub(bgr: np.ndarray, engine=None, **_kwargs):
        if truncated:
            return {
                "cards": [],
                "fallback_required": True,
                "reason": "truncated_atk_box:mock_ci",
                "truncated_count": 1,
                "timings_ms": {"locate": 0.1, "ink": 0.1, "ocr": 0.0, "total": 0.2},
            }
        rows = sfs.locate_card_rows_fast(bgr)
        cards = []
        for i, (row, spec) in enumerate(zip(rows, page_specs)):
            ctop, cbot = row["band_y"]
            cards.append({
                "Level": int(spec["Level"]),
                "HP": int(spec["HP"]),
                "ATK": int(spec["ATK"]),
                "atk_conf": 0.99,
                "hp_conf": 0.99,
                "band_y": [ctop, cbot],
                "box": row["click_box"],
                "avatar_roi": row["avatar_roi"],
                "ar_roi": row["ar_roi"],
                "fingerprint": f"FMOCK{i}_{spec['Level']}_{spec['HP']}_{spec['ATK']}",
            })
        return {
            "cards": cards,
            "fallback_required": not bool(cards),
            "reason": "ok" if cards else "no_card_anchors",
            "truncated_count": 0,
            "timings_ms": {"locate": 0.1, "ink": 0.1, "ocr": 0.0, "total": 0.2},
        }
    return _stub


def test_48_left_truncated_samples_and_icon_intrusion_zero_wrong_accept():
    """Reproduce Codex's 48 clipped ATK crops (incl. 12568->2568) + left icon intrusion: wrong_accept == 0/48."""
    _require_tiny_ocr()
    values = [
        "8123", "8899", "9560", "9998", "9999", "9669", "8101", "9876",
        "10000", "10001", "10008", "11111", "10854", "12568", "13888", "10909",
    ]
    fonts = ["arialbd.ttf", "msyhbd.ttc", "meiryob.ttc"]

    raw_wrong_without_guard = 0
    guarded_wrong_accept = 0
    intact_exact = 0
    total = 0

    with tiny.TinyOcrEngine() as eng:
        for fontname in fonts:
            for ix, num in enumerate(values):
                total += 1
                size = 19 + ix % 6
                font = _load_font(fontname, size)
                img = Image.new("RGB", (106, 41), (43, 71, 101))
                ImageDraw.Draw(img).text((8, 21), num, font=font, anchor="lm", fill="#fffcec")

                # Intact crop must pass guard and decode accurately
                intact_bgr = np.ascontiguousarray(np.asarray(img)[:, :, ::-1])
                chk_ok = sfs.check_crop_not_truncated(intact_bgr)
                assert chk_ok["ok"] and not chk_ok["truncated"], f"False reject on intact {num} ({fontname})"
                txt_ok, conf_ok = sfs._run_ocr(eng, [chk_ok["tight_crop"]], width=96, digit_only=True)[0]
                if txt_ok == num and conf_ok >= 0.70:
                    intact_exact += 1

                # Clipped crop (exact Codex atk.py formula: leading digit outside ROI -> e.g. 12568 -> 2568)
                clipped = img.crop((8 + round(font.getlength(num[0])), 0, 106, 41))
                clip_bgr = np.ascontiguousarray(np.asarray(clipped)[:, :, ::-1])

                # Measure unguarded Tiny OCR false accepts (proves the attack is real!)
                raw_txt, raw_conf = sfs._run_ocr(eng, [clip_bgr], width=96, digit_only=True)[0]
                if re.fullmatch(r"[1-9][0-9]{3,4}", raw_txt) and raw_conf >= 0.70 and raw_txt != num:
                    raw_wrong_without_guard += 1

                # Guarded check MUST reject all 48 clipped crops
                chk_clip = sfs.check_crop_not_truncated(clip_bgr)
                if not chk_clip["truncated"]:
                    guarded_wrong_accept += 1

        # Test auto-expand left 16px recovery on full canvas (12568 cut to 2568 -> expands -> reads 12568!)
        canvas = Image.new("RGB", (1280, 720), (38, 55, 78))
        font = _load_font("arialbd.ttf", 23)
        ImageDraw.Draw(canvas).text((820, 290), "12568", font=font, anchor="lm", fill=(249, 250, 252))
        full_bgr = np.ascontiguousarray(np.asarray(canvas)[:, :, ::-1])
        cut_x = 820 + round(font.getlength("1"))  # cuts off leading '1'
        tight_box = (cut_x, 272, 912 - cut_x, 36)
        tight_crop = full_bgr[tight_box[1] : tight_box[1] + tight_box[3], tight_box[0] : tight_box[0] + tight_box[2]]
        chk_rec = sfs.check_crop_not_truncated(tight_crop, full_bgr, tight_box)
        assert chk_rec["ok"] and chk_rec["expanded"] and not chk_rec["truncated"]
        rec_txt, rec_conf = sfs._run_ocr(eng, [chk_rec["tight_crop"]], width=96, digit_only=True)[0]
        assert rec_txt == "12568" and rec_conf >= 0.85, f"Expected recovered '12568', got {(rec_txt, rec_conf)}"

        # Test left icon intrusion (RF '81,100' class): both wide rainbow icon AND small 12px colorful icon
        icon_wrong_accept = 0
        for icon_w, icon_x in [(24, 796), (12, 804), (16, 802)]:
            ic_canvas = Image.new("RGB", (1280, 720), (38, 55, 78))
            d = ImageDraw.Draw(ic_canvas)
            d.ellipse([icon_x, 278, icon_x + icon_w, 302], fill=(255, 60, 175), outline=(255, 225, 30), width=2)
            d.text((822, 290), "1100", font=font, anchor="lm", fill=(249, 250, 252))
            ic_bgr = np.ascontiguousarray(np.asarray(ic_canvas)[:, :, ::-1])
            box = (812, 272, 100, 36)
            crop = ic_bgr[box[1] : box[1] + box[3], box[0] : box[0] + box[2]]
            chk_ic = sfs.check_crop_not_truncated(crop, ic_bgr, box)
            if not chk_ic["truncated"]:
                icon_wrong_accept += 1

    print(
        f"[Exp-3/Adversarial] total={total} intact_exact={intact_exact}/{total} "
        f"unguarded_wrong={raw_wrong_without_guard}/{total} guarded_wrong_accept={guarded_wrong_accept}/{total} "
        f"icon_wrong_accept={icon_wrong_accept}/3 expand_recover='12568'->{rec_txt!r}"
    )
    assert total == 48
    assert raw_wrong_without_guard >= 1, "Control failed: unguarded Tiny OCR should reproduce >=1 truncated misread"
    assert guarded_wrong_accept == 0, f"Hard gate failed: wrong_accept={guarded_wrong_accept}/48"
    assert icon_wrong_accept == 0, f"Left icon intrusion accepted: {icon_wrong_accept}/3"
    assert intact_exact == 48


def test_high_fidelity_3card_page_e2e_speed_partial_and_nomember():
    """High-fidelity 1280x720 3-card support page (ATK>=10000, multi-skin, low-star): locate <0.5ms, page <=15ms."""
    _require_tiny_ocr()
    cards_spec = [
        {
            "player": "MasakadoMain", "rank": 118, "Level": 85, "lv_text": "85/85", "HP": 11240, "ATK": 12568,
            "char_img": "character/masakado/02/skin1/icon_masakado02_skin1.png",
            "ar_img": "ar/ar_7thAnniversary_exchange.png",
        },
        {
            "player": "GoblinMob", "rank": 64, "Level": 65, "lv_text": "65/65", "HP": 6840, "ATK": 5420,
            "char_img": "character/goblin/evil/skin1/icon_goblinevil01_skin1.png",
            "ar_img": None,
        },
        {
            "player": "FiveDigitCarry", "rank": 103, "Level": 80, "lv_text": "80/90", "HP": 12136, "ATK": 10854,
            "char_img": "character/masakado/01/skin2/icon_masakado01_skin2.png",
            "ar_img": "ar/ar_7thAnniversary_gift.png",
        },
    ]
    page_bgr = _build_support_page(cards_spec)

    # 1. Zero-det row localization speed (< 0.5 ms)
    loc_times = []
    for _ in range(25):
        t0 = time.perf_counter()
        rows = sfs.locate_card_rows_fast(page_bgr)
        loc_times.append((time.perf_counter() - t0) * 1e3)
    loc_p50 = float(np.median(loc_times))
    assert len(rows) == 3
    assert all(r["complete"] and r["anchor_confidence"] >= 0.75 for r in rows)

    # 2. End-to-end single-page scan latency (<= 15 ms, vs 550 ms baseline)
    with tiny.TinyOcrEngine() as eng:
        # Warmup
        for _ in range(3):
            res_warm = sfs.scan_page_numbers_fast(page_bgr, engine=eng)
            assert not res_warm["fallback_required"]

        page_times = []
        last_res = None
        for _ in range(15):
            t0 = time.perf_counter()
            last_res = sfs.scan_page_numbers_fast(page_bgr, engine=eng)
            page_times.append((time.perf_counter() - t0) * 1e3)

    page_p50 = float(np.median(page_times))
    assert last_res is not None and not last_res["fallback_required"]
    assert len(last_res["cards"]) == 3
    for got, exp in zip(last_res["cards"], cards_spec):
        assert got["Level"] == exp["Level"]
        assert got["HP"] == exp["HP"]
        assert got["ATK"] == exp["ATK"]

    # 3. Scrolled page with partial clipped top & bottom cards must skip partial cards cleanly
    scrolled_bgr = _build_support_page(cards_spec + [cards_spec[0]], y_offset=-60)
    scrolled_rows = sfs.locate_card_rows_fast(scrolled_bgr)
    assert len(scrolled_rows) == 2, f"Expected 2 complete cards on scrolled page, got {len(scrolled_rows)}"

    # 4. Page containing a NO MEMBER card must skip empty slot and read the 2 real cards
    nomem_bgr = _build_support_page([{"player": "EmptySlot", "no_member": True}, cards_spec[0], cards_spec[2]])
    with tiny.TinyOcrEngine() as eng:
        nomem_res = sfs.scan_page_numbers_fast(nomem_bgr, engine=eng)
    assert not nomem_res["fallback_required"] and len(nomem_res["cards"]) == 2
    assert [c["ATK"] for c in nomem_res["cards"]] == [12568, 10854]

    # 5. Page with left icon intrusion on ATK must reject and trigger safe fallback
    intruded_spec = [dict(c) for c in cards_spec]
    intruded_spec[1]["intrude_atk_icon"] = True
    intruded_bgr = _build_support_page(intruded_spec)
    with tiny.TinyOcrEngine() as eng:
        intr_res = sfs.scan_page_numbers_fast(intruded_bgr, engine=eng)
    assert intr_res["fallback_required"] and intr_res["truncated_count"] >= 1

    print(
        f"[Exp-3/Speed] locate_p50={loc_p50:.3f}ms (<0.5ms) | "
        f"page_3card_p50={page_p50:.3f}ms (<=15ms, vs 550ms baseline -> {550.0 / page_p50:.1f}x) | "
        f"breakdown={last_res['timings_ms']}"
    )
    assert loc_p50 < 0.5, f"locate_card_rows_fast too slow: {loc_p50:.3f} ms"
    assert page_p50 <= 15.0, f"Single-page scan exceeded 15ms target: {page_p50:.3f} ms"


def test_isolated_process_private_memory_delta_under_8_mib():
    """Measure isolated-process Private Bytes delta for support_fast_scan + Tiny DLL (target <= 8 MiB vs 458 MiB)."""
    _require_tiny_ocr()
    cards_spec = [
        {"player": "P1", "Level": 85, "HP": 11240, "ATK": 12568},
        {"player": "P2", "Level": 70, "HP": 8120, "ATK": 9876},
        {"player": "P3", "Level": 80, "HP": 12136, "ATK": 10854},
    ]
    page_bgr = _build_support_page(cards_spec)
    tmp_npy = ROOT / "tests" / "agent" / "_tmp_exp3_page.npy"
    np.save(tmp_npy, page_bgr)
    worker_code = f"""
import ctypes as ct, importlib.util, json, sys, time
from pathlib import Path
import numpy as np

def private_mb():
    class C(ct.Structure):
        _fields_ = [("cb", ct.c_ulong), ("pf", ct.c_ulong)] + [(f"n{{i}}", ct.c_size_t) for i in range(9)]
    c = C(); c.cb = ct.sizeof(c)
    gp = ct.windll.kernel32.GetCurrentProcess; gp.restype = ct.c_void_p
    assert ct.windll.psapi.GetProcessMemoryInfo(ct.c_void_p(gp()), ct.byref(c), c.cb)
    return c.n8 / 1048576.0

page = np.load(r"{tmp_npy}")
mem0 = private_mb()
spec = importlib.util.spec_from_file_location("sfs", r"{FAST_SCAN_PATH}")
mod = importlib.util.module_from_spec(spec); spec.loader.exec_module(mod)
t0 = time.perf_counter()
res0 = mod.scan_page_numbers_fast(page)
cold_ms = (time.perf_counter() - t0) * 1e3
times = []
for _ in range(9):
    t1 = time.perf_counter()
    res = mod.scan_page_numbers_fast(page)
    times.append((time.perf_counter() - t1) * 1e3)
mem_delta = private_mb() - mem0
print(json.dumps({{
    "ok": not res["fallback_required"],
    "atks": [c["ATK"] for c in res["cards"]],
    "cold_ms": round(cold_ms, 3),
    "warm_p50_ms": round(float(np.median(times)), 3),
    "private_delta_mib": round(mem_delta, 3),
}}))
"""
    try:
        proc = subprocess.run(
            [sys.executable, "-I", "-B", "-c", worker_code],
            capture_output=True, text=True, check=True,
            env={**os.environ, "OMP_NUM_THREADS": "1", "OPENBLAS_NUM_THREADS": "1"},
        )
    finally:
        tmp_npy.unlink(missing_ok=True)

    data = json.loads(proc.stdout.strip().splitlines()[-1])
    print(f"[Exp-3/IsolatedMem] {data} (target <= 8 MiB vs 458 MiB baseline)")
    assert data["ok"] and data["atks"] == [12568, 9876, 10854]
    assert data["private_delta_mib"] <= 8.0, f"Private memory delta exceeded 8 MiB: {data['private_delta_mib']}"
    assert data["warm_p50_ms"] <= 15.0, f"Warm p50 exceeded 15 ms: {data['warm_p50_ms']}"


def test_select_support_integration_v2_avatar_zero_feature_match_and_fallbacks():
    """Verify SelectSupport fast path (0 UtilsOCR), v2 winner avatar (0 UtilsFeatureMatch), and safe fallbacks."""
    shared = NS(select_support_fast=True)
    helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
    mod = load_agent_module(
        "agent/custom/action/select_support.py",
        info_share=shared,
        act_mgr=helper.act_mgr,
        proj_path=NS(
            AUTO_COMBAT_DIR="unused",
            UI_FILE="unused",
            CHAR_FILE="unused",
            AR_FILE="unused",
            IMAGE_DIR=IMAGE_DIR,
            INDEX_DIR=ROOT / "assets" / "index",
            PROJECT_ROOT=ROOT,
        ),
        data_io=NS(read_data=lambda _: {}),
    )
    action = mod.SelectSupport()
    ctx = MagicMock()

    cards_spec = [
        {
            "player": "MasakadoSkin", "Level": 85, "HP": 11240, "ATK": 12568,
            "char_img": "character/masakado/02/skin1/icon_masakado02_skin1.png",
            "ar_img": "ar/ar_7thAnniversary_exchange.png",
        },
        {
            "player": "GoblinMob", "Level": 65, "HP": 6840, "ATK": 5420,
            "char_img": "character/goblin/evil/skin1/icon_goblinevil01_skin1.png",
            "ar_img": None,
        },
        {
            "player": "Masakado01Skin2", "Level": 80, "HP": 10200, "ATK": 10854,
            "char_img": "character/masakado/01/skin2/icon_masakado01_skin2.png",
            "ar_img": None,
        },
    ]
    page_bgr = _build_support_page(cards_spec)
    ctx.tasker.controller.cached_image = page_bgr

    # 1. Fast path reads all 3 cards with ZERO UtilsOCR calls
    has_tiny_dll = mod.support_fast_scan.is_tiny_ocr_available()
    with ExitStack() as stack:
        stack.enter_context(patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}))
        if not has_tiny_dll:
            stack.enter_context(patch.object(mod.support_fast_scan, "is_tiny_ocr_available", return_value=True))
            stack.enter_context(
                patch.object(mod.support_fast_scan, "scan_page_numbers_fast", side_effect=_build_mock_fast_scan(cards_spec))
            )
        cards, fps = action._scan_live_page_cards(ctx, page_bgr, None, "world", 0, 0)
    assert len(cards) == 3 and len(fps) == 3
    assert [c["ATK"] for c in cards] == [12568, 5420, 10854]
    assert [c["HP"] for c in cards] == [11240, 6840, 12136 if False else 10200]
    assert [c["Level"] for c in cards] == [85, 65, 80]
    ctx.run_recognition.assert_not_called()

    # 2. Winner card avatar identification goes directly to avatar_identifier v2 (0 UtilsFeatureMatch calls!)
    winner = dict(cards[0])
    action._identify_winner_card_if_needed(ctx, winner, winner["box"])
    assert winner.get("character_name") == "masakado" and winner.get("character_id") == 2
    assert winner.get("ar_name") == "ar_7thAnniversary_exchange"
    ctx.run_recognition.assert_not_called()

    # Low-star mob with NO EQUIPMENT AR slot: still 0 UtilsFeatureMatch calls!
    mob_card = dict(cards[1])
    action._identify_winner_card_if_needed(ctx, mob_card, mob_card["box"])
    assert mob_card.get("character_name") == "goblin"
    ctx.run_recognition.assert_not_called()

    # 3. Safe fallback to UtilsOCR when env disabled, DLL unavailable, or ink truncated
    ctx.run_recognition.return_value = NS(all_results=[], filtered_results=[])
    with patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "0"}):
        action._scan_live_page_cards(ctx, page_bgr, None, "world", 0, 0)
    assert ctx.run_recognition.call_count == 1

    ctx.run_recognition.reset_mock()
    with patch.object(mod.support_fast_scan, "is_tiny_ocr_available", return_value=False):
        action._scan_live_page_cards(ctx, page_bgr, None, "world", 0, 0)
    assert ctx.run_recognition.call_count == 1

    ctx.run_recognition.reset_mock()
    intruded_spec = [dict(c) for c in cards_spec]
    intruded_spec[0]["intrude_atk_icon"] = True
    intruded_bgr = _build_support_page(intruded_spec)
    with ExitStack() as stack:
        stack.enter_context(patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}))
        if not has_tiny_dll:
            stack.enter_context(patch.object(mod.support_fast_scan, "is_tiny_ocr_available", return_value=True))
            stack.enter_context(
                patch.object(
                    mod.support_fast_scan,
                    "scan_page_numbers_fast",
                    side_effect=_build_mock_fast_scan(intruded_spec, truncated=True),
                )
            )
        action._scan_live_page_cards(ctx, intruded_bgr, None, "world", 0, 0)
    assert ctx.run_recognition.call_count == 1
    print("[Exp-3/SelectSupport] 0 UtilsOCR on fast path, 0 UtilsFeatureMatch on v2 avatar, 3/3 safe fallbacks OK")


def _load_real_1280_bgr(path: Path) -> np.ndarray:
    im = Image.open(path).convert("RGB")
    if im.size != (1280, 720):
        im = im.resize((1280, 720), Image.Resampling.BILINEAR)
    return np.ascontiguousarray(np.asarray(im, dtype=np.uint8)[:, :, ::-1])


def test_real_video18_frames_gt_nomember_truncation_and_latency():
    """Real video18 support frames: 6-page GT 14/14, 100% NO MEMBER exclusion, 9-box FP=0/9 FN=0/9, p50<=12.5ms."""
    if REAL_SUPPORT_DENSE_DIR is None or not REAL_SUPPORT_DENSE_DIR.is_dir():
        pytest.skip("Set HAA_VIDEO18_DENSE_DIR to run real video18 frame verification")
    _require_tiny_ocr()

    gt_pages = {
        "sup1_012_t095.17s.png": [(65, 8369, 3825), (70, 9086, 4001)],  # middle Dimas is NO MEMBER
        "sup1_021_t098.17s.png": [(70, 7104, 5576), (70, 8775, 4667)],  # top partial + bot NO MEMBER
        "sup1_025_t099.50s.png": [(22, 3246, 1232)],                    # 2x NO MEMBER excluded
        "sup1_033_t102.17s.png": [(70, 8499, 5148), (83, 14290, 3123), (90, 12590, 7473)],
        "sup1_046_t106.50s.png": [(14, 1903, 913), (70, 5454, 7225), (74, 8876, 5777)],
        "sup2_015_t352.17s.png": [(70, 8499, 5148), (83, 14290, 3123), (14, 1903, 913)],
    }

    with tiny.TinyOcrEngine() as eng:
        bgr33 = _load_real_1280_bgr(REAL_SUPPORT_DENSE_DIR / "sup1_033_t102.17s.png")
        for _ in range(3):
            res_w = sfs.scan_page_numbers_fast(bgr33, engine=eng)
            assert not res_w["fallback_required"]

        # 1. 6 static GT pages -> 14/14 (100%) + NO MEMBER exclusion on mixed pages
        gt_hits = 0
        gt_total = 0
        for fn, exp in gt_pages.items():
            bgr = _load_real_1280_bgr(REAL_SUPPORT_DENSE_DIR / fn)
            res = sfs.scan_page_numbers_fast(bgr, engine=eng)
            assert not res["fallback_required"], f"{fn} unexpectedly triggered fallback: {res['reason']}"
            got = [(c["Level"], c["HP"], c["ATK"]) for c in res["cards"]]
            assert got == exp, f"{fn} mismatch: got={got}, exp={exp}"
            for c in res["cards"]:
                assert c["avatar_roi"][0] == 488 and c["avatar_roi"][2] == 104
                assert c["ar_roi"][0] == 611 and c["ar_roi"][2] == 104
            gt_hits += len(exp)
            gt_total += len(exp)
        assert gt_hits == 14 and gt_total == 14

        # 2. Pure NO MEMBER page must exclude 100% (0 false cards)
        nomem_path = REAL_SUPPORT_DENSE_DIR / "sup1_023_t098.83s.png"
        if nomem_path.is_file():
            nomem_res = sfs.scan_page_numbers_fast(_load_real_1280_bgr(nomem_path), engine=eng)
            assert nomem_res["fallback_required"] and nomem_res["reason"] == "no_card_anchors"
            assert len(nomem_res["cards"]) == 0

        # 3. 9 real-box truncation test on sup1_033: FP=0/9, FN=0/9
        rows33 = sfs.locate_card_rows_fast(bgr33)
        assert len(rows33) == 3
        fp_cnt = 0
        fn_cnt = 0
        for row in rows33:
            for k in ("atk_box", "hp_box", "lv_box"):
                x, y, w, h = row[k]
                crop = bgr33[y : y + h, x : x + w]
                chk = sfs.check_crop_not_truncated(crop, bgr33, row[k])
                if chk["truncated"]:
                    fp_cnt += 1
                _, _, _, _, _, thr, col_ink, _, _, _, _, _ = sfs._edge_ink(crop)
                nz = np.flatnonzero(col_ink >= thr)
                assert nz.size > 0
                clip_x = x + int(nz[0]) + 4
                clipped = bgr33[y : y + h, clip_x : x + w]
                chk_clip = sfs.check_crop_not_truncated(clipped, None, None)
                if not chk_clip["truncated"]:
                    fn_cnt += 1
        assert fp_cnt == 0, f"Real 9-box false positives: {fp_cnt}/9"
        assert fn_cnt == 0, f"Real 9-box false negatives: {fn_cnt}/9"

        # 4. Real 3-card full-page latency benchmark (p50 <= 12.5 ms)
        tl, ti, to, tt = [], [], [], []
        for _ in range(30):
            res = sfs.scan_page_numbers_fast(bgr33, engine=eng)
            assert not res["fallback_required"]
            tm = res["timings_ms"]
            tl.append(tm["locate"])
            ti.append(tm["ink"])
            to.append(tm["ocr"])
            tt.append(tm["total"])

    loc_p50 = float(np.median(tl))
    ink_p50 = float(np.median(ti))
    ocr_p50 = float(np.median(to))
    tot_p50 = float(np.median(tt))
    tot_p95 = float(np.percentile(tt, 95))
    print(
        f"[Calib/RealVideo18] GT={gt_hits}/{gt_total} (100%) | NO_MEMBER=100% excluded | "
        f"9-box trunc FP={fp_cnt}/9 FN={fn_cnt}/9 | "
        f"3-card p50={tot_p50:.3f}ms (p95={tot_p95:.3f}ms) "
        f"[locate={loc_p50:.3f}ms, ink={ink_p50:.3f}ms, ocr={ocr_p50:.3f}ms]"
    )
    assert tot_p50 <= 12.5, f"Real 3-card full-page p50 exceeded 12.5 ms: {tot_p50:.3f} ms"


def test_p02_info1_maxed_100_never_misparsed_and_hack2_info1_fast_scan():
    """P0-2 + P1-2 + Hack-2: info1 100/100 rejected by info2 scanner; info1 fast scan reads AR_Lv; av_sig jitter-stable."""
    _require_tiny_ocr()
    info1_spec = [
        {
            "player": "MaxedAR", "Level": 85, "S.A.Lv": 100, "AR_Lv": 100,
            "char_img": "character/masakado/02/skin1/icon_masakado02_skin1.png",
            "ar_img": "ar/ar_7thAnniversary_exchange.png",
        },
        {
            "player": "MidAR", "Level": 70, "S.A.Lv": 100, "AR_Lv": 25,
            "char_img": "character/goblin/evil/skin1/icon_goblinevil01_skin1.png",
            "ar_img": "ar/ar_7thAnniversary_gift.png",
        },
        {
            "player": "LowAR", "Level": 80, "S.A.Lv": 100, "AR_Lv": 1,
            "char_img": "character/masakado/01/skin2/icon_masakado01_skin2.png",
            "ar_img": "ar/ar_7thAnniversary_exchange.png",
        },
    ]
    info1_bgr = _build_support_page(info1_spec, info_mode=1)
    info2_spec = [
        {"player": "P1", "Level": 85, "HP": 11240, "ATK": 12568, "char_img": "character/masakado/02/skin1/icon_masakado02_skin1.png"},
        {"player": "P2", "Level": 70, "HP": 8120, "ATK": 9876, "char_img": "character/goblin/evil/skin1/icon_goblinevil01_skin1.png"},
        {"player": "P3", "Level": 80, "HP": 10200, "ATK": 10854, "char_img": "character/masakado/01/skin2/icon_masakado01_skin2.png"},
    ]
    info2_bgr = _build_support_page(info2_spec, info_mode=2)

    with tiny.TinyOcrEngine() as eng:
        # 1. P0-2: info1 maxed 100/100 MUST NEVER be misparsed as HP=100, ATK=100
        bad_i2 = sfs.scan_page_numbers_fast(info1_bgr, engine=eng)
        assert bad_i2["fallback_required"] is True and len(bad_i2["cards"]) == 0
        assert "not_info2_label" in bad_i2["reason"] or "suspicious_info1" in bad_i2["reason"]

        # Even if a synthetic info1 frame had 3-digit values > 150, label check still rejects it
        tricky_spec = [dict(c, **{"S.A.Lv": 500, "AR_Lv": 500}) for c in info1_spec]
        bad_tricky = sfs.scan_page_numbers_fast(_build_support_page(tricky_spec, info_mode=1), engine=eng)
        assert bad_tricky["fallback_required"] is True and "not_info2_label" in bad_tricky["reason"]

        # 2. Hack-2: scan_page_info1_fast reads Level + AR_Lv accurately and rejects info2 frames
        i1_res = sfs.scan_page_info1_fast(info1_bgr, engine=eng)
        assert not i1_res["fallback_required"], f"scan_page_info1_fast failed: {i1_res}"
        assert [(c["Level"], c["AR_Lv"]) for c in i1_res["cards"]] == [(85, 100), (70, 25), (80, 1)]

        i1_no_lv = sfs.scan_page_info1_fast(info1_bgr, engine=eng, read_level=False)
        assert not i1_no_lv["fallback_required"]
        assert [c["AR_Lv"] for c in i1_no_lv["cards"]] == [100, 25, 1]

        bad_i1 = sfs.scan_page_info1_fast(info2_bgr, engine=eng)
        assert bad_i1["fallback_required"] is True and "not_info1_label" in bad_i1["reason"]

        # 3. P1-2: av_sig coarse quantization resists +-1..2px bottom-bounce vertical jitter
        fp0 = [c["fingerprint"] for c in sfs.scan_page_numbers_fast(info2_bgr, engine=eng)["cards"]]
        for dy in (-2, -1, 1, 2):
            shifted = _build_support_page(info2_spec, y_offset=dy, info_mode=2)
            fp_dy = [c["fingerprint"] for c in sfs.scan_page_numbers_fast(shifted, engine=eng)["cards"]]
            assert fp_dy == fp0, f"Fingerprint jittered at dy={dy}: {fp_dy} != {fp0}"

    # 4. SelectSupport._scan_info1_fields uses scan_page_info1_fast (0 UtilsOCR) and falls back safely
    shared = NS(select_support_fast=True)
    helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
    mod = load_agent_module(
        "agent/custom/action/select_support.py",
        info_share=shared,
        act_mgr=helper.act_mgr,
        proj_path=NS(
            AUTO_COMBAT_DIR="unused", UI_FILE="unused", CHAR_FILE="unused", AR_FILE="unused",
            IMAGE_DIR=IMAGE_DIR, INDEX_DIR=ROOT / "assets" / "index", PROJECT_ROOT=ROOT,
        ),
        data_io=NS(read_data=lambda _: {}),
    )
    action = mod.SelectSupport()
    ctx = MagicMock()
    ctx.run_recognition.return_value = NS(all_results=[], filtered_results=[])

    with patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}):
        cards, fps = action._scan_info1_fields(ctx, info1_bgr, "world", 0, 0)
    assert len(cards) == 3 and len(fps) == 3
    assert [c["AR_Lv"] for c in cards] == [100, 25, 1]
    assert [c["Level"] for c in cards] == [85, 70, 80]
    ctx.run_recognition.assert_not_called()

    # Fallback on info2 frame or require_ocr=True
    with patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}):
        action._scan_info1_fields(ctx, info2_bgr, "world", 0, 0)
    assert ctx.run_recognition.call_count == 1

    ctx.run_recognition.reset_mock()
    with patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}):
        action._scan_info1_fields(ctx, info1_bgr, "world", 0, 0, require_ocr=True)
    assert ctx.run_recognition.call_count == 1
    print("[Exp-4/P0-2+P1-2+Hack-2] info1 100/100 blocked, AR_Lv fast scan 0 UtilsOCR, av_sig jitter-free OK")


def test_hack3_enrich_cards_uses_v2_avatar_zero_traversematch_and_safe_fallback():
    """Hack-3: v2 rule char/AR enrichment calls avatar_identifier v2 with 0 TraverseMatch; falls back on miss or element_unknown+needs_element."""
    shared = NS(select_support_fast=True)
    helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
    mod = load_agent_module(
        "agent/custom/action/select_support.py",
        info_share=shared,
        act_mgr=helper.act_mgr,
        proj_path=NS(
            AUTO_COMBAT_DIR="unused", UI_FILE="unused", CHAR_FILE="unused", AR_FILE="unused",
            IMAGE_DIR=IMAGE_DIR, INDEX_DIR=ROOT / "assets" / "index", PROJECT_ROOT=ROOT,
        ),
        data_io=NS(read_data=lambda _: {}),
    )
    action = mod.SelectSupport()
    ctx = MagicMock()
    ctx.run_recognition.return_value = NS(hit=False, box=None, best_result=None)

    cards_spec = [
        {
            "player": "MasakadoMain", "Level": 85, "HP": 11240, "ATK": 12568,
            "char_img": "character/masakado/02/skin1/icon_masakado02_skin1.png",
            "ar_img": "ar/ar_7thAnniversary_exchange.png",
        },
        {
            "player": "GoblinMob", "Level": 65, "HP": 6840, "ATK": 5420,
            "char_img": "character/goblin/evil/skin1/icon_goblinevil01_skin1.png",
            "ar_img": None,
        },
        {
            "player": "Masakado01", "Level": 80, "HP": 10200, "ATK": 10854,
            "char_img": "character/masakado/01/skin2/icon_masakado01_skin2.png",
            "ar_img": "ar/ar_7thAnniversary_gift.png",
        },
    ]
    page_bgr = _build_support_page(cards_spec, info_mode=2)

    has_tiny_dll = mod.support_fast_scan.is_tiny_ocr_available()
    with ExitStack() as stack:
        stack.enter_context(patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}))
        if not has_tiny_dll:
            stack.enter_context(patch.object(mod.support_fast_scan, "is_tiny_ocr_available", return_value=True))
            stack.enter_context(
                patch.object(mod.support_fast_scan, "scan_page_numbers_fast", side_effect=_build_mock_fast_scan(cards_spec))
            )
        cards, _ = action._scan_live_page_cards(ctx, page_bgr, None, "default", 0, 0)
        assert len(cards) == 3
        action._enrich_cards_with_character_and_ar(
            ctx,
            page_bgr,
            cards,
            target_chars=[{"name": "masakado", "variant_id": 2, "elements": ["world"]}],
            target_ar_names={"ar_7thAnniversary_exchange"},
            match_logic="AND",
            needs_element=False,
        )
    # 1. Zero TraverseMatch calls across all 3 cards (incl. NO EQUIPMENT slot & non-target char)
    ctx.run_recognition.assert_not_called()
    assert cards[0]["character_name"] == "masakado" and cards[0]["character_id"] == 2
    assert cards[0]["ar_name"] == "ar_7thAnniversary_exchange" and cards[0]["AR"]["matched"] is True
    assert cards[1]["character_name"] == "goblin" and cards[1]["AR"]["matched"] is False
    assert cards[2]["character_name"] == "masakado" and cards[2]["character_id"] == 1
    assert cards[2]["ar_name"] == "ar_7thAnniversary_gift"

    # 2. element_unknown: no fallback when needs_element=False; triggers TraverseMatch when needs_element=True
    fake_family_only = {
        "character_name": "goblin",
        "character_id": 1,
        "element_unknown": True,
        "match_mode": "family_only",
    }
    dummy_card_no_elem = {"_band": cards[1]["_band"], "character_name": "", "character_id": 0, "ar_name": "", "element": ""}
    with (
        patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}),
        patch.object(mod.avatar_identifier, "identify_support_card", return_value=fake_family_only),
    ):
        action._enrich_cards_with_character_and_ar(
            ctx, page_bgr, [dummy_card_no_elem],
            target_chars=[{"name": "goblin", "variant_id": 1, "elements": ["evil"]}],
            target_ar_names=set(), match_logic="AND", needs_element=False,
        )
    ctx.run_recognition.assert_not_called()

    dummy_card_need_elem = {"_band": cards[1]["_band"], "character_name": "", "character_id": 0, "ar_name": "", "element": ""}
    with (
        patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}),
        patch.object(mod.avatar_identifier, "identify_support_card", return_value=fake_family_only),
    ):
        action._enrich_cards_with_character_and_ar(
            ctx, page_bgr, [dummy_card_need_elem],
            target_chars=[{"name": "goblin", "variant_id": 1, "elements": ["evil"]}],
            target_ar_names=set(), match_logic="AND", needs_element=True,
        )
    assert ctx.run_recognition.call_count == 1
    assert ctx.run_recognition.call_args[0][0] == "TraverseMatch"

    # 3. Unrecognized portrait falls back to TraverseMatch
    ctx.run_recognition.reset_mock()
    unknown_spec = [dict(cards_spec[0], char_img=None, ar_img=None)]
    unknown_bgr = _build_support_page(unknown_spec, info_mode=2)
    with ExitStack() as stack:
        stack.enter_context(patch.dict(os.environ, {"HAA_EXP_FAST_SUPPORT": "1"}))
        if not has_tiny_dll:
            stack.enter_context(patch.object(mod.support_fast_scan, "is_tiny_ocr_available", return_value=True))
            stack.enter_context(
                patch.object(mod.support_fast_scan, "scan_page_numbers_fast", side_effect=_build_mock_fast_scan(unknown_spec))
            )
        u_cards, _ = action._scan_live_page_cards(ctx, unknown_bgr, None, "default", 0, 0)
        action._enrich_cards_with_character_and_ar(
            ctx, unknown_bgr, u_cards,
            target_chars=[{"name": "masakado", "variant_id": 2, "elements": ["world"]}],
            target_ar_names=set(), match_logic="AND", needs_element=False,
        )
    assert ctx.run_recognition.call_count == 1
    assert ctx.run_recognition.call_args[0][0] == "TraverseMatch"
    print("[Exp-4/Hack-3] v2 avatar+AR enrichment 0 TraverseMatch + safe fallbacks OK")


def test_single_mega_batch_recognize_batch_bgr_call_count():
    """Verify 3-card Info-2 and Info-1 scans invoke engine.recognize_batch_bgr exactly ONCE (mega-batch)."""
    info2_spec = [
        {"player": "P1", "Level": 85, "HP": 11240, "ATK": 12568},
        {"player": "P2", "Level": 65, "HP": 6840, "ATK": 5420},
        {"player": "P3", "Level": 80, "HP": 12136, "ATK": 10854},
    ]
    info1_spec = [
        {"player": "P1", "Level": 85, "S.A.Lv": 100, "AR_Lv": 100},
        {"player": "P2", "Level": 70, "S.A.Lv": 100, "AR_Lv": 25},
        {"player": "P3", "Level": 80, "S.A.Lv": 100, "AR_Lv": 1},
    ]
    page2 = _build_support_page(info2_spec, info_mode=2)
    page1 = _build_support_page(info1_spec, info_mode=1)

    class _MockBatchEngine:
        def __init__(self, responses):
            self._responses = responses
            self.calls = []

        def recognize_batch_bgr(self, crops, width=96, digit_only=True):
            self.calls.append((len(crops), width, digit_only))
            return list(self._responses)

    eng2_full = _MockBatchEngine(
        [("12568", 0.99), ("5420", 0.99), ("10854", 0.99), ("11240", 0.99), ("6840", 0.99), ("12136", 0.99),
         ("85/85", 0.99), ("65/65", 0.99), ("80/80", 0.99), ("ATK", 0.99)]
    )
    r2_full = sfs.scan_page_numbers_fast(page2, engine=eng2_full, read_level=True)
    assert not r2_full["fallback_required"] and len(r2_full["cards"]) == 3
    assert eng2_full.calls == [(10, [80] * 9 + [64], [True] * 6 + [False] * 4)]

    eng2_nolv = _MockBatchEngine(
        [("12568", 0.99), ("5420", 0.99), ("10854", 0.99), ("11240", 0.99), ("6840", 0.99), ("12136", 0.99), ("ATK", 0.99)]
    )
    r2_nolv = sfs.scan_page_numbers_fast(page2, engine=eng2_nolv, read_level=False)
    assert not r2_nolv["fallback_required"] and len(r2_nolv["cards"]) == 3
    assert eng2_nolv.calls == [(7, [80] * 6 + [64], [True] * 6 + [False])]

    eng1_full = _MockBatchEngine(
        [("100", 0.99), ("25", 0.99), ("1", 0.99), ("85/85", 0.99), ("70/70", 0.99), ("80/80", 0.99), ("AR Lv", 0.99)]
    )
    r1_full = sfs.scan_page_info1_fast(page1, engine=eng1_full, read_level=True)
    assert not r1_full["fallback_required"] and len(r1_full["cards"]) == 3
    assert eng1_full.calls == [(7, [80] * 6 + [64], [False] * 7)]

    eng1_nolv = _MockBatchEngine([("100", 0.99), ("25", 0.99), ("1", 0.99), ("AR Lv", 0.99)])
    r1_nolv = sfs.scan_page_info1_fast(page1, engine=eng1_nolv, read_level=False)
    assert not r1_nolv["fallback_required"] and len(r1_nolv["cards"]) == 3
    assert eng1_nolv.calls == [(4, [80] * 3 + [64], [False] * 4)]

    if sfs.is_tiny_ocr_available():
        with tiny.TinyOcrEngine() as eng:
            orig_batch = eng.recognize_batch_bgr
            spy_calls = []

            def _spy(crops, width=96, digit_only=True):
                spy_calls.append((len(crops), width, digit_only))
                return orig_batch(crops, width=width, digit_only=digit_only)

            eng.recognize_batch_bgr = _spy
            res2 = sfs.scan_page_numbers_fast(page2, engine=eng)
            assert not res2["fallback_required"] and [c["ATK"] for c in res2["cards"]] == [12568, 5420, 10854]
            assert spy_calls == [(10, [80] * 9 + [64], [True] * 6 + [False] * 4)]

            spy_calls.clear()
            res1 = sfs.scan_page_info1_fast(page1, engine=eng)
            assert not res1["fallback_required"] and [c["AR_Lv"] for c in res1["cards"]] == [100, 25, 1]
            assert spy_calls == [(7, [80] * 6 + [64], [False] * 7)]
    print("[Exp-6/MegaBatchEx] Info-2 (10 crops) & Info-1 (7 crops) single heterogeneous recognize_batch_bgr call OK")


def test_multiserver_label_guard_and_info1_info2_mutual_rejection():
    """Verify CHS/TW/JP/EN label gates: info1 100/100 rejected across servers; AR+Lv accepted for AR_Lv."""
    info2_spec = [
        {"player": "P1", "Level": 85, "HP": 11240, "ATK": 12568},
        {"player": "P2", "Level": 65, "HP": 6840, "ATK": 5420},
        {"player": "P3", "Level": 80, "HP": 12136, "ATK": 10854},
    ]
    info1_spec = [
        {"player": "MaxedAR", "Level": 85, "S.A.Lv": 100, "AR_Lv": 100},
        {"player": "MidAR", "Level": 70, "S.A.Lv": 100, "AR_Lv": 25},
        {"player": "LowAR", "Level": 80, "S.A.Lv": 100, "AR_Lv": 1},
    ]
    page2 = _build_support_page(info2_spec, info_mode=2)
    page1 = _build_support_page(info1_spec, info_mode=1)

    class _LblEngine:
        def __init__(self, values, lbl_text, lbl_conf=0.95):
            self._values = values
            self._lbl = (lbl_text, lbl_conf)

        def recognize_batch_bgr(self, crops, width=96, digit_only=True):
            assert len(crops) == len(self._values) + 1
            return list(self._values) + [self._lbl]

    i2_vals = [("12568", 0.99), ("5420", 0.99), ("10854", 0.99), ("11240", 0.99), ("6840", 0.99), ("12136", 0.99),
               ("85/85", 0.99), ("65/65", 0.99), ("80/80", 0.99)]
    i1_vals = [("100", 0.99), ("25", 0.99), ("1", 0.99), ("85/85", 0.99), ("70/70", 0.99), ("80/80", 0.99)]
    i1_100_as_i2 = [("100", 0.99)] * 6 + [("85/85", 0.99), ("70/70", 0.99), ("80/80", 0.99)]

    info2_labels = ("ATK", "atk", "Atk", "攻击", "攻击力", "攻撃", "攻撃力", "攻擊", "攻擊力")
    info1_labels = ("AR Lv", "AR Lv.", "ARLv", "AR Level", "AR 等级", "AR等级", "AR 等級", "AR等級")
    non_ar_lv_labels = ("ATK", "攻击", "攻撃", "攻擊", "HP", "Level", "S.A. Lv", "AR", "")

    for lbl in info2_labels:
        res = sfs.scan_page_numbers_fast(page2, engine=_LblEngine(i2_vals, lbl))
        assert not res["fallback_required"], f"Info-2 rejected valid label {lbl!r}: {res}"
        bad = sfs.scan_page_info1_fast(page2, engine=_LblEngine(i1_vals, lbl))
        assert bad["fallback_required"] and "not_info1_label" in bad["reason"], f"Info-1 accepted {lbl!r}"

    for lbl in info1_labels:
        res = sfs.scan_page_info1_fast(page1, engine=_LblEngine(i1_vals, lbl))
        assert not res["fallback_required"] and [c["AR_Lv"] for c in res["cards"]] == [100, 25, 1], f"{lbl!r}: {res}"
        bad = sfs.scan_page_numbers_fast(page1, engine=_LblEngine(i1_100_as_i2, lbl))
        assert bad["fallback_required"] and "not_info2_label" in bad["reason"], f"Info-2 accepted {lbl!r}"

    for lbl in non_ar_lv_labels:
        bad = sfs.scan_page_info1_fast(page1, engine=_LblEngine(i1_vals, lbl))
        assert bad["fallback_required"] and "not_info1_label" in bad["reason"], f"Info-1 accepted {lbl!r}"

    if sfs.is_tiny_ocr_available():
        with tiny.TinyOcrEngine() as eng:
            # Real Tiny OCR checks on rendered multi-server canvases (with graceful CJK font skip for CI)
            i2_cases = [("arialbd.ttf", "ATK"), ("arialbd.ttf", "atk")]
            if _has_font("msyhbd.ttc"):
                i2_cases.append(("msyhbd.ttc", "攻击力"))
            if _has_font("meiryob.ttc"):
                i2_cases.append(("meiryob.ttc", "攻撃"))
            for fn, lbl in i2_cases:
                p_i2 = _build_support_page(info2_spec, info_mode=2, atk_label=lbl, label_font_name=fn)
                r2 = sfs.scan_page_numbers_fast(p_i2, engine=eng)
                assert not r2["fallback_required"], f"Real TinyOCR Info-2 failed on {fn}/{lbl!r}: {r2}"
                assert [c["ATK"] for c in r2["cards"]] == [12568, 5420, 10854]

            i1_cases = [("arialbd.ttf", "AR Lv")]
            if _has_font("msyhbd.ttc"):
                i1_cases.extend([("msyhbd.ttc", "AR 等级"), ("msyhbd.ttc", "AR 等級")])
            if _has_font("meiryob.ttc"):
                i1_cases.append(("meiryob.ttc", "AR Lv"))
            for fn, lbl in i1_cases:
                p_i1 = _build_support_page(info1_spec, info_mode=1, ar_label=lbl, label_font_name=fn)
                bad_100 = sfs.scan_page_numbers_fast(p_i1, engine=eng)
                assert bad_100["fallback_required"] and "not_info2_label" in bad_100["reason"], f"{fn}/{lbl!r}: {bad_100}"
                r1 = sfs.scan_page_info1_fast(p_i1, engine=eng)
                assert not r1["fallback_required"], f"Real TinyOCR Info-1 failed on {fn}/{lbl!r}: {r1}"
                assert [(c["Level"], c["AR_Lv"]) for c in r1["cards"]] == [(85, 100), (70, 25), (80, 1)]
    print("[Exp-5/MultiServer] 4-server label gates & info1/info2 mutual rejection OK")


def test_72_cross_font_confusable_digits_zero_error():
    """Hard gate: 24 confusable 4-5 digit numbers x 3 fonts (72 samples) via heterogeneous batch == 0/72 errors."""
    _require_tiny_ocr()
    confusable_24 = [
        "10854", "8750", "10000", "9999", "12001", "7854", "7105", "10500",
        "8892", "9627", "15841", "6210", "8123", "7023", "11111", "12480",
        "8704", "10201", "9000", "10486", "7777", "8659", "12893", "8166",
    ]
    fonts = ["arialbd.ttf", "msyhbd.ttc", "meiryob.ttc"]
    crops: list[np.ndarray] = []
    expected: list[tuple[str, str]] = []
    for fontname in fonts:
        for ix, num in enumerate(confusable_24):
            font = _load_font(fontname, 19 + ix % 6)
            img = Image.new("RGB", (106, 41), (43, 71, 101))
            ImageDraw.Draw(img).text((8, 21), num, font=font, anchor="lm", fill="#fffcec")
            bgr = np.ascontiguousarray(np.asarray(img)[:, :, ::-1])
            chk = sfs.check_crop_not_truncated(bgr)
            assert chk["ok"] and not chk["truncated"], f"False reject on {num} ({fontname})"
            crops.append(chk["tight_crop"])
            expected.append((num, fontname))

    errors: list[tuple[str, str, str, float]] = []
    with tiny.TinyOcrEngine() as eng:
        out = eng.recognize_batch_bgr(crops, width=[80] * len(crops), digit_only=[True] * len(crops))
    for (txt, conf), (num, fontname) in zip(out, expected):
        if txt != num or conf < 0.70:
            errors.append((num, fontname, txt, round(conf, 4)))
    print(f"[Exp-6/CrossFont72] errors={len(errors)}/72")
    assert len(errors) == 0, f"Cross-font confusable digit errors: {errors}"

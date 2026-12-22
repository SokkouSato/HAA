"""Zero-det support row locator, ink truncation guard, and Tiny DLL fast reader."""
from __future__ import annotations

import importlib.util, re, sys, time
from pathlib import Path
from typing import Any
import numpy as np

LIST_Y0, LIST_Y1, LBL_X0, LBL_X1, VAL_X0, VAL_X1, LABEL_RIGHT_X = 165, 715, 732, 812, 812, 887, 796
_DIGIT_RE, _LEVEL_RE = re.compile(r"^\d{3,6}$"), re.compile(r"^(\d{1,3})(?:/\d{1,3})?$")


def _load_tiny_module():
    try:
        from . import tiny_ocr_ctypes
        return tiny_ocr_ctypes
    except Exception:
        if "haa_tiny_ocr_ctypes" in sys.modules: return sys.modules["haa_tiny_ocr_ctypes"]
        p = Path(__file__).resolve().with_name("tiny_ocr_ctypes.py")
        spec = importlib.util.spec_from_file_location("haa_tiny_ocr_ctypes", p) if p.is_file() else None
        if not spec or not spec.loader: return None
        mod = importlib.util.module_from_spec(spec); sys.modules["haa_tiny_ocr_ctypes"] = mod; spec.loader.exec_module(mod)
        return mod

def is_tiny_ocr_available() -> bool:
    m = _load_tiny_module()
    if not m: return False
    fn = getattr(m, "is_available", None) or getattr(m, "is_tiny_ocr_available", None)
    if callable(fn): return bool(fn())
    return bool(m.DEFAULT_DLL.is_file() and m.DEFAULT_WEIGHTS.is_file() and m.DEFAULT_KEYS.is_file())

def _edge_ink(crop: np.ndarray):
    """Divider-aware NumPy foreground contrast profile + L4/R4/T1/B1 edge-touch check."""
    sub = crop[::4, ::6].reshape(-1, 3)
    bg = np.partition(sub, sub.shape[0] // 2, axis=0)[sub.shape[0] // 2].astype(np.int16)
    fg = np.max(np.abs(crop.astype(np.int16) - bg), axis=2)
    valid = np.flatnonzero((fg <= 32).sum(axis=1) > (fg.shape[1] // 2))
    if valid.size < 6:
        return True, True, True, True, -1, 42.0, fg.max(axis=0), fg, bg, crop, 0, 0
    ry0, ry1 = int(valid[0]), int(valid[-1]) + 1
    fg_c, crop_c = fg[ry0:ry1], crop[ry0:ry1]
    col_ink, row_ink = fg_c.max(axis=0), fg_c.max(axis=1)
    peak = int(col_ink.max()) if col_ink.size else 0; thr = max(42.0, 0.30 * peak)
    if peak < 40:
        return False, False, False, False, peak, thr, col_ink, fg_c, bg, crop_c, ry0, ry1
    return bool(col_ink[:4].max() >= thr), bool(col_ink[-4:].max() >= thr), bool(row_ink[0] >= thr), bool(row_ink[-1] >= thr), peak, thr, col_ink, fg_c, bg, crop_c, ry0, ry1

def _tighten_x(crop: np.ndarray, col_ink: np.ndarray, thr: float) -> np.ndarray:
    nz = np.flatnonzero(col_ink >= thr)
    x0, x1 = (max(0, int(nz[0]) - 5), min(crop.shape[1], int(nz[-1]) + 6)) if nz.size else (0, crop.shape[1])
    return crop[:, x0:x1] if (x1 - x0) >= 8 else crop

def _icon_or_detached(exp: np.ndarray, e_fg: np.ndarray, e_col: np.ndarray, thr: float, dx: int, orig: np.ndarray, o_fg: np.ndarray) -> bool:
    m_new = e_fg[:, :dx] >= thr
    if np.any(m_new):
        sat_new = float(np.percentile(np.ptp(exp[:, :dx][m_new].astype(np.int16), axis=1), 90))
        mid = orig.shape[1] // 3; m_ref = o_fg[:, mid:] >= thr
        sat_ref = float(np.median(np.ptp(orig[:, mid:][m_ref].astype(np.int16), axis=1))) if np.any(m_ref) else 0.0
        if sat_new >= max(65.0, sat_ref + 40.0): return True
    nz = np.flatnonzero(e_col >= thr)
    return bool(nz.size > 1 and int(np.max(np.diff(nz))) >= 8)

def check_crop_not_truncated(crop: np.ndarray, full_bgr: np.ndarray | None = None, box: tuple[int, int, int, int] | None = None, *, min_x: int = LABEL_RIGHT_X, expand_left: int = 16) -> dict[str, Any]:
    """Verify L4/R4/T1/B1 ink (divider-stripped) & left icon intrusion; expand left <=16px once else reject."""
    ret = lambda ok, exp, bx, cr, tc, r: {"ok": ok, "truncated": not ok, "expanded": exp, "box": bx, "crop": cr, "tight_crop": tc, "reason": r}
    if not isinstance(crop, np.ndarray) or crop.ndim != 3 or crop.shape[0] < 6 or crop.shape[1] < 10:
        return ret(False, False, box, crop, crop, "invalid_crop")
    lh, rh, th, bh, peak, thr, col_ink, fg_c, bg, crop_c, ry0, ry1 = _edge_ink(crop)
    if peak < 0: return ret(False, False, box, crop, crop, "all_divider")
    if not lh and peak >= 40 and full_bgr is not None and box is not None:
        x, y, w, h = (int(v) for v in box); ext_x0 = max(int(min_x), x - 4)
        if ext_x0 < x:
            ext = full_bgr[y + ry0 : y + ry1, ext_x0:x].astype(np.int16)
            lh = bool(ext.size and int(np.max(np.abs(ext - bg))) >= thr)
    if lh:
        if full_bgr is not None and box is not None:
            x, y, w, h = (int(v) for v in box); new_x = max(int(min_x), x - int(expand_left)); dx = x - new_x
            if dx > 0:
                exp_box, exp_crop = (new_x, y, w + dx, h), full_bgr[y : y + h, new_x : new_x + w + dx]
                el, er, et, eb, e_pk, e_thr, e_col, e_fg, _, exp_c, _, _ = _edge_ink(exp_crop)
                if e_pk >= 0 and not (el or er or et or eb) and not _icon_or_detached(exp_c, e_fg, e_col, e_thr, dx, crop_c, fg_c):
                    return ret(True, True, exp_box, exp_c, _tighten_x(exp_c, e_col, e_thr), "expanded_ok")
                return ret(False, True, exp_box, exp_crop, exp_crop, "edge_ink_after_expand")
        return ret(False, False, box, crop_c, crop_c, "left_edge_ink")
    return ret(False, False, box, crop_c, crop_c, "border_edge_ink") if (rh or th or bh) else ret(True, False, box, crop_c, _tighten_x(crop_c, col_ink, thr), "ok")

def locate_card_rows_fast(bgr: np.ndarray) -> list[dict[str, Any]]:
    """<0.5ms pure-NumPy zero-det row locator for 1280x720 support list pages."""
    if not isinstance(bgr, np.ndarray) or bgr.ndim != 3 or bgr.shape[:2] != (720, 1280): return []
    g = bgr[LIST_Y0:LIST_Y1, LBL_X0:VAL_X1:2, 1]; gs = g[:, ::2]; k25 = gs.shape[1] // 4
    bg_row = np.partition(gs, k25, axis=1)[:, k25 : k25 + 1].astype(np.int16)
    diff = np.abs(g.astype(np.int16) - bg_row); mid_x = (LBL_X1 - LBL_X0) // 2
    lbl_prof, val_slice = diff[:, :mid_x].max(axis=1), diff[:, mid_x:]
    is_div = (val_slice > 25).sum(axis=1) >= (val_slice.shape[1] * 3 // 4)
    val_prof = np.where(is_div, 0, val_slice.max(axis=1)); peak = int(val_prof.max())
    if peak < 45: return []
    thr = max(40.0, 0.28 * peak); idx = np.flatnonzero(val_prof >= thr)
    runs = [(int(c[0]), int(c[-1]) + 1) for c in np.split(idx, np.flatnonzero(np.diff(idx) > 3) + 1) if 8 <= (int(c[-1]) - int(c[0]) + 1) <= 26] if idx.size else []
    if not runs: return []
    clusters: list[list[tuple[int, int]]] = [[runs[0]]]
    for r in runs[1:]:
        (clusters[-1] if 0.5 * (r[0] + r[1] - clusters[-1][-1][0] - clusters[-1][-1][1]) <= 45.0 else clusters.append([]) or clusters[-1]).append(r)
    rows, n_rows, bg1d = [], len(is_div), bg_row[:, 0]
    for cl in clusters:
        if len(cl) not in (3, 4): continue
        cs = [0.5 * (a + b) for a, b in cl]
        steps, span, y0, y1 = [cs[i + 1] - cs[i] for i in range(len(cs) - 1)], cs[-1] - cs[0], cl[0][0] + LIST_Y0, cl[-1][1] + LIST_Y0
        if not (70.0 <= span <= 115.0) or min(steps) < 22.0 or max(steps) > 1.5 * min(steps) or (len(cl) == 3 and span < 80.0) or y0 <= LIST_Y0 + 3 or y1 >= LIST_Y1 - 3:
            continue
        conf, ctop, cbot = sum(1 for a, b in cl if float(lbl_prof[a:b].max()) >= thr * 0.85) / float(len(cl)), max(LIST_Y0, y0 - 12), min(LIST_Y1, y1 + 12)
        if conf < 0.5 or cbot - ctop < 100: continue
        def mk(seg: tuple[int, int]) -> tuple[int, int, int, int]:
            t, b = seg; sbg = int(bg1d[(t + b) // 2])
            while t > seg[0] - 3 and t > 0 and not is_div[t - 1] and abs(int(bg1d[t - 1]) - sbg) <= 25: t -= 1
            while b < seg[1] + 3 and b < n_rows and not is_div[b] and abs(int(bg1d[b]) - sbg) <= 25: b += 1
            sy0, sy1 = max(ctop, t + LIST_Y0), min(cbot, b + LIST_Y0)
            return (VAL_X0, sy0, VAL_X1 - VAL_X0, sy1 - sy0)
        atk_box = mk(cl[-1])
        rows.append({"band_y": (ctop, cbot), "lv_box": mk(cl[0]), "hp_box": mk(cl[2] if len(cl) == 4 else cl[1]), "atk_box": atk_box, "ar_lv_box": atk_box,
                     "click_box": [730, ctop + 22, 220, max(60, min(95, cbot - ctop - 30))], "avatar_roi": [488, ctop, 104, cbot - ctop],
                     "ar_roi": [611, ctop, 104, cbot - ctop], "complete": True, "anchor_confidence": round(conf, 3)})
        if len(rows) >= 3: break
    return rows

def _av_bucket(bgr: np.ndarray, ctop: int, cbot: int) -> int:
    """Coarse brightness bucket on inner portrait core (immune to +-1..2px scroll-bounce jitter)."""
    y0, y1 = min(cbot, ctop + 16), max(ctop + 16, cbot - 16)
    av = bgr[y0:y1:8, 504:576:8]
    return int(av.mean()) // 8 if av.size else 0

def _resolve_engine(engine: Any) -> Any:
    if engine is not None: return engine
    tm = _load_tiny_module()
    if not tm: return None
    fn = getattr(tm, "try_get_engine", None)
    if callable(fn): return fn()
    return tm.get_engine() if is_tiny_ocr_available() else None

def _run_ocr(engine: Any, crops: list[np.ndarray], *, width: int = 96, digit_only: bool = True) -> list[tuple[str, float]]:
    if not crops: return []
    if hasattr(engine, "recognize_batch_bgr"):
        return [item for i in range(0, len(crops), 6) for item in engine.recognize_batch_bgr(crops[i : i + 6], width=width, digit_only=digit_only)]
    fn = getattr(engine, "recognize_bgr", None) or getattr(engine, "recognize")
    return [fn(c, width=width, digit_only=digit_only) for c in crops]

def scan_page_numbers_fast(bgr: np.ndarray, engine: Any = None, *, read_level: bool = True, min_conf: float = 0.70) -> dict[str, Any]:
    """Row locate -> ink truncation check -> Tiny DLL batch read + info2 label guard -> structured cards."""
    t0, rows = time.perf_counter(), locate_card_rows_fast(bgr)
    t_loc = time.perf_counter(); loc_ms = round((t_loc - t0) * 1e3, 3)
    fail = lambda r, tm, tc=0: {"cards": [], "fallback_required": True, "reason": r, "truncated_count": tc, "timings_ms": tm}
    if not rows: return fail("no_card_anchors", {"locate": loc_ms, "ink": 0.0, "ocr": 0.0, "total": loc_ms})
    digit_crops, lv_crops, keys = [], [], (("atk_box", "hp_box", "lv_box") if read_level else ("atk_box", "hp_box"))
    for row in rows:
        chk_map = {}
        for k in keys:
            x, y, w, h = row[k]
            chk = check_crop_not_truncated(bgr[y : y + h, x : x + w], bgr, row[k])
            if chk["truncated"]:
                t_ink = time.perf_counter()
                return fail(f"truncated_{k}:{chk['reason']}", {"locate": loc_ms, "ink": round((t_ink - t_loc) * 1e3, 3), "ocr": 0.0, "total": round((t_ink - t0) * 1e3, 3)}, 1)
            chk_map[k] = chk
        digit_crops.extend((chk_map["atk_box"]["tight_crop"], chk_map["hp_box"]["tight_crop"]))
        if read_level: lv_crops.append(chk_map["lv_box"]["tight_crop"])
    t_ink = time.perf_counter(); ink_ms = round((t_ink - t_loc) * 1e3, 3)
    engine = _resolve_engine(engine)
    if engine is None:
        return fail("tiny_dll_unavailable", {"locate": loc_ms, "ink": ink_ms, "ocr": 0.0, "total": round((t_ink - t0) * 1e3, 3)})
    _, y_a, _, h_a = rows[0]["atk_box"]
    lbl_t, lbl_c = _run_ocr(engine, [bgr[y_a : y_a + h_a, LBL_X0 : LBL_X0 + 56]], width=48, digit_only=False)[0]
    if "atk" not in lbl_t.lower() or lbl_c < min_conf:
        t_ocr = time.perf_counter()
        return fail(f"not_info2_label:{lbl_t!r}", {"locate": loc_ms, "ink": ink_ms, "ocr": round((t_ocr - t_ink) * 1e3, 3), "total": round((t_ocr - t0) * 1e3, 3)})
    digit_out, lv_out = _run_ocr(engine, digit_crops, width=80, digit_only=True), (_run_ocr(engine, lv_crops, width=80, digit_only=False) if read_level else [])
    t_ocr = time.perf_counter(); timings = {"locate": loc_ms, "ink": ink_ms, "ocr": round((t_ocr - t_ink) * 1e3, 3), "total": round((t_ocr - t0) * 1e3, 3)}
    cards: list[dict[str, Any]] = []
    for i, row in enumerate(rows):
        atk_t, atk_c, hp_t, hp_c = *digit_out[2 * i], *digit_out[2 * i + 1]
        if not _DIGIT_RE.match(atk_t) or atk_c < min_conf or not _DIGIT_RE.match(hp_t) or hp_c < min_conf:
            return fail(f"bad_digit:{atk_t!r}/{hp_t!r}", timings)
        hp_val, atk_val = int(hp_t), int(atk_t)
        if hp_val <= 150 and atk_val <= 150:
            return fail(f"suspicious_info1_values:{hp_val}/{atk_val}", timings)
        m = _LEVEL_RE.match(lv_out[i][0].strip()) if read_level else None
        if read_level and (not m or lv_out[i][1] < min_conf):
            return fail(f"bad_level:{lv_out[i][0]!r}", timings)
        lv_val, (ctop, cbot) = (int(m.group(1)) if m else 0), row["band_y"]
        av_sig = _av_bucket(bgr, ctop, cbot)
        cards.append({"Level": lv_val, "HP": hp_val, "ATK": atk_val, "atk_conf": round(float(atk_c), 4), "hp_conf": round(float(hp_c), 4),
                      "band_y": [ctop, cbot], "box": row["click_box"], "avatar_roi": row["avatar_roi"], "ar_roi": row["ar_roi"], "fingerprint": f"F{lv_val}_{hp_t}_{atk_t}_{av_sig}"})
    return {"cards": cards, "fallback_required": False, "reason": "ok", "truncated_count": 0, "timings_ms": timings}

def scan_page_info1_fast(bgr: np.ndarray, engine: Any = None, *, read_level: bool = True, min_conf: float = 0.70) -> dict[str, Any]:
    """Hack-2: Zero-det Info-1 fast reader for row-4 AR_Lv (+ optional Level) with AR label verification."""
    t0, rows = time.perf_counter(), locate_card_rows_fast(bgr)
    t_loc = time.perf_counter(); loc_ms = round((t_loc - t0) * 1e3, 3)
    fail = lambda r, tm, tc=0: {"cards": [], "fallback_required": True, "reason": r, "truncated_count": tc, "timings_ms": tm}
    if not rows: return fail("no_card_anchors", {"locate": loc_ms, "ink": 0.0, "ocr": 0.0, "total": loc_ms})
    ar_crops, lv_crops, keys = [], [], (("ar_lv_box", "lv_box") if read_level else ("ar_lv_box",))
    for row in rows:
        chk_map = {}
        for k in keys:
            x, y, w, h = row[k]
            chk = check_crop_not_truncated(bgr[y : y + h, x : x + w], bgr, row[k])
            if chk["truncated"]:
                t_ink = time.perf_counter()
                return fail(f"truncated_{k}:{chk['reason']}", {"locate": loc_ms, "ink": round((t_ink - t_loc) * 1e3, 3), "ocr": 0.0, "total": round((t_ink - t0) * 1e3, 3)}, 1)
            chk_map[k] = chk
        ar_crops.append(chk_map["ar_lv_box"]["tight_crop"])
        if read_level: lv_crops.append(chk_map["lv_box"]["tight_crop"])
    t_ink = time.perf_counter(); ink_ms = round((t_ink - t_loc) * 1e3, 3)
    engine = _resolve_engine(engine)
    if engine is None:
        return fail("tiny_dll_unavailable", {"locate": loc_ms, "ink": ink_ms, "ocr": 0.0, "total": round((t_ink - t0) * 1e3, 3)})
    _, y_ar, _, h_ar = rows[0]["ar_lv_box"]
    lbl_crop = bgr[y_ar : y_ar + h_ar, LBL_X0:LBL_X1]
    out = _run_ocr(engine, ar_crops + lv_crops + [lbl_crop], width=80, digit_only=False)
    t_ocr = time.perf_counter(); timings = {"locate": loc_ms, "ink": ink_ms, "ocr": round((t_ocr - t_ink) * 1e3, 3), "total": round((t_ocr - t0) * 1e3, 3)}
    lbl_t, lbl_c = out[-1]
    if "ar" not in lbl_t.lower() or lbl_c < 0.50:
        return fail(f"not_info1_label:{lbl_t!r}", timings)
    n, cards = len(rows), []
    for i, row in enumerate(rows):
        ar_t, ar_c = out[i]
        am = _LEVEL_RE.match(ar_t.strip())
        ar_val = int(am.group(1)) if am else -1
        if not am or ar_c < min_conf or not (0 <= ar_val <= 150):
            return fail(f"bad_ar_lv:{ar_t!r}", timings)
        lm = _LEVEL_RE.match(out[n + i][0].strip()) if read_level else None
        if read_level and (not lm or out[n + i][1] < min_conf):
            return fail(f"bad_level:{out[n + i][0]!r}", timings)
        lv_val, (ctop, cbot) = (int(lm.group(1)) if lm else 0), row["band_y"]
        av_sig = _av_bucket(bgr, ctop, cbot)
        cards.append({"Level": lv_val, "AR_Lv": ar_val, "ar_conf": round(float(ar_c), 4),
                      "band_y": [ctop, cbot], "box": row["click_box"], "avatar_roi": row["avatar_roi"], "ar_roi": row["ar_roi"], "fingerprint": f"I1_{lv_val}_{ar_val}_{av_sig}"})
    return {"cards": cards, "fallback_required": False, "reason": "ok", "truncated_count": 0, "timings_ms": timings}

if __name__ == "__main__":
    import json; from PIL import Image
    im = Image.open(sys.argv[1]).convert("RGB")
    im = im.resize((1280, 720), Image.Resampling.BILINEAR) if im.size != (1280, 720) else im
    print(json.dumps(scan_page_numbers_fast(np.ascontiguousarray(np.asarray(im)[:, :, ::-1])), ensure_ascii=False, indent=2))

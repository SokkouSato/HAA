"""High-speed support list scroll stream tracker, deduplicator, brake & fail-closed sentinel."""
from __future__ import annotations

import importlib.util, inspect, sys, time
from pathlib import Path
from typing import Any, Callable
import numpy as np

# 1280x720 calibrated viewport & 6-strip 1D vertical projection (L=270, max_s=180 -> nfft=512).
VIEW_Y0, VIEW_Y1, Y_STEP, CENTER_Y = 170, 710, 2, 440.0
_COL_SLICE_STD = slice(120, 880, 140)  # x=120,260,400 (player), 540 (avatar), 680 (AR), 820 (stats)
_STATIC_Y_SLICE, _STATIC_X_SLICE = slice(180, 700, 16), slice(120, 880, 32)
_NCC_CACHE: dict[tuple[int, int], tuple[int, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = {}

def _load_fast_scan():
    try:
        from . import support_fast_scan
        return support_fast_scan
    except Exception:
        if "haa_support_fast_scan" in sys.modules: return sys.modules["haa_support_fast_scan"]
        p = Path(__file__).resolve().with_name("support_fast_scan.py")
        spec = importlib.util.spec_from_file_location("haa_support_fast_scan", p) if p.is_file() else None
        if not spec or not spec.loader: return None
        mod = importlib.util.module_from_spec(spec); sys.modules["haa_support_fast_scan"] = mod; spec.loader.exec_module(mod)
        return mod

def _ncc_plan(length: int, max_s: int):
    plan = _NCC_CACHE.get((length, max_s))
    if plan is not None: return plan
    nfft, shifts = 1 << (length + max_s - 1).bit_length(), np.arange(-max_s, max_s + 1, dtype=np.intp)
    plan = (nfft, shifts, np.maximum(shifts, 0), np.maximum(-shifts, 0), shifts % nfft, (length - np.abs(shifts)).astype(np.float64))
    _NCC_CACHE[(length, max_s)] = plan
    return plan

def _static_sample(bgr: np.ndarray) -> np.ndarray:
    if bgr.shape[:2] == (720, 1280): return bgr[_STATIC_Y_SLICE, _STATIC_X_SLICE, 1]
    h, w = bgr.shape[:2]
    y0, y1, x0, x1 = int(h * 0.25), int(h * 0.97), int(w * 0.10), int(w * 0.70)
    return bgr[y0 : y1 : max(1, (y1 - y0) // 32), x0 : x1 : max(1, (x1 - x0) // 24), 1]

def _has_texture(st: np.ndarray) -> bool: return st.size > 0 and (int(st.max()) - int(st.min())) >= 4
def _fast_static_diff(s_prev: np.ndarray, s_curr: np.ndarray) -> float:
    return float(np.abs(s_prev.astype(np.int16) - s_curr.astype(np.int16)).mean())

def _extract_proj_cl(bgr: np.ndarray) -> tuple[np.ndarray, int]:
    if bgr.shape[:2] == (720, 1280):
        return np.ascontiguousarray(bgr[VIEW_Y0:VIEW_Y1:Y_STEP, _COL_SLICE_STD, 1].T, dtype=np.float32), Y_STEP
    h, w = bgr.shape[:2]
    y0, y1, x0, x1 = int(h * 0.236), int(h * 0.986), int(w * 0.09), int(w * 0.70)
    step = 2 if (y1 - y0) >= 240 else 1
    return np.ascontiguousarray(bgr[y0:y1:step, x0 : x1 : max(1, (x1 - x0) // 6), 1].T, dtype=np.float32), step

def _cumsum_12(proj_cl: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    n = proj_cl.shape[1]
    s1, s2 = np.empty(n + 1, dtype=np.float64), np.empty(n + 1, dtype=np.float64)
    s1[0] = s2[0] = 0.0
    np.cumsum(proj_cl.sum(axis=0, dtype=np.float64), out=s1[1:])
    np.cumsum(np.einsum("ij,ij->j", proj_cl, proj_cl, dtype=np.float64), out=s2[1:])
    return s1, s2

def _build_sig(bgr: np.ndarray, max_dy: int = 360, *, st: np.ndarray | None = None) -> dict[str, Any]:
    proj, step = _extract_proj_cl(bgr)
    c, n = proj.shape; ms = min(max(1, n - 20), (int(max_dy) + step - 1) // step)
    s1, s2 = _cumsum_12(proj)
    return {"L": n, "C": c, "step": step, "max_s": ms, "fft": np.fft.rfft(proj, n=_ncc_plan(n, ms)[0], axis=-1), "s1": s1, "s2": s2, "st": st}

def _solve_ncc(cc_full: np.ndarray, p1: np.ndarray, p2: np.ndarray, q1: np.ndarray, q2: np.ndarray, n: int, c: int, step: int, ms: int) -> tuple[float, float]:
    _, shifts, s_pos, s_neg, idx_fft, ov = _ncc_plan(n, ms)
    n_el = ov * float(c)
    sp1, sp2, sq1, sq2 = p1[n - s_neg] - p1[s_pos], p2[n - s_neg] - p2[s_pos], q1[n - s_pos] - q1[s_neg], q2[n - s_pos] - q2[s_neg]
    vp, vq = sp2 - (sp1 * sp1) / n_el, sq2 - (sq1 * sq1) / n_el
    valid = (vp > n_el) & (vq > n_el)
    if not valid.any(): return 0.0, 0.0
    ncc = np.where(valid, (cc_full[idx_fft] - (sp1 * sq1) / n_el) / np.sqrt(np.where(valid, vp * vq, 1.0)), 0.0)
    bi = int(np.argmax(ncc)); bs, bc = float(shifts[bi]), float(ncc[bi])
    if 0 < bi < len(ncc) - 1:
        y0, y1, y2 = float(ncc[bi - 1]), float(ncc[bi]), float(ncc[bi + 1]); dn = y0 - 2.0 * y1 + y2
        if abs(dn) > 1e-9 and abs(0.5 * (y0 - y2) / dn) < 1.0: bs += 0.5 * (y0 - y2) / dn
    return bs * float(step), min(1.0, max(-1.0, bc))

def estimate_scroll_dy(prev_bgr: np.ndarray, curr_bgr: np.ndarray, *, max_dy: int = 360, static_diff_thr: float = 1.2) -> tuple[float, float]:
    """Pure-NumPy 1D vertical projection NCC (<0.3ms/frame). Positive dy means scrolling down (y_curr = y_prev - dy)."""
    if not isinstance(prev_bgr, np.ndarray) or not isinstance(curr_bgr, np.ndarray) or prev_bgr.ndim != 3 or prev_bgr.shape != curr_bgr.shape or prev_bgr.shape[0] < 100:
        return 0.0, 0.0
    sp, sc = _static_sample(prev_bgr), _static_sample(curr_bgr)
    if _fast_static_diff(sp, sc) < static_diff_thr: return (0.0, 1.0) if (_has_texture(sp) and _has_texture(sc)) else (0.0, 0.0)
    p_cl, step = _extract_proj_cl(prev_bgr); q_cl, _ = _extract_proj_cl(curr_bgr)
    c, n = p_cl.shape; ms = min(max(1, n - 20), (int(max_dy) + step - 1) // step); nfft = _ncc_plan(n, ms)[0]
    pq = np.empty((2, c, n), dtype=np.float32); pq[0], pq[1] = p_cl, q_cl
    ff = np.fft.rfft(pq, n=nfft, axis=-1)
    cc_full = np.fft.irfft((ff[0] * np.conj(ff[1])).sum(axis=0), n=nfft)
    p1, p2 = _cumsum_12(p_cl); q1, q2 = _cumsum_12(q_cl)
    return _solve_ncc(cc_full, p1, p2, q1, q2, n, c, step, ms)

def extract_avatar_fingerprint(bgr: np.ndarray, row: dict[str, Any]) -> np.ndarray:
    """Zero-mean L2-normalized 8x8x3 inner avatar feature vector for cross-frame tracking & deduplication."""
    x, y, w, h = (int(v) for v in row["avatar_roi"])
    h_img, w_img, pad_x = bgr.shape[0], bgr.shape[1], min(8, w // 6)
    patch = bgr[max(0, y + max(4, (h - 88) // 2)) : min(h_img, y + min(h - 4, (h + 88) // 2)), max(0, x + pad_x) : min(w_img, x + w - pad_x)]
    ph, pw = patch.shape[:2]
    if ph < 8 or pw < 8: return np.zeros(192, dtype=np.float32)
    bh, bw = ph // 8, pw // 8
    feat = patch[: bh * 8, : bw * 8].reshape(8, bh, 8, bw, 3).mean(axis=(1, 3), dtype=np.float32).ravel()
    feat -= feat.mean(); norm = float(np.linalg.norm(feat))
    return feat / norm if norm > 1e-6 else feat

def scan_card_row_fast(bgr: np.ndarray, row: dict[str, Any], engine: Any = None, *, read_level: bool = True, min_conf: float = 0.70) -> dict[str, Any] | None:
    """Single-row ink-guarded Tiny DLL reader reusing support_fast_scan primitives."""
    sfs = _load_fast_scan()
    if sfs is None: return None
    keys, crops = (("atk_box", "hp_box", "lv_box") if read_level else ("atk_box", "hp_box")), []
    for k in keys:
        x, y, w, h = row[k]; chk = sfs.check_crop_not_truncated(bgr[y : y + h, x : x + w], bgr, row[k])
        if chk["truncated"]: return None
        crops.append(chk["tight_crop"])
    eng = sfs._resolve_engine(engine)
    if eng is None: return None
    _, y4, _, h4 = row["atk_box"]; lbl_raw = bgr[y4 : y4 + h4, sfs.LBL_X0 : sfs.LBL_X1]
    _, _, _, _, lpk, lthr, lcol, _, _, lcc, _, _ = sfs._edge_ink(lbl_raw)
    crops.append(sfs._tighten_x(lcc, lcol, lthr) if lpk >= 40 else lbl_raw)
    out = sfs._run_ocr(eng, crops, width=[80] * (len(crops) - 1) + [64], digit_only=[True, True] + ([False] if read_level else []) + [False])
    (atk_t, atk_c), (hp_t, hp_c), (lbl_t, lbl_c) = out[0], out[1], out[-1]
    if not sfs._is_info2_label(lbl_t) or lbl_c < min(min_conf, 0.50): return None
    if not sfs._DIGIT_RE.match(atk_t) or atk_c < min_conf or not sfs._DIGIT_RE.match(hp_t) or hp_c < min_conf: return None
    hp_v, atk_v, lv_v = int(hp_t), int(atk_t), 0
    if hp_v <= 150 and atk_v <= 150: return None
    if read_level:
        m = sfs._LEVEL_RE.match(out[2][0].strip())
        if not m or out[2][1] < min_conf: return None
        lv_v = int(m.group(1))
    ctop, cbot = row["band_y"]
    return {"Level": lv_v, "HP": hp_v, "ATK": atk_v, "atk_conf": round(float(atk_c), 4), "hp_conf": round(float(hp_c), 4),
            "band_y": [ctop, cbot], "box": list(row["click_box"]), "avatar_roi": list(row["avatar_roi"]),
            "ar_roi": list(row["ar_roi"]), "fingerprint": f"F{lv_v}_{hp_t}_{atk_t}_{sfs._av_bucket(bgr, ctop, cbot)}"}

class _CardTrack:
    __slots__ = ("track_id", "yc", "y_world", "fp", "best_center_dist", "last_seen", "scanned", "attempts", "card")
    def __init__(self, track_id: int, yc: float, y_world: float, fp: np.ndarray, dist: float, fi: int) -> None:
        self.track_id, self.yc, self.y_world, self.fp, self.best_center_dist, self.last_seen = track_id, yc, y_world, fp, dist, fi
        self.scanned, self.attempts, self.card = False, 0, None

class ScrollStreamCollector:
    """Track scrolling support cards, scan each once at peak center, brake early, and fail-closed on anomalies."""
    def __init__(
        self, *, max_dy_px: float = 320.0, min_corr: float = 0.75, max_dt_ms: float = 180.0, static_dy_px: float = 2.0,
        static_diff_thr: float = 1.2, center_y: float = CENTER_Y, y_match_tol: float = 42.0, avatar_sim_thr: float = 0.70,
        reentry_sim_thr: float = 0.88, reentry_world_tol: float = 55.0, max_scan_attempts: int = 3, engine: Any = None,
    ) -> None:
        self.max_dy_px, self.min_corr, self.max_dt_ms = float(max_dy_px), float(min_corr), float(max_dt_ms)
        self.static_dy_px, self.static_diff_thr, self.center_y = float(static_dy_px), float(static_diff_thr), float(center_y)
        self.y_match_tol, self.avatar_sim_thr, self.reentry_sim_thr, self.reentry_world_tol = float(y_match_tol), float(avatar_sim_thr), float(reentry_sim_thr), float(reentry_world_tol)
        self.max_scan_attempts, self._engine, self._sfs = int(max_scan_attempts), engine, _load_fast_scan()
        self.reset()

    def reset(self) -> None:
        self._frame_idx, self._prev_sig, self._prev_ts_ms, self._scroll_y = 0, None, None, 0.0
        self._tracks, self._next_id, self._scan_calls, self._static_skipped = [], 0, 0, 0
        self.cards, self.needs_fallback, self.fallback_reason, self.fallback_reasons = [], False, None, []
        self._dy_ms, self._static_ms = [], []

    def _trigger_fallback(self, fi: int, reason: str) -> str:
        self.needs_fallback = True
        if self.fallback_reason is None: self.fallback_reason = reason
        self.fallback_reasons.append((fi, reason))
        return reason

    def _invoke_scan(self, scan_fn: Callable | None, bgr: np.ndarray, row: dict[str, Any]) -> dict[str, Any] | None:
        if scan_fn is None: return scan_card_row_fast(bgr, row, engine=self._engine)
        try: n_pos = sum(1 for p in inspect.signature(scan_fn).parameters.values() if p.kind in (p.POSITIONAL_ONLY, p.POSITIONAL_OR_KEYWORD))
        except (TypeError, ValueError): n_pos = 2
        if n_pos <= 1:
            res = scan_fn(bgr); items = res.get("cards", []) if isinstance(res, dict) else (res or [])
            yc = 0.5 * (row["band_y"][0] + row["band_y"][1])
            return next((dict(c) for c in items if c.get("band_y") and abs(0.5 * (c["band_y"][0] + c["band_y"][1]) - yc) <= 24.0), None)
        return scan_fn(bgr, row)

    def _match_track(self, yc: float, y_world: float, dy: float, fp: np.ndarray, fi: int, used: set[int]) -> _CardTrack | None:
        best_t, best_sc = None, -1e9
        for tr in self._tracks:
            if tr.track_id in used or (fi - tr.last_seen) > 3: continue
            y_err = abs(yc - (tr.yc - dy))
            if y_err <= self.y_match_tol:
                sim = float(np.dot(fp, tr.fp))
                if sim >= self.avatar_sim_thr and (sim - y_err * 0.01) > best_sc: best_sc, best_t = sim - y_err * 0.01, tr
        if best_t is not None: return best_t
        return next((tr for tr in self._tracks if tr.track_id not in used and abs(y_world - tr.y_world) <= self.reentry_world_tol and float(np.dot(fp, tr.fp)) >= self.reentry_sim_thr), None)

    def _result(self, fi: int, dy: float, corr: float, dt_ms: float, dy_ms: float, static_skipped: bool, new_cards: list[dict[str, Any]],
                tracked: int, frame_fb: str | None, brake: tuple[bool, dict[str, Any] | None, list[int] | None, tuple[int, int] | None]) -> dict[str, Any]:
        return {"frame_idx": fi, "dy_px": round(dy, 2), "corr": round(corr, 4), "dt_ms": round(dt_ms, 2), "dy_ms": round(dy_ms, 3),
                "static_skipped": static_skipped, "new_cards": new_cards, "tracked_count": tracked, "total_unique_cards": len(self.cards),
                "needs_fallback": self.needs_fallback, "fallback_reason": self.fallback_reason, "frame_fallback_reason": frame_fb,
                "should_brake": brake[0], "brake_card": brake[1], "brake_box": brake[2], "brake_center": brake[3]}

    def ingest(self, bgr: np.ndarray, ts_ms: float, *, scan_fn: Callable | None = None, brake_predicate: Callable[[dict[str, Any]], bool] | None = None) -> dict[str, Any]:
        fi, dy, corr, dt_ms, dy_ms, static_fast, frame_fb = self._frame_idx, 0.0, 1.0, 0.0, 0.0, False, None
        self._frame_idx += 1; max_dy_cap = max(360, int(self.max_dy_px) + 40)
        if self._prev_sig is not None and self._prev_ts_ms is not None:
            dt_ms, t0, st_curr = float(ts_ms) - self._prev_ts_ms, time.perf_counter(), _static_sample(bgr)
            if _fast_static_diff(self._prev_sig["st"], st_curr) < self.static_diff_thr:
                if _has_texture(self._prev_sig["st"]) and _has_texture(st_curr):
                    static_fast, dy_ms = True, (time.perf_counter() - t0) * 1e3; self._static_ms.append(dy_ms)
                else:
                    corr, dy_ms, self._prev_sig = 0.0, (time.perf_counter() - t0) * 1e3, _build_sig(bgr, max_dy=max_dy_cap, st=st_curr); self._dy_ms.append(dy_ms)
            else:
                cs = _build_sig(bgr, max_dy=max_dy_cap, st=st_curr); ms = min(self._prev_sig["max_s"], cs["max_s"])
                cc = np.fft.irfft((self._prev_sig["fft"] * np.conj(cs["fft"])).sum(axis=0), n=_ncc_plan(cs["L"], ms)[0])
                dy, corr = _solve_ncc(cc, self._prev_sig["s1"], self._prev_sig["s2"], cs["s1"], cs["s2"], cs["L"], cs["C"], cs["step"], ms)
                dy_ms, self._prev_sig = (time.perf_counter() - t0) * 1e3, cs; self._dy_ms.append(dy_ms)
            self._prev_ts_ms = float(ts_ms)
            if corr < self.min_corr:
                frame_fb = self._trigger_fallback(fi, f"low_corr:{corr:.3f}<{self.min_corr:.3f}")
                return self._result(fi, dy, corr, dt_ms, dy_ms, False, [], 0, frame_fb, (False, None, None, None))
            if dt_ms > self.max_dt_ms: frame_fb = self._trigger_fallback(fi, f"dt_exceeded:{dt_ms:.1f}ms>{self.max_dt_ms:.1f}ms")
            if abs(dy) > self.max_dy_px: frame_fb = self._trigger_fallback(fi, f"dy_exceeded:{abs(dy):.1f}px>{self.max_dy_px:.1f}px")
            self._scroll_y += dy
        else:
            self._prev_sig, self._prev_ts_ms = _build_sig(bgr, max_dy=max_dy_cap, st=_static_sample(bgr)), float(ts_ms)

        if fi > 0 and static_fast and abs(dy) < self.static_dy_px and not any((not t.scanned) and (t.attempts < self.max_scan_attempts) and (fi - t.last_seen <= 2) for t in self._tracks):
            self._static_skipped += 1
            return self._result(fi, 0.0, 1.0, dt_ms, dy_ms, True, [], 0, frame_fb, (False, None, None, None))

        rows = self._sfs.locate_card_rows_fast(bgr) if self._sfs is not None else []
        used, new_cards, brake = set(), [], (False, None, None, None)
        for row in rows:
            ctop, cbot = row["band_y"]; yc = 0.5 * (ctop + cbot)
            y_world, dist_now, fp = yc + self._scroll_y, abs(yc - self.center_y), extract_avatar_fingerprint(bgr, row)
            tr = self._match_track(yc, y_world, dy, fp, fi, used)
            if tr is None:
                tr = _CardTrack(self._next_id, yc, y_world, fp, dist_now, fi); self._next_id += 1; self._tracks.append(tr)
            else:
                tr.yc, tr.y_world, tr.last_seen = yc, y_world, fi
                if dist_now <= tr.best_center_dist + 8.0: tr.fp, tr.best_center_dist = fp, min(tr.best_center_dist, dist_now)
            used.add(tr.track_id)
            if not tr.scanned and tr.attempts < self.max_scan_attempts:
                yc_next = yc - dy
                if (fi == 0 or abs(dy) < self.static_dy_px or dist_now <= abs(yc_next - self.center_y) or dist_now <= 20.0
                        or (dy > 0.0 and yc_next < 245.0) or (dy < 0.0 and yc_next > 635.0)):
                    self._scan_calls += 1; tr.attempts += 1; card = self._invoke_scan(scan_fn, bgr, row)
                    if card is not None:
                        card = dict(card, box=list(row["click_box"]), band_y=[ctop, cbot])
                        tr.scanned, tr.card = True, card; self.cards.append(card); new_cards.append(card)
            if tr.scanned and tr.card is not None and brake_predicate is not None and brake_predicate(tr.card):
                bx = list(row["click_box"])
                brake = (True, dict(tr.card, box=bx, band_y=[ctop, cbot]), bx, (int(bx[0] + bx[2] // 2), int(bx[1] + bx[3] // 2)))
                break
        return self._result(fi, dy, corr, dt_ms, dy_ms, False, new_cards, len(rows), frame_fb, brake)

    def summary(self) -> dict[str, Any]:
        uniq, dup = len(self.cards), max(0, self._scan_calls - len(self.cards))
        arr = np.asarray(self._dy_ms, dtype=np.float64) if self._dy_ms else np.zeros(1, dtype=np.float64)
        st = np.asarray(self._static_ms, dtype=np.float64) if self._static_ms else np.zeros(1, dtype=np.float64)
        return {"frames": self._frame_idx, "static_skipped": self._static_skipped, "scan_calls": self._scan_calls,
                "unique_cards": uniq, "duplicate_scans": dup, "duplicate_rate": round(dup / max(1, self._scan_calls), 4),
                "dy_ms_p50": round(float(np.median(arr)), 3), "dy_ms_p95": round(float(np.percentile(arr, 95)), 3),
                "static_ms_p50": round(float(np.median(st)), 3), "needs_fallback": self.needs_fallback,
                "fallback_reason": self.fallback_reason, "fallback_count": len(self.fallback_reasons)}

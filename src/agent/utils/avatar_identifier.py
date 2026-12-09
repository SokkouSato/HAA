"""Fast two-stage support card avatar & AR identifier + clean Chinese log formatter.

Stage 1: Pure-NumPy 2x2 spatial BGR histogram search (< 2ms across 3,500+ icons, zero PIL/cv2 deps).
Stage 2: MaaFramework native C++ FeatureMatch verification on the top candidates (< 150ms).
"""

from __future__ import annotations

import json
from pathlib import Path
import re
from typing import Any

import numpy as np

from utils import logger, proj_path

_ELEMENT_ZH: dict[str, str] = {
    "default": "FREE",
    "god": "FREE",
    "fire": "火",
    "water": "水",
    "wood": "木",
    "light": "天",
    "dark": "冥",
    "evil": "魔",
    "hero": "英雄",
    "world": "世界",
    "all": "全",
    "zero": "零",
    "infinity": "无限",
}

_INDEX_CACHE: dict[str, Any] | None = None
_CHAR_NAMES_CACHE: dict[str, dict[str, Any]] | None = None


def compute_spatial_bgr_hist(bgr: np.ndarray, crop_margin: float = 0.14) -> np.ndarray:
    """Compute an L2-normalized 2x2 spatial grid x 4x4x4 BGR color histogram (256-D float32)."""
    if bgr is None or bgr.ndim < 3 or bgr.shape[0] < 4 or bgr.shape[1] < 4:
        return np.zeros(256, dtype=np.float32)
    h, w = bgr.shape[:2]
    my = max(0, int(round(h * crop_margin)))
    mx = max(0, int(round(w * crop_margin)))
    y0, y1 = my, max(my + 2, h - my)
    x0, x1 = mx, max(mx + 2, w - mx)
    patch = bgr[y0:y1, x0:x1]
    ph, pw = patch.shape[:2]
    hy, hx = max(1, ph // 2), max(1, pw // 2)

    quads = (
        patch[:hy, :hx],
        patch[:hy, hx:],
        patch[hy:, :hx],
        patch[hy:, hx:],
    )
    parts: list[np.ndarray] = []
    for q in quads:
        if q.size == 0:
            parts.append(np.zeros(64, dtype=np.float32))
            continue
        b = (q[:, :, 0] >> 6).astype(np.int32)
        g = (q[:, :, 1] >> 6).astype(np.int32)
        r = (q[:, :, 2] >> 6).astype(np.int32)
        bins = (b << 4) | (g << 2) | r
        parts.append(np.bincount(bins.ravel(), minlength=64).astype(np.float32))

    vec = np.concatenate(parts, axis=0)
    norm = float(np.linalg.norm(vec))
    if norm > 1e-6:
        vec /= norm
    return vec


def _find_index_file(filename: str) -> Path | None:
    candidates: list[Path] = []
    idx_dir = getattr(proj_path, "INDEX_DIR", None)
    if idx_dir is not None:
        candidates.append(Path(idx_dir) / filename)
    proj_root = getattr(proj_path, "PROJECT_ROOT", None)
    if proj_root is not None:
        root_p = Path(proj_root)
        candidates.append(root_p / "assets" / "index" / filename)
        candidates.append(root_p / "resource" / "index" / filename)
    fallback_root = Path(__file__).resolve().parents[3]
    candidates.append(fallback_root / "assets" / "index" / filename)
    for c in candidates:
        if c.is_file():
            return c
    return None


def _load_descriptor_index() -> dict[str, Any] | None:
    global _INDEX_CACHE
    if _INDEX_CACHE is not None:
        return _INDEX_CACHE

    npz_path = _find_index_file("avatar_descriptors.npz")
    if npz_path is None:
        return None
    try:
        with np.load(npz_path, allow_pickle=False) as data:
            _INDEX_CACHE = {
                "char_vecs": data["char_vecs"].astype(np.float32),
                "char_names": [str(x) for x in data["char_names"].tolist()],
                "char_ids": [int(x) for x in data["char_ids"].tolist()],
                "char_elements": [str(x).lower() for x in data["char_elements"].tolist()],
                "char_templates": [str(x) for x in data["char_templates"].tolist()],
                "ar_vecs": data["ar_vecs"].astype(np.float32),
                "ar_keys": [str(x) for x in data["ar_keys"].tolist()],
                "ar_templates": [str(x) for x in data["ar_templates"].tolist()],
            }
            return _INDEX_CACHE
    except Exception as exc:
        logger.debug(f"加载头像特征索引失败: {exc}")
        return None


def _load_character_names() -> dict[str, dict[str, Any]]:
    global _CHAR_NAMES_CACHE
    if _CHAR_NAMES_CACHE is not None:
        return _CHAR_NAMES_CACHE

    path = _find_index_file("character_names.json")
    if path is None:
        _CHAR_NAMES_CACHE = {}
        return _CHAR_NAMES_CACHE
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
        chars = raw.get("characters", {}) if isinstance(raw, dict) else {}
        _CHAR_NAMES_CACHE = {str(k).lower(): v for k, v in chars.items() if isinstance(v, dict)}
    except Exception:
        _CHAR_NAMES_CACHE = {}
    return _CHAR_NAMES_CACHE


def format_character_label(char_key: str | None, char_id: int = 0) -> str:
    """Format character key + variant id into a clean Chinese display label, e.g. '平将门 #02'."""
    key = str(char_key or "").strip().lower()
    if not key:
        return ""
    names = _load_character_names()
    info = names.get(key)
    zh = str(info.get("zh") or "").strip() if isinstance(info, dict) else ""
    display = zh or key
    try:
        vid = int(char_id or 0)
    except (TypeError, ValueError):
        vid = 0
    return f"{display} #{vid:02d}" if vid > 0 else display


def format_ar_label(ar_key: str | None, ar_data: dict[str, Any] | None = None) -> str:
    key = str(ar_key or "").strip()
    if not key:
        return ""
    if isinstance(ar_data, dict):
        info = ar_data.get(key)
        if isinstance(info, dict):
            name = str(info.get("zh_name") or info.get("jp_rawname") or "").strip()
            if name:
                return name
    return key


def format_element_label(tab_or_element: str | None) -> str:
    key = str(tab_or_element or "").strip().lower()
    return _ELEMENT_ZH.get(key, key.upper() if key else "FREE")


def _extract_multi_crop_queries(
    image: np.ndarray,
    roi: list[int],
    x_offsets: tuple[int, ...],
    box_size: int,
    crop_margin: float,
) -> list[np.ndarray]:
    """Build several tightly shifted square patch descriptors to tolerate minor icon offsets."""
    h, w = image.shape[:2]
    rx, ry, rw, rh = roi
    cy = ry + rh // 2
    half = box_size // 2
    y0 = max(0, min(h - 4, cy - half))
    y1 = max(y0 + 4, min(h, cy + half))

    queries: list[np.ndarray] = []
    for dx in x_offsets:
        x0 = max(0, min(w - 4, rx + dx))
        x1 = max(x0 + 4, min(w, x0 + box_size))
        crop = image[y0:y1, x0:x1]
        if crop.shape[0] >= 16 and crop.shape[1] >= 16:
            queries.append(compute_spatial_bgr_hist(crop, crop_margin=crop_margin))
    if not queries:
        x0 = max(0, min(w - 4, rx))
        x1 = max(x0 + 4, min(w, rx + rw))
        y0b = max(0, min(h - 4, ry))
        y1b = max(y0b + 4, min(h, ry + rh))
        crop = image[y0b:y1b, x0:x1]
        if crop.shape[0] >= 8 and crop.shape[1] >= 8:
            queries.append(compute_spatial_bgr_hist(crop, crop_margin=crop_margin))
    return queries


def _rank_candidates_by_hist(
    vecs: np.ndarray,
    queries: list[np.ndarray],
    mask: np.ndarray | None = None,
    top_k: int = 12,
) -> list[tuple[int, float]]:
    if vecs.shape[0] == 0 or not queries:
        return []
    qmat = np.stack(queries, axis=1)  # (256, Q)
    scores = (vecs @ qmat).max(axis=1)  # (N,)
    if mask is not None:
        scores = np.where(mask, scores, -2.0)
    k = min(top_k, int(scores.shape[0]))
    if k <= 0:
        return []
    top_idx = np.argpartition(scores, -k)[-k:]
    top_idx = top_idx[np.argsort(scores[top_idx])[::-1]]
    return [(int(i), float(scores[i])) for i in top_idx if float(scores[i]) > 0.0]


def _verify_with_feature_match(
    context: Any,
    image: np.ndarray,
    roi: list[int],
    candidate_templates: list[tuple[Any, str]],
    early_stop_count: int = 24,
    min_count: int = 12,
) -> tuple[Any, int] | None:
    """Verify shortlisted candidates with MaaFramework native C++ FeatureMatch on a tight single-card ROI."""
    best_meta = None
    best_count = 0
    for meta, tpl_rel in candidate_templates:
        try:
            res = context.run_recognition(
                "UtilsFeatureMatch",
                image,
                pipeline_override={
                    "UtilsFeatureMatch": {
                        "recognition": {
                            "param": {
                                "template": tpl_rel,
                                "roi": roi,
                            }
                        }
                    }
                },
            )
        except Exception:
            continue
        if not res or not getattr(res, "hit", False):
            continue
        filtered = getattr(res, "filtered_results", None) or []
        best_res = getattr(res, "best_result", None)
        counts = [int(getattr(fr, "count", 0) or 0) for fr in filtered]
        if best_res is not None:
            counts.append(int(getattr(best_res, "count", 0) or 0))
        top_count = max(counts) if counts else 0
        if top_count > best_count:
            best_count = top_count
            best_meta = meta
            if best_count >= early_stop_count:
                break

    if best_meta is not None and best_count >= min_count:
        return best_meta, best_count
    return None


def identify_support_card(
    context: Any,
    image: Any,
    band: list[int] | tuple[int, int] | None,
    element_hint: str = "",
    *,
    need_character: bool = True,
    need_ar: bool = True,
) -> dict[str, Any]:
    """Identify the character (and optionally AR card) on a single winning support card band."""
    result: dict[str, Any] = {}
    if image is None or not isinstance(getattr(image, "shape", None), tuple) or len(image.shape) < 3:
        return result
    if not band or len(band) < 2:
        return result

    index = _load_descriptor_index()
    if index is None:
        return result

    img_h, img_w = image.shape[:2]
    card_top = max(0, min(img_h - 20, int(band[0])))
    card_bottom = max(card_top + 20, min(img_h, int(band[1])))
    band_h = card_bottom - card_top

    if need_character and index["char_vecs"].shape[0] > 0:
        char_roi = [450, card_top, min(165, img_w - 450), band_h]
        queries = _extract_multi_crop_queries(
            image, char_roi, x_offsets=(8, 22, 36), box_size=min(104, band_h), crop_margin=0.14
        )
        elem = str(element_hint or "").strip().lower()
        elem_mask = None
        if elem and elem not in ("default", "god"):
            elem_mask = np.asarray([e == elem for e in index["char_elements"]], dtype=bool)
            if not np.any(elem_mask):
                elem_mask = None

        matched = None
        # Pass 1: Element-filtered shortlist when scanning a specific attribute tab
        if elem_mask is not None:
            ranked = _rank_candidates_by_hist(index["char_vecs"], queries, mask=elem_mask, top_k=12)
            cands = [
                ((index["char_names"][i], index["char_ids"][i]), index["char_templates"][i])
                for i, _ in ranked
            ]
            matched = _verify_with_feature_match(context, image, char_roi, cands)

        # Pass 2: Global shortlist (for FREE tab or cross-element fallback)
        if matched is None:
            ranked_all = _rank_candidates_by_hist(index["char_vecs"], queries, mask=None, top_k=14)
            cands_all = [
                ((index["char_names"][i], index["char_ids"][i]), index["char_templates"][i])
                for i, _ in ranked_all
            ]
            matched = _verify_with_feature_match(context, image, char_roi, cands_all)

        if matched is not None:
            (cname, cid), count = matched
            result["character_name"] = cname
            result["character_id"] = cid
            result["character_match_count"] = count

    if need_ar and index["ar_vecs"].shape[0] > 0 and img_w > 640:
        ar_roi = [595, card_top, min(145, img_w - 595), band_h]
        ar_patch = image[card_top:card_bottom, 610:min(img_w, 720)]
        # Skip empty/uniform dark AR slots quickly
        if ar_patch.size > 0 and float(ar_patch.std()) >= 18.0:
            ar_queries = _extract_multi_crop_queries(
                image, ar_roi, x_offsets=(8, 22), box_size=min(96, band_h), crop_margin=0.12
            )
            ranked_ar = _rank_candidates_by_hist(index["ar_vecs"], ar_queries, mask=None, top_k=6)
            ar_cands = [(index["ar_keys"][i], index["ar_templates"][i]) for i, _ in ranked_ar]
            matched_ar = _verify_with_feature_match(
                context, image, ar_roi, ar_cands, early_stop_count=20, min_count=12
            )
            if matched_ar is not None:
                ar_key, _ = matched_ar
                result["ar_name"] = ar_key

    return result


def verify_character_portrait(
    image: Any,
    box: list[int] | tuple[int, ...] | None,
    expected_name: str | None,
    expected_id: int | str | None = 0,
    expected_element: str | None = "",
) -> bool:
    """Verify a FeatureMatch hit's inner portrait against precomputed avatar descriptors.

    Rejects border-only SIFT false positives when an unowned character shares the same
    rarity stars / element icon / weapon badge with an owned character in the grid.
    Fails open (returns True) on synthetic test frames or when the index is unavailable.
    """
    if not isinstance(image, np.ndarray) or image.ndim < 3:
        return True
    if not isinstance(box, (list, tuple)) or len(box) < 4:
        return True
    name = str(expected_name or "").strip().lower()
    if not name:
        return True

    img_h, img_w = image.shape[:2]
    x = max(0, int(box[0]))
    y = max(0, int(box[1]))
    w = min(img_w - x, int(box[2]))
    h = min(img_h - y, int(box[3]))
    if w < 28 or h < 28:
        return True

    index = _load_descriptor_index()
    if index is None or index["char_vecs"].shape[0] == 0:
        return True

    try:
        cid = int(str(expected_id or 0).strip())
    except (TypeError, ValueError):
        cid = 0
    elem = str(expected_element or "").strip().lower()

    matching_indices = [
        i
        for i, cname in enumerate(index["char_names"])
        if cname.lower() == name
        and (
            (cid > 0 and index["char_ids"][i] == cid)
            or (cid == 0 and (not elem or index["char_elements"][i] == elem))
        )
    ]
    if not matching_indices:
        matching_indices = [i for i, cname in enumerate(index["char_names"]) if cname.lower() == name]
    if not matching_indices:
        return True

    patch = image[y : y + h, x : x + w]
    if patch.size == 0 or float(patch.std()) < 8.0:
        return True

    q = compute_spatial_bgr_hist(patch, crop_margin=0.18)
    if float(np.linalg.norm(q)) < 1e-4:
        return True

    all_scores = index["char_vecs"] @ q
    expected_best = float(np.max(all_scores[matching_indices]))
    global_best = float(np.max(all_scores))

    # If the inner portrait looks nothing like any skin of the expected character
    # while strongly matching a different character in the index, reject as border noise.
    if expected_best < 0.70 and (global_best - expected_best) > 0.12:
        return False
    return True


def format_support_selection_log(
    best: dict[str, Any],
    reason: str = "",
    ar_data: dict[str, Any] | None = None,
) -> tuple[bool, str]:
    """Format the winning support selection into a crisp, human-friendly two-line log entry.

    Returns (is_fallback, message).
    """
    is_fallback = "无完全匹配" in str(reason or "")
    char_label = format_character_label(best.get("character_name"), int(best.get("character_id") or 0))
    if not char_label:
        player = str((best.get("_identity") or {}).get("player") or "").strip()
        char_label = f"{player} 的助战" if player else "未识别角色"

    tab_zh = format_element_label(best.get("tab") or best.get("element"))
    page_num = int(best.get("_scan_page") or 0) + 1

    # Extract concise score & match counts from reason without noisy raw punctuation
    score_m = re.search(r"评分=([+-]?\d+(?:\.\d+)?)", str(reason or ""))
    match_m = re.search(r"共\s*(\d+/\d+)\s*个符合", str(reason or ""))

    header_tags = [tab_zh, f"第{page_num}页"]
    if is_fallback:
        if "最高 ATK" in reason:
            header_tags.append("按最高 ATK 兜底")
        elif "部分匹配" in reason:
            header_tags.append("按最接近条件兜底")
        elif "首个候选" in reason:
            header_tags.append("按首个候选兜底")
        else:
            header_tags.append("按排序最优兜底")

    prefix = "兜底助战" if is_fallback else "已选助战"
    line1 = f"{prefix}：{char_label}（{' / '.join(header_tags)}）"

    stat_parts: list[str] = []
    lv = int(best.get("Level") or best.get("SLevel") or 0)
    hp = int(best.get("HP") or best.get("SHP") or 0)
    atk = int(best.get("ATK") or best.get("SATK") or 0)
    ar_lv = int(best.get("AR_Lv") or 0)
    ar_label = format_ar_label(best.get("ar_name"), ar_data)

    if lv > 0:
        stat_parts.append(f"Lv.{lv}")
    if hp > 0:
        stat_parts.append(f"HP {hp}")
    if atk > 0:
        stat_parts.append(f"ATK {atk}")
    if ar_label and ar_lv > 0:
        stat_parts.append(f"AR {ar_label} Lv.{ar_lv}")
    elif ar_label:
        stat_parts.append(f"AR {ar_label}")
    elif ar_lv > 0:
        stat_parts.append(f"AR Lv.{ar_lv}")

    meta_parts: list[str] = []
    if score_m:
        meta_parts.append(f"评分 {score_m.group(1)}")
    if match_m:
        meta_parts.append(f"命中 {match_m.group(1)}")

    line2 = " / ".join(stat_parts)
    if meta_parts:
        meta_txt = f"（{' / '.join(meta_parts)}）"
        line2 = f"{line2}{meta_txt}" if line2 else meta_txt

    return is_fallback, f"{line1}\n{line2}" if line2 else line1

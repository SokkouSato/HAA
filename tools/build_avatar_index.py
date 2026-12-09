"""Precompute compact 2x2 spatial BGR color histogram descriptors for all character & AR icons.

Output: assets/index/avatar_descriptors.npz (~1.5 MB compressed)
Runtime requires ONLY numpy (no PIL / OpenCV needed in embedded Python).
"""

from __future__ import annotations

import json
from pathlib import Path
import time

import numpy as np
from PIL import Image


ROOT = Path(__file__).resolve().parents[1]
INDEX_DIR = ROOT / "assets" / "index"
IMAGE_DIR = ROOT / "assets" / "resource" / "base" / "image"


def compute_spatial_bgr_hist(bgr: np.ndarray, crop_margin: float = 0.14) -> np.ndarray:
    """Compute an L2-normalized 2x2 spatial grid x 4x4x4 BGR color histogram (256-D float32)."""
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
        hist = np.bincount(bins.ravel(), minlength=64).astype(np.float32)
        parts.append(hist)

    vec = np.concatenate(parts, axis=0)
    norm = float(np.linalg.norm(vec))
    if norm > 1e-6:
        vec /= norm
    return vec


def _load_bgr(path: Path) -> np.ndarray:
    with Image.open(path) as im:
        rgb = np.asarray(im.convert("RGB"), dtype=np.uint8)
    return rgb[:, :, ::-1]


def build_index() -> Path:
    t0 = time.monotonic()
    char_data = json.loads((INDEX_DIR / "characters.json").read_text(encoding="utf-8"))
    ar_data = json.loads((INDEX_DIR / "ar.json").read_text(encoding="utf-8"))

    char_vecs: list[np.ndarray] = []
    char_names: list[str] = []
    char_ids: list[int] = []
    char_elements: list[str] = []
    char_templates: list[str] = []

    for cname, variants in sorted(char_data.items()):
        if not isinstance(variants, dict):
            continue
        for vid_str, info in sorted(variants.items()):
            if not isinstance(info, dict):
                continue
            rel_dir = str(info.get("path") or "").strip().replace("\\", "/")
            if not rel_dir:
                continue
            folder = IMAGE_DIR / rel_dir
            if not folder.is_dir():
                continue
            elem = str(info.get("element") or "").strip().lower()
            vid_int = int(vid_str) if str(vid_str).isdigit() else 0
            for png in sorted(folder.rglob("*.png")):
                try:
                    bgr = _load_bgr(png)
                    vec = compute_spatial_bgr_hist(bgr, crop_margin=0.14)
                except Exception:
                    continue
                tpl_rel = png.relative_to(IMAGE_DIR).as_posix()
                char_vecs.append(vec)
                char_names.append(cname)
                char_ids.append(vid_int)
                char_elements.append(elem)
                char_templates.append(tpl_rel)

    ar_vecs: list[np.ndarray] = []
    ar_keys: list[str] = []
    ar_templates: list[str] = []

    for ar_key, info in sorted(ar_data.items()):
        if not isinstance(info, dict):
            continue
        raw_path = str(info.get("path") or "").strip().replace("\\", "/")
        if not raw_path:
            continue
        png = IMAGE_DIR / raw_path
        if not png.is_file():
            continue
        try:
            bgr = _load_bgr(png)
            vec = compute_spatial_bgr_hist(bgr, crop_margin=0.12)
        except Exception:
            continue
        ar_vecs.append(vec)
        ar_keys.append(ar_key)
        ar_templates.append(raw_path)

    out_path = INDEX_DIR / "avatar_descriptors.npz"
    np.savez_compressed(
        out_path,
        char_vecs=np.asarray(char_vecs, dtype=np.float16) if char_vecs else np.zeros((0, 256), dtype=np.float16),
        char_names=np.asarray(char_names, dtype=str),
        char_ids=np.asarray(char_ids, dtype=np.int16),
        char_elements=np.asarray(char_elements, dtype=str),
        char_templates=np.asarray(char_templates, dtype=str),
        ar_vecs=np.asarray(ar_vecs, dtype=np.float16) if ar_vecs else np.zeros((0, 256), dtype=np.float16),
        ar_keys=np.asarray(ar_keys, dtype=str),
        ar_templates=np.asarray(ar_templates, dtype=str),
    )
    elapsed = time.monotonic() - t0
    size_kb = out_path.stat().st_size / 1024.0
    print(
        f"Built {out_path} ({size_kb:.1f} KB) in {elapsed:.2f}s: "
        f"{len(char_vecs)} char icons, {len(ar_vecs)} AR icons."
    )
    return out_path


if __name__ == "__main__":
    build_index()

"""Precompute compact avatar & AR descriptors for fast pure-NumPy runtime matching.

v1 Output: assets/index/avatar_descriptors.npz (2x2 spatial BGR histogram, legacy)
v2 Output: assets/index/avatar_descriptors_v2.npz (Y24C8 uint8/int8 + 89-group low-star local chroma banks)
Runtime requires ONLY numpy (no PIL / OpenCV needed in embedded Python).
"""

from __future__ import annotations

import argparse
import collections
from functools import lru_cache
import io
import json
from pathlib import Path, PurePosixPath
import time
import zipfile

import numpy as np
from numpy.lib import format as np_format
from PIL import Image


ROOT = Path(__file__).resolve().parents[1]
INDEX_DIR = ROOT / "assets" / "index"
IMAGE_DIR = ROOT / "assets" / "resource" / "base" / "image"
MIN_ICON_DIM = 64
SVD_DIM = 48
AR_SVD_DIM = 32
_IMAGE_EXT_PRIORITY = {".png": 0, ".jpg": 1, ".jpeg": 2}


def _build_char_masks() -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Build fixed live-UI occlusion masks for character portraits (outer 2px border + top-left weapon + bottom-right stars)."""
    m24 = np.ones((24, 24), dtype=np.float32)
    m24[:2, :] = 0.0
    m24[-2:, :] = 0.0
    m24[:, :2] = 0.0
    m24[:, -2:] = 0.0
    m24[:9, :8] = 0.0    # top-left weapon badge
    m24[19:, 10:] = 0.0  # bottom-right rarity stars

    m8 = np.ones((8, 8), dtype=np.float32)
    m8[:3, :3] = 0.0     # top-left weapon badge
    m8[6:, 3:] = 0.0     # bottom-right rarity stars

    m16 = np.ones((16, 16), dtype=bool)
    m16[[0, -1], :] = False
    m16[:, [0, -1]] = False
    m16[:6, :6] = False   # top-left weapon badge (exact 2x of m8[:3, :3], covers m24[:9, :8])
    m16[12:, 6:] = False  # bottom-right rarity stars (exact 2x of m8[6:, 3:], covers m24[19:, 10:])

    m24_flat = np.ascontiguousarray(m24.ravel(), dtype=np.float32)
    m24_mean_w = np.ascontiguousarray(m24_flat / float(m24_flat.sum()), dtype=np.float32)
    m8_flat = np.ascontiguousarray(m8.ravel(), dtype=np.float32)
    m_c8_scaled = np.ascontiguousarray(np.concatenate((m8_flat, m8_flat)) * 3.0, dtype=np.float32)
    return m24_flat, m24_mean_w, m8_flat, m_c8_scaled, m16


_CHAR_MASK24_FLAT, _CHAR_MASK24_MEAN_W, _CHAR_MASK8_FLAT, _CHAR_MASK_C8_SCALED, _CHAR_MASK16 = _build_char_masks()
_CHAR_MASK24_ZERO = _CHAR_MASK24_FLAT == 0.0
_CHAR_MASK_C8_ZERO = _CHAR_MASK_C8_SCALED == 0.0


def _iter_icon_files(folder: Path) -> list[Path]:
    """Yield icon image files (*.png / *.jpg / *.jpeg) under folder, deterministically deduplicated by stem."""
    chosen: dict[str, tuple[int, Path]] = {}
    for p in folder.rglob("*"):
        if not p.is_file():
            continue
        prio = _IMAGE_EXT_PRIORITY.get(p.suffix.lower())
        if prio is None:
            continue
        rel_stem = p.relative_to(folder).with_suffix("").as_posix().lower()
        prev = chosen.get(rel_stem)
        if prev is None or prio < prev[0] or (prio == prev[0] and p.as_posix() < prev[1].as_posix()):
            chosen[rel_stem] = (prio, p)
    return [item[1] for _, item in sorted(chosen.items(), key=lambda kv: kv[0])]


def _resolve_image_path(img_dir: Path, raw_path: str) -> tuple[Path, str] | None:
    """Resolve an index-referenced image path, seamlessly falling back between .png and .jpg/.jpeg."""
    p = img_dir / raw_path
    if p.is_file():
        return p, p.relative_to(img_dir).as_posix()
    for alt_ext in (".jpg", ".jpeg", ".png"):
        alt = p.with_suffix(alt_ext)
        if alt.is_file():
            return alt, alt.relative_to(img_dir).as_posix()
    return None


def _decode_y24c8_table(y24_u8: np.ndarray, c8_i8: np.ndarray, *, masked: bool = False) -> np.ndarray:
    """Decode compact uint8 Y24 + int8 C8 into L2-normalized (N, 704) float32 descriptors."""
    n = int(y24_u8.shape[0])
    if n == 0:
        return np.zeros((0, 704), dtype=np.float32)
    vecs = np.empty((n, 704), dtype=np.float32)
    y_part = vecs[:, :576]
    y_part[:] = y24_u8
    if masked:
        y_part -= (y_part @ _CHAR_MASK24_MEAN_W)[:, None]
        y_part *= _CHAR_MASK24_FLAT
        vecs[:, 576:] = c8_i8
        vecs[:, 576:] *= _CHAR_MASK_C8_SCALED
    else:
        y_part -= y_part.mean(axis=1, keepdims=True)
        vecs[:, 576:] = c8_i8
        vecs[:, 576:] *= 3.0
    norms = np.sqrt(np.einsum("ij,ij->i", vecs, vecs))
    np.maximum(norms, 1e-8, out=norms)
    vecs /= norms[:, None]
    return vecs


def _quantize_svd_proj(proj_f32: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Per-row absmax int8 quantization of (N, D) float32 SVD projections."""
    if proj_f32.shape[0] == 0:
        return np.zeros(proj_f32.shape, dtype=np.int8), np.zeros((0,), dtype=np.float32)
    row_max = np.maximum(np.abs(proj_f32).max(axis=1, keepdims=True), 1e-6)
    proj_i8 = np.clip(np.rint(proj_f32 / row_max * 127.0), -127.0, 127.0).astype(np.int8)
    scale = (row_max[:, 0] / 127.0).astype(np.float32)
    return proj_i8, scale


def _to_ascii_bytes_array(strings: list[str]) -> np.ndarray:
    """Store strings as compact UTF-8/ASCII fixed-width |S array (4x smaller than UCS-4 <U)."""
    if not strings:
        return np.zeros((0,), dtype="S1")
    encoded = [s.encode("utf-8") for s in strings]
    max_len = max(1, max(len(b) for b in encoded))
    return np.asarray(encoded, dtype=f"S{max_len}")


def _savez_selective(path: Path, arrays: dict[str, np.ndarray], *, deflate_keys: set[str]) -> None:
    """Write a standard .npz archive compressing only high-ratio arrays to cut cold load time by ~40%."""
    with zipfile.ZipFile(path, "w") as zf:
        for key, arr in arrays.items():
            buf = io.BytesIO()
            np_format.write_array(buf, np.asanyarray(arr), allow_pickle=False)
            comp = zipfile.ZIP_DEFLATED if key in deflate_keys else zipfile.ZIP_STORED
            zf.writestr(f"{key}.npy", buf.getvalue(), compress_type=comp)


def _dict_encode_strings(strings: list[str], *, allow_u8: bool = False) -> tuple[np.ndarray, np.ndarray]:
    """Dictionary-encode repetitive string columns into compact (|S vocab, uint8/uint16 indices)."""
    vocab_map: dict[str, int] = {}
    vocab_list: list[str] = []
    idx_list: list[int] = []
    for s in strings:
        vid = vocab_map.get(s)
        if vid is None:
            vid = len(vocab_list)
            vocab_map[s] = vid
            vocab_list.append(s)
        idx_list.append(vid)
    if allow_u8 and len(vocab_list) <= 255:
        idx_dtype: type = np.uint8
    elif len(vocab_list) <= 65535:
        idx_dtype = np.uint16
    else:
        idx_dtype = np.int32
    return _to_ascii_bytes_array(vocab_list), np.asarray(idx_list, dtype=idx_dtype)


@lru_cache(maxsize=256)
def _bilinear_weights(src_len: int, dst_len: int) -> np.ndarray:
    """Separable antialiased triangle/bilinear filter weights matching PIL BILINEAR."""
    scale = src_len / float(dst_len)
    support = max(scale, 1.0)
    centers = (np.arange(dst_len, dtype=np.float32) + 0.5) * scale
    coords = np.arange(src_len, dtype=np.float32) + 0.5
    dist = np.abs(coords[None, :] - centers[:, None]) / support
    w = np.maximum(0.0, 1.0 - dist)
    w_sum = w.sum(axis=1, keepdims=True)
    return (w / np.maximum(w_sum, 1e-8)).astype(np.float32)


def resize_rgb_bilinear(rgb: np.ndarray, dst_h: int, dst_w: int) -> np.ndarray:
    """Pure-NumPy antialiased bilinear resize for (H, W, 3) RGB arrays -> float32."""
    h, w = rgb.shape[:2]
    wy = _bilinear_weights(h, dst_h)
    wx = _bilinear_weights(w, dst_w)
    x = np.moveaxis(rgb.astype(np.float32), -1, 0)
    out = (wy @ x) @ wx.T
    return np.moveaxis(out, 0, -1)


def extract_y24c8_raw(rgb: np.ndarray, *, masked: bool = False) -> tuple[np.ndarray, np.ndarray]:
    """Extract compact Y24 (uint8, 576) and centered Cb8/Cr8 (int8, 128) from RGB array."""
    r24 = resize_rgb_bilinear(rgb, 24, 24)
    y = 0.299000 * r24[:, :, 0] + 0.587000 * r24[:, :, 1] + 0.114000 * r24[:, :, 2]
    y_u8 = np.clip(np.rint(y), 0.0, 255.0).astype(np.uint8).ravel()

    r8 = resize_rgb_bilinear(rgb, 8, 8)
    cb = -0.168736 * r8[:, :, 0] - 0.331264 * r8[:, :, 1] + 0.500000 * r8[:, :, 2]
    cr = 0.500000 * r8[:, :, 0] - 0.418688 * r8[:, :, 1] - 0.081312 * r8[:, :, 2]
    c_i8 = np.clip(np.rint(np.concatenate((cb.ravel(), cr.ravel()))), -128.0, 127.0).astype(np.int8)
    if masked:
        y_u8[_CHAR_MASK24_ZERO] = 0
        c_i8[_CHAR_MASK_C8_ZERO] = 0
    return y_u8, c_i8


def extract_chroma16(rgb: np.ndarray) -> np.ndarray:
    """Extract 16x16 centered (Cb-128, Cr-128) float32 grid from RGB array."""
    r16 = resize_rgb_bilinear(rgb, 16, 16)
    cb = -0.168736 * r16[:, :, 0] - 0.331264 * r16[:, :, 1] + 0.500000 * r16[:, :, 2]
    cr = 0.500000 * r16[:, :, 0] - 0.418688 * r16[:, :, 1] - 0.081312 * r16[:, :, 2]
    return np.stack((cb, cr), axis=-1).astype(np.float32)


def is_excluded_evil_overlay(rel_path: str) -> bool:
    """Return True ONLY for post-numeric-id 'evil' transparent eye-diff overlay assets.

    Example excluded: character/suzuka/01/evil/icon_suzuka01_evil.png
    Example kept:     character/goblin/evil/skin1/icon_goblinevil01_skin1.png
                      character/jerseydevil/01/default/icon_jerseydevil01.png
    """
    parts = PurePosixPath(rel_path.replace("\\", "/")).parts
    if parts and parts[0].lower() == "character":
        parts = parts[1:]
    # Layout for high-star variant assets: <char_name>/<numeric_id>/<variant_dir>/<file>
    return len(parts) >= 4 and parts[1].isdigit() and parts[2].lower() == "evil"


def _select_chroma_bank(native_grids: list[np.ndarray]) -> tuple[np.ndarray, np.ndarray, int] | None:
    """Select up to 8 separated high-variance interior points avoiding live UI occlusion zones."""
    grid = np.stack(native_grids, axis=0)  # (M, 16, 16, 2)
    var = grid.var(axis=0).sum(axis=2)  # (16, 16)
    var[~_CHAR_MASK16] = 0.0
    spots: list[list[int]] = []
    for _ in range(8):
        y, x = np.unravel_index(int(var.argmax()), var.shape)
        if float(var[y, x]) <= 10.0:
            break
        spots.append([int(y), int(x)])
        var[max(0, y - 1) : y + 2, max(0, x - 1) : x + 2] = 0.0
    if not spots:
        return None
    n_pts = len(spots)
    yx_arr = np.full((8, 2), 255, dtype=np.uint8)
    for k, (sy, sx) in enumerate(spots):
        yx_arr[k, 0] = sy
        yx_arr[k, 1] = sx
    ys = np.array([s[0] for s in spots], dtype=np.intp)
    xs = np.array([s[1] for s in spots], dtype=np.intp)
    proto = np.zeros((len(native_grids), 8, 2), dtype=np.int8)
    sampled = grid[:, ys, xs, :]
    proto[:, :n_pts, :] = np.clip(np.rint(sampled), -128.0, 127.0).astype(np.int8)
    return yx_arr, proto, n_pts


def _load_rgb(path: Path) -> np.ndarray:
    with Image.open(path) as im:
        return np.asarray(im.convert("RGB"), dtype=np.uint8)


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
            for img_file in _iter_icon_files(folder):
                try:
                    bgr = _load_bgr(img_file)
                    vec = compute_spatial_bgr_hist(bgr, crop_margin=0.14)
                except Exception:
                    continue
                tpl_rel = img_file.relative_to(IMAGE_DIR).as_posix()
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
        resolved = _resolve_image_path(IMAGE_DIR, raw_path)
        if resolved is None:
            continue
        img_file, resolved_rel = resolved
        try:
            bgr = _load_bgr(img_file)
            vec = compute_spatial_bgr_hist(bgr, crop_margin=0.12)
        except Exception:
            continue
        ar_vecs.append(vec)
        ar_keys.append(ar_key)
        ar_templates.append(resolved_rel)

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


def build_index_v2(
    index_dir: Path | None = None,
    image_dir: Path | None = None,
    out_path: Path | None = None,
) -> Path:
    """Build v2 compact Y24C8 + 89-group low-star local chroma index.

    Scans characters.json + characters_lowstar.json + ar.json, preserving all switchable skins
    while excluding:
      - Tiny corrupted icons with min(w, h) < 64 (e.g. 36x25 goblin/evil/default)
      - Post-numeric-id 'evil' transparent eye-diff overlay assets (e.g. suzuka/01/evil/*)
    """
    t0 = time.monotonic()
    idx_dir = index_dir or INDEX_DIR
    img_dir = image_dir or IMAGE_DIR
    target_path = out_path or (idx_dir / "avatar_descriptors_v2.npz")

    char_data = json.loads((idx_dir / "characters.json").read_text(encoding="utf-8"))
    low_file = idx_dir / "characters_lowstar.json"
    low_data = json.loads(low_file.read_text(encoding="utf-8")) if low_file.is_file() else {}
    ar_file = idx_dir / "ar.json"
    ar_data = json.loads(ar_file.read_text(encoding="utf-8")) if ar_file.is_file() else {}

    char_y24: list[np.ndarray] = []
    char_c8: list[np.ndarray] = []
    char_names: list[str] = []
    char_ids: list[int] = []
    char_elements: list[str] = []
    char_skins: list[str] = []
    char_is_lowstar: list[bool] = []
    char_templates: list[str] = []
    char_group_keys: list[str] = []
    char_family_keys: list[str] = []

    excluded_evil: list[str] = []
    excluded_small: list[str] = []

    lowstar_native_c16: dict[int, np.ndarray] = {}
    lowstar_groups: dict[str, list[int]] = collections.defaultdict(list)

    # 1. High-star characters (all switchable skins)
    for cname, variants in sorted(char_data.items()):
        if not isinstance(variants, dict):
            continue
        for vid_str, info in sorted(variants.items()):
            if not isinstance(info, dict):
                continue
            rel_dir = str(info.get("path") or "").strip().replace("\\", "/")
            if not rel_dir:
                continue
            folder = img_dir / rel_dir
            if not folder.is_dir():
                continue
            elem = str(info.get("element") or "").strip().lower()
            vid_int = int(vid_str) if str(vid_str).isdigit() else 0
            vid_tag = f"{vid_int:02d}" if vid_int > 0 else str(vid_str)
            group_key = f"{cname}/{vid_tag}"
            family_key = group_key

            for img_file in _iter_icon_files(folder):
                tpl_rel = img_file.relative_to(img_dir).as_posix()
                if is_excluded_evil_overlay(tpl_rel):
                    excluded_evil.append(tpl_rel)
                    continue
                try:
                    rgb = _load_rgb(img_file)
                except Exception:
                    continue
                h, w = rgb.shape[:2]
                if min(w, h) < MIN_ICON_DIM:
                    excluded_small.append(tpl_rel)
                    continue
                rel_sub = img_file.relative_to(folder).parts
                skin = rel_sub[-2] if len(rel_sub) >= 2 else "default"
                y24, c8 = extract_y24c8_raw(rgb, masked=True)
                char_y24.append(y24)
                char_c8.append(c8)
                char_names.append(cname)
                char_ids.append(vid_int)
                char_elements.append(elem)
                char_skins.append(skin)
                char_is_lowstar.append(False)
                char_templates.append(tpl_rel)
                char_group_keys.append(group_key)
                char_family_keys.append(family_key)

    # 2. Low-star mobs (all elements & switchable skins)
    for cname, info in sorted(low_data.items()):
        if not isinstance(info, dict):
            continue
        for elem_key, einfo in sorted(info.items()):
            if not isinstance(einfo, dict) or "path" not in einfo:
                continue
            rel_dir = str(einfo.get("path") or "").strip().replace("\\", "/")
            if not rel_dir:
                continue
            folder = img_dir / rel_dir
            if not folder.is_dir():
                continue
            elem = str(elem_key).strip().lower()
            for img_file in _iter_icon_files(folder):
                tpl_rel = img_file.relative_to(img_dir).as_posix()
                if is_excluded_evil_overlay(tpl_rel):
                    excluded_evil.append(tpl_rel)
                    continue
                try:
                    rgb = _load_rgb(img_file)
                except Exception:
                    continue
                h, w = rgb.shape[:2]
                if min(w, h) < MIN_ICON_DIM:
                    excluded_small.append(tpl_rel)
                    continue
                rel_sub = img_file.relative_to(folder).parts
                skin = rel_sub[-2] if len(rel_sub) >= 2 else "default"
                group_key = f"{cname}/{skin}"
                family_key = cname
                y24, c8 = extract_y24c8_raw(rgb, masked=True)
                idx = len(char_y24)
                char_y24.append(y24)
                char_c8.append(c8)
                char_names.append(cname)
                char_ids.append(0)
                char_elements.append(elem)
                char_skins.append(skin)
                char_is_lowstar.append(True)
                char_templates.append(tpl_rel)
                char_group_keys.append(group_key)
                char_family_keys.append(family_key)
                lowstar_native_c16[idx] = extract_chroma16(rgb)
                lowstar_groups[group_key].append(idx)

    # Dense group & family IDs
    group_key_to_id: dict[str, int] = {}
    group_keys_list: list[str] = []
    char_group_ids: list[int] = []
    for gk in char_group_keys:
        gid = group_key_to_id.get(gk)
        if gid is None:
            gid = len(group_keys_list)
            group_key_to_id[gk] = gid
            group_keys_list.append(gk)
        char_group_ids.append(gid)

    family_key_to_id: dict[str, int] = {}
    family_keys_list: list[str] = []
    char_family_ids: list[int] = []
    for fk in char_family_keys:
        fid = family_key_to_id.get(fk)
        if fid is None:
            fid = len(family_keys_list)
            family_key_to_id[fk] = fid
            family_keys_list.append(fk)
        char_family_ids.append(fid)

    # 3. Low-star local chroma point banks (multi-element same-skin groups) & colorcheck masks
    bank_group_ids: list[int] = []
    bank_yx: list[np.ndarray] = []
    bank_n_pts: list[int] = []
    bank_member_offsets: list[int] = [0]
    bank_member_char_idx: list[int] = []
    bank_member_protos: list[np.ndarray] = []

    colorcheck_char_idx: list[int] = []
    colorcheck_mask_bits: list[np.ndarray] = []
    colorcheck_ref_energy: list[float] = []

    for gk in sorted(lowstar_groups.keys()):
        members = lowstar_groups[gk]
        grids = [lowstar_native_c16[i] for i in members]
        if len(members) > 1:
            selected = _select_chroma_bank(grids)
            if selected is not None:
                yx_arr, proto_arr, n_pts = selected
                bank_group_ids.append(group_key_to_id[gk])
                bank_yx.append(yx_arr)
                bank_n_pts.append(n_pts)
                bank_member_char_idx.extend(members)
                for m_i in range(len(members)):
                    bank_member_protos.append(proto_arr[m_i])
                bank_member_offsets.append(len(bank_member_char_idx))

            shared_low_var = np.stack(grids, axis=0).var(axis=0).sum(axis=2) < 25.0
        else:
            shared_low_var = np.ones((16, 16), dtype=bool)

        for ci, refc in zip(members, grids):
            mask = shared_low_var & _CHAR_MASK16 & ((refc ** 2).sum(axis=2) > 200.0)
            if int(mask.sum()) >= 16:
                ref_energy = float((refc[mask] ** 2).sum())
                bits = np.packbits(mask.ravel())
            else:
                ref_energy = 0.0
                bits = np.zeros(32, dtype=np.uint8)
            colorcheck_char_idx.append(ci)
            colorcheck_mask_bits.append(bits)
            colorcheck_ref_energy.append(ref_energy)

    # 4. AR cards
    ar_y24: list[np.ndarray] = []
    ar_c8: list[np.ndarray] = []
    ar_keys: list[str] = []
    ar_templates: list[str] = []

    for ar_key, info in sorted(ar_data.items()):
        if not isinstance(info, dict):
            continue
        raw_path = str(info.get("path") or "").strip().replace("\\", "/")
        if not raw_path:
            continue
        resolved = _resolve_image_path(img_dir, raw_path)
        if resolved is None:
            continue
        img_file, resolved_rel = resolved
        try:
            rgb = _load_rgb(img_file)
        except Exception:
            continue
        h, w = rgb.shape[:2]
        if min(w, h) < MIN_ICON_DIM:
            excluded_small.append(resolved_rel)
            continue
        y24, c8 = extract_y24c8_raw(rgb)
        ar_y24.append(y24)
        ar_c8.append(c8)
        ar_keys.append(ar_key)
        ar_templates.append(resolved_rel)

    char_y24_arr = np.asarray(char_y24, dtype=np.uint8) if char_y24 else np.zeros((0, 576), dtype=np.uint8)
    char_c8_arr = np.asarray(char_c8, dtype=np.int8) if char_c8 else np.zeros((0, 128), dtype=np.int8)
    ar_y24_arr = np.asarray(ar_y24, dtype=np.uint8) if ar_y24 else np.zeros((0, 576), dtype=np.uint8)
    ar_c8_arr = np.asarray(ar_c8, dtype=np.int8) if ar_c8 else np.zeros((0, 128), dtype=np.int8)

    # 5. Offline SVD coarse projection bases + quantized int8 coarse feature tables
    # Characters use UI-occlusion-masked Y24C8; AR cards keep unmasked full-frame Y24C8.
    char_vecs_f32 = _decode_y24c8_table(char_y24_arr, char_c8_arr, masked=True)
    ar_vecs_f32 = _decode_y24c8_table(ar_y24_arr, ar_c8_arr, masked=False)
    if char_vecs_f32.shape[0] > 0:
        d_svd = min(SVD_DIM, int(char_vecs_f32.shape[0]), 704)
        _, _, vt = np.linalg.svd(char_vecs_f32, full_matrices=False)
        svd_basis_f32 = np.ascontiguousarray(vt[:d_svd].T, dtype=np.float32)
    else:
        svd_basis_f32 = np.zeros((704, SVD_DIM), dtype=np.float32)
    svd_basis_f16 = svd_basis_f32.astype(np.float16)
    char_proj_i8, char_proj_scale = _quantize_svd_proj(char_vecs_f32 @ svd_basis_f32)

    if ar_vecs_f32.shape[0] > 0:
        d_ar_svd = min(AR_SVD_DIM, int(ar_vecs_f32.shape[0]), 704)
        _, _, vt_ar = np.linalg.svd(ar_vecs_f32, full_matrices=False)
        ar_svd_basis_f32 = np.ascontiguousarray(vt_ar[:d_ar_svd].T, dtype=np.float32)
    else:
        ar_svd_basis_f32 = np.zeros((704, AR_SVD_DIM), dtype=np.float32)
    ar_svd_basis_f16 = ar_svd_basis_f32.astype(np.float16)
    ar_proj_i8, ar_proj_scale = _quantize_svd_proj(ar_vecs_f32 @ ar_svd_basis_f32)

    # 6. Precomputed CSR group membership & dense identity IDs (zero Python expansion at runtime)
    num_groups = len(group_keys_list)
    group_lists: list[list[int]] = [[] for _ in range(num_groups)]
    for i_row, gid in enumerate(char_group_ids):
        group_lists[gid].append(i_row)
    group_member_offsets = [0]
    group_member_indices: list[int] = []
    for members in group_lists:
        group_member_indices.extend(members)
        group_member_offsets.append(len(group_member_indices))

    identity_to_id: dict[tuple[str, int, str], int] = {}
    char_identity_ids: list[int] = []
    for nm, cid, el in zip(char_names, char_ids, char_elements):
        ikey = (nm, cid, el)
        iid = identity_to_id.get(ikey)
        if iid is None:
            iid = len(identity_to_id)
            identity_to_id[ikey] = iid
        char_identity_ids.append(iid)

    id_dtype = np.int16 if max(len(group_keys_list), len(family_keys_list), len(identity_to_id)) < 32767 else np.int32
    char_name_vocab, char_name_idx = _dict_encode_strings(char_names)
    char_elem_vocab, char_elem_idx = _dict_encode_strings(char_elements, allow_u8=True)
    char_skin_vocab, char_skin_idx = _dict_encode_strings(char_skins, allow_u8=True)

    payload = {
        "format_version": np.asarray([4], dtype=np.int16),
        "char_y24": char_y24_arr,
        "char_c8": char_c8_arr,
        "svd_basis": svd_basis_f16,
        "ar_svd_basis": ar_svd_basis_f16,
        "char_proj": char_proj_i8,
        "char_proj_scale": char_proj_scale,
        "ar_proj": ar_proj_i8,
        "ar_proj_scale": ar_proj_scale,
        "char_name_vocab": char_name_vocab,
        "char_name_idx": char_name_idx,
        "char_ids": np.asarray(char_ids, dtype=np.int16),
        "char_elem_vocab": char_elem_vocab,
        "char_elem_idx": char_elem_idx,
        "char_skin_vocab": char_skin_vocab,
        "char_skin_idx": char_skin_idx,
        "char_is_lowstar": np.asarray(char_is_lowstar, dtype=bool),
        "char_templates": _to_ascii_bytes_array(char_templates),
        "char_group_ids": np.asarray(char_group_ids, dtype=id_dtype),
        "char_family_ids": np.asarray(char_family_ids, dtype=id_dtype),
        "char_identity_ids": np.asarray(char_identity_ids, dtype=id_dtype),
        "group_member_offsets": np.asarray(group_member_offsets, dtype=np.int32),
        "group_member_indices": np.asarray(group_member_indices, dtype=np.int32),
        "group_keys": _to_ascii_bytes_array(group_keys_list),
        "family_keys": _to_ascii_bytes_array(family_keys_list),
        "bank_group_ids": np.asarray(bank_group_ids, dtype=np.int32),
        "bank_yx": np.asarray(bank_yx, dtype=np.uint8) if bank_yx else np.zeros((0, 8, 2), dtype=np.uint8),
        "bank_n_pts": np.asarray(bank_n_pts, dtype=np.uint8),
        "bank_member_offsets": np.asarray(bank_member_offsets, dtype=np.int32),
        "bank_member_char_idx": np.asarray(bank_member_char_idx, dtype=np.int32),
        "bank_member_protos": (
            np.asarray(bank_member_protos, dtype=np.int8)
            if bank_member_protos
            else np.zeros((0, 8, 2), dtype=np.int8)
        ),
        "colorcheck_char_idx": np.asarray(colorcheck_char_idx, dtype=np.int32),
        "colorcheck_mask_bits": (
            np.asarray(colorcheck_mask_bits, dtype=np.uint8)
            if colorcheck_mask_bits
            else np.zeros((0, 32), dtype=np.uint8)
        ),
        "colorcheck_ref_energy": np.asarray(colorcheck_ref_energy, dtype=np.float32),
        "ar_y24": ar_y24_arr,
        "ar_c8": ar_c8_arr,
        "ar_keys": _to_ascii_bytes_array(ar_keys),
        "ar_templates": _to_ascii_bytes_array(ar_templates),
    }
    _savez_selective(
        target_path,
        payload,
        deflate_keys={"char_y24", "char_c8", "char_templates"},
    )

    elapsed = time.monotonic() - t0
    size_kb = target_path.stat().st_size / 1024.0
    low_cnt = sum(1 for x in char_is_lowstar if x)
    hi_cnt = len(char_is_lowstar) - low_cnt
    print(
        f"Built {target_path} ({size_kb:.1f} KB) in {elapsed:.2f}s: "
        f"{len(char_y24)} char icons ({hi_cnt} high-star + {low_cnt} low-star), "
        f"SVD-{svd_basis_f16.shape[1]} int8 coarse, "
        f"{len(bank_group_ids)} chroma banks, {len(ar_y24)} AR icons; "
        f"excluded {len(excluded_evil)} evil overlays + {len(excluded_small)} small (<{MIN_ICON_DIM}px)."
    )
    return target_path


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build HAA avatar & AR descriptor index.")
    parser.add_argument("--v1", action="store_true", help="Build legacy v1 spatial BGR histogram index.")
    parser.add_argument("--v2", action="store_true", help="Build v2 Y24C8 + low-star chroma bank index.")
    parser.add_argument("--all", action="store_true", help="Build both v1 and v2 indices.")
    args = parser.parse_args(argv)

    if args.all:
        build_index()
        build_index_v2()
    elif args.v1 and not args.v2:
        build_index()
    else:
        build_index_v2()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

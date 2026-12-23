"""Fast pure-NumPy avatar & AR identifier (v2 Y24C8 + 89-group local chroma) + clean Chinese log formatter.

v2 Fast Path (default, zero PIL/OpenCV runtime deps, ~1-2ms per card):
  - Compact uint8/int8 Y24C8 full-bank vector search (4,091 char icons incl. all switchable skins + 294 ARs)
  - Top-4 distinct group shortlist (forced inter-family rival) + 11 alignment variants (9 shifts + 2 scales)
  - 89-group low-star local chroma patch RMS disambiguation + shared high-chroma gain guard [0.70, 1.35]
  - Safe partial degradation: returns element=None, element_unknown=True, match_mode="family_only" when color
    is untrusted instead of guessing the wrong element.

Legacy Fallback (when v2 index unavailable):
  - Stage 1: Pure-NumPy 2x2 spatial BGR histogram search
  - Stage 2: MaaFramework native C++ FeatureMatch verification
"""

from __future__ import annotations

import ast
from collections.abc import Iterator, Sequence
from functools import lru_cache
import io
import json
import mmap
import os
from pathlib import Path
import re
import struct
from typing import Any
import zipfile
import zlib

import numpy as np
from numpy.lib import format as np_format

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
_V2_INDEX_CACHE: dict[str, Any] | None = None
_CHAR_NAMES_CACHE: dict[str, dict[str, Any]] | None = None

# v2 decision thresholds (calibrated on family.py / scale.py + video18.mp4 live screen)
_V2_MIN_SCORE = 0.90
_V2_MIN_MARGIN = 0.01
_V2_RELAXED_MIN_SCORE = 0.85
_V2_RELAXED_MIN_MARGIN = 0.08
_V2_CHROMA_MAX_RMS = 24.0
_V2_CHROMA_MAX_RATIO = 0.70
_V2_CHROMA_MIN_GAP = 2.0
_V2_MIN_MEAN_CHROMA_SQ = 4.0
_V2_COLOR_GAIN_MIN = 0.70
_V2_COLOR_GAIN_MAX = 1.35


def _build_char_masks() -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Fixed live-UI occlusion masks for character portraits (outer 2px border + top-left weapon + bottom-right stars)."""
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
_CHAR_MASK8_SCALED = np.ascontiguousarray(_CHAR_MASK8_FLAT * 3.0, dtype=np.float32)


@lru_cache(maxsize=256)
def _bilinear_weights(src_len: int, dst_len: int) -> np.ndarray:
    """Separable antialiased triangle/bilinear weights matching PIL BILINEAR."""
    scale = src_len / float(dst_len)
    support = max(scale, 1.0)
    centers = (np.arange(dst_len, dtype=np.float32) + 0.5) * scale
    coords = np.arange(src_len, dtype=np.float32) + 0.5
    dist = np.abs(coords[None, :] - centers[:, None]) / support
    w = np.maximum(0.0, 1.0 - dist)
    w_sum = w.sum(axis=1, keepdims=True)
    return (w / np.maximum(w_sum, 1e-8)).astype(np.float32)


def _to_rgb_f32(crop: np.ndarray, color_order: str = "bgr") -> np.ndarray:
    """Convert an HxWx3+ numpy image into contiguous float32 RGB array."""
    arr = crop[:, :, :3]
    if color_order.lower() == "bgr":
        arr = arr[:, :, ::-1]
    return np.ascontiguousarray(arr, dtype=np.float32)


def _resize_chw_bilinear(chw: np.ndarray, dst_h: int, dst_w: int) -> np.ndarray:
    """Resize (..., H, W) float32 array to (..., dst_h, dst_w) using separable bilinear weights."""
    h, w = chw.shape[-2], chw.shape[-1]
    wy = _bilinear_weights(h, dst_h)
    wx = _bilinear_weights(w, dst_w)
    return (wy @ chw) @ wx.T


def _rgb_to_ycbcr_planes(rgb: np.ndarray) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Convert (H, W, 3) float32 RGB into (Y, Cb-128, Cr-128) float32 planes."""
    r = rgb[:, :, 0]
    g = rgb[:, :, 1]
    b = rgb[:, :, 2]
    y = 0.299000 * r + 0.587000 * g + 0.114000 * b
    cb = -0.168736 * r - 0.331264 * g + 0.500000 * b
    cr = 0.500000 * r - 0.418688 * g - 0.081312 * b
    return y, cb, cr


def _extract_single_y24c8_from_planes(
    y: np.ndarray, cb: np.ndarray, cr: np.ndarray, *, masked: bool = False
) -> np.ndarray:
    """Compute a single L2-normalized 704-D Y24C8 vector from (Y, Cb-128, Cr-128) planes."""
    h, w = y.shape
    y24 = (_bilinear_weights(h, 24) @ y @ _bilinear_weights(w, 24).T).ravel()
    wy8 = _bilinear_weights(h, 8)
    wx8_t = _bilinear_weights(w, 8).T
    cb8 = (wy8 @ cb @ wx8_t).ravel()
    cr8 = (wy8 @ cr @ wx8_t).ravel()
    if masked:
        y24 = (y24 - float(y24 @ _CHAR_MASK24_MEAN_W)) * _CHAR_MASK24_FLAT
        vec = np.concatenate((y24, _CHAR_MASK8_SCALED * cb8, _CHAR_MASK8_SCALED * cr8))
    else:
        y24 = y24 - y24.mean()
        vec = np.concatenate((y24, 3.0 * cb8, 3.0 * cr8))
    norm = max(float(np.linalg.norm(vec)), 1e-8)
    return (vec / norm).astype(np.float32, copy=False)


def extract_y24c8(crop: np.ndarray, *, color_order: str = "bgr", masked: bool = False) -> np.ndarray:
    """Extract a single L2-normalized 704-D Y24C8 float32 vector (pure NumPy)."""
    rgb = _to_rgb_f32(crop, color_order=color_order)
    y, cb, cr = _rgb_to_ycbcr_planes(rgb)
    return _extract_single_y24c8_from_planes(y, cb, cr, masked=masked)


_RGB_TO_YCBCR_T = np.array(
    [
        [0.299000, -0.168736, 0.500000],
        [0.587000, -0.331264, -0.418688],
        [0.114000, 0.500000, -0.081312],
    ],
    dtype=np.float32,
)
_BGR_TO_YCBCR_T = np.ascontiguousarray(_RGB_TO_YCBCR_T[::-1])
_INV_576 = np.float32(1.0 / 576.0)


def _extract_11_variants_from_crop(
    crop: np.ndarray, *, color_order: str = "bgr", masked: bool = False
) -> np.ndarray:
    """Compute 11 alignment variants (9 shifts + 2 scales) as (11, 704) normalized float32 directly from crop.

    Indices 0..8: dx = (idx // 3 - 1) * 2, dy = (idx % 3 - 1) * 2 (idx=4 is center 0,0).
    Index 9: 2.5% inward crop.
    Index 10: 2.5% outward edge-pad.
    Avoids np.pad / np.stack overhead and intermediate RGB copies.
    """
    h, w = crop.shape[:2]
    px = max(1, int(round(w * 0.025)))
    py = max(1, int(round(h * 0.025)))
    r = max(4, px, py)

    mat = _BGR_TO_YCBCR_T if color_order.lower() == "bgr" else _RGB_TO_YCBCR_T
    ycbcr = crop[:, :, :3] @ mat  # (H, W, 3) float32

    pad = np.empty((3, h + 2 * r, w + 2 * r), dtype=np.float32)
    core = pad[:, r : r + h, r : r + w]
    core[0] = ycbcr[:, :, 0]
    core[1] = ycbcr[:, :, 1]
    core[2] = ycbcr[:, :, 2]
    pad[:, :r, r : r + w] = core[:, :1, :]
    pad[:, r + h :, r : r + w] = core[:, -1:, :]
    pad[:, :, :r] = pad[:, :, r : r + 1]
    pad[:, :, r + w :] = pad[:, :, r + w - 1 : r + w]

    wy24 = _bilinear_weights(h, 24)
    wx24_t = _bilinear_weights(w, 24).T
    wy8 = _bilinear_weights(h, 8)
    wx8_t = _bilinear_weights(w, 8).T

    y_pad = pad[0]
    c_pad = pad[1:]
    y_v0 = wy24 @ y_pad[r + 2 : r + h + 2]
    y_v1 = wy24 @ y_pad[r : r + h]
    y_v2 = wy24 @ y_pad[r - 2 : r + h - 2]
    c_v0 = wy8 @ c_pad[:, r + 2 : r + h + 2]
    c_v1 = wy8 @ c_pad[:, r : r + h]
    c_v2 = wy8 @ c_pad[:, r - 2 : r + h - 2]

    out = np.empty((11, 704), dtype=np.float32)
    for xi, dx in enumerate((-2, 0, 2)):
        x0 = r - dx
        x1 = x0 + w
        base = xi * 3
        out[base, :576] = (y_v0[:, x0:x1] @ wx24_t).ravel()
        out[base + 1, :576] = (y_v1[:, x0:x1] @ wx24_t).ravel()
        out[base + 2, :576] = (y_v2[:, x0:x1] @ wx24_t).ravel()
        out[base, 576:] = (c_v0[:, :, x0:x1] @ wx8_t).ravel()
        out[base + 1, 576:] = (c_v1[:, :, x0:x1] @ wx8_t).ravel()
        out[base + 2, 576:] = (c_v2[:, :, x0:x1] @ wx8_t).ravel()

    if h - 2 * py >= 4 and w - 2 * px >= 4:
        hi, wi = h - 2 * py, w - 2 * px
        out[9, :576] = (_bilinear_weights(hi, 24) @ core[0, py : h - py, px : w - px] @ _bilinear_weights(wi, 24).T).ravel()
        out[9, 576:] = (_bilinear_weights(hi, 8) @ core[1:, py : h - py, px : w - px] @ _bilinear_weights(wi, 8).T).ravel()
    else:
        out[9] = out[4]

    ho, wo = h + 2 * py, w + 2 * px
    out[10, :576] = (_bilinear_weights(ho, 24) @ y_pad[r - py : r + h + py, r - px : r + w + px] @ _bilinear_weights(wo, 24).T).ravel()
    out[10, 576:] = (_bilinear_weights(ho, 8) @ c_pad[:, r - py : r + h + py, r - px : r + w + px] @ _bilinear_weights(wo, 8).T).ravel()

    y_part = out[:, :576]
    if masked:
        y_part -= (y_part @ _CHAR_MASK24_MEAN_W)[:, None]
        y_part *= _CHAR_MASK24_FLAT
        out[:, 576:] *= _CHAR_MASK_C8_SCALED
    else:
        y_part -= y_part.sum(axis=1, keepdims=True) * _INV_576
        out[:, 576:] *= 3.0

    norms = np.sqrt(np.einsum("ij,ij->i", out, out))
    np.maximum(norms, 1e-8, out=norms)
    out /= norms[:, None]
    return out


def _extract_11_variants_from_rgb(rgb: np.ndarray, *, masked: bool = False) -> np.ndarray:
    """Compute 11 alignment variants from an RGB array."""
    return _extract_11_variants_from_crop(rgb, color_order="rgb", masked=masked)


def extract_y24c8_variants(crop: np.ndarray, *, color_order: str = "bgr", masked: bool = False) -> np.ndarray:
    """Public helper returning all 11 alignment Y24C8 vectors for an image crop."""
    return _extract_11_variants_from_crop(crop, color_order=color_order, masked=masked)


def _apply_alignment_rgb(rgb: np.ndarray, align_idx: int) -> np.ndarray:
    """Apply alignment variant 0..10 to an (H, W, 3) float32 RGB array."""
    h, w = rgb.shape[:2]
    if align_idx == 4:
        return rgb
    if 0 <= align_idx < 9:
        dx = (align_idx // 3 - 1) * 2
        dy = (align_idx % 3 - 1) * 2
        r = 4
        padded = np.pad(rgb, ((r, r), (r, r), (0, 0)), mode="edge")
        return padded[r - dy : r + h - dy, r - dx : r + w - dx]
    px = max(1, int(round(w * 0.025)))
    py = max(1, int(round(h * 0.025)))
    if align_idx == 9:
        if h - 2 * py >= 4 and w - 2 * px >= 4:
            return rgb[py : h - py, px : w - px]
        return rgb
    return np.pad(rgb, ((py, py), (px, px), (0, 0)), mode="edge")


def _extract_chroma16_rgb(rgb: np.ndarray) -> np.ndarray:
    """Extract 16x16 centered (Cb-128, Cr-128) float32 grid from (H, W, 3) float32 RGB."""
    chw = np.moveaxis(rgb, -1, 0)  # (3, H, W)
    r16 = _resize_chw_bilinear(chw, 16, 16)  # (3, 16, 16)
    cb = -0.168736 * r16[0] - 0.331264 * r16[1] + 0.500000 * r16[2]
    cr = 0.500000 * r16[0] - 0.418688 * r16[1] - 0.081312 * r16[2]
    return np.stack((cb, cr), axis=-1).astype(np.float32)


def _decode_y24c8_table(y24_u8: np.ndarray, c8_i8: np.ndarray, *, masked: bool = False) -> np.ndarray:
    """Decode compact uint8 Y24 + int8 C8 rows into L2-normalized (N, 704) float32 matrix."""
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
        y_part -= y_part.sum(axis=1, keepdims=True) * _INV_576
        vecs[:, 576:] = c8_i8
        vecs[:, 576:] *= 3.0
    norms = np.sqrt(np.einsum("ij,ij->i", vecs, vecs))
    np.maximum(norms, 1e-8, out=norms)
    vecs /= norms[:, None]
    return vecs


class _BytesStrView(Sequence[str]):
    """Read-only zero-expansion str sequence backed by a compact fixed-width |S NumPy array."""

    __slots__ = ("_arr",)

    def __init__(self, arr: np.ndarray) -> None:
        self._arr = arr

    @property
    def nbytes(self) -> int:
        return int(self._arr.nbytes)

    def __len__(self) -> int:
        return int(self._arr.shape[0])

    def __getitem__(self, idx: int | slice) -> Any:
        if isinstance(idx, slice):
            return [bytes(b).decode("utf-8") for b in self._arr[idx]]
        return bytes(self._arr[idx]).decode("utf-8")

    def __iter__(self) -> Iterator[str]:
        for b in self._arr:
            yield bytes(b).decode("utf-8")


class _DictStrView(Sequence[str]):
    """Read-only zero-expansion str sequence backed by a small vocab tuple + uint8/uint16 index array."""

    __slots__ = ("_vocab", "_idx")

    def __init__(self, vocab: tuple[str, ...], idx: np.ndarray) -> None:
        self._vocab = vocab
        self._idx = idx

    @property
    def nbytes(self) -> int:
        return int(self._idx.nbytes)

    def __len__(self) -> int:
        return int(self._idx.shape[0])

    def __getitem__(self, idx: int | slice) -> Any:
        if isinstance(idx, slice):
            v = self._vocab
            return [v[int(i)] for i in self._idx[idx].tolist()]
        return self._vocab[int(self._idx[idx])]

    def __iter__(self) -> Iterator[str]:
        v = self._vocab
        for i in self._idx.tolist():
            yield v[i]


def _parse_npy_from_buffer(buf: bytes | memoryview, path_name: str, entry_name: str) -> np.ndarray:
    """Zero-copy parse of a standard NPY v1/v2/v3 buffer (allow_pickle=False)."""
    if len(buf) >= 10 and bytes(buf[:6]) == b"\x93NUMPY":
        major = buf[6]
        minor = buf[7]
        if (major, minor) == (1, 0):
            hlen = int.from_bytes(buf[8:10], "little")
            hdr_start = 10
            enc = "latin1"
        elif (major, minor) in ((2, 0), (3, 0)):
            hlen = int.from_bytes(buf[8:12], "little")
            hdr_start = 12
            enc = "utf-8" if major == 3 else "latin1"
        else:
            hlen = -1
            hdr_start = 0
            enc = "latin1"
        data_off = hdr_start + hlen
        if hlen >= 0 and data_off <= len(buf):
            hdr = ast.literal_eval(bytes(buf[hdr_start:data_off]).decode(enc).strip())
            dtype = np_format.descr_to_dtype(hdr["descr"])
            if dtype.hasobject:
                raise ValueError(f"Object arrays are disallowed in {path_name}: {entry_name}")
            order = "F" if hdr["fortran_order"] else "C"
            return np.frombuffer(buf, dtype=dtype, offset=data_off).reshape(hdr["shape"], order=order)

    bio = io.BytesIO(buf)
    return np_format.read_array(bio, allow_pickle=False)


def _load_npz_via_zipfile(path: Path) -> dict[str, np.ndarray]:
    """Fallback .npz loader via stdlib zipfile + direct zlib(-15) for Zip64/exotic archives."""
    arrays: dict[str, np.ndarray] = {}
    with path.open("rb") as fp:
        with zipfile.ZipFile(fp, "r") as zf:
            for info in zf.infolist():
                name = info.filename
                if not name.endswith(".npy"):
                    continue
                raw = zf.read(name)
                arrays[name[:-4]] = _parse_npy_from_buffer(raw, path.name, name)
    return arrays


def _load_npz_zero_copy(path: Path) -> dict[str, np.ndarray]:
    """Load an .npz archive with mmap zero-copy for ZIP_STORED and zlib(-15) for ZIP_DEFLATED."""
    with path.open("rb") as fp:
        file_size = os.fstat(fp.fileno()).st_size
        if file_size == 0:
            return {}
        mm = mmap.mmap(fp.fileno(), 0, access=mmap.ACCESS_READ)

    used_mmap = False
    fallback_zipfile = False
    arrays: dict[str, np.ndarray] = {}
    buf: bytes | memoryview | None = None
    mv: memoryview | None = memoryview(mm)
    try:
        eocd = mm.rfind(b"PK\x05\x06", max(0, file_size - 65557))
        if eocd < 0 or eocd + 22 > file_size:
            raise ValueError("Missing ZIP EOCD")
        cd_count, _cd_size, cd_offset = struct.unpack_from("<HII", mv, eocd + 10)
        if cd_count == 0xFFFF or cd_offset == 0xFFFFFFFF or cd_offset >= file_size:
            raise ValueError("Zip64 or invalid central directory")

        pos = cd_offset
        for _ in range(cd_count):
            if pos + 46 > file_size or bytes(mv[pos : pos + 4]) != b"PK\x01\x02":
                raise ValueError("Invalid ZIP central directory header")
            flags, comp_method = struct.unpack_from("<HH", mv, pos + 8)
            comp_size, uncomp_size, fn_len, ex_len, cm_len = struct.unpack_from("<IIHHH", mv, pos + 20)
            lfh_off = struct.unpack_from("<I", mv, pos + 42)[0]
            name = bytes(mv[pos + 46 : pos + 46 + fn_len]).decode("utf-8")
            pos += 46 + fn_len + ex_len + cm_len
            if not name.endswith(".npy"):
                continue
            if (
                (flags & 0x01)
                or comp_method not in (0, 8)
                or comp_size == 0xFFFFFFFF
                or uncomp_size == 0xFFFFFFFF
                or lfh_off == 0xFFFFFFFF
                or lfh_off + 30 > file_size
                or bytes(mv[lfh_off : lfh_off + 4]) != b"PK\x03\x04"
            ):
                raise ValueError("Unsupported ZIP entry; using zipfile fallback")
            l_fn_len, l_ex_len = struct.unpack_from("<HH", mv, lfh_off + 26)
            data_start = lfh_off + 30 + l_fn_len + l_ex_len
            data_end = data_start + comp_size
            if data_end > file_size:
                raise ValueError("Truncated ZIP entry")

            if comp_method == 0:
                buf = mv[data_start:data_end]
                used_mmap = True
            else:
                buf = zlib.decompress(mv[data_start:data_end], -15)

            arrays[name[:-4]] = _parse_npy_from_buffer(buf, path.name, name)
            buf = None
    except ValueError:
        arrays.clear()
        used_mmap = False
        fallback_zipfile = True
    except BaseException:
        arrays.clear()
        used_mmap = False
        raise
    finally:
        if isinstance(buf, memoryview):
            buf.release()
        buf = None
        if mv is not None:
            mv.release()
            mv = None
        if not used_mmap and not mm.closed:
            mm.close()

    if fallback_zipfile:
        return _load_npz_via_zipfile(path)
    return arrays


def _decode_bytes_vocab(arr: np.ndarray, *, lower: bool = False) -> tuple[str, ...]:
    if arr.dtype.kind == "S":
        if lower:
            return tuple(bytes(b).decode("utf-8").lower() for b in arr)
        return tuple(bytes(b).decode("utf-8") for b in arr)
    if lower:
        return tuple(str(x).lower() for x in arr.tolist())
    return tuple(str(x) for x in arr.tolist())


def v2_index_array_nbytes(idx_data: dict[str, Any]) -> int:
    """Return total resident bytes across all NumPy arrays held inside a loaded v2 index dict."""
    seen: set[int] = set()
    total = 0

    def _walk(obj: Any) -> None:
        nonlocal total
        if isinstance(obj, np.ndarray):
            oid = id(obj)
            if oid not in seen:
                seen.add(oid)
                total += int(obj.nbytes)
        elif isinstance(obj, _BytesStrView):
            _walk(obj._arr)
        elif isinstance(obj, _DictStrView):
            _walk(obj._idx)
        elif isinstance(obj, dict):
            for v in obj.values():
                _walk(v)
        elif isinstance(obj, (list, tuple)):
            for v in obj:
                _walk(v)

    _walk(idx_data)
    return total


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


def load_v2_index(npz_path: Path | None = None, *, use_cache: bool = True) -> dict[str, Any] | None:
    """Load compact v2 Y24C8 + SVD coarse + 89-group local chroma index (zero full-bank float32 expansion)."""
    global _V2_INDEX_CACHE
    if use_cache and npz_path is None and _V2_INDEX_CACHE is not None:
        return _V2_INDEX_CACHE

    path = npz_path or _find_index_file("avatar_descriptors_v2.npz")
    if path is None or not path.is_file():
        return None
    try:
        data = _load_npz_zero_copy(path)
        char_y24 = data["char_y24"]
        char_c8 = data["char_c8"]
        ar_y24 = data["ar_y24"]
        ar_c8 = data["ar_c8"]
        n_char = int(char_y24.shape[0])

        # Compact SVD coarse projection tables (never expands full 11 MiB float32 matrix)
        svd_basis = np.ascontiguousarray(data["svd_basis"], dtype=np.float32)
        ar_svd_basis = (
            np.ascontiguousarray(data["ar_svd_basis"], dtype=np.float32)
            if "ar_svd_basis" in data
            else svd_basis
        )
        char_proj = data["char_proj"]
        char_proj_scale = data["char_proj_scale"]
        ar_proj = data["ar_proj"]
        ar_proj_scale = data["ar_proj_scale"]

        # Compact string views (|S bytes / dict-encoded indices, zero eager 4,091-tuple expansion)
        char_name_vocab = _decode_bytes_vocab(data["char_name_vocab"])
        char_name_idx = data["char_name_idx"]
        char_names = _DictStrView(char_name_vocab, char_name_idx)

        char_elem_vocab = _decode_bytes_vocab(data["char_elem_vocab"], lower=True)
        char_elem_idx = data["char_elem_idx"]
        char_elements = _DictStrView(char_elem_vocab, char_elem_idx)

        char_skin_vocab = _decode_bytes_vocab(data["char_skin_vocab"])
        char_skin_idx = data["char_skin_idx"]
        char_skins = _DictStrView(char_skin_vocab, char_skin_idx)

        char_ids = data["char_ids"]
        char_is_lowstar = data["char_is_lowstar"]
        char_templates = _BytesStrView(data["char_templates"])
        char_group_ids = data["char_group_ids"]
        char_family_ids = data["char_family_ids"]
        char_identity_ids = data["char_identity_ids"]

        group_member_offsets = data["group_member_offsets"]
        group_member_indices = data["group_member_indices"]
        group_keys = _BytesStrView(data["group_keys"])
        family_keys = _BytesStrView(data["family_keys"])

        # Compact per-group local chroma banks (keep protos as int8; cast to float32 only on Stage-3 hit)
        bank_by_group: dict[int, tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = {}
        b_gids = data["bank_group_ids"].tolist()
        b_yx = data["bank_yx"]
        b_npts = data["bank_n_pts"].tolist()
        b_offs = data["bank_member_offsets"].tolist()
        b_m_idx = data["bank_member_char_idx"]
        b_m_proto = data["bank_member_protos"]
        for bi, gid in enumerate(b_gids):
            n_pts = int(b_npts[bi])
            if n_pts <= 0:
                continue
            s0, s1 = int(b_offs[bi]), int(b_offs[bi + 1])
            ys = b_yx[bi, :n_pts, 0]
            xs = b_yx[bi, :n_pts, 1]
            bank_by_group[int(gid)] = (ys, xs, b_m_idx[s0:s1], b_m_proto[s0:s1, :n_pts, :])

        # Lazy per-lowstar colorcheck table (no eager unpacking of 573 masks)
        cc_char_idx = data["colorcheck_char_idx"]
        cc_mask_bits = data["colorcheck_mask_bits"]
        cc_ref_energy = data["colorcheck_ref_energy"]
        cc_char_to_pos = np.full(n_char, -1, dtype=np.int16)
        if cc_char_idx.shape[0] > 0:
            cc_char_to_pos[cc_char_idx] = np.arange(cc_char_idx.shape[0], dtype=np.int16)

        loaded = {
            "path": str(path),
            "char_y24": char_y24,
            "char_c8": char_c8,
            "svd_basis": svd_basis,
            "ar_svd_basis": ar_svd_basis,
            "char_proj": char_proj,
            "char_proj_scale": char_proj_scale,
            "ar_proj": ar_proj,
            "ar_proj_scale": ar_proj_scale,
            "char_name_vocab": char_name_vocab,
            "char_name_idx": char_name_idx,
            "char_names": char_names,
            "char_ids": char_ids,
            "char_elem_vocab": char_elem_vocab,
            "char_elem_idx": char_elem_idx,
            "char_elements": char_elements,
            "char_skins": char_skins,
            "char_is_lowstar": char_is_lowstar,
            "char_templates": char_templates,
            "char_group_ids": char_group_ids,
            "char_family_ids": char_family_ids,
            "char_identity_ids": char_identity_ids,
            "group_member_offsets": group_member_offsets,
            "group_member_indices": group_member_indices,
            "group_keys": group_keys,
            "family_keys": family_keys,
            "bank_by_group": bank_by_group,
            "colorcheck_char_to_pos": cc_char_to_pos,
            "colorcheck_mask_bits": cc_mask_bits,
            "colorcheck_ref_energy": cc_ref_energy,
            "ar_y24": ar_y24,
            "ar_c8": ar_c8,
            "ar_keys": _BytesStrView(data["ar_keys"]),
            "ar_templates": _BytesStrView(data["ar_templates"]),
        }
        if use_cache and npz_path is None:
            _V2_INDEX_CACHE = loaded
        return loaded
    except Exception as exc:
        logger.debug(f"加载 v2 头像特征索引失败: {exc}")
        return None


def _rejected_result(reason: str, score: float = 0.0, margin: float = 0.0) -> dict[str, Any]:
    return {
        "matched": False,
        "character_name": None,
        "character_id": 0,
        "element": None,
        "element_unknown": False,
        "match_mode": "rejected",
        "score": float(score),
        "margin": float(margin),
        "skin": None,
        "template": None,
        "is_lowstar": False,
        "reason": reason,
    }


def _family_only_result(
    idx_data: dict[str, Any],
    best_idx: int,
    score: float,
    margin: float,
    reason: str,
) -> dict[str, Any]:
    return {
        "matched": True,
        "character_name": idx_data["char_names"][best_idx],
        "character_id": int(idx_data["char_ids"][best_idx]),
        "element": None,
        "element_unknown": True,
        "match_mode": "family_only",
        "score": float(score),
        "margin": float(margin),
        "skin": idx_data["char_skins"][best_idx],
        "template": None,
        "is_lowstar": bool(idx_data["char_is_lowstar"][best_idx]),
        "reason": reason,
    }


def _check_lowstar_color_trust(
    rgb: np.ndarray,
    idx_data: dict[str, Any],
    candidate_idx: int,
) -> tuple[bool, str]:
    """Verify chroma presence and shared high-chroma gain ratio [0.70, 1.35] for low-star mobs."""
    q16 = _extract_chroma16_rgb(rgb)
    if float(np.mean((q16 * q16)[_CHAR_MASK16])) < _V2_MIN_MEAN_CHROMA_SQ:
        return False, "low_chroma"
    cc_pos = int(idx_data["colorcheck_char_to_pos"][candidate_idx])
    if cc_pos >= 0:
        ref_energy = float(idx_data["colorcheck_ref_energy"][cc_pos])
        if ref_energy > 0.0:
            mask_16x16 = np.unpackbits(idx_data["colorcheck_mask_bits"][cc_pos])[:256].astype(bool).reshape(16, 16)
            q_energy = float(np.sum(q16[mask_16x16] ** 2))
            gain = float(np.sqrt(q_energy / ref_energy))
            if not (_V2_COLOR_GAIN_MIN <= gain <= _V2_COLOR_GAIN_MAX):
                return False, "color_gain"
    return True, "ok"


def _coarse_svd_scores(proj_i8: np.ndarray, scale: np.ndarray, svd_basis: np.ndarray, q_vec: np.ndarray) -> np.ndarray:
    """Compute approximate cosine similarity across all rows via compact SVD int8 coarse table."""
    q_proj = q_vec @ svd_basis
    scores = proj_i8.astype(np.float32) @ q_proj
    scores *= scale
    return scores


def identify_avatar_fast(
    crop: np.ndarray,
    *,
    element_hint: str = "",
    color_order: str = "bgr",
    index: dict[str, Any] | None = None,
    excluded_mask: np.ndarray | None = None,
) -> dict[str, Any]:
    """Pure-NumPy SVD-coarse + on-demand Y24C8 + 89-group local chroma avatar identification.

    Parameters
    ----------
    crop:
        Input portrait image array (HxWx3 uint8, BGR by default).
    element_hint:
        Optional attribute hint (retained for signature parity; global search always runs
        to preserve full inter-family competition and zero-false-accept guarantees).
    color_order:
        "bgr" (default, MaaFramework / OpenCV convention) or "rgb".
    index:
        Optional preloaded v2 index dict (for testing / Leave-One-Identity-Out evaluation).
    excluded_mask:
        Optional boolean array of shape (N_char,) where True excludes templates from search.
    """
    _ = element_hint
    if not isinstance(crop, np.ndarray) or crop.ndim < 3 or crop.shape[0] < 8 or crop.shape[1] < 8:
        return _rejected_result("invalid_crop")

    idx_data = index if index is not None else load_v2_index()
    if idx_data is None or idx_data["char_y24"].shape[0] == 0:
        return _rejected_result("no_index")

    char_y24: np.ndarray = idx_data["char_y24"]
    char_c8: np.ndarray = idx_data["char_c8"]
    svd_basis: np.ndarray = idx_data["svd_basis"]
    char_proj: np.ndarray = idx_data["char_proj"]
    char_proj_scale: np.ndarray = idx_data["char_proj_scale"]
    group_ids: np.ndarray = idx_data["char_group_ids"]
    family_ids: np.ndarray = idx_data["char_family_ids"]
    identity_ids: np.ndarray = idx_data["char_identity_ids"]
    gm_offsets: np.ndarray = idx_data["group_member_offsets"]
    gm_indices: np.ndarray = idx_data["group_member_indices"]
    is_lowstar: np.ndarray = idx_data["char_is_lowstar"]

    feats = _extract_11_variants_from_crop(crop, color_order=color_order, masked=True)  # (11, 704)
    q_center = feats[4]

    # Stage 1A: Compact SVD coarse scan across full bank -> Top-64 candidates
    approx = _coarse_svd_scores(char_proj, char_proj_scale, svd_basis, q_center)
    if excluded_mask is not None:
        approx = np.where(excluded_mask, -2.0, approx)

    n_total = int(approx.shape[0])
    k_pool = min(64, n_total)
    if k_pool <= 0:
        return _rejected_result("empty_bank")

    if k_pool < n_total:
        pool_idx = np.argpartition(approx, -k_pool)[-k_pool:]
    else:
        pool_idx = np.arange(n_total, dtype=np.int32)
    pool_idx = pool_idx[approx[pool_idx] > -1.5].astype(np.int32, copy=False)
    if pool_idx.size == 0:
        return _rejected_result("empty_shortlist")

    # Guarantee inter-family presence in the coarse pool
    lead_approx_pos = int(np.argmax(approx[pool_idx]))
    lead_approx_fam = int(family_ids[int(pool_idx[lead_approx_pos])])
    if np.all(family_ids[pool_idx] == lead_approx_fam):
        rival_scores = np.where(family_ids == lead_approx_fam, -2.0, approx)
        rival_idx = int(np.argmax(rival_scores))
        if float(rival_scores[rival_idx]) > -1.5:
            pool_idx = np.append(pool_idx, np.int32(rival_idx))

    # Stage 1B: On-demand exact 704-D decode ONLY on <= 65 coarse rows -> exact Top-4 groups
    pool_vecs = _decode_y24c8_table(char_y24[pool_idx], char_c8[pool_idx], masked=True)
    exact_pool = pool_vecs @ q_center
    ranked_local = np.argsort(-exact_pool)

    selected_groups: list[int] = []
    seen_groups: set[int] = set()
    for loc in ranked_local.tolist():
        gid = int(group_ids[int(pool_idx[loc])])
        if gid not in seen_groups:
            seen_groups.add(gid)
            selected_groups.append(gid)
            if len(selected_groups) >= 4:
                break

    if len(selected_groups) < 4:
        full_ranked = np.argsort(-approx)
        for j in full_ranked.tolist():
            if float(approx[j]) <= -1.5:
                break
            gid = int(group_ids[j])
            if gid not in seen_groups:
                seen_groups.add(gid)
                selected_groups.append(gid)
                if len(selected_groups) >= 4:
                    break

    if not selected_groups:
        return _rejected_result("empty_shortlist")

    cand_list: list[int] = []
    for gid in selected_groups:
        s0, s1 = int(gm_offsets[gid]), int(gm_offsets[gid + 1])
        for m in gm_indices[s0:s1].tolist():
            if excluded_mask is None or not bool(excluded_mask[m]):
                cand_list.append(m)

    if not cand_list:
        return _rejected_result("empty_shortlist")

    # Force at least one rival from a different family to guarantee inter-family competition
    lead_family = int(family_ids[cand_list[0]])
    if all(int(family_ids[j]) == lead_family for j in cand_list):
        rival_scores = np.where(family_ids == lead_family, -2.0, approx)
        rival_idx = int(np.argmax(rival_scores))
        if float(rival_scores[rival_idx]) > -1.5:
            rival_gid = int(group_ids[rival_idx])
            if rival_gid not in seen_groups:
                seen_groups.add(rival_gid)
                s0, s1 = int(gm_offsets[rival_gid]), int(gm_offsets[rival_gid + 1])
                for m in gm_indices[s0:s1].tolist():
                    if excluded_mask is None or not bool(excluded_mask[m]):
                        cand_list.append(m)

    cand_arr = np.asarray(cand_list, dtype=np.int32)

    # Reuse already-decoded pool_vecs and on-demand decode only any remaining group members
    pool_pos = {int(g): loc for loc, g in enumerate(pool_idx.tolist())}
    missing_pos: list[int] = []
    missing_idx: list[int] = []
    cand_vecs = np.empty((cand_arr.shape[0], 704), dtype=np.float32)
    for ci, global_i in enumerate(cand_list):
        loc = pool_pos.get(global_i)
        if loc is not None:
            cand_vecs[ci] = pool_vecs[loc]
        else:
            missing_pos.append(ci)
            missing_idx.append(global_i)
    if missing_idx:
        miss_arr = np.asarray(missing_idx, dtype=np.int32)
        cand_vecs[missing_pos] = _decode_y24c8_table(char_y24[miss_arr], char_c8[miss_arr], masked=True)

    # Stage 2: Exact 11-alignment rerank on shortlisted templates (100% equivalent to full-bank decode)
    sim_11 = feats @ cand_vecs.T  # (11, K)
    peaks = sim_11.max(axis=0)
    which = sim_11.argmax(axis=0)

    best_pos = int(np.argmax(peaks))
    best_idx = int(cand_arr[best_pos])
    best_score = float(peaks[best_pos])
    best_align = int(which[best_pos])
    best_gid = int(group_ids[best_idx])
    best_fid = int(family_ids[best_idx])

    rival_family_score = -1.0
    for j, v in zip(cand_list, peaks.tolist()):
        if int(family_ids[j]) != best_fid and v > rival_family_score:
            rival_family_score = v
    family_margin = best_score - rival_family_score

    pass_strict = best_score >= _V2_MIN_SCORE and family_margin >= _V2_MIN_MARGIN
    pass_relaxed = best_score >= _V2_RELAXED_MIN_SCORE and family_margin >= _V2_RELAXED_MIN_MARGIN
    if not (pass_strict or pass_relaxed):
        reason = "coarse_margin" if best_score >= _V2_MIN_SCORE else "coarse_low"
        return _rejected_result(reason, score=best_score, margin=family_margin)

    # High-star character: family == card identity, direct match!
    if not bool(is_lowstar[best_idx]):
        return {
            "matched": True,
            "character_name": idx_data["char_names"][best_idx],
            "character_id": int(idx_data["char_ids"][best_idx]),
            "element": idx_data["char_elements"][best_idx] or None,
            "element_unknown": False,
            "match_mode": "direct",
            "score": best_score,
            "margin": family_margin,
            "skin": idx_data["char_skins"][best_idx],
            "template": idx_data["char_templates"][best_idx],
            "is_lowstar": False,
            "reason": "direct",
        }

    # Low-star mob: family is confirmed; now disambiguate element & validate color trust
    best_id_key = int(identity_ids[best_idx])
    rival_id_score = -1.0
    for j, v in zip(cand_list, peaks.tolist()):
        if int(identity_ids[j]) != best_id_key and v > rival_id_score:
            rival_id_score = v
    id_margin = best_score - rival_id_score

    tentative_idx: int | None = None
    tentative_mode = "direct"
    rgb: np.ndarray | None = None

    if id_margin >= _V2_MIN_MARGIN:
        tentative_idx = best_idx
        tentative_mode = "direct"
    else:
        # Check cross-skin conflict outside best_gid
        s0, s1 = int(gm_offsets[best_gid]), int(gm_offsets[best_gid + 1])
        best_group_id_keys = {
            int(identity_ids[m])
            for m in gm_indices[s0:s1].tolist()
            if excluded_mask is None or not bool(excluded_mask[m])
        }
        for j, v in zip(cand_list, peaks.tolist()):
            if (
                int(group_ids[j]) != best_gid
                and int(identity_ids[j]) != best_id_key
                and (best_score - v) < _V2_MIN_MARGIN
                and int(identity_ids[j]) not in best_group_id_keys
            ):
                return _family_only_result(idx_data, best_idx, best_score, family_margin, "skin_conflict")

        # Stage 3: Local chroma patch RMS disambiguation (89 low-star banks)
        bank = idx_data["bank_by_group"].get(best_gid)
        if bank is None:
            return _family_only_result(idx_data, best_idx, best_score, family_margin, "no_bank")

        y_pts_u8, x_pts_u8, member_idx, protos_i8 = bank
        if excluded_mask is not None:
            keep = ~excluded_mask[member_idx]
            member_idx = member_idx[keep]
            protos_i8 = protos_i8[keep]
        if member_idx.shape[0] < 2:
            return _family_only_result(idx_data, best_idx, best_score, family_margin, "no_bank")

        rgb = _to_rgb_f32(crop, color_order=color_order)
        aligned_rgb = _apply_alignment_rgb(rgb, best_align)
        c16 = _extract_chroma16_rgb(aligned_rgb)
        z = c16[y_pts_u8.astype(np.intp), x_pts_u8.astype(np.intp), :]  # (P, 2)
        protos_f32 = protos_i8.astype(np.float32)
        dist = np.sqrt(np.mean(np.square(protos_f32 - z[None, :, :]), axis=(1, 2)))
        order = np.argsort(dist)
        first, second = int(order[0]), int(order[1])
        d1, d2 = float(dist[first]), float(dist[second])
        if d1 > _V2_CHROMA_MAX_RMS or d1 > _V2_CHROMA_MAX_RATIO * d2 or (d2 - d1) < _V2_CHROMA_MIN_GAP:
            return _family_only_result(idx_data, best_idx, best_score, family_margin, "chroma_weak")

        tentative_idx = int(member_idx[first])
        tentative_mode = "chroma_patch"

    # Color gain & chroma presence guard (never force-guess element on tinted/desaturated/gray frames)
    if rgb is None:
        rgb = _to_rgb_f32(crop, color_order=color_order)
    ok_color, color_reason = _check_lowstar_color_trust(rgb, idx_data, tentative_idx)
    if not ok_color:
        return _family_only_result(idx_data, best_idx, best_score, family_margin, color_reason)

    return {
        "matched": True,
        "character_name": idx_data["char_names"][tentative_idx],
        "character_id": int(idx_data["char_ids"][tentative_idx]),
        "element": idx_data["char_elements"][tentative_idx] or None,
        "element_unknown": False,
        "match_mode": tentative_mode,
        "score": best_score,
        "margin": family_margin,
        "skin": idx_data["char_skins"][tentative_idx],
        "template": idx_data["char_templates"][tentative_idx],
        "is_lowstar": True,
        "reason": "direct" if tentative_mode == "direct" else "patch",
    }


def identify_ar_fast(
    crop: np.ndarray,
    *,
    color_order: str = "bgr",
    index: dict[str, Any] | None = None,
    excluded_mask: np.ndarray | None = None,
) -> dict[str, Any]:
    """Pure-NumPy SVD-coarse + on-demand Y24C8 AR card identification with 11-alignment rerank."""
    if not isinstance(crop, np.ndarray) or crop.ndim < 3 or crop.shape[0] < 8 or crop.shape[1] < 8:
        return {"matched": False, "ar_key": None, "score": 0.0, "margin": 0.0, "template": None}

    idx_data = index if index is not None else load_v2_index()
    if idx_data is None or idx_data["ar_y24"].shape[0] == 0:
        return {"matched": False, "ar_key": None, "score": 0.0, "margin": 0.0, "template": None}

    ar_y24: np.ndarray = idx_data["ar_y24"]
    ar_c8: np.ndarray = idx_data["ar_c8"]
    feats = _extract_11_variants_from_crop(crop, color_order=color_order, masked=False)
    q_center = feats[4]

    ar_svd_basis = idx_data.get("ar_svd_basis", idx_data["svd_basis"])
    approx = _coarse_svd_scores(idx_data["ar_proj"], idx_data["ar_proj_scale"], ar_svd_basis, q_center)
    if excluded_mask is not None:
        approx = np.where(excluded_mask, -2.0, approx)

    n_ar = int(approx.shape[0])
    k_pool = min(32, n_ar)
    if k_pool <= 0:
        return {"matched": False, "ar_key": None, "score": 0.0, "margin": 0.0, "template": None}

    if k_pool < n_ar:
        pool_idx = np.argpartition(approx, -k_pool)[-k_pool:]
    else:
        pool_idx = np.arange(n_ar, dtype=np.int32)
    pool_idx = pool_idx[approx[pool_idx] > -1.5].astype(np.int32, copy=False)
    if pool_idx.size == 0:
        return {"matched": False, "ar_key": None, "score": 0.0, "margin": 0.0, "template": None}

    pool_vecs = _decode_y24c8_table(ar_y24[pool_idx], ar_c8[pool_idx], masked=False)
    exact_center = pool_vecs @ q_center
    k_top = min(6, int(pool_idx.shape[0]))
    top_loc = np.argsort(-exact_center)[:k_top]
    cand_arr = pool_idx[top_loc]
    cand_vecs = pool_vecs[top_loc]

    peaks = (feats @ cand_vecs.T).max(axis=0)
    order = np.argsort(-peaks)
    best_idx = int(cand_arr[int(order[0])])
    best_score = float(peaks[int(order[0])])
    second_score = float(peaks[int(order[1])]) if len(order) > 1 else -1.0
    margin = best_score - second_score

    if best_score < _V2_MIN_SCORE or margin < _V2_MIN_MARGIN:
        return {"matched": False, "ar_key": None, "score": best_score, "margin": margin, "template": None}

    return {
        "matched": True,
        "ar_key": idx_data["ar_keys"][best_idx],
        "score": best_score,
        "margin": margin,
        "template": idx_data["ar_templates"][best_idx],
    }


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


def _extract_roi_crops(
    image: np.ndarray,
    roi: list[int],
    x_offsets: tuple[int, ...],
    box_size: int,
) -> list[np.ndarray]:
    """Extract tightly shifted square crops from a support card ROI."""
    h, w = image.shape[:2]
    rx, ry, rw, rh = roi
    cy = ry + rh // 2
    half = box_size // 2
    y0 = max(0, min(h - 4, cy - half))
    y1 = max(y0 + 4, min(h, cy + half))

    crops: list[np.ndarray] = []
    for dx in x_offsets:
        x0 = max(0, min(w - 4, rx + dx))
        x1 = max(x0 + 4, min(w, x0 + box_size))
        crop = image[y0:y1, x0:x1]
        if crop.shape[0] >= 16 and crop.shape[1] >= 16:
            crops.append(crop)
    if not crops:
        x0 = max(0, min(w - 4, rx))
        x1 = max(x0 + 4, min(w, rx + rw))
        y0b = max(0, min(h - 4, ry))
        y1b = max(y0b + 4, min(h, ry + rh))
        crop = image[y0b:y1b, x0:x1]
        if crop.shape[0] >= 8 and crop.shape[1] >= 8:
            crops.append(crop)
    return crops


def _extract_multi_crop_queries(
    image: np.ndarray,
    roi: list[int],
    x_offsets: tuple[int, ...],
    box_size: int,
    crop_margin: float,
) -> list[np.ndarray]:
    """Build several tightly shifted square patch descriptors to tolerate minor icon offsets."""
    crops = _extract_roi_crops(image, roi, x_offsets, box_size)
    return [compute_spatial_bgr_hist(c, crop_margin=crop_margin) for c in crops]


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
    if context is None:
        return None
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
    """Identify the character (and optionally AR card) on a single winning support card band.

    Prefers the pure-NumPy v2 Y24C8 + 89-group local chroma fast path (zero UtilsFeatureMatch
    calls), falling back to legacy histogram + FeatureMatch only if v2 is unavailable or misses.
    """
    result: dict[str, Any] = {}
    if image is None or not isinstance(getattr(image, "shape", None), tuple) or len(image.shape) < 3:
        return result
    if not band or len(band) < 2:
        return result

    img_h, img_w = image.shape[:2]
    card_top = max(0, min(img_h - 20, int(band[0])))
    card_bottom = max(card_top + 20, min(img_h, int(band[1])))
    band_h = card_bottom - card_top

    v2_index = load_v2_index()

    # --- Character identification ---
    if need_character:
        char_roi = [480, card_top, min(120, img_w - 480), band_h]
        v2_matched = False

        if v2_index is not None and v2_index["char_y24"].shape[0] > 0:
            crops = _extract_roi_crops(image, char_roi, x_offsets=(8, 4, 12), box_size=min(104, band_h))
            best_hit: dict[str, Any] | None = None
            for crop in crops:
                hit = identify_avatar_fast(crop, element_hint=element_hint, index=v2_index)
                if not hit["matched"]:
                    continue
                if best_hit is None:
                    best_hit = hit
                else:
                    # Prefer full match over family_only, then higher score
                    cur_rank = (0 if hit["element_unknown"] else 1, hit["score"])
                    old_rank = (0 if best_hit["element_unknown"] else 1, best_hit["score"])
                    if cur_rank > old_rank:
                        best_hit = hit
                if not hit["element_unknown"] and hit["score"] >= 0.94:
                    break

            if best_hit is not None:
                v2_matched = True
                result["character_name"] = best_hit["character_name"]
                result["character_id"] = int(best_hit["character_id"])
                result["character_score"] = best_hit["score"]
                result["character_skin"] = best_hit["skin"]
                result["match_mode"] = best_hit["match_mode"]
                result["element_unknown"] = bool(best_hit["element_unknown"])
                if best_hit["element"] is not None:
                    result["character_element"] = best_hit["element"]

        # Legacy fallback only when v2 didn't hit and context is provided
        if not v2_matched and context is not None:
            index = _load_descriptor_index()
            if index is not None and index["char_vecs"].shape[0] > 0:
                queries = _extract_multi_crop_queries(
                    image, char_roi, x_offsets=(8, 4, 12), box_size=min(104, band_h), crop_margin=0.14
                )
                elem = str(element_hint or "").strip().lower()
                elem_mask = None
                if elem and elem not in ("default", "god"):
                    elem_mask = np.asarray([e == elem for e in index["char_elements"]], dtype=bool)
                    if not np.any(elem_mask):
                        elem_mask = None

                matched = None
                if elem_mask is not None:
                    ranked = _rank_candidates_by_hist(index["char_vecs"], queries, mask=elem_mask, top_k=12)
                    cands = [
                        ((index["char_names"][i], index["char_ids"][i]), index["char_templates"][i])
                        for i, _ in ranked
                    ]
                    matched = _verify_with_feature_match(context, image, char_roi, cands)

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

    # --- AR identification ---
    if need_ar and img_w > 640:
        ar_roi = [603, card_top, min(120, img_w - 603), band_h]
        ar_patch = image[card_top:card_bottom, 611:min(img_w, 715)]
        # Skip empty/uniform dark AR slots quickly
        if ar_patch.size > 0 and float(ar_patch.std()) >= 18.0:
            v2_ar_matched = False
            if v2_index is not None and v2_index["ar_y24"].shape[0] > 0:
                ar_crops = _extract_roi_crops(image, ar_roi, x_offsets=(8, 4), box_size=min(104, band_h))
                best_ar: dict[str, Any] | None = None
                for crop in ar_crops:
                    ar_hit = identify_ar_fast(crop, index=v2_index)
                    if ar_hit["matched"] and (best_ar is None or ar_hit["score"] > best_ar["score"]):
                        best_ar = ar_hit
                        if ar_hit["score"] >= 0.94:
                            break
                if best_ar is not None:
                    v2_ar_matched = True
                    result["ar_name"] = best_ar["ar_key"]
                    result["ar_score"] = best_ar["score"]

            if not v2_ar_matched and context is not None:
                index = _load_descriptor_index()
                if index is not None and index["ar_vecs"].shape[0] > 0:
                    ar_queries = _extract_multi_crop_queries(
                        image, ar_roi, x_offsets=(8, 4), box_size=min(104, band_h), crop_margin=0.12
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

    patch = image[y : y + h, x : x + w]
    if patch.size == 0 or float(patch.std()) < 8.0:
        return True

    try:
        cid = int(str(expected_id or 0).strip())
    except (TypeError, ValueError):
        cid = 0
    elem = str(expected_element or "").strip().lower()

    # Prefer v2 Y24C8 verification when available (on-demand decode, zero full-bank float32)
    v2_index = load_v2_index()
    if v2_index is not None and v2_index["char_y24"].shape[0] > 0:
        char_ids = v2_index["char_ids"]
        name_vocab = v2_index["char_name_vocab"]
        name_matches = [vi for vi, nm in enumerate(name_vocab) if nm.lower() == name]
        if not name_matches:
            return True
        name_mask = np.isin(v2_index["char_name_idx"], name_matches)
        if cid > 0:
            exact_mask = name_mask & (char_ids == cid)
        elif elem:
            elem_matches = [ei for ei, el in enumerate(v2_index["char_elem_vocab"]) if el == elem]
            exact_mask = name_mask & np.isin(v2_index["char_elem_idx"], elem_matches) if elem_matches else name_mask
        else:
            exact_mask = name_mask
        matching_arr = np.flatnonzero(exact_mask).astype(np.int32)
        if matching_arr.size == 0:
            matching_arr = np.flatnonzero(name_mask).astype(np.int32)
        if matching_arr.size == 0:
            return True

        q = extract_y24c8(patch, color_order="bgr", masked=True)
        char_y24 = v2_index["char_y24"]
        char_c8 = v2_index["char_c8"]
        expected_vecs = _decode_y24c8_table(char_y24[matching_arr], char_c8[matching_arr], masked=True)
        expected_best = float(np.max(expected_vecs @ q))

        approx = _coarse_svd_scores(
            v2_index["char_proj"], v2_index["char_proj_scale"], v2_index["svd_basis"], q
        )
        k_pool = min(64, int(approx.shape[0]))
        pool_idx = np.argpartition(approx, -k_pool)[-k_pool:] if k_pool < approx.shape[0] else np.arange(approx.shape[0])
        pool_vecs = _decode_y24c8_table(char_y24[pool_idx], char_c8[pool_idx], masked=True)
        global_best = max(expected_best, float(np.max(pool_vecs @ q)))
        if expected_best < 0.72 and (global_best - expected_best) > 0.10:
            return False
        return True

    # Legacy v1 histogram fallback
    index = _load_descriptor_index()
    if index is None or index["char_vecs"].shape[0] == 0:
        return True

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

    q = compute_spatial_bgr_hist(patch, crop_margin=0.18)
    if float(np.linalg.norm(q)) < 1e-4:
        return True

    all_scores = index["char_vecs"] @ q
    expected_best = float(np.max(all_scores[matching_indices]))
    global_best = float(np.max(all_scores))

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

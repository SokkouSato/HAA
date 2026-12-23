"""Lightweight ctypes wrapper for haa_ocr_tiny.dll (PP-OCRv6 Tiny AVX2+FMA+F16C)."""
from __future__ import annotations

import atexit
import ctypes as ct
import math
import os
import threading
from collections.abc import Sequence
from pathlib import Path

import numpy as np

RC_OK, RC_REJECTED, RC_INVALID_ARG, RC_UNSUPPORTED_CPU = 0, 1, -1, -2
MAX_WIDTH = 4096
MAX_BATCH = 16

_DLL_NAME = "haa_ocr_tiny.dll"
_WEIGHTS_NAME = "rec_v6_tiny.f16.bin"
_KEYS_NAME = "keys_v6_tiny.txt"

_THIS_FILE = Path(__file__).resolve()
_AGENT_DIR = _THIS_FILE.parents[1]
_AGENT_PARENT = _THIS_FILE.parents[2]
if _AGENT_PARENT.name == "src" and (_AGENT_PARENT.parent / "assets").is_dir():
    _PROJECT_ROOT = _AGENT_PARENT.parent
else:
    _PROJECT_ROOT = _AGENT_PARENT

_NATIVE_DIR = _AGENT_PARENT / "native" / "ocr_tiny"
_DEFAULT_BUILD = _NATIVE_DIR / "build"


def _candidate_dirs(env_dir: str | None = None) -> list[Path]:
    """Return ordered lookup directories for Tiny OCR runtime assets."""
    raw_env = env_dir if env_dir is not None else os.environ.get("HAA_OCR_TINY_DIR", "")
    candidates: list[Path] = []
    if raw_env and raw_env.strip():
        candidates.append(Path(raw_env.strip()))
    candidates.extend(
        (
            _PROJECT_ROOT / "assets" / "model" / "ocr_tiny",
            _AGENT_DIR / "native" / "ocr_tiny",
            _DEFAULT_BUILD,
        )
    )
    unique: list[Path] = []
    seen: set[Path] = set()
    for cand in candidates:
        try:
            key = cand.resolve()
        except OSError:
            key = cand
        if key not in seen:
            seen.add(key)
            unique.append(cand)
    return unique


def resolve_tiny_ocr_paths(env_dir: str | None = None) -> tuple[Path, Path, Path]:
    """Resolve (dll, weights, keys) across env, portable, agent-native, and dev-build paths."""
    for cand in _candidate_dirs(env_dir=env_dir):
        dll = cand / _DLL_NAME
        weights = cand / _WEIGHTS_NAME
        keys = cand / _KEYS_NAME
        if not keys.is_file():
            parent_keys = cand.parent / _KEYS_NAME
            if parent_keys.is_file():
                keys = parent_keys
        if dll.is_file() and weights.is_file() and keys.is_file():
            return dll, weights, keys
    return _DEFAULT_BUILD / _DLL_NAME, _DEFAULT_BUILD / _WEIGHTS_NAME, _NATIVE_DIR / _KEYS_NAME


DEFAULT_DLL, DEFAULT_WEIGHTS, DEFAULT_KEYS = resolve_tiny_ocr_paths()

_CPU_LOCK = threading.Lock()
_CPU_SUPPORTED: bool | None = None


def reset_cpu_support_cache() -> None:
    """Clear the cached CPU AVX2+FMA+F16C capability probe (primarily for tests)."""
    global _CPU_SUPPORTED
    with _CPU_LOCK:
        _CPU_SUPPORTED = None


def _mark_cpu_unsupported() -> None:
    global _CPU_SUPPORTED
    with _CPU_LOCK:
        _CPU_SUPPORTED = False


def check_cpu_supported(dll_path: Path | str | None = None) -> bool:
    """Probe and permanently cache whether this CPU supports AVX2+FMA+F16C."""
    global _CPU_SUPPORTED
    cached = _CPU_SUPPORTED
    if cached is not None:
        return cached
    with _CPU_LOCK:
        if _CPU_SUPPORTED is not None:
            return _CPU_SUPPORTED
        target_dll = Path(dll_path) if dll_path is not None else resolve_tiny_ocr_paths()[0]
        if not target_dll.is_file():
            return False
        lib = ct.CDLL(str(target_dll))
        lib.tiny_cpu_supported.restype = ct.c_int
        _CPU_SUPPORTED = bool(lib.tiny_cpu_supported())
        return _CPU_SUPPORTED


def is_available(env_dir: str | None = None) -> bool:
    """Return True iff Tiny OCR assets exist and CPU supports AVX2+FMA+F16C (cached)."""
    if _CPU_SUPPORTED is False:
        return False
    dll, weights, keys = resolve_tiny_ocr_paths(env_dir=env_dir)
    if not (dll.is_file() and weights.is_file() and keys.is_file()):
        return False
    try:
        return check_cpu_supported(dll)
    except OSError:
        return False


is_tiny_ocr_available = is_available


def _resize_bilinear(img: np.ndarray, out_h: int, out_w: int) -> np.ndarray:
    h, w = img.shape[:2]
    if h == out_h and w == out_w:
        return img.astype(np.float32, copy=False)
    ys = (np.arange(out_h, dtype=np.float32) + 0.5) * (h / out_h) - 0.5
    xs = (np.arange(out_w, dtype=np.float32) + 0.5) * (w / out_w) - 0.5
    y0 = np.clip(np.floor(ys).astype(np.int32), 0, h - 1)
    x0 = np.clip(np.floor(xs).astype(np.int32), 0, w - 1)
    y1, x1 = np.minimum(y0 + 1, h - 1), np.minimum(x0 + 1, w - 1)
    wy = np.clip(ys - y0, 0.0, 1.0)[:, None, None]
    wx = np.clip(xs - x0, 0.0, 1.0)[None, :, None]
    top = img[y0][:, x0] * (1.0 - wx) + img[y0][:, x1] * wx
    bot = img[y1][:, x0] * (1.0 - wx) + img[y1][:, x1] * wx
    return (top * (1.0 - wy) + bot * wy).astype(np.float32, copy=False)


def _resolve_width(h: int, w: int, width: int | None) -> int:
    if width is None:
        scaled_w = max(1, math.ceil(w * 48 / h))
        width = max(96, ((min(320, scaled_w) + 15) // 16) * 16)
    width = int(width)
    if width < 16 or width > MAX_WIDTH or (width & 15) != 0:
        raise ValueError(f"width must be a multiple of 16 in [16, {MAX_WIDTH}], got {width}")
    return width


def _prepare_bgr_view(bgr: np.ndarray) -> tuple[np.ndarray, int, int, int]:
    if bgr.ndim != 3 or bgr.shape[2] != 3 or bgr.shape[0] == 0 or bgr.shape[1] == 0:
        raise ValueError(f"Expected non-empty HxWx3 BGR image, got {bgr.shape}")
    h, w = int(bgr.shape[0]), int(bgr.shape[1])
    if (
        bgr.dtype == np.uint8
        and bgr.strides[1] == 3
        and bgr.strides[2] == 1
        and bgr.strides[0] >= w * 3
    ):
        return bgr, h, w, int(bgr.strides[0])
    arr = np.ascontiguousarray(bgr, dtype=np.uint8)
    return arr, h, w, w * 3


def preprocess_bgr(bgr: np.ndarray, width: int | None = None) -> np.ndarray:
    """Pure-NumPy resize HxWx3 uint8 BGR crop to NCHW float32 [1, 3, 48, W] in [-1, 1]."""
    if bgr.ndim != 3 or bgr.shape[2] != 3 or bgr.shape[0] == 0 or bgr.shape[1] == 0:
        raise ValueError(f"Expected non-empty HxWx3 BGR image, got {bgr.shape}")
    h, w = bgr.shape[:2]
    scaled_w = max(1, math.ceil(w * 48 / h))
    width = _resolve_width(h, w, width)
    rw = min(width, scaled_w)
    out = np.zeros((1, 3, 48, width), dtype=np.float32)
    out[0, :, :, :rw] = _resize_bilinear(bgr, 48, rw).transpose(2, 0, 1) * (1.0 / 127.5) - 1.0
    return out


class TinyOcrEngine:
    def __init__(
        self,
        dll_path: Path | str | None = None,
        weight_path: Path | str | None = None,
        keys_path: Path | str | None = None,
        max_w: int = 256,
    ) -> None:
        global _CPU_SUPPORTED
        self._handle = None
        self._lock = threading.Lock()
        if _CPU_SUPPORTED is False:
            raise RuntimeError("CPU does not support required AVX2+FMA+F16C instructions (rc=-2)")
        if dll_path is None or weight_path is None or keys_path is None:
            def_dll, def_weights, def_keys = resolve_tiny_ocr_paths()
            if dll_path is None:
                dll_path = def_dll
            if weight_path is None:
                weight_path = def_weights
            if keys_path is None:
                keys_path = def_keys
        self._lib = ct.CDLL(str(dll_path))
        self._lib.tiny_cpu_supported.restype = ct.c_int
        self._lib.tiny_create.argtypes = [ct.c_char_p, ct.c_int, ct.POINTER(ct.c_int)]
        self._lib.tiny_create.restype = ct.c_void_p
        self._lib.tiny_run.argtypes = [ct.c_void_p, ct.c_void_p, ct.c_int, ct.c_int, ct.c_void_p, ct.c_void_p]
        self._lib.tiny_run.restype = ct.c_int
        self._lib.tiny_run_bgr.argtypes = [
            ct.c_void_p,
            ct.c_void_p, ct.c_int, ct.c_int, ct.c_int,
            ct.c_int, ct.c_int,
            ct.c_void_p, ct.c_void_p,
        ]
        self._lib.tiny_run_bgr.restype = ct.c_int
        self._lib.tiny_run_batch_bgr.argtypes = [
            ct.c_void_p,
            ct.c_int,
            ct.POINTER(ct.c_void_p),
            ct.POINTER(ct.c_int),
            ct.POINTER(ct.c_int),
            ct.POINTER(ct.c_int),
            ct.c_int,
            ct.c_int,
            ct.c_void_p,
            ct.c_void_p,
            ct.POINTER(ct.c_int),
        ]
        self._lib.tiny_run_batch_bgr.restype = ct.c_int
        self._has_batch_ex = hasattr(self._lib, "tiny_run_batch_bgr_ex")
        if self._has_batch_ex:
            self._lib.tiny_run_batch_bgr_ex.argtypes = [
                ct.c_void_p,
                ct.c_int,
                ct.POINTER(ct.c_void_p),
                ct.POINTER(ct.c_int),
                ct.POINTER(ct.c_int),
                ct.POINTER(ct.c_int),
                ct.POINTER(ct.c_int),
                ct.c_uint32,
                ct.c_void_p,
                ct.c_void_p,
                ct.POINTER(ct.c_int),
            ]
            self._lib.tiny_run_batch_bgr_ex.restype = ct.c_int
        self._lib.tiny_destroy.argtypes = [ct.c_void_p]

        supported = bool(self._lib.tiny_cpu_supported())
        with _CPU_LOCK:
            _CPU_SUPPORTED = supported
        if not supported:
            raise RuntimeError("CPU does not support required AVX2+FMA+F16C instructions (rc=-2)")
        err = ct.c_int(0)
        self._handle = self._lib.tiny_create(str(weight_path).encode("utf-8"), int(max_w), ct.byref(err))
        if not self._handle:
            if err.value == RC_UNSUPPORTED_CPU:
                with _CPU_LOCK:
                    _CPU_SUPPORTED = False
            raise RuntimeError(f"tiny_create failed with error code {err.value}")
        keys = Path(keys_path).read_text(encoding="utf-8-sig").splitlines()
        self.vocab = [""] + keys + [" "]
        init_steps = max(max_w // 8, MAX_BATCH * 12)
        self._ids = np.empty(init_steps, dtype=np.int32)
        self._conf = np.empty(init_steps, dtype=np.float32)
        self._batch_ptrs = (ct.c_void_p * MAX_BATCH)()
        self._batch_hs = (ct.c_int * MAX_BATCH)()
        self._batch_ws = (ct.c_int * MAX_BATCH)()
        self._batch_strides = (ct.c_int * MAX_BATCH)()
        self._batch_out_ws = (ct.c_int * MAX_BATCH)()
        self._batch_rc = (ct.c_int * MAX_BATCH)()

    def _ensure_out_buffers(self, total_steps: int) -> None:
        if self._ids.size < total_steps:
            self._ids = np.empty(total_steps, dtype=np.int32)
            self._conf = np.empty(total_steps, dtype=np.float32)

    def _decode_ctc(self, offset: int, length: int) -> tuple[str, float]:
        ids_list = self._ids[offset : offset + length].tolist()
        conf_list = self._conf[offset : offset + length].tolist()
        vocab = self.vocab
        chars: list[str] = []
        conf_sum = 0.0
        prev = 0
        for cid, cf in zip(ids_list, conf_list):
            if cid and cid != prev:
                chars.append(vocab[cid])
                conf_sum += cf
            prev = cid
        if not chars:
            return "", 0.0
        return "".join(chars), conf_sum / len(chars)

    def recognize_tensor(self, x: np.ndarray, digit_only: bool = False) -> tuple[str, float]:
        x = np.ascontiguousarray(x, dtype=np.float32)
        if x.ndim != 4 or x.shape[:3] != (1, 3, 48):
            raise ValueError(f"Expected shape (1, 3, 48, W), got {x.shape}")
        w = int(x.shape[3])
        if w < 16 or w > MAX_WIDTH or (w & 15) != 0:
            raise ValueError(f"width must be a multiple of 16 in [16, {MAX_WIDTH}], got {w}")
        t = w // 8
        with self._lock:
            if self._handle is None:
                raise RuntimeError("TinyOcrEngine has been closed")
            self._ensure_out_buffers(t)
            rc = self._lib.tiny_run(
                self._handle, x.ctypes.data, w, 1 if digit_only else 0, self._ids.ctypes.data, self._conf.ctypes.data
            )
            if rc == RC_REJECTED:
                return "", 0.0
            if rc != RC_OK:
                if rc == RC_UNSUPPORTED_CPU:
                    _mark_cpu_unsupported()
                raise RuntimeError(f"tiny_run failed with error code {rc}")
            return self._decode_ctc(0, t)

    def recognize_bgr(self, bgr: np.ndarray, width: int | None = None, digit_only: bool = False) -> tuple[str, float]:
        arr, h, w, stride = _prepare_bgr_view(bgr)
        out_w = _resolve_width(h, w, width)
        t = out_w // 8
        with self._lock:
            if self._handle is None:
                raise RuntimeError("TinyOcrEngine has been closed")
            self._ensure_out_buffers(t)
            rc = self._lib.tiny_run_bgr(
                self._handle,
                arr.ctypes.data, h, w, stride,
                out_w, 1 if digit_only else 0,
                self._ids.ctypes.data, self._conf.ctypes.data,
            )
            if rc == RC_REJECTED:
                return "", 0.0
            if rc != RC_OK:
                if rc == RC_UNSUPPORTED_CPU:
                    _mark_cpu_unsupported()
                raise RuntimeError(f"tiny_run_bgr failed with error code {rc}")
            return self._decode_ctc(0, t)

    def recognize(self, bgr: np.ndarray, width: int | None = None, digit_only: bool = False) -> tuple[str, float]:
        return self.recognize_bgr(bgr, width=width, digit_only=digit_only)

    def recognize_batch_bgr(
        self,
        crops: Sequence[np.ndarray],
        width: int | Sequence[int] | None = 96,
        digit_only: bool | Sequence[bool] = True,
    ) -> list[tuple[str, float]]:
        n = len(crops)
        if n == 0:
            return []
        views = [_prepare_bgr_view(c) for c in crops]
        if width is None:
            if self._has_batch_ex:
                out_ws = [_resolve_width(h, w, None) for _, h, w, _ in views]
            else:
                uni_w = max(_resolve_width(h, w, None) for _, h, w, _ in views)
                out_ws = [uni_w] * n
        elif isinstance(width, Sequence) and not isinstance(width, (str, bytes)):
            if len(width) != n:
                raise ValueError(f"Expected {n} widths, got {len(width)}")
            out_ws = [_resolve_width(h, w, int(ow)) for (_, h, w, _), ow in zip(views, width)]
        else:
            uni_w = _resolve_width(views[0][1], views[0][2], int(width))
            out_ws = [uni_w] * n

        if isinstance(digit_only, Sequence) and not isinstance(digit_only, (str, bytes)):
            if len(digit_only) != n:
                raise ValueError(f"Expected {n} digit_only flags, got {len(digit_only)}")
            dflags = [bool(d) for d in digit_only]
        else:
            dflags = [bool(digit_only)] * n

        results: list[tuple[str, float]] = []
        with self._lock:
            if self._handle is None:
                raise RuntimeError("TinyOcrEngine has been closed")
            if self._has_batch_ex:
                for start in range(0, n, MAX_BATCH):
                    end = min(start + MAX_BATCH, n)
                    b = end - start
                    chunk_ws = out_ws[start:end]
                    total_t = sum(ow // 8 for ow in chunk_ws)
                    self._ensure_out_buffers(total_t)
                    mask = 0
                    for i in range(b):
                        arr, h, w, stride = views[start + i]
                        self._batch_ptrs[i] = arr.ctypes.data
                        self._batch_hs[i] = h
                        self._batch_ws[i] = w
                        self._batch_strides[i] = stride
                        self._batch_out_ws[i] = chunk_ws[i]
                        if dflags[start + i]:
                            mask |= 1 << i
                    rc = self._lib.tiny_run_batch_bgr_ex(
                        self._handle,
                        b,
                        self._batch_ptrs,
                        self._batch_hs,
                        self._batch_ws,
                        self._batch_strides,
                        self._batch_out_ws,
                        ct.c_uint32(mask),
                        self._ids.ctypes.data,
                        self._conf.ctypes.data,
                        self._batch_rc,
                    )
                    if rc != RC_OK:
                        if rc == RC_UNSUPPORTED_CPU:
                            _mark_cpu_unsupported()
                        raise RuntimeError(f"tiny_run_batch_bgr_ex failed with error code {rc}")
                    off = 0
                    for i in range(b):
                        ti = chunk_ws[i] // 8
                        if self._batch_rc[i] == RC_REJECTED:
                            results.append(("", 0.0))
                        else:
                            results.append(self._decode_ctc(off, ti))
                        off += ti
            else:
                legacy_batch = 6
                for start in range(0, n, legacy_batch):
                    end = min(start + legacy_batch, n)
                    b = end - start
                    out_w = max(out_ws[start:end])
                    t = out_w // 8
                    all_dig = all(dflags[start:end])
                    self._ensure_out_buffers(b * t)
                    for i in range(b):
                        arr, h, w, stride = views[start + i]
                        self._batch_ptrs[i] = arr.ctypes.data
                        self._batch_hs[i] = h
                        self._batch_ws[i] = w
                        self._batch_strides[i] = stride
                    rc = self._lib.tiny_run_batch_bgr(
                        self._handle,
                        b,
                        self._batch_ptrs,
                        self._batch_hs,
                        self._batch_ws,
                        self._batch_strides,
                        out_w,
                        1 if all_dig else 0,
                        self._ids.ctypes.data,
                        self._conf.ctypes.data,
                        self._batch_rc,
                    )
                    if rc != RC_OK:
                        if rc == RC_UNSUPPORTED_CPU:
                            _mark_cpu_unsupported()
                        raise RuntimeError(f"tiny_run_batch_bgr failed with error code {rc}")
                    for i in range(b):
                        if self._batch_rc[i] == RC_REJECTED:
                            results.append(("", 0.0))
                        else:
                            txt, cf = self._decode_ctc(i * t, t)
                            if dflags[start + i] and not all_dig and (not txt or not txt.isdigit()):
                                results.append(("", 0.0))
                            else:
                                results.append((txt, cf))
        return results

    def close(self) -> None:
        with self._lock:
            if self._handle is not None:
                self._lib.tiny_destroy(self._handle)
                self._handle = None

    def __enter__(self) -> TinyOcrEngine:
        return self

    def __exit__(self, *_exc) -> None:
        self.close()

    def __del__(self) -> None:
        lock = getattr(self, "_lock", None)
        if lock is not None:
            self.close()


_SINGLETON_LOCK = threading.Lock()
_SINGLETON: TinyOcrEngine | None = None
_SINGLETON_KEY: tuple[str, str, str] | None = None
_SINGLETON_ENV_DIR: str | None = None


def get_engine(
    dll_path: Path | str | None = None,
    weight_path: Path | str | None = None,
    keys_path: Path | str | None = None,
    max_w: int = 256,
) -> TinyOcrEngine:
    global _SINGLETON, _SINGLETON_KEY, _SINGLETON_ENV_DIR
    if _CPU_SUPPORTED is False:
        raise RuntimeError("CPU does not support required AVX2+FMA+F16C instructions (rc=-2)")
    if dll_path is None or weight_path is None or keys_path is None:
        def_dll, def_weights, def_keys = resolve_tiny_ocr_paths()
        if dll_path is None:
            dll_path = def_dll
        if weight_path is None:
            weight_path = def_weights
        if keys_path is None:
            keys_path = def_keys
    key = (str(Path(dll_path).resolve()), str(Path(weight_path).resolve()), str(Path(keys_path).resolve()))
    with _SINGLETON_LOCK:
        if _SINGLETON is None or _SINGLETON._handle is None or _SINGLETON_KEY != key:
            if _SINGLETON is not None:
                _SINGLETON.close()
                _SINGLETON = None
                _SINGLETON_KEY = None
                _SINGLETON_ENV_DIR = None
            _SINGLETON = TinyOcrEngine(dll_path, weight_path, keys_path, max_w=max_w)
            _SINGLETON_KEY = key
            _SINGLETON_ENV_DIR = os.environ.get("HAA_OCR_TINY_DIR", "")
        return _SINGLETON


def try_get_engine(max_w: int = 256, env_dir: str | None = None) -> TinyOcrEngine | None:
    """Return cached TinyOcrEngine or None; permanently fast-returns None after rc=-2 without raising."""
    global _SINGLETON_ENV_DIR
    if _CPU_SUPPORTED is False:
        return None
    cur_env = env_dir if env_dir is not None else os.environ.get("HAA_OCR_TINY_DIR", "")
    eng = _SINGLETON
    if eng is not None and eng._handle is not None and _SINGLETON_ENV_DIR == cur_env:
        return eng
    dll, weights, keys = resolve_tiny_ocr_paths(env_dir=env_dir)
    if not (dll.is_file() and weights.is_file() and keys.is_file()):
        return None
    try:
        inst = get_engine(dll, weights, keys, max_w=max_w)
        with _SINGLETON_LOCK:
            _SINGLETON_ENV_DIR = cur_env
        return inst
    except Exception:
        return None


def release_engine() -> None:
    global _SINGLETON, _SINGLETON_KEY, _SINGLETON_ENV_DIR
    with _SINGLETON_LOCK:
        if _SINGLETON is not None:
            _SINGLETON.close()
            _SINGLETON = None
            _SINGLETON_KEY = None
            _SINGLETON_ENV_DIR = None


atexit.register(release_engine)

"""Unit, security-boundary, UTF-8 path, batching, thread-safety, and numerical-parity tests
for haa_ocr_tiny.dll + tiny_ocr_ctypes.py."""
from __future__ import annotations

import ctypes as ct
import importlib.util
import json
import os
import shutil
import sys
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from types import SimpleNamespace as NS
from unittest.mock import Mock, patch

import numpy as np
import pytest
from PIL import Image, ImageDraw, ImageFont

from agent_modules import load_agent_module

ROOT_DIR = Path(__file__).resolve().parents[2]
_SPEC = importlib.util.spec_from_file_location(
    "tiny_ocr_ctypes", ROOT_DIR / "src" / "agent" / "utils" / "tiny_ocr_ctypes.py"
)
tiny = importlib.util.module_from_spec(_SPEC)
sys.modules["tiny_ocr_ctypes"] = tiny
_SPEC.loader.exec_module(tiny)

NATIVE_DIR = ROOT_DIR / "src" / "native" / "ocr_tiny"
BUILD_DIR = NATIVE_DIR / "build"
DLL_PATH = BUILD_DIR / "haa_ocr_tiny.dll"
FP16_PATH = BUILD_DIR / "rec_v6_tiny.f16.bin"
FP32_PATH = BUILD_DIR / "rec_v6_tiny.f32.bin"
KEYS_PATH = NATIVE_DIR / "keys_v6_tiny.txt"
_ONNX_ENV = os.environ.get("HAA_EXP_V6_TINY_ONNX", "").strip()
ONNX_PATH = Path(_ONNX_ENV) if _ONNX_ENV else None
_PYLIBS_ENV = os.environ.get("HAA_EXP_PYLIBS_DIR", "").strip()
PYLIBS_DIR = Path(_PYLIBS_ENV) if _PYLIBS_ENV else None


_LATIN_FONT_FALLBACKS = (
    "arialbd.ttf",
    "segoeuib.ttf",
    "tahomabd.ttf",
    "verdanab.ttf",
    "arial.ttf",
    "segoeui.ttf",
)
_CJK_FONT_FALLBACKS = (
    "msyhbd.ttc",
    "msyh.ttc",
    "simhei.ttf",
    "simsun.ttc",
    "meiryob.ttc",
    "meiryo.ttc",
    "msgothic.ttc",
    "yugothr.ttc",
    "msjh.ttc",
    "mingliu.ttc",
)


def _find_cjk_font(preferred: str) -> str | None:
    fonts_dir = Path("C:/Windows/Fonts")
    seen: set[str] = set()
    for name in (preferred, *_CJK_FONT_FALLBACKS):
        low = name.lower()
        if low in seen:
            continue
        seen.add(low)
        if (fonts_dir / name).is_file():
            return str(fonts_dir / name)
    return None


def _load_font(font_name: str, size: int, *, require_cjk: bool = False) -> ImageFont.FreeTypeFont | ImageFont.ImageFont:
    fonts_dir = Path("C:/Windows/Fonts")
    if require_cjk:
        cjk_path = _find_cjk_font(font_name)
        if cjk_path is not None:
            return ImageFont.truetype(cjk_path, size)
        raise FileNotFoundError(f"No CJK font available for {font_name}")
    seen: set[str] = set()
    for name in (font_name, *_LATIN_FONT_FALLBACKS):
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


def _render_bgr(text: str, font_name: str = "arialbd.ttf", size: int = 28) -> np.ndarray:
    needs_cjk = any(ord(ch) > 127 for ch in text)
    font = _load_font(font_name, size, require_cjk=needs_cjk)
    if text:
        a, b, c_, d = font.getbbox(text)
        w, h = max(16, c_ - a + 12), max(24, d - b + 12)
        img = Image.new("RGB", (w, h), (40, 51, 73))
        ImageDraw.Draw(img).text((6 - a, 6 - b), text, font=font, fill=(249, 249, 248))
    else:
        img = Image.new("RGB", (96, 40), (40, 51, 73))
    return np.ascontiguousarray(np.asarray(img)[:, :, ::-1])


def _require_tiny_assets() -> None:
    if not (DLL_PATH.is_file() and FP16_PATH.is_file() and KEYS_PATH.is_file()):
        pytest.skip("haa_ocr_tiny.dll / weights unavailable")


def test_artifacts_size_keys_and_width_bounds():
    _require_tiny_assets()
    assert tiny.DEFAULT_KEYS.resolve() == KEYS_PATH.resolve()
    assert "haa-experiments" not in str(tiny.DEFAULT_KEYS).lower()
    assert DLL_PATH.stat().st_size <= 80 * 1024  # <= 80 KiB
    assert 2.0 * 1024 * 1024 <= FP16_PATH.stat().st_size <= 2.3 * 1024 * 1024  # ~2.11 MiB

    lib = ct.CDLL(str(DLL_PATH))
    lib.tiny_cpu_supported.restype = ct.c_int
    lib.tiny_weight_count.restype = ct.c_int
    lib.tiny_scratch_floats.argtypes = [ct.c_int]
    lib.tiny_scratch_floats.restype = ct.c_int

    assert lib.tiny_cpu_supported() == 1
    assert lib.tiny_weight_count() == 1103804
    assert lib.tiny_scratch_floats(96) == 2 * (288 * 96)
    assert lib.tiny_scratch_floats(256) == 2 * (288 * 256)
    assert lib.tiny_scratch_floats(4096) == 2 * (288 * 4096)
    # Overflow / bounds rejection
    assert lib.tiny_scratch_floats(0) == -1
    assert lib.tiny_scratch_floats(15) == -1
    assert lib.tiny_scratch_floats(100) == -1
    assert lib.tiny_scratch_floats(4112) == -1
    assert lib.tiny_scratch_floats(1 << 24) == -1


def test_chinese_utf8_path_loading_and_inference():
    _require_tiny_assets()
    with tempfile.TemporaryDirectory(prefix="haa_测试中文_") as tmp:
        tmp_dir = Path(tmp) / "模型目录_中文测试"
        tmp_dir.mkdir(parents=True, exist_ok=True)
        w_copy = tmp_dir / "权重_v6_微.f16.bin"
        k_copy = tmp_dir / "字典_中文.txt"
        shutil.copy2(FP16_PATH, w_copy)
        shutil.copy2(KEYS_PATH, k_copy)

        with tiny.TinyOcrEngine(DLL_PATH, w_copy, k_copy, max_w=96) as eng:
            text, conf = eng.recognize_bgr(_render_bgr("10854"), width=96, digit_only=True)
            assert text == "10854"
            assert conf > 0.90
            batch_res = eng.recognize_batch_bgr(
                [_render_bgr("9999"), _render_bgr("12480"), _render_bgr("7105")],
                width=96,
                digit_only=True,
            )
            assert [t for t, _ in batch_res] == ["9999", "12480", "7105"]
            assert all(c > 0.90 for _, c in batch_res)


def test_preprocess_bgr_pure_numpy():
    bgr = _render_bgr("10854")
    x96 = tiny.preprocess_bgr(bgr, width=96)
    assert x96.shape == (1, 3, 48, 96)
    assert x96.dtype == np.float32
    assert x96.flags.c_contiguous
    assert -1.001 <= float(x96.min()) <= float(x96.max()) <= 1.001

    x_auto = tiny.preprocess_bgr(bgr, width=None)
    assert x_auto.shape[0:3] == (1, 3, 48)
    assert x_auto.shape[3] >= 96 and x_auto.shape[3] % 16 == 0

    with pytest.raises(ValueError):
        tiny.preprocess_bgr(bgr, width=100)
    with pytest.raises(ValueError):
        tiny.preprocess_bgr(bgr, width=4112)
    with pytest.raises(ValueError):
        tiny.preprocess_bgr(np.zeros((0, 10, 3), dtype=np.uint8), width=96)


def test_raw_api_canary_guards_and_error_codes():
    _require_tiny_assets()
    lib = ct.CDLL(str(DLL_PATH))
    lib.tiny_weight_count.restype = ct.c_int
    lib.tiny_scratch_floats.argtypes = [ct.c_int]
    lib.tiny_scratch_floats.restype = ct.c_int
    lib.tiny_recognize_raw.argtypes = [
        ct.c_void_p, ct.c_int, ct.c_void_p, ct.c_int, ct.c_int,
        ct.c_void_p, ct.c_int, ct.c_int, ct.c_void_p, ct.c_void_p,
    ]
    lib.tiny_recognize_raw.restype = ct.c_int
    lib.tiny_create.argtypes = [ct.c_char_p, ct.c_int, ct.POINTER(ct.c_int)]
    lib.tiny_create.restype = ct.c_void_p

    raw_bytes = FP16_PATH.read_bytes()
    payload = np.frombuffer(raw_bytes[16:], dtype=np.uint16)
    w_count = lib.tiny_weight_count()
    assert payload.size == w_count

    for width in (16, 48, 80, 96, 160, 256):
        need = lib.tiny_scratch_floats(width)
        arena = np.zeros(need + 32, dtype=np.float32)
        arena[:16] = 12345.0
        arena[-16:] = 12345.0
        scratch = arena[16:-16]
        x = tiny.preprocess_bgr(_render_bgr("9999"), width=width)
        ids = np.zeros(width // 8, dtype=np.int32)
        conf = np.zeros(width // 8, dtype=np.float32)

        rc = lib.tiny_recognize_raw(
            x.ctypes.data, width, payload.ctypes.data, 1, w_count,
            scratch.ctypes.data, scratch.size, 0, ids.ctypes.data, conf.ctypes.data,
        )
        assert rc == 0
        assert (arena[:16] == 12345.0).all() and (arena[-16:] == 12345.0).all()
        assert np.isfinite(conf).all() and conf.min() >= 0.0 and conf.max() <= 1.0001

    # Invalid arguments must return -1 cleanly
    assert lib.tiny_recognize_raw(
        x.ctypes.data, 100, payload.ctypes.data, 1, w_count,
        scratch.ctypes.data, scratch.size, 0, ids.ctypes.data, conf.ctypes.data,
    ) == -1
    assert lib.tiny_recognize_raw(
        x.ctypes.data, 4112, payload.ctypes.data, 1, w_count,
        scratch.ctypes.data, scratch.size, 0, ids.ctypes.data, conf.ctypes.data,
    ) == -1
    assert lib.tiny_recognize_raw(
        x.ctypes.data, 96, payload.ctypes.data, 1, w_count - 1,
        scratch.ctypes.data, scratch.size, 0, ids.ctypes.data, conf.ctypes.data,
    ) == -1

    err = ct.c_int(0)
    assert lib.tiny_create(str(FP16_PATH).encode("utf-8"), 4112, ct.byref(err)) is None
    assert err.value == -1


def test_recognize_bgr_strided_view_and_dynamic_widths():
    _require_tiny_assets()
    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, max_w=96) as eng:
        for num in ("10854", "9999", "12480", "7105", "8123"):
            crop = _render_bgr(num)
            # Embed crop inside a 1280x720 canvas to verify zero-copy strided slice handling
            canvas = np.zeros((720, 1280, 3), dtype=np.uint8)
            h, w = crop.shape[:2]
            canvas[120 : 120 + h, 340 : 340 + w] = crop
            roi_view = canvas[120 : 120 + h, 340 : 340 + w]
            assert not roi_view.flags.c_contiguous

            t_bgr, c_bgr = eng.recognize_bgr(roi_view, width=96, digit_only=True)
            t_old, c_old = eng.recognize(crop, width=96, digit_only=True)
            t_ten, c_ten = eng.recognize_tensor(tiny.preprocess_bgr(crop, width=96), digit_only=True)
            assert t_bgr == t_old == t_ten == num
            assert c_bgr > 0.90
            assert abs(c_bgr - c_old) < 1e-6
            assert abs(c_bgr - c_ten) < 1e-4

        # Auto-grow scratch when width > initial max_w (96 -> 256)
        if _find_cjk_font("msyhbd.ttc") is not None:
            text_zh, conf_zh = eng.recognize_bgr(_render_bgr("助战选择", "msyhbd.ttc"), width=256)
            assert text_zh == "助战选择"
            assert conf_zh > 0.90
        else:
            text_wide, conf_wide = eng.recognize_bgr(_render_bgr("NO MEMBER", "arialbd.ttf"), width=256)
            assert text_wide == "NO MEMBER"
            assert conf_wide > 0.90

        text_en, conf_en = eng.recognize_bgr(_render_bgr("NO MEMBER", "arialbd.ttf"), width=160)
        assert text_en == "NO MEMBER"
        assert conf_en > 0.90


def test_recognize_batch_bgr_parity_mixed_rejection_and_chunking():
    _require_tiny_assets()
    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, max_w=96) as eng:
        assert eng.recognize_batch_bgr([], width=96, digit_only=True) == []

        # 3-box batch matches single-box recognize_bgr bit-for-bit
        nums = ["10854", "9999", "12480"]
        crops3 = [_render_bgr(n) for n in nums]
        singles = [eng.recognize_bgr(c, width=96, digit_only=True) for c in crops3]
        batched = eng.recognize_batch_bgr(crops3, width=96, digit_only=True)
        assert len(batched) == 3
        for (ts, cs), (tb, cb) in zip(singles, batched):
            assert ts == tb
            assert abs(cs - cb) < 1e-6

        # Mixed valid digits + non-digits with digit_only=True (per-box rejection, no contamination)
        non_digit_cjk = ("确定", "msyhbd.ttc", "") if _find_cjk_font("msyhbd.ttc") is not None else ("RANK", "arialbd.ttf", "")
        mixed_specs = [
            ("10854", "arialbd.ttf", "10854"),
            ("ATK", "arialbd.ttf", ""),
            ("9999", "arialbd.ttf", "9999"),
            non_digit_cjk,
            ("12480", "arialbd.ttf", "12480"),
            ("Lv.80", "arialbd.ttf", ""),
        ]
        mixed_crops = [_render_bgr(txt, fnt) for txt, fnt, _ in mixed_specs]
        mixed_res = eng.recognize_batch_bgr(mixed_crops, width=160, digit_only=True)
        for (txt, conf), (_, _, exp) in zip(mixed_res, mixed_specs):
            assert txt == exp
            if exp:
                assert conf > 0.90
            else:
                assert conf == 0.0

        # Batch > MAX_BATCH (18 boxes) auto-chunks transparently across MAX_BATCH=16 boundary
        eighteen_nums = [
            "10854", "8750", "10000", "9999", "12001", "7854", "7105", "10500", "12568",
            "8892", "9627", "15841", "6210", "8123", "7023", "11111", "12480", "8704",
        ]
        eighteen_res = eng.recognize_batch_bgr([_render_bgr(n) for n in eighteen_nums], width=96, digit_only=True)
        assert [t for t, _ in eighteen_res] == eighteen_nums
        assert all(c > 0.90 for _, c in eighteen_res)


def test_recognize_batch_bgr_ex_heterogeneous_widths_digit_mask_and_bounds():
    _require_tiny_assets()
    has_cjk = _find_cjk_font("msyhbd.ttc") is not None
    wide_txt = "助战选择" if has_cjk else "NO MEMBER"
    wide_fnt = "msyhbd.ttc" if has_cjk else "arialbd.ttf"
    specs = [
        ("12568", "arialbd.ttf", 80, True, "12568"),
        ("ATK", "arialbd.ttf", 64, True, ""),       # rejected by digit_mask bit 1
        ("85/85", "arialbd.ttf", 80, False, "85/85"),
        ("11111", "arialbd.ttf", 80, True, "11111"),
        ("ATK", "arialbd.ttf", 64, False, "ATK"),   # allowed when digit_mask bit 4 == 0
        ("NO MEMBER", "arialbd.ttf", 160, False, "NO MEMBER"),
        (wide_txt, wide_fnt, 256, False, wide_txt),
        ("Lv.80", "arialbd.ttf", 96, True, ""),     # rejected by digit_mask bit 7
        ("10000", "arialbd.ttf", 80, True, "10000"),
        ("72/72", "arialbd.ttf", 80, False, "72/72"),
    ]
    crops = [_render_bgr(txt, fnt) for txt, fnt, _, _, _ in specs]
    widths = [w for _, _, w, _, _ in specs]
    dflags = [d for _, _, _, d, _ in specs]

    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, max_w=96) as eng:
        assert eng._has_batch_ex is True
        singles = [eng.recognize_bgr(c, width=w, digit_only=d) for c, w, d in zip(crops, widths, dflags)]
        batched = eng.recognize_batch_bgr(crops, width=widths, digit_only=dflags)
        assert len(batched) == len(specs)
        for (ts, cs), (tb, cb), (_, _, _, _, exp) in zip(singles, batched, specs):
            assert ts == tb == exp
            assert abs(cs - cb) < 1e-6

        # Auto per-crop widths (width=None) with mixed digit_only flags
        auto_res = eng.recognize_batch_bgr(crops[:5], width=None, digit_only=dflags[:5])
        assert [t for t, _ in auto_res] == [exp for _, _, _, _, exp in specs[:5]]

        # Validation errors on mismatched lengths or bad widths
        with pytest.raises(ValueError):
            eng.recognize_batch_bgr(crops[:3], width=[80, 80], digit_only=True)
        with pytest.raises(ValueError):
            eng.recognize_batch_bgr(crops[:3], width=[80, 80, 80], digit_only=[True, False])
        with pytest.raises(ValueError):
            eng.recognize_batch_bgr(crops[:2], width=[80, 100], digit_only=True)

        # Direct C-API boundary checks for tiny_run_batch_bgr_ex
        rc_null = eng._lib.tiny_run_batch_bgr_ex(
            eng._handle, 1, None, eng._batch_hs, eng._batch_ws, eng._batch_strides,
            eng._batch_out_ws, ct.c_uint32(0), eng._ids.ctypes.data, eng._conf.ctypes.data, eng._batch_rc,
        )
        assert rc_null == tiny.RC_INVALID_ARG
        rc_bad_b = eng._lib.tiny_run_batch_bgr_ex(
            eng._handle, tiny.MAX_BATCH + 1, eng._batch_ptrs, eng._batch_hs, eng._batch_ws, eng._batch_strides,
            eng._batch_out_ws, ct.c_uint32(0), eng._ids.ctypes.data, eng._conf.ctypes.data, eng._batch_rc,
        )
        assert rc_bad_b == tiny.RC_INVALID_ARG


def test_digit_only_rejects_non_digits_without_shrinking_softmax():
    _require_tiny_assets()
    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, max_w=160) as eng:
        bgr_ok = _render_bgr("10854")
        t_full, c_full = eng.recognize_bgr(bgr_ok, width=96, digit_only=False)
        t_dig, c_dig = eng.recognize_bgr(bgr_ok, width=96, digit_only=True)
        assert t_full == t_dig == "10854"
        assert abs(c_full - c_dig) < 1e-6

        bad_cases = [
            ("ATK", "arialbd.ttf"),
            ("RANK", "arialbd.ttf"),
            ("Lv.80", "arialbd.ttf"),
            ("+35", "arialbd.ttf"),
            ("8,750", "arialbd.ttf"),
        ]
        if _find_cjk_font("msyhbd.ttc") is not None:
            bad_cases.append(("确定", "msyhbd.ttc"))
        for bad, font in bad_cases:
            t_rej, c_rej = eng.recognize_bgr(_render_bgr(bad, font), width=160, digit_only=True)
            assert (t_rej, c_rej) == ("", 0.0), f"Expected rejection for {bad!r}, got {(t_rej, c_rej)}"

        assert eng.recognize_bgr(_render_bgr(""), width=96, digit_only=True) == ("", 0.0)


def test_thread_safety_concurrent_calls():
    _require_tiny_assets()
    crops_num = [_render_bgr("10854"), _render_bgr("9999"), _render_bgr("12480")]
    has_cjk = _find_cjk_font("msyhbd.ttc") is not None
    wide_label = "助战选择" if has_cjk else "NO MEMBER"
    wide_font = "msyhbd.ttc" if has_cjk else "arialbd.ttf"
    crop_wide = _render_bgr(wide_label, wide_font)
    barrier = threading.Barrier(4)

    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, max_w=96) as eng:
        def worker(tid: int) -> None:
            barrier.wait()
            for step in range(8):
                if (tid + step) % 3 == 0:
                    res = eng.recognize_batch_bgr(crops_num, width=96, digit_only=True)
                    assert [t for t, _ in res] == ["10854", "9999", "12480"]
                elif (tid + step) % 3 == 1:
                    t, c = eng.recognize_bgr(crop_wide, width=256, digit_only=False)
                    assert t == wide_label and c > 0.90
                else:
                    t, c = eng.recognize_bgr(crops_num[step % 3], width=96, digit_only=True)
                    assert t == ["10854", "9999", "12480"][step % 3] and c > 0.90

        with ThreadPoolExecutor(max_workers=4) as pool:
            futs = [pool.submit(worker, i) for i in range(4)]
            for f in futs:
                f.result()


def test_singleton_lifecycle_and_bad_weight_path():
    _require_tiny_assets()
    tiny.release_engine()
    e1 = tiny.get_engine(DLL_PATH, FP16_PATH)
    e2 = tiny.get_engine(DLL_PATH, FP16_PATH)
    assert e1 is e2
    txt, conf = e1.recognize_bgr(_render_bgr("9999"), width=96, digit_only=True)
    assert txt == "9999" and conf > 0.9

    tiny.release_engine()
    with pytest.raises(RuntimeError):
        e1.recognize_bgr(_render_bgr("9999"), width=96)

    e3 = tiny.get_engine(DLL_PATH, FP16_PATH)
    assert e3 is not e1
    assert e3.recognize_bgr(_render_bgr("7777"), width=96, digit_only=True)[0] == "7777"
    tiny.release_engine()

    with pytest.raises(RuntimeError):
        tiny.TinyOcrEngine(DLL_PATH, BUILD_DIR / "nonexistent.bin")


def test_numerical_parity_against_ort_v6_tiny():
    if PYLIBS_DIR is not None and PYLIBS_DIR.is_dir() and str(PYLIBS_DIR) not in sys.path:
        sys.path.insert(0, str(PYLIBS_DIR))
    if ONNX_PATH is None or not ONNX_PATH.is_file():
        pytest.skip("Set HAA_EXP_V6_TINY_ONNX to run ORT numerical parity test")
    _require_tiny_assets()
    ort = pytest.importorskip("onnxruntime")

    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    so.log_severity_level = 3
    sess = ort.InferenceSession(str(ONNX_PATH), so, providers=["CPUExecutionProvider"])

    cases = [
        ("10854", "arialbd.ttf", 96),
        ("9999", "msyhbd.ttc", 96),
        ("12001", "meiryob.ttc", 96),
        ("ATK", "arialbd.ttf", 96),
        ("NO MEMBER", "arialbd.ttf", 160),
    ]
    if _find_cjk_font("msyhbd.ttc") is not None:
        cases.extend([
            ("助战选择", "msyhbd.ttc", 256),
            ("领取奖励", "msyhbd.ttc", 256),
        ])

    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, max_w=256) as eng_f16:
        eng_f32 = tiny.TinyOcrEngine(DLL_PATH, FP32_PATH, max_w=256) if FP32_PATH.is_file() else None
        try:
            for label, font, width in cases:
                bgr = _render_bgr(label, font)
                x = tiny.preprocess_bgr(bgr, width=width)
                raw = sess.run(None, {"x": x})[0][0]
                ort_ids = raw.argmax(axis=1)
                ort_probs = raw[np.arange(len(ort_ids)), ort_ids]
                tok = [i for i, cid in enumerate(ort_ids) if cid and (i == 0 or cid != ort_ids[i - 1])]
                ort_txt = "".join(eng_f16.vocab[int(ort_ids[i])] for i in tok)
                ort_conf = float(np.mean(ort_probs[tok])) if tok else 0.0

                txt16, conf16 = eng_f16.recognize_tensor(x)
                assert txt16 == ort_txt
                assert abs(conf16 - ort_conf) < 0.01

                txt16_bgr, conf16_bgr = eng_f16.recognize_bgr(bgr, width=width)
                assert txt16_bgr == ort_txt
                assert abs(conf16_bgr - ort_conf) < 0.01

                if eng_f32 is not None:
                    txt32, conf32 = eng_f32.recognize_tensor(x)
                    assert txt32 == ort_txt
                    assert abs(conf32 - ort_conf) < 1e-4

                    txt32_bgr, conf32_bgr = eng_f32.recognize_bgr(bgr, width=width)
                    assert txt32_bgr == ort_txt
                    assert abs(conf32_bgr - ort_conf) < 1e-4
        finally:
            if eng_f32 is not None:
                eng_f32.close()


def _copy_tiny_bundle(dst: Path) -> None:
    dst.mkdir(parents=True, exist_ok=True)
    shutil.copy2(DLL_PATH, dst / "haa_ocr_tiny.dll")
    shutil.copy2(FP16_PATH, dst / "rec_v6_tiny.f16.bin")
    shutil.copy2(KEYS_PATH, dst / "keys_v6_tiny.txt")


def test_portable_candidate_path_resolution_order(monkeypatch):
    _require_tiny_assets()
    with tempfile.TemporaryDirectory(prefix="haa_tiny_paths_") as td:
        root = Path(td)
        env_dir = root / "from_env"
        portable_dir = root / "assets" / "model" / "ocr_tiny"
        agent_dir = root / "agent"
        agent_native_dir = agent_dir / "native" / "ocr_tiny"
        dev_native_dir = root / "src" / "native" / "ocr_tiny"
        dev_build_dir = dev_native_dir / "build"

        monkeypatch.setattr(tiny, "_PROJECT_ROOT", root)
        monkeypatch.setattr(tiny, "_AGENT_DIR", agent_dir)
        monkeypatch.setattr(tiny, "_NATIVE_DIR", dev_native_dir)
        monkeypatch.setattr(tiny, "_DEFAULT_BUILD", dev_build_dir)
        monkeypatch.delenv("HAA_OCR_TINY_DIR", raising=False)

        # 4) Fallback to dev build dir (keys in parent dir)
        dev_build_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(DLL_PATH, dev_build_dir / "haa_ocr_tiny.dll")
        shutil.copy2(FP16_PATH, dev_build_dir / "rec_v6_tiny.f16.bin")
        shutil.copy2(KEYS_PATH, dev_native_dir / "keys_v6_tiny.txt")
        dll, weights, keys = tiny.resolve_tiny_ocr_paths()
        assert dll == dev_build_dir / "haa_ocr_tiny.dll"
        assert weights == dev_build_dir / "rec_v6_tiny.f16.bin"
        assert keys == dev_native_dir / "keys_v6_tiny.txt"

        # 3) agent/native/ocr_tiny overrides dev build
        _copy_tiny_bundle(agent_native_dir)
        dll, weights, keys = tiny.resolve_tiny_ocr_paths()
        assert dll.parent == agent_native_dir and keys.parent == agent_native_dir

        # 2) assets/model/ocr_tiny overrides agent/native/ocr_tiny
        _copy_tiny_bundle(portable_dir)
        dll, weights, keys = tiny.resolve_tiny_ocr_paths()
        assert dll.parent == portable_dir and keys.parent == portable_dir

        # 1) HAA_OCR_TINY_DIR env overrides portable assets/model/ocr_tiny
        _copy_tiny_bundle(env_dir)
        monkeypatch.setenv("HAA_OCR_TINY_DIR", str(env_dir))
        dll, weights, keys = tiny.resolve_tiny_ocr_paths()
        assert dll.parent == env_dir and keys.parent == env_dir

        # Verify actual inference works from the side-by-side portable layout
        lib_handle = None
        try:
            with tiny.TinyOcrEngine(dll, weights, keys, max_w=96) as eng:
                lib_handle = eng._lib._handle
                txt, conf = eng.recognize_bgr(_render_bgr("1100"), width=96, digit_only=True)
                assert txt == "1100" and conf > 0.90
        finally:
            if lib_handle is not None and sys.platform == "win32":
                import _ctypes
                _ctypes.FreeLibrary(lib_handle)


def test_cpu_unsupported_negative_cache_fast_fails_without_retrying():
    tiny.release_engine()
    tiny.reset_cpu_support_cache()
    cdll_calls = 0

    class _FakeLib:
        def __init__(self):
            self.tiny_cpu_supported = Mock(return_value=0)
            self.tiny_create = Mock()
            self.tiny_run = Mock()
            self.tiny_run_bgr = Mock()
            self.tiny_run_batch_bgr = Mock()
            self.tiny_destroy = Mock()

    def _fake_cdll(_path):
        nonlocal cdll_calls
        cdll_calls += 1
        return _FakeLib()

    with tempfile.TemporaryDirectory(prefix="haa_cpu_neg_") as td:
        fake_dir = Path(td)
        fake_dll = fake_dir / "haa_ocr_tiny.dll"
        fake_weights = fake_dir / "rec_v6_tiny.f16.bin"
        fake_keys = fake_dir / "keys_v6_tiny.txt"
        fake_dll.write_bytes(b"")
        fake_weights.write_bytes(b"")
        fake_keys.write_text("", encoding="utf-8")
        fake_paths = (fake_dll, fake_weights, fake_keys)

        try:
            with (
                patch.object(tiny, "resolve_tiny_ocr_paths", return_value=fake_paths),
                patch.object(tiny.ct, "CDLL", side_effect=_fake_cdll),
            ):
                assert tiny.is_available() is False
                assert tiny._CPU_SUPPORTED is False
                assert cdll_calls == 1

                # Subsequent availability checks and try_get_engine permanently fast-return with 0 CDLL/exceptions
                assert tiny.is_available() is False
                assert tiny.try_get_engine() is None
                assert tiny.try_get_engine() is None
                assert cdll_calls == 1

                # Direct TinyOcrEngine() fails fast before touching CDLL
                with pytest.raises(RuntimeError, match="rc=-2"):
                    tiny.TinyOcrEngine(fake_dll, fake_weights, fake_keys)
                assert cdll_calls == 1

            # Also test tiny_create returning rc=-2 flips _CPU_SUPPORTED to False
            tiny.reset_cpu_support_cache()
            cdll_calls = 0

            def _fake_cdll_create_rc2(_path):
                nonlocal cdll_calls
                cdll_calls += 1
                lib = _FakeLib()
                lib.tiny_cpu_supported = Mock(return_value=1)

                def _fail_rc2(_w, _mw, err_ptr):
                    ct.cast(err_ptr, ct.POINTER(ct.c_int)).contents.value = tiny.RC_UNSUPPORTED_CPU
                    return None

                lib.tiny_create = Mock(side_effect=_fail_rc2)
                return lib

            with (
                patch.object(tiny, "resolve_tiny_ocr_paths", return_value=fake_paths),
                patch.object(tiny.ct, "CDLL", side_effect=_fake_cdll_create_rc2),
            ):
                assert tiny.try_get_engine() is None
                assert tiny._CPU_SUPPORTED is False
                assert cdll_calls == 1
                assert tiny.try_get_engine() is None
                assert cdll_calls == 1
        finally:
            tiny.release_engine()
            tiny.reset_cpu_support_cache()


def test_resource_record_rf_roi_fixed_and_tiny_batch_with_fallback():
    rr_json = ROOT_DIR / "assets" / "resource" / "base" / "pipeline" / "record" / "resource_record.json"
    cfg = json.loads(rr_json.read_text(encoding="utf-8"))
    assert cfg["ResourceRecord.RF"]["recognition"]["param"]["roi"] == [260, 594, 69, 24]

    # Build a 1280x720 synthetic homepage canvas with Stone/RF/Coin/AP crops
    canvas = np.full((720, 1280, 3), (40, 51, 73), dtype=np.uint8)
    for text, (x, y, w, h) in (
        ("89", (140, 592, 100, 28)),
        ("1,100", (260, 594, 69, 24)),
        ("10,841,081", (355, 592, 110, 28)),
        ("72/72", (320, 626, 76, 30)),
    ):
        crop = _render_bgr(text, size=20)
        ch, cw = min(h, crop.shape[0]), min(w, crop.shape[1])
        canvas[y : y + ch, x : x + cw] = crop[:ch, :cw]

    saved = {}
    data_io = Mock(
        read_app_state=Mock(return_value={}),
        write_app_state=Mock(side_effect=lambda k, v: saved.update({k: v})),
    )
    mod = load_agent_module(
        "agent/custom/action/resource_record.py",
        data_io=data_io,
        tiny_ocr_ctypes=tiny,
    )
    action = mod.ResourceRecord()
    ctx = Mock()
    ctx.tasker.controller.cached_image = canvas

    t0 = time.perf_counter()
    if tiny.is_available():
        ok = action.run(ctx, NS(node_name="ResourceRecord.Stone", reco_detail=NS(filtered_results=[])))
    else:
        fake_eng = NS(
            recognize_batch_bgr=Mock(
                return_value=[("89", 0.99), ("1,100", 0.99), ("10,841,081", 0.99), ("72/72", 0.99)]
            )
        )
        with patch.object(tiny, "try_get_engine", return_value=fake_eng):
            ok = action.run(ctx, NS(node_name="ResourceRecord.Stone", reco_detail=NS(filtered_results=[])))
    elapsed_ms = (time.perf_counter() - t0) * 1000.0
    assert ok is True
    assert "resources" in saved
    assert saved["resources"]["Stone"] == 89
    assert saved["resources"]["RF"] == 1100
    assert saved["resources"]["Coin"] == 10841081
    assert saved["resources"]["AP"]["value"] == 72
    assert saved["resources"]["AP"]["upper_limit"] == 72
    assert elapsed_ms < 50.0  # first call may warm singleton; steady-state <10 ms

    # Verify fallback to UtilsOCR reco_detail when Tiny DLL raises
    saved.clear()
    broken_tiny = NS(try_get_engine=Mock(side_effect=RuntimeError("boom")))
    mod_fb = load_agent_module(
        "agent/custom/action/resource_record.py",
        data_io=data_io,
        tiny_ocr_ctypes=broken_tiny,
    )
    ok_fb = mod_fb.ResourceRecord().run(
        ctx,
        NS(node_name="ResourceRecord.RF", reco_detail=NS(filtered_results=[NS(text="1,100")])),
    )
    assert ok_fb is True
    assert saved["resources"]["RF"] == 1100


def test_formation_read_team_cost_tiny_and_jpg_template_fallback():
    with tempfile.TemporaryDirectory(prefix="haa_form_jpg_") as td:
        img_root = Path(td)
        (img_root / "fight" / "community").mkdir(parents=True, exist_ok=True)
        (img_root / "fight" / "community" / "community_test.jpg").write_bytes(b"\xff\xd8\xff\xd9")

        mod = load_agent_module(
            "agent/custom/action/formation.py",
            proj_path=NS(
                AUTO_COMBAT_DIR="unused",
                CHAR_FILE="unused",
                CHAR_LOWSTAR_FILE="unused",
                AR_FILE="unused",
                UI_FILE="unused",
                IMAGE_DIR=img_root,
                RESOURCE_DIR=img_root,
            ),
            act_mgr=NS(normalize_template_path=lambda p: str(p or "").replace("\\", "/")),
            tiny_ocr_ctypes=tiny,
        )
        form = mod.Formation()
        # P2: .png -> .jpg fallback
        assert form._template_path_exists("fight/community/community_test.png") is True
        assert form._template_path_exists("fight/community/community_missing.png") is False

        # Hack-1: TOTAL COST direct read via Tiny DLL (~1.5 ms) with 0 UtilsOCR calls
        canvas = np.full((720, 1280, 3), (35, 42, 58), dtype=np.uint8)
        lbl = _render_bgr("TOTAL COST", size=14)
        val = _render_bgr("24/98", size=24)
        canvas[500 : 500 + lbl.shape[0], 1130 : 1130 + min(140, lbl.shape[1])] = lbl[:, :140]
        canvas[532 : 532 + val.shape[0], 1140 : 1140 + min(120, val.shape[1])] = val[:, :120]

        ctx = Mock()
        ctx.tasker.controller.cached_image = canvas
        ctx.run_recognition.return_value = NS(all_results=[])
        if tiny.is_available():
            cost = form._read_team_cost(ctx, retries=1)
        else:
            fake_eng = NS(recognize_bgr=Mock(return_value=("24/98", 0.99)))
            with patch.object(tiny, "try_get_engine", return_value=fake_eng):
                cost = form._read_team_cost(ctx, retries=1)
        assert cost == (24, 98)
        ctx.run_recognition.assert_not_called()

        # Blank frame falls back cleanly to UtilsOCR
        ctx_fb = Mock()
        ctx_fb.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx_fb.run_recognition.return_value = NS(all_results=[NS(text="18/98")])
        assert form._read_team_cost(ctx_fb, retries=1) == (18, 98)
        assert ctx_fb.run_recognition.call_count == 1


def _current_process_handle_and_thread_counts() -> tuple[int, int]:
    """Return (handle_count, thread_count) for the current Windows process."""
    kernel32 = ct.windll.kernel32
    kernel32.GetCurrentProcess.restype = ct.c_void_p
    h_proc = ct.c_void_p(kernel32.GetCurrentProcess())

    handle_count = ct.c_ulong(0)
    assert kernel32.GetProcessHandleCount(h_proc, ct.byref(handle_count)) != 0

    class THREADENTRY32(ct.Structure):
        _fields_ = [
            ("dwSize", ct.c_ulong),
            ("cntUsage", ct.c_ulong),
            ("th32ThreadID", ct.c_ulong),
            ("th32OwnerProcessID", ct.c_ulong),
            ("tpBasePri", ct.c_long),
            ("tpDeltaPri", ct.c_long),
            ("dwFlags", ct.c_ulong),
        ]

    TH32CS_SNAPTHREAD = 0x00000004
    INVALID_HANDLE_VALUE = ct.c_void_p(-1).value
    kernel32.CreateToolhelp32Snapshot.argtypes = [ct.c_ulong, ct.c_ulong]
    kernel32.CreateToolhelp32Snapshot.restype = ct.c_void_p
    kernel32.Thread32First.argtypes = [ct.c_void_p, ct.POINTER(THREADENTRY32)]
    kernel32.Thread32First.restype = ct.c_int
    kernel32.Thread32Next.argtypes = [ct.c_void_p, ct.POINTER(THREADENTRY32)]
    kernel32.Thread32Next.restype = ct.c_int
    kernel32.CloseHandle.argtypes = [ct.c_void_p]
    kernel32.CloseHandle.restype = ct.c_int

    pid = os.getpid()
    snap = kernel32.CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0)
    assert snap and snap != INVALID_HANDLE_VALUE
    threads = 0
    try:
        entry = THREADENTRY32()
        entry.dwSize = ct.sizeof(THREADENTRY32)
        if kernel32.Thread32First(snap, ct.byref(entry)):
            while True:
                if entry.th32OwnerProcessID == pid:
                    threads += 1
                if not kernel32.Thread32Next(snap, ct.byref(entry)):
                    break
    finally:
        kernel32.CloseHandle(snap)
    return int(handle_count.value), threads


def test_single_thread_vs_multithread_numerical_parity(monkeypatch):
    """Verify 1T (HAA_TINY_THREADS=1) vs 2T/3T sharded classify_h80 parity (<1e-6 conf, bit-exact argmax)."""
    _require_tiny_assets()
    cases = [
        ("10854", "arialbd.ttf", 80, True),
        ("9999", "arialbd.ttf", 96, True),
        ("12480", "arialbd.ttf", 80, True),
        ("85/85", "arialbd.ttf", 80, False),
        ("ATK", "arialbd.ttf", 64, False),
        ("NO MEMBER", "arialbd.ttf", 160, False),
        ("Lv.80", "arialbd.ttf", 96, True),
    ]
    if _find_cjk_font("msyhbd.ttc") is not None:
        cases.extend([
            ("助战选择", "msyhbd.ttc", 256, False),
            ("确定", "msyhbd.ttc", 96, False),
        ])

    crops = [_render_bgr(txt, fnt) for txt, fnt, _, _ in cases]
    widths = [w for _, _, w, _ in cases]
    dflags = [d for _, _, _, d in cases]
    tensor0 = tiny.preprocess_bgr(crops[0], width=96)
    # Multi-chunk batch crossing CLASSIFY_CHUNK=128 boundary (6 * 32 = 192 timesteps)
    chunk_crops = [crops[-1]] * 6
    chunk_widths = [256] * 6

    def _run_mode(n_threads: int):
        monkeypatch.setenv("HAA_TINY_THREADS", str(n_threads))
        with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, KEYS_PATH, max_w=256) as eng:
            tensor_res = eng.recognize_tensor(tensor0, digit_only=True)
            singles = [eng.recognize_bgr(c, width=w, digit_only=d) for c, w, d in zip(crops, widths, dflags)]
            batched = eng.recognize_batch_bgr(crops, width=widths, digit_only=dflags)
            multichunk = eng.recognize_batch_bgr(chunk_crops, width=chunk_widths, digit_only=False)
            raw_steps = []
            for c, w in zip(crops, widths):
                arr, h, ww, st = tiny._prepare_bgr_view(c)
                t = w // 8
                ids = np.zeros(t, dtype=np.int32)
                conf = np.zeros(t, dtype=np.float32)
                rc = eng._lib.tiny_run_bgr(
                    eng._handle, arr.ctypes.data, h, ww, st, w, 0, ids.ctypes.data, conf.ctypes.data
                )
                assert rc == tiny.RC_OK
                raw_steps.append((ids, conf))
        return tensor_res, singles, batched, multichunk, raw_steps

    ref_tensor, ref_singles, ref_batched, ref_chunk, ref_steps = _run_mode(1)
    for n_threads in (2, 3):
        t_res, s_res, b_res, c_res, step_res = _run_mode(n_threads)
        assert t_res[0] == ref_tensor[0]
        assert abs(t_res[1] - ref_tensor[1]) < 1e-6

        for (t1, c1), (tm, cm) in zip(ref_singles, s_res):
            assert t1 == tm
            assert abs(c1 - cm) < 1e-6

        for (t1, c1), (tm, cm) in zip(ref_batched, b_res):
            assert t1 == tm
            assert abs(c1 - cm) < 1e-6

        for (t1, c1), (tm, cm) in zip(ref_chunk, c_res):
            assert t1 == tm
            assert abs(c1 - cm) < 1e-6

        for (i1, p1), (im, pm) in zip(ref_steps, step_res):
            assert np.array_equal(i1, im)
            assert float(np.max(np.abs(p1 - pm))) < 1e-6


def test_20x_create_run_destroy_zero_thread_and_handle_leak(monkeypatch):
    """Verify 20x create/run/destroy cycles leak 0 Win32 worker threads/handles, and 1T spawns 0 workers."""
    _require_tiny_assets()
    if sys.platform != "win32":
        pytest.skip("Windows handle/thread leak audit only runs on win32")

    crops3 = [_render_bgr("10854"), _render_bgr("9999"), _render_bgr("12480")]
    crop1 = crops3[0]

    # Strict 1T mode must spawn zero extra threads even while engine is active
    monkeypatch.setenv("HAA_TINY_THREADS", "1")
    _, threads_1t_before = _current_process_handle_and_thread_counts()
    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, KEYS_PATH, max_w=96) as eng1:
        assert eng1.recognize_bgr(crop1, width=80, digit_only=True)[0] == "10854"
        assert [t for t, _ in eng1.recognize_batch_bgr(crops3, width=80, digit_only=True)] == ["10854", "9999", "12480"]
        _, threads_1t_during = _current_process_handle_and_thread_counts()
    assert threads_1t_during == threads_1t_before

    # Warmup 1 MT cycle so CRT/DLL one-time handles settle before baseline snapshot
    monkeypatch.setenv("HAA_TINY_THREADS", "3")
    with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, KEYS_PATH, max_w=96) as eng_w:
        assert eng_w.recognize_bgr(crop1, width=80, digit_only=True)[0] == "10854"
        assert [t for t, _ in eng_w.recognize_batch_bgr(crops3, width=80, digit_only=True)] == ["10854", "9999", "12480"]

    handles_before, threads_before = _current_process_handle_and_thread_counts()
    for _ in range(20):
        with tiny.TinyOcrEngine(DLL_PATH, FP16_PATH, KEYS_PATH, max_w=96) as eng:
            t1, c1 = eng.recognize_bgr(crop1, width=80, digit_only=True)
            assert t1 == "10854" and c1 > 0.90
            bres = eng.recognize_batch_bgr(crops3, width=[80, 80, 80], digit_only=[True, True, True])
            assert [t for t, _ in bres] == ["10854", "9999", "12480"]
            assert all(c > 0.90 for _, c in bres)
    handles_after, threads_after = _current_process_handle_and_thread_counts()

    # 20 cycles * 2 workers * 3 handles (thread + 2 events) = 120 handles; any leak would be >= 20
    assert threads_after <= threads_before, f"Thread leak detected: {threads_before} -> {threads_after}"
    assert handles_after - handles_before <= 2, f"Handle leak detected: {handles_before} -> {handles_after}"

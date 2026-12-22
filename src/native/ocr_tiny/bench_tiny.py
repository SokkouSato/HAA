"""3-round isolated-process benchmark: ORT PP-OCRv6 Tiny vs handwritten AVX2+FMA+F16C haa_ocr_tiny.dll.

Measures both tensor-only and end-to-end (including uint8 BGR preprocessing + 3-box batching):
- Artifact sizes: DLL bytes (KiB), FP16/FP32 packed weight bytes (MiB)
- Process Private Bytes delta (MiB) via Windows GetProcessMemoryInfo
- Cold load time (ms), single-line latency p50/p95 (ms), 3-box latency p50 (ms)
- Numerical consistency vs ORT v6 Tiny: per-timestep argmax agreement rate & max line confidence error
"""
from __future__ import annotations

import ctypes as ct
import json
import math
import os
import subprocess
import sys
import time
from pathlib import Path

os.environ["OMP_NUM_THREADS"] = "1"
os.environ["OPENBLAS_NUM_THREADS"] = "1"

import numpy as np
from PIL import Image, ImageDraw, ImageFont

HERE = Path(__file__).resolve().parent
BUILD = HERE / "build"
DLL_PATH = BUILD / "haa_ocr_tiny.dll"
FP16_PATH = BUILD / "rec_v6_tiny.f16.bin"
FP32_PATH = BUILD / "rec_v6_tiny.f32.bin"
KEYS_PATH = HERE / "keys_v6_tiny.txt"

_v6_tiny_env = os.environ.get("HAA_V6_TINY_DIR", "").strip()
V6_TINY_DIR: Path | None = Path(_v6_tiny_env) if _v6_tiny_env else None
ONNX_PATH: Path | None = (V6_TINY_DIR / "rec.onnx") if V6_TINY_DIR is not None else None
_pylibs_env = os.environ.get("HAA_ORT_PYLIBS_DIR", "").strip()
PYLIBS_DIR: Path | None = Path(_pylibs_env) if _pylibs_env else None


def load_vocab() -> list[str]:
    return [""] + KEYS_PATH.read_text(encoding="utf-8-sig").splitlines() + [" "]


def private_mb() -> float:
    class CountersEx(ct.Structure):
        _fields_ = [("cb", ct.c_ulong), ("pf", ct.c_ulong)] + [(f"n{i}", ct.c_size_t) for i in range(9)]

    info = CountersEx()
    info.cb = ct.sizeof(info)
    get_proc = ct.windll.kernel32.GetCurrentProcess
    get_proc.restype = ct.c_void_p
    ok = ct.windll.psapi.GetProcessMemoryInfo(ct.c_void_p(get_proc()), ct.byref(info), info.cb)
    assert ok
    return info.n8 / 1048576.0


def targets_all() -> list[tuple[str, str]]:
    digits = [
        "10854", "8,750", "10000", "9999", "12001", "7854", "7105", "10500",
        "8892", "9627", "15841", "6210", "8123", "7023", "11111", "12480",
        "8704", "10201", "9000", "10486", "7777", "8659", "12893", "8166",
    ]
    groups = {
        "ATK": digits,
        "labels": ["ATK", "HP", "Level", "RANK", "NO MEMBER", "Friend", "Rank 72", "Skill", "Support", "NO MEMBER", "OK", "ATK 10020"],
        "zh": ["确定", "取消", "助战选择", "确认使用", "体力不足", "今日任务", "战友", "返回", "恢复体力", "是否继续", "领取奖励", "活动任务"],
        "tw": ["確定", "取消", "選擇支援", "確認使用", "體力不足", "今日任務", "戰友", "返回", "恢復體力", "是否繼續", "領取獎勵", "活動任務"],
        "ja": ["決定", "キャンセル", "サポート選択", "確認", "スタミナ不足", "ミッション", "戦友", "戻る", "回復", "続ける", "受け取る", "イベント"],
        "names": ["タケマル", "シロウ", "チラマンテㇷ゚", "バディの絆", "ヴァルキリー", "絆", "孙悟空", "仙狸", "瓦尔基里", "哈奴曼", "牛若丸", "雷神托尔"],
        "foreign": ["彧翊", "暁纏", "綺羅", "鵺", "茉莉花", "龍驤", "燈籠", "祭典", "黄昏", "瑠璃", "叢雲", "霧雨"],
    }
    return [(k, t) for k, seq in groups.items() for t in seq]


def targets_digits_only() -> list[tuple[str, str]]:
    nums = [
        "10854", "8750", "10000", "9999", "12001", "7854", "7105", "10500",
        "8892", "9627", "15841", "6210", "8123", "7023", "11111", "12480",
        "8704", "10201", "9000", "10486", "7777", "8659", "12893", "8166",
    ]
    return [("ATK", n) for n in nums]


def make_bgr_crop(i: int, group: str, text: str) -> np.ndarray:
    font_name = {
        "ATK": ["arialbd.ttf", "msyhbd.ttc", "meiryob.ttc"][i % 3],
        "labels": "arialbd.ttf",
        "zh": "msyhbd.ttc",
        "tw": "msjhbd.ttc",
        "ja": "meiryob.ttc",
        "names": "meiryo.ttc",
        "foreign": "msyh.ttc",
    }[group]
    size = 27 + i % 5
    font = ImageFont.truetype(str(Path("C:/Windows/Fonts") / font_name), size)
    a, b, c_, d = font.getbbox(text)
    fg, bg = ((249, 249, 248), (40, 51, 73)) if i % 2 == 0 else ((25, 32, 40), (241, 233, 213))
    img = Image.new("RGB", (c_ - a + 10, d - b + 10), bg)
    ImageDraw.Draw(img).text(
        (5 - a, 5 - b), text, font=font, fill=fg, stroke_width=1 if i % 4 == 0 else 0, stroke_fill=(95, 93, 102)
    )
    return np.ascontiguousarray(np.asarray(img, dtype=np.uint8)[:, :, ::-1])


def preprocess_bgr_numpy(bgr: np.ndarray, width: int) -> np.ndarray:
    h, w = bgr.shape[:2]
    rw = min(width, max(1, math.ceil(w * 48 / h)))
    ys = (np.arange(48, dtype=np.float32) + 0.5) * (h / 48) - 0.5
    xs = (np.arange(rw, dtype=np.float32) + 0.5) * (w / rw) - 0.5
    y0 = np.clip(np.floor(ys).astype(np.int32), 0, h - 1)
    x0 = np.clip(np.floor(xs).astype(np.int32), 0, w - 1)
    y1, x1 = np.minimum(y0 + 1, h - 1), np.minimum(x0 + 1, w - 1)
    wy = np.clip(ys - y0, 0.0, 1.0)[:, None, None]
    wx = np.clip(xs - x0, 0.0, 1.0)[None, :, None]
    top = bgr[y0][:, x0] * (1.0 - wx) + bgr[y0][:, x1] * wx
    bot = bgr[y1][:, x0] * (1.0 - wx) + bgr[y1][:, x1] * wx
    resized = (top * (1.0 - wy) + bot * wy).astype(np.float32, copy=False)
    data = np.zeros((1, 3, 48, width), dtype=np.float32)
    data[0, :, :, :rw] = resized.transpose(2, 0, 1) * (1.0 / 127.5) - 1.0
    return data


def normalize_text(s: str) -> str:
    return s.replace(" ", "").replace("\u3000", "")


def run_worker(protocol: str) -> None:
    backend, width_str = protocol.rsplit("-w", 1)
    width = int(width_str)
    vocab = load_vocab()
    samples = targets_digits_only() if width == 96 else targets_all()
    bgr_crops = [make_bgr_crop(i, g, t) for i, (g, t) in enumerate(samples)]
    tensors = [preprocess_bgr_numpy(c, width) for c in bgr_crops]
    steps = width // 8

    mem_before = private_mb()

    if backend == "ort":
        if ONNX_PATH is None or not ONNX_PATH.is_file():
            raise FileNotFoundError(
                "HAA_V6_TINY_DIR must point to a directory containing rec.onnx for ORT benchmark"
            )
        if PYLIBS_DIR is not None and PYLIBS_DIR.is_dir():
            sys.path.insert(0, str(PYLIBS_DIR))
        import onnxruntime as ort

        version = f"ORT {ort.__version__}"
        so = ort.SessionOptions()
        so.intra_op_num_threads = 1
        so.inter_op_num_threads = 1
        so.log_severity_level = 3
        t0 = time.perf_counter_ns()
        sess = ort.InferenceSession(str(ONNX_PATH), so, providers=["CPUExecutionProvider"])
        load_ms = (time.perf_counter_ns() - t0) / 1e6

        def infer_tensor(x: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
            raw = sess.run(None, {"x": x})[0][0]
            ids = raw.argmax(axis=1).astype(np.int32)
            probs = raw[np.arange(len(ids)), ids].astype(np.float32)
            return ids, probs

        def infer_bgr(c: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
            return infer_tensor(preprocess_bgr_numpy(c, width))

        def infer_3box_e2e(c0: np.ndarray, c1: np.ndarray, c2: np.ndarray):
            return [infer_bgr(c0), infer_bgr(c1), infer_bgr(c2)]

        cleanup = lambda: None
    else:
        assert backend in ("avx-f16", "avx-f32", "avx-f16-batch", "avx-f32-batch")
        is_f16 = "f16" in backend
        is_batch = backend.endswith("-batch")
        wpath = FP16_PATH if is_f16 else FP32_PATH
        version = f"AVX2+FMA+F16C ({'FP16' if is_f16 else 'FP32'}{', C++ BGR+Batch' if is_batch else ', Tensor'})"
        t0 = time.perf_counter_ns()
        lib = ct.CDLL(str(DLL_PATH))
        lib.tiny_cpu_supported.restype = ct.c_int
        lib.tiny_create.argtypes = [ct.c_char_p, ct.c_int, ct.POINTER(ct.c_int)]
        lib.tiny_create.restype = ct.c_void_p
        lib.tiny_run.argtypes = [ct.c_void_p, ct.c_void_p, ct.c_int, ct.c_int, ct.c_void_p, ct.c_void_p]
        lib.tiny_run.restype = ct.c_int
        lib.tiny_run_bgr.argtypes = [
            ct.c_void_p, ct.c_void_p, ct.c_int, ct.c_int, ct.c_int,
            ct.c_int, ct.c_int, ct.c_void_p, ct.c_void_p,
        ]
        lib.tiny_run_bgr.restype = ct.c_int
        lib.tiny_run_batch_bgr.argtypes = [
            ct.c_void_p, ct.c_int,
            ct.POINTER(ct.c_void_p), ct.POINTER(ct.c_int), ct.POINTER(ct.c_int), ct.POINTER(ct.c_int),
            ct.c_int, ct.c_int, ct.c_void_p, ct.c_void_p, ct.POINTER(ct.c_int),
        ]
        lib.tiny_run_batch_bgr.restype = ct.c_int
        lib.tiny_destroy.argtypes = [ct.c_void_p]
        assert lib.tiny_cpu_supported() == 1
        err = ct.c_int(0)
        handle = lib.tiny_create(str(wpath).encode("utf-8"), width, ct.byref(err))
        assert handle and err.value == 0, f"tiny_create err={err.value}"
        load_ms = (time.perf_counter_ns() - t0) / 1e6

        ids_buf = np.zeros(3 * steps, dtype=np.int32)
        conf_buf = np.zeros(3 * steps, dtype=np.float32)
        b_ptrs = (ct.c_void_p * 3)()
        b_hs = (ct.c_int * 3)()
        b_ws = (ct.c_int * 3)()
        b_st = (ct.c_int * 3)()
        b_rc = (ct.c_int * 3)()

        def infer_tensor(x: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
            rc = lib.tiny_run(handle, x.ctypes.data, width, 0, ids_buf.ctypes.data, conf_buf.ctypes.data)
            assert rc == 0, f"tiny_run rc={rc}"
            return ids_buf[:steps].copy(), conf_buf[:steps].copy()

        def infer_bgr(c: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
            rc = lib.tiny_run_bgr(
                handle, c.ctypes.data, c.shape[0], c.shape[1], c.strides[0],
                width, 0, ids_buf.ctypes.data, conf_buf.ctypes.data,
            )
            assert rc == 0, f"tiny_run_bgr rc={rc}"
            return ids_buf[:steps].copy(), conf_buf[:steps].copy()

        def infer_3box_e2e(c0: np.ndarray, c1: np.ndarray, c2: np.ndarray):
            if is_batch:
                for idx, c in enumerate((c0, c1, c2)):
                    b_ptrs[idx] = c.ctypes.data
                    b_hs[idx] = c.shape[0]
                    b_ws[idx] = c.shape[1]
                    b_st[idx] = c.strides[0]
                rc = lib.tiny_run_batch_bgr(
                    handle, 3, b_ptrs, b_hs, b_ws, b_st,
                    width, 0, ids_buf.ctypes.data, conf_buf.ctypes.data, b_rc,
                )
                assert rc == 0, f"tiny_run_batch_bgr rc={rc}"
                return [
                    (ids_buf[k * steps : (k + 1) * steps].copy(), conf_buf[k * steps : (k + 1) * steps].copy())
                    for k in range(3)
                ]
            return [infer_bgr(c0), infer_bgr(c1), infer_bgr(c2)]

        cleanup = lambda: lib.tiny_destroy(handle)

    use_bgr_single = backend.endswith("-batch")

    # Warmup
    for idx in range(min(8, len(bgr_crops))):
        if use_bgr_single:
            infer_bgr(bgr_crops[idx])
        else:
            infer_tensor(tensors[idx])
    if len(bgr_crops) >= 3:
        infer_3box_e2e(bgr_crops[0], bgr_crops[1], bgr_crops[2])

    # Single-line timing + predictions
    times_ms: list[float] = []
    rows = []
    for x, crop, (group, target) in zip(tensors, bgr_crops, samples):
        t0 = time.perf_counter_ns()
        ids, probs = infer_bgr(crop) if use_bgr_single else infer_tensor(x)
        times_ms.append((time.perf_counter_ns() - t0) / 1e6)
        assert np.isfinite(probs).all() and probs.min() >= 0.0 and probs.max() < 1.001
        tok = [i for i, cid in enumerate(ids) if cid and (i == 0 or cid != ids[i - 1])]
        text = "".join(vocab[int(ids[i])] for i in tok)
        line_conf = float(np.mean(probs[tok])) if tok else 0.0
        rows.append(
            dict(
                group=group,
                target=target,
                text=text,
                ok=normalize_text(text) == normalize_text(target),
                tokens=ids.tolist(),
                confidence=probs.tolist(),
                line_confidence=line_conf,
            )
        )

    # 3-box timing (E2E including BGR preprocess for batch/ort; tensor-only for legacy protocols)
    three_box_ms: list[float] = []
    batch_rows = []
    for start in range(0, len(bgr_crops) - 2, 3):
        t0 = time.perf_counter_ns()
        if use_bgr_single or backend == "ort":
            outs = infer_3box_e2e(bgr_crops[start], bgr_crops[start + 1], bgr_crops[start + 2])
        else:
            outs = [infer_tensor(tensors[start]), infer_tensor(tensors[start + 1]), infer_tensor(tensors[start + 2])]
        three_box_ms.append((time.perf_counter_ns() - t0) / 1e6)
        if use_bgr_single:
            for k, (ids, probs) in enumerate(outs):
                tok = [i for i, cid in enumerate(ids) if cid and (i == 0 or cid != ids[i - 1])]
                text = "".join(vocab[int(ids[i])] for i in tok)
                line_conf = float(np.mean(probs[tok])) if tok else 0.0
                group, target = samples[start + k]
                batch_rows.append(
                    dict(
                        group=group,
                        target=target,
                        text=text,
                        ok=normalize_text(text) == normalize_text(target),
                        tokens=ids.tolist(),
                        confidence=probs.tolist(),
                        line_confidence=line_conf,
                    )
                )

    if use_bgr_single and len(batch_rows) == len(rows):
        rows = batch_rows

    private_delta = round(private_mb() - mem_before, 3)
    cleanup()

    out = dict(
        protocol=protocol,
        backend=backend,
        width=width,
        version=version,
        lines=len(rows),
        success=sum(r["ok"] for r in rows),
        p50_ms=round(float(np.median(times_ms)), 4),
        p95_ms=round(float(np.percentile(times_ms, 95)), 4),
        three_box_p50_ms=round(float(np.median(three_box_ms)), 4),
        load_ms=round(load_ms, 3),
        private_delta_mib=private_delta,
        rows=rows,
    )
    (BUILD / f"bench_{protocol}.json").write_text(json.dumps(out, ensure_ascii=False), encoding="utf-8")
    summary_line = {k: v for k, v in out.items() if k != "rows"}
    print(json.dumps(summary_line, ensure_ascii=False), flush=True)


def run_compare(rounds: int = 3) -> None:
    protocols = [
        "ort-w96",
        "avx-f16-w96",
        "avx-f16-batch-w96",
        "avx-f32-batch-w96",
        "ort-w256",
        "avx-f16-w256",
        "avx-f16-batch-w256",
    ]
    runs: dict[str, list[dict]] = {p: [] for p in protocols}

    for r in range(rounds):
        order = protocols[::-1] if (r % 2 == 1) else protocols
        print(f"--- Round {r + 1}/{rounds} ---", flush=True)
        for p in order:
            subprocess.run([sys.executable, "-B", str(Path(__file__).resolve()), "worker", p], check=True)
            rec = json.loads((BUILD / f"bench_{p}.json").read_text(encoding="utf-8"))
            rec.pop("rows")
            runs[p].append(rec)

    details = {p: json.loads((BUILD / f"bench_{p}.json").read_text(encoding="utf-8"))["rows"] for p in protocols}
    summary: dict[str, dict] = {}
    for p in protocols:
        w = int(p.rsplit("-w", 1)[1])
        ref = details[f"ort-w{w}"]
        obs = details[p]
        ref_tok = np.array([a["tokens"] for a in ref])
        obs_tok = np.array([b["tokens"] for b in obs])
        total_steps = int(ref_tok.size)
        same_steps = int((ref_tok == obs_tok).sum())
        ref_conf = np.array([a["confidence"] for a in ref])
        obs_conf = np.array([b["confidence"] for b in obs])
        ref_lconf = np.array([a["line_confidence"] for a in ref])
        obs_lconf = np.array([b["line_confidence"] for b in obs])

        summary[p] = dict(
            width=w,
            lines=len(obs),
            success=int(np.median([x["success"] for x in runs[p]])),
            p50_ms=round(float(np.median([x["p50_ms"] for x in runs[p]])), 3),
            p95_ms=round(float(np.median([x["p95_ms"] for x in runs[p]])), 3),
            three_box_p50_ms=round(float(np.median([x["three_box_p50_ms"] for x in runs[p]])), 3),
            load_ms=round(float(np.median([x["load_ms"] for x in runs[p]])), 2),
            private_delta_mib=round(float(np.median([x["private_delta_mib"] for x in runs[p]])), 2),
            step_match=f"{same_steps}/{total_steps}",
            step_match_pct=round(100.0 * same_steps / total_steps, 3),
            diff_lines=sum(a["text"] != b["text"] for a, b in zip(ref, obs)),
            max_step_conf_err=round(float(np.max(np.abs(ref_conf - obs_conf))), 6),
            max_line_conf_err=round(float(np.max(np.abs(ref_lconf - obs_lconf))), 6),
        )

    if ONNX_PATH is None or not ONNX_PATH.is_file():
        raise FileNotFoundError(
            "HAA_V6_TINY_DIR must point to a directory containing rec.onnx for ORT benchmark"
        )
    artifacts = dict(
        dll_bytes=DLL_PATH.stat().st_size,
        dll_kib=round(DLL_PATH.stat().st_size / 1024.0, 2),
        fp16_bytes=FP16_PATH.stat().st_size,
        fp16_mib=round(FP16_PATH.stat().st_size / 1048576.0, 3),
        fp32_bytes=FP32_PATH.stat().st_size,
        fp32_mib=round(FP32_PATH.stat().st_size / 1048576.0, 3),
        onnx_bytes=ONNX_PATH.stat().st_size,
        onnx_mib=round(ONNX_PATH.stat().st_size / 1048576.0, 3),
    )

    report = dict(rounds=rounds, artifacts=artifacts, summary=summary, runs=runs)
    (BUILD / "bench_summary.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    print("\n=== Artifacts ===")
    print(
        f"DLL: {artifacts['dll_bytes']:,} B ({artifacts['dll_kib']} KiB) | "
        f"FP16: {artifacts['fp16_bytes']:,} B ({artifacts['fp16_mib']} MiB) | "
        f"FP32: {artifacts['fp32_bytes']:,} B ({artifacts['fp32_mib']} MiB) | "
        f"ONNX: {artifacts['onnx_bytes']:,} B ({artifacts['onnx_mib']} MiB)"
    )
    print("\n=== 3-Round Median Comparison ===")
    hdr = f"{'Protocol':<20} {'OK':>6} {'p50(ms)':>8} {'p95(ms)':>8} {'3box(ms)':>9} {'Load(ms)':>9} {'Priv(MiB)':>10} {'Steps%':>8} {'MaxLineErr':>11}"
    print(hdr)
    print("-" * len(hdr))
    for p in protocols:
        s = summary[p]
        print(
            f"{p:<20} {s['success']:>2}/{s['lines']:<3} {s['p50_ms']:>8.3f} {s['p95_ms']:>8.3f} "
            f"{s['three_box_p50_ms']:>9.3f} {s['load_ms']:>9.2f} {s['private_delta_mib']:>10.2f} "
            f"{s['step_match_pct']:>7.2f}% {s['max_line_conf_err']:>11.6f}"
        )


if __name__ == "__main__":
    if len(sys.argv) >= 3 and sys.argv[1] == "worker":
        run_worker(sys.argv[2])
    else:
        n_rounds = int(sys.argv[1]) if len(sys.argv) >= 2 else 3
        run_compare(n_rounds)

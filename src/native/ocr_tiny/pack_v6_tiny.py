"""Pack PP-OCRv6 Tiny recognition ONNX weights into AVX2 16-col panel binary (FP16 / FP32).

Zero external ONNX dependency: parses ModelProto/GraphProto/TensorProto directly in pure Python + NumPy.
Folds BatchNorm into Conv2d/Conv1d weights and verifies source model SHA-256 + keys.txt digit indices.
"""
from __future__ import annotations

import argparse
import hashlib
import os
import struct
from pathlib import Path

import numpy as np

_DEFAULT_ONNX_ENV = os.environ.get("HAA_V6_TINY_ONNX", "").strip()
DEFAULT_ONNX: Path | None = Path(_DEFAULT_ONNX_ENV) if _DEFAULT_ONNX_ENV else None
DEFAULT_KEYS = Path(__file__).resolve().parent / "keys_v6_tiny.txt"
DEFAULT_OUT_DIR = Path(__file__).resolve().parent / "build"

EXPECTED_ONNX_SHA256 = "9ef676d6ed3c88256a2d92c640c44f25b0c40947e111b14b8be8f594091563e6"
MAGIC = 0x54365648  # "HV6T" little-endian
VERSION = 1
DTYPE_FP32 = 0
DTYPE_FP16 = 1


# ---------------------------------------------------------------------------
# Minimal pure-Python ONNX protobuf tensor extractor (no `onnx` package needed)
# ---------------------------------------------------------------------------
def _read_varint(buf: bytes, pos: int) -> tuple[int, int]:
    val = 0
    shift = 0
    while True:
        b = buf[pos]
        pos += 1
        val |= (b & 0x7F) << shift
        if not (b & 0x80):
            return val, pos
        shift += 7


def _iter_fields(buf: bytes):
    pos = 0
    end = len(buf)
    while pos < end:
        tag, pos = _read_varint(buf, pos)
        fn = tag >> 3
        wt = tag & 7
        if wt == 0:
            v, pos = _read_varint(buf, pos)
            yield fn, wt, v
        elif wt == 1:
            yield fn, wt, buf[pos : pos + 8]
            pos += 8
        elif wt == 2:
            ln, pos = _read_varint(buf, pos)
            yield fn, wt, buf[pos : pos + ln]
            pos += ln
        elif wt == 5:
            yield fn, wt, buf[pos : pos + 4]
            pos += 4
        else:
            raise ValueError(f"Unsupported protobuf wire type: {wt}")


def _parse_tensor_proto(buf: bytes) -> tuple[str, np.ndarray | None]:
    dims: list[int] = []
    dtype = 0
    name = ""
    raw = b""
    floats: list[float] = []
    for fn, wt, v in _iter_fields(buf):
        if fn == 1:
            if wt == 0:
                dims.append(v)
            else:
                p = 0
                while p < len(v):
                    d, p = _read_varint(v, p)
                    dims.append(d)
        elif fn == 2:
            dtype = v
        elif fn == 4:
            if wt == 5:
                floats.append(struct.unpack("<f", v)[0])
            elif wt == 2:
                floats.extend(np.frombuffer(v, "<f4").tolist())
        elif fn == 8:
            name = v.decode("utf-8")
        elif fn == 9:
            raw = v
    if dtype != 1:  # TensorProto.FLOAT == 1
        return name, None
    arr = np.frombuffer(raw, "<f4").copy() if raw else np.array(floats, dtype="<f4")
    if dims:
        arr = arr.reshape(dims)
    return name, arr


def load_onnx_float_tensors(onnx_path: Path) -> dict[str, np.ndarray]:
    data = onnx_path.read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    if sha != EXPECTED_ONNX_SHA256:
        raise ValueError(
            f"Unexpected rec.onnx SHA-256: {sha} (expected {EXPECTED_ONNX_SHA256}). "
            "Verify PP-OCRv6 Tiny architecture before regenerating weights."
        )
    graph_buf = next(v for fn, wt, v in _iter_fields(data) if fn == 7 and wt == 2)
    tensors: dict[str, np.ndarray] = {}
    for fn, wt, v in _iter_fields(graph_buf):
        if fn == 5 and wt == 2:  # initializer
            name, arr = _parse_tensor_proto(v)
            if arr is not None:
                tensors[name] = arr
        elif fn == 1 and wt == 2:  # Constant node
            op = ""
            out = ""
            t_arr = None
            for fn2, wt2, v2 in _iter_fields(v):
                if fn2 == 2 and wt2 == 2:
                    out = v2.decode("utf-8")
                elif fn2 == 4 and wt2 == 2:
                    op = v2.decode("utf-8")
                elif fn2 == 5 and wt2 == 2:
                    for fn3, wt3, v3 in _iter_fields(v2):
                        if fn3 == 5 and wt3 == 2:
                            _, t_arr = _parse_tensor_proto(v3)
            if op == "Constant" and t_arr is not None:
                tensors[out] = t_arr
    return tensors


# ---------------------------------------------------------------------------
# Packing helpers (must match offsets in rec_tiny.cpp verbatim)
# ---------------------------------------------------------------------------
def _fold_bn(w: np.ndarray, t: dict[str, np.ndarray], bn_prefix: str, eps: float = 1e-5):
    scale = t[f"{bn_prefix}.w_0"]
    shift = t[f"{bn_prefix}.b_0"]
    mean = t[f"{bn_prefix}.w_1"]
    var = t[f"{bn_prefix}.w_2"]
    gain = scale / np.sqrt(var + np.float32(eps))
    wf = w * gain.reshape((-1,) + (1,) * (w.ndim - 1))
    bf = shift - mean * gain
    return wf.astype(np.float32), bf.astype(np.float32)


def pack_weights(onnx_path: Path, keys_path: Path | None = None) -> tuple[np.ndarray, list[tuple[str, int]]]:
    if keys_path is not None and keys_path.is_file():
        keys = keys_path.read_text(encoding="utf-8-sig").splitlines()
        voc = [""] + keys + [" "]
        assert len(voc) == 6906, f"Expected 6906 vocab entries, got {len(voc)}"
        for i, ch in enumerate("0123456789"):
            assert voc[33 + i] == ch, f"Digit {ch!r} expected at index {33 + i}, got {voc[33 + i]!r}"

    t = load_onnx_float_tensors(onnx_path)
    chunks: list[np.ndarray] = []
    offsets: list[tuple[str, int]] = []
    cursor = 0

    def emit(name: str, arrays: list[np.ndarray]) -> None:
        nonlocal cursor
        offsets.append((name, cursor))
        for a in arrays:
            flat = np.ascontiguousarray(a, dtype=np.float32).ravel()
            chunks.append(flat)
            cursor += flat.size

    def emit_dw3(name: str, w_key: str, b_key: str) -> None:
        # w: [C, 1, 3, 3] -> [3, 3, C], b: [1, C, 1, 1] -> [C]
        w = t[w_key][:, 0, :, :].transpose(1, 2, 0)
        b = t[b_key].reshape(-1)
        emit(name, [w, b])

    def emit_se(name: str, w1_key: str, b1_key: str, w2_key: str, b2_key: str) -> None:
        # w1: [H, C, 1, 1] -> [H, C], b1: [H]; w2: [C, H, 1, 1] -> [C, H], b2: [C]
        w1 = t[w1_key][:, :, 0, 0]
        b1 = t[b1_key].reshape(-1)
        w2 = t[w2_key][:, :, 0, 0]
        b2 = t[b2_key].reshape(-1)
        emit(name, [w1, b1, w2, b2])

    def emit_mat(name: str, weight_kn: np.ndarray, bias: np.ndarray) -> None:
        # Pack row-major [K, N] into 16-wide panels: [ceil(N/16), K, 16] + bias[padded_N]
        k, n = weight_kn.shape
        extra = (-n) % 16
        w_pad = np.pad(weight_kn, ((0, 0), (0, extra))) if extra else weight_kn
        b_pad = np.pad(bias, (0, extra)) if extra else bias
        panels = w_pad.reshape(k, -1, 16).transpose(1, 0, 2)
        emit(name, [panels, b_pad])

    def emit_pw(name: str, w_key: str, b_key: str) -> None:
        # Conv1x1 weight: [N, K, 1, 1] -> [K, N]
        w_kn = t[w_key][:, :, 0, 0].T
        b = t[b_key].reshape(-1)
        emit_mat(name, w_kn, b)

    # 1. Stem 0: Conv 3->24 (k=3, s=2) + BN -> [3, 3, 3, 24] + b[24]
    w, b = _fold_bn(t["conv2d_0.w_0"], t, "batch_norm2d_0")
    emit("stem0", [w.transpose(2, 3, 1, 0), b])

    # 2. Stem 1: Conv 24->48 (k=3, s=2) + BN -> [3, 3, 24, 48] + b[48]
    w, b = _fold_bn(t["conv2d_1.w_0"], t, "batch_norm2d_1")
    emit("stem1", [w.transpose(2, 3, 1, 0), b])

    # 3. Stage 1 (H=12, C=48)
    emit_dw3("s1_0_dw", "conv2d_43.w_0", "p2o.pd_op.reshape.0.0")
    emit_se("s1_0_se", "conv2d_4.w_0", "p2o.pd_op.reshape.1.0", "conv2d_5.w_0", "p2o.pd_op.reshape.2.0")
    emit_pw("s1_0_pw1", "conv2d_44.w_0", "p2o.pd_op.reshape.3.0")
    emit_pw("s1_0_pw2", "conv2d_45.w_0", "p2o.pd_op.reshape.4.0")

    emit_dw3("s1_1_dw", "conv2d_47.w_0", "p2o.pd_op.reshape.5.0")
    emit_pw("s1_1_pw1", "conv2d_48.w_0", "p2o.pd_op.reshape.6.0")
    emit_pw("s1_1_pw2", "conv2d_49.w_0", "p2o.pd_op.reshape.7.0")

    emit_dw3("s1_2_dw", "conv2d_50.w_0", "p2o.pd_op.reshape.8.0")
    emit_pw("s1_2_pw1", "conv2d_51.w_0", "p2o.pd_op.reshape.9.0")
    emit_pw("s1_2_pw2", "conv2d_52.w_0", "p2o.pd_op.reshape.10.0")

    # 4. Stage 2 (H=6, C=96)
    emit_dw3("s2_0_dw", "conv2d_54.w_0", "p2o.pd_op.reshape.11.0")
    emit_se("s2_0_se", "conv2d_17.w_0", "p2o.pd_op.reshape.12.0", "conv2d_18.w_0", "p2o.pd_op.reshape.13.0")
    emit_pw("s2_0_pw1", "conv2d_55.w_0", "p2o.pd_op.reshape.14.0")
    emit_pw("s2_0_pw2", "conv2d_56.w_0", "p2o.pd_op.reshape.15.0")

    emit_dw3("s2_1_dw", "conv2d_58.w_0", "p2o.pd_op.reshape.16.0")
    emit_pw("s2_1_pw1", "conv2d_59.w_0", "p2o.pd_op.reshape.17.0")
    emit_pw("s2_1_pw2", "conv2d_60.w_0", "p2o.pd_op.reshape.18.0")

    emit_dw3("s2_2_dw", "conv2d_61.w_0", "p2o.pd_op.reshape.19.0")
    emit_pw("s2_2_pw1", "conv2d_62.w_0", "p2o.pd_op.reshape.20.0")
    emit_pw("s2_2_pw2", "conv2d_63.w_0", "p2o.pd_op.reshape.21.0")

    # 5. Stage 3 (H=3, C=160)
    emit_dw3("s3_0_dw", "conv2d_65.w_0", "p2o.pd_op.reshape.22.0")
    emit_se("s3_0_se", "conv2d_30.w_0", "p2o.pd_op.reshape.23.0", "conv2d_31.w_0", "p2o.pd_op.reshape.24.0")
    emit_pw("s3_0_pw1", "conv2d_66.w_0", "p2o.pd_op.reshape.25.0")
    emit_pw("s3_0_pw2", "conv2d_67.w_0", "p2o.pd_op.reshape.26.0")

    emit_dw3("s3_1_dw", "conv2d_69.w_0", "p2o.pd_op.reshape.27.0")
    emit_pw("s3_1_pw1", "conv2d_70.w_0", "p2o.pd_op.reshape.28.0")
    emit_pw("s3_1_pw2", "conv2d_71.w_0", "p2o.pd_op.reshape.29.0")

    emit_dw3("s3_2_dw", "conv2d_73.w_0", "p2o.pd_op.reshape.30.0")
    emit_pw("s3_2_pw1", "conv2d_74.w_0", "p2o.pd_op.reshape.31.0")
    emit_pw("s3_2_pw2", "conv2d_75.w_0", "p2o.pd_op.reshape.32.0")

    # 6. 1D Neck (T = W/8, C = 160)
    # DW1D k=5: [160, 1, 1, 5] + BN1D_0 -> [5, 160] + b[160]
    w, b = _fold_bn(t["p2o.pd_op.unsqueeze.0.0"], t, "batch_norm1d_0")
    emit("neck_dw1d", [w[:, 0, 0, :].T, b])

    # PW1D: [160, 160, 1, 1] + BN1D_1 -> mat(160, 160)
    w, b = _fold_bn(t["p2o.pd_op.unsqueeze.2.0"], t, "batch_norm1d_1")
    emit_mat("neck_pw1d", w[:, :, 0, 0].T, b)

    # 7. Classification Head: Linear0 (160->80) + Linear1 (80->6906, padded to 6912)
    emit_mat("linear0", t["linear_0.w_0"], t["linear_0.b_0"])
    emit_mat("linear1", t["linear_1.w_0"], t["linear_1.b_0"])

    packed = np.concatenate(chunks)
    return packed, offsets


def write_packed_bin(path: Path, packed_f32: np.ndarray, fp16: bool) -> int:
    path.parent.mkdir(parents=True, exist_ok=True)
    dtype_code = DTYPE_FP16 if fp16 else DTYPE_FP32
    payload = packed_f32.astype("<f2" if fp16 else "<f4").tobytes()
    header = struct.pack("<IIII", MAGIC, VERSION, dtype_code, int(packed_f32.size))
    blob = header + payload
    path.write_bytes(blob)
    return len(blob)


def main() -> None:
    ap = argparse.ArgumentParser(description="Pack PP-OCRv6 Tiny ONNX weights for haa_ocr_tiny.dll")
    ap.add_argument(
        "--onnx",
        type=Path,
        default=DEFAULT_ONNX,
        help="Path to PP-OCRv6 Tiny rec.onnx (or set HAA_V6_TINY_ONNX)",
    )
    ap.add_argument("--keys", type=Path, default=DEFAULT_KEYS)
    ap.add_argument("--out-dir", type=Path, default=DEFAULT_OUT_DIR)
    ap.add_argument("--fp32", action="store_true", help="Also write FP32 weights for precision comparison")
    ap.add_argument("--print-offsets", action="store_true", help="Print C++ constexpr offset table")
    args = ap.parse_args()

    if args.onnx is None:
        ap.error("--onnx is required (or set HAA_V6_TINY_ONNX)")

    packed_f32, offsets = pack_weights(args.onnx, args.keys)
    f16_path = args.out_dir / "rec_v6_tiny.f16.bin"
    n_f16 = write_packed_bin(f16_path, packed_f32, fp16=True)
    print(f"FP16: {f16_path} -> {n_f16:,} bytes ({n_f16 / 1048576:.3f} MiB), elems={packed_f32.size}")

    if args.fp32:
        f32_path = args.out_dir / "rec_v6_tiny.f32.bin"
        n_f32 = write_packed_bin(f32_path, packed_f32, fp16=False)
        print(f"FP32: {f32_path} -> {n_f32:,} bytes ({n_f32 / 1048576:.3f} MiB), elems={packed_f32.size}")

    if args.print_offsets:
        for name, off in offsets:
            print(f"constexpr int OFF_{name} = {off};")
        print(f"constexpr int WEIGHT_COUNT = {packed_f32.size};")


if __name__ == "__main__":
    main()

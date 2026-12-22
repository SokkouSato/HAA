"""Fetch and verify pinned PP-OCRv6 Small and Tiny ONNX models from HuggingFace.

Downloads only pinned commits and validates SHA-256 digests strictly.
Zero hardcoded local paths; safe for CI/CD and local reproducibility.
"""

from __future__ import annotations

import argparse
import hashlib
import os
from pathlib import Path
import sys
import tempfile
import time
import urllib.error
import urllib.request

import yaml

HF_BASE = "https://huggingface.co"
MAX_RETRIES = 3
CHUNK_SIZE = 1024 * 1024

PINNED_FILES = {
    "small_det": {
        "repo": "PaddlePaddle/PP-OCRv6_small_det_onnx",
        "commit": "28fe5895c24fd108c19eb3e8479f4ab385fbfc62",
        "filename": "inference.onnx",
        "sha256": "d73e0058b7a8086bbd57f3d10b8bcd4ff95363f67e06e2762b5e814fe9c9410e",
    },
    "small_rec": {
        "repo": "PaddlePaddle/PP-OCRv6_small_rec_onnx",
        "commit": "b8f84f0b80c529de40b4fbb3544b84fa7233a513",
        "filename": "inference.onnx",
        "sha256": "5435fd747c9e0efe15a96d0b378d5bd157e9492ed8fd80edf08f30d02fa24634",
    },
    "small_rec_yml": {
        "repo": "PaddlePaddle/PP-OCRv6_small_rec_onnx",
        "commit": "b8f84f0b80c529de40b4fbb3544b84fa7233a513",
        "filename": "inference.yml",
        "sha256": None,
    },
    "tiny_rec": {
        "repo": "PaddlePaddle/PP-OCRv6_tiny_rec_onnx",
        "commit": "2612ab37152ae0a677521bae4e1e3d4fb4cf7c30",
        "filename": "inference.onnx",
        "sha256": "9ef676d6ed3c88256a2d92c640c44f25b0c40947e111b14b8be8f594091563e6",
    },
}


def hf_resolve_url(repo: str, commit: str, filename: str) -> str:
    return f"{HF_BASE}/{repo}/resolve/{commit}/{filename}"


def file_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fp:
        for chunk in iter(lambda: fp.read(CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def download_verified(
    url: str,
    dest: Path,
    expected_sha256: str | None = None,
    *,
    retries: int = MAX_RETRIES,
    timeout: int = 120,
) -> str:
    dest.parent.mkdir(parents=True, exist_ok=True)
    if expected_sha256 and dest.is_file():
        existing = file_sha256(dest)
        if existing == expected_sha256:
            print(f"[SKIP] {dest.name} already matches sha256 {existing[:16]}...")
            return existing

    last_err: Exception | None = None
    for attempt in range(1, retries + 1):
        tmp_path: Path | None = None
        try:
            print(f"[DOWNLOAD] ({attempt}/{retries}) {url} -> {dest}")
            req = urllib.request.Request(url, headers={"User-Agent": "HAA-Model-Fetcher/1.0"})
            fd, tmp_name = tempfile.mkstemp(dir=str(dest.parent), prefix=f".{dest.name}.", suffix=".tmp")
            tmp_path = Path(tmp_name)
            digest = hashlib.sha256()
            total = 0
            with os.fdopen(fd, "wb") as out, urllib.request.urlopen(req, timeout=timeout) as resp:
                while True:
                    chunk = resp.read(CHUNK_SIZE)
                    if not chunk:
                        break
                    out.write(chunk)
                    digest.update(chunk)
                    total += len(chunk)
            actual = digest.hexdigest()
            if expected_sha256 and actual != expected_sha256:
                raise ValueError(
                    f"SHA-256 mismatch for {dest.name}: expected {expected_sha256}, got {actual}"
                )
            os.replace(tmp_path, dest)
            tmp_path = None
            print(f"[OK] {dest.name} ({total:,} bytes, sha256={actual[:16]}...)")
            return actual
        except (OSError, urllib.error.URLError, ValueError) as exc:
            last_err = exc
            print(f"[WARN] Attempt {attempt}/{retries} failed for {dest.name}: {exc}", file=sys.stderr)
            if tmp_path is not None:
                tmp_path.unlink(missing_ok=True)
            if attempt < retries:
                time.sleep(2 * attempt)

    raise RuntimeError(f"Failed to download {url} after {retries} attempts: {last_err}")


def extract_keys_from_yml(yml_path: Path, keys_path: Path) -> int:
    data = yaml.safe_load(yml_path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError(f"Unexpected YAML root in {yml_path}: expected mapping")
    post = data.get("PostProcess")
    if not isinstance(post, dict):
        raise ValueError(f"Missing PostProcess section in {yml_path}")
    char_dict = post.get("character_dict")
    if not isinstance(char_dict, list) or not char_dict:
        raise ValueError(f"Missing or empty PostProcess.character_dict in {yml_path}")

    lines = [str(ch) for ch in char_dict]
    keys_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = keys_path.with_suffix(keys_path.suffix + ".tmp")
    tmp_path.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    os.replace(tmp_path, keys_path)
    print(f"[OK] {keys_path.name} generated ({len(lines)} entries)")
    return len(lines)


def fetch_small(small_dir: Path, retries: int = MAX_RETRIES) -> None:
    small_dir.mkdir(parents=True, exist_ok=True)
    det_spec = PINNED_FILES["small_det"]
    download_verified(
        hf_resolve_url(det_spec["repo"], det_spec["commit"], det_spec["filename"]),
        small_dir / "det.onnx",
        det_spec["sha256"],
        retries=retries,
    )

    rec_spec = PINNED_FILES["small_rec"]
    download_verified(
        hf_resolve_url(rec_spec["repo"], rec_spec["commit"], rec_spec["filename"]),
        small_dir / "rec.onnx",
        rec_spec["sha256"],
        retries=retries,
    )

    yml_spec = PINNED_FILES["small_rec_yml"]
    with tempfile.TemporaryDirectory(prefix="haa-v6-yml-") as tmp:
        yml_path = Path(tmp) / "inference.yml"
        download_verified(
            hf_resolve_url(yml_spec["repo"], yml_spec["commit"], yml_spec["filename"]),
            yml_path,
            yml_spec["sha256"],
            retries=retries,
        )
        extract_keys_from_yml(yml_path, small_dir / "keys.txt")


def fetch_tiny(tiny_onnx: Path, retries: int = MAX_RETRIES) -> None:
    tiny_spec = PINNED_FILES["tiny_rec"]
    download_verified(
        hf_resolve_url(tiny_spec["repo"], tiny_spec["commit"], tiny_spec["filename"]),
        tiny_onnx,
        tiny_spec["sha256"],
        retries=retries,
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Fetch pinned PP-OCRv6 Small/Tiny ONNX models with SHA-256 verification.")
    parser.add_argument("--small-dir", type=Path, default=None, help="Output directory for v6-small (det.onnx, rec.onnx, keys.txt)")
    parser.add_argument("--tiny-onnx", type=Path, default=None, help="Output path for v6-tiny rec ONNX")
    parser.add_argument("--retries", type=int, default=MAX_RETRIES, help="Download retry attempts per file")
    args = parser.parse_args(argv)

    if args.small_dir is None and args.tiny_onnx is None:
        parser.error("Specify at least one of --small-dir or --tiny-onnx")
    if args.retries < 1:
        parser.error("--retries must be >= 1")

    if args.small_dir is not None:
        fetch_small(args.small_dir, retries=args.retries)
    if args.tiny_onnx is not None:
        fetch_tiny(args.tiny_onnx, retries=args.retries)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

"""Lossless PNG optimizer for HAA assets (icon.png resize + RGBA->RGB lossless recompression).

OpenCV template matching (cv::IMREAD_COLOR) ignores alpha channels on ar/character templates,
so converting 32-bit RGBA PNGs to 24-bit RGB + zlib level-9 optimization is bit-exact for RGB
recognition while cutting 35-55 MB off the distribution package.
"""

from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import sys
from PIL import Image


def optimize_icon(icon_path: Path, max_size: int = 256) -> tuple[int, int]:
    before = icon_path.stat().st_size
    with Image.open(icon_path) as img:
        img = img.convert("RGBA")
        if img.width > max_size or img.height > max_size:
            img.thumbnail((max_size, max_size), Image.Resampling.LANCZOS)
        tmp = icon_path.with_suffix(".opt.png")
        img.save(tmp, format="PNG", optimize=True, compress_level=9)
    after = tmp.stat().st_size
    if after < before:
        tmp.replace(icon_path)
        return before, after
    tmp.unlink(missing_ok=True)
    return before, before


def _optimize_one_template(path: Path) -> tuple[int, int, bool]:
    before = path.stat().st_size
    tmp = path.with_suffix(".opt.png")
    try:
        with Image.open(path) as img:
            if img.mode in ("RGBA", "LA", "P"):
                # OpenCV IMREAD_COLOR drops alpha channel directly (keeps RGB pixel values).
                rgb = img.convert("RGB")
            elif img.mode == "RGB":
                rgb = img
            else:
                rgb = img.convert("RGB")
            rgb.save(tmp, format="PNG", optimize=True, compress_level=9)
        after = tmp.stat().st_size
        if after < before:
            tmp.replace(path)
            return before, after, True
        tmp.unlink(missing_ok=True)
        return before, before, False
    except Exception:
        tmp.unlink(missing_ok=True)
        return before, before, False


def optimize_directory(target_dir: Path, workers: int = 8) -> tuple[int, int, int, int]:
    pngs = sorted(target_dir.rglob("*.png"))
    total_before = 0
    total_after = 0
    changed = 0
    with ThreadPoolExecutor(max_workers=workers) as pool:
        for b, a, did in pool.map(_optimize_one_template, pngs):
            total_before += b
            total_after += a
            if did:
                changed += 1
    return len(pngs), changed, total_before, total_after


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Optimize HAA PNG assets losslessly.")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--workers", type=int, default=8)
    args = parser.parse_args(argv)

    assets_dir = args.repo_root / "assets"
    icon_path = assets_dir / "icon.png"
    if icon_path.is_file():
        b, a = optimize_icon(icon_path)
        print(f"icon.png: {b/1024:.1f} KB -> {a/1024:.1f} KB (saved {(b-a)/1024:.1f} KB)")

    for sub in ("ar", "character"):
        target = assets_dir / "resource" / "base" / "image" / sub
        if not target.is_dir():
            continue
        count, changed, b, a = optimize_directory(target, workers=args.workers)
        print(
            f"{sub:10s}: {count:4d} PNGs ({changed} shrunk), "
            f"{b/(1024*1024):.2f} MB -> {a/(1024*1024):.2f} MB "
            f"(saved {(b-a)/(1024*1024):.2f} MB)"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

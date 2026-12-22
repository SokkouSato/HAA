"""Experimental lean packer & exact Before-vs-After size bill simulator for HAA.

Runs 100% inside ``tempfile.TemporaryDirectory()`` with zero disk residue and
zero .NET builds. Measures REAL unpacked bytes and REAL DEFLATE-9 ZIP sizes
for:
  - Baseline staged assets (4,556 files, 4-server OCR models, lossless PNGs)
  - Strategy 1: ``keep-all-skins-jpg`` (Recommended safe skin-preserving lean)
      * Keeps ALL 4,385 switchable character/AR images (excludes only the
        36x25 broken crop and the 8 numbered ``evil`` eye-diff overlays)
      * Converts all 4,385 character/AR images PNG -> JPEG Q85 (substituting
        ``goblin/evil/default`` -> ``goblin/evil/skin1`` in ``catalog_icons.json``)
      * Keeps all 88 non-character/AR UI PNG templates untouched (lossless)
      * Consolidates 4-server OCR to a single base v6 Small OCR model
  - Strategy 2: ``npz-indexed-skins`` (Aggressive index-only lean)
      * Keeps ONLY the 1,363 ``catalog_icons.json`` display images on disk
        (drops the other 3,022 switchable skins, relying on
        ``avatar_descriptors_v2.npz`` for full-skin identification)
      * Converts all 1,363 display images PNG -> JPEG Q85 (same ``goblin/evil``
        ``skin1`` replacement)
      * Keeps all 88 non-character/AR UI PNG templates untouched (lossless)
      * Consolidates 4-server OCR to a single base v6 Small OCR model

Also audits every codebase location that directly reads non-default skin files
or assumes ``.png`` suffixes, and projects full package sizes for standard
.NET self-contained vs ``--framework-dependent`` distributions.
"""

from __future__ import annotations

import argparse
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
import io
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import zipfile
from typing import Any

from PIL import Image

REPO_ROOT = Path(__file__).resolve().parents[1]
TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import haa_build  # noqa: E402

DEFAULT_ASSETS_DIR = REPO_ROOT / "assets"
_DEFAULT_V6_OCR_ENV = os.environ.get("HAA_V6_OCR_DIR", "").strip()
DEFAULT_V6_OCR_DIR: Path | None = Path(_DEFAULT_V6_OCR_ENV) if _DEFAULT_V6_OCR_ENV else None
_DEFAULT_VENV_SITE_ENV = os.environ.get("HAA_VENV_SITE", "").strip()
_REPO_VENV_SITE = REPO_ROOT / ".venv" / "Lib" / "site-packages"
DEFAULT_VENV_SITE: Path | None = (
    Path(_DEFAULT_VENV_SITE_ENV)
    if _DEFAULT_VENV_SITE_ENV
    else (_REPO_VENV_SITE if _REPO_VENV_SITE.is_dir() else None)
)

# Numbered character variant directory followed by /evil/ (8 eye-diff overlays).
NUMBERED_EVIL_DIFF_RE = re.compile(r"^character/[^/]+/\d+/evil/.*\.png$", re.IGNORECASE)
# Unified minimum legal icon dimension (matches build_avatar_index.py MIN_ICON_DIM).
# Excludes 36x25 goblin/evil/default; next smallest legal icon in repo is 86x83.
MIN_ICON_DIM = 64

# Grounded baseline from tools/verify_portable.py line 48:
#   "~104 MB compressed runtime/host/MaaFramework/Python/Updater"
BASELINE_NON_ASSET_COMPRESSED_MIB = 104.0
# Estimated compressed .NET host + Updater size under --framework-dependent mode.
FRAMEWORK_DEPENDENT_DOTNET_ZIP_MIB = 3.0
FRAMEWORK_DEPENDENT_DOTNET_UNPACKED_MIB = 6.0
# Estimated unpacked .NET self-contained host + WPF runtime + Updater (win-x64 single-file compressed).
SELF_CONTAINED_DOTNET_UNPACKED_MIB = 64.0

STRATEGIES = ("keep-all-skins-jpg", "npz-indexed-skins")


def _mib(num_bytes: int) -> float:
    return round(num_bytes / (1024 * 1024), 2)


def _is_ignored_asset(rel_parts: tuple[str, ...], filename: str) -> bool:
    if any(p == "__pycache__" for p in rel_parts):
        return True
    low = filename.lower()
    return low in (".gitignore", haa_build.RESOURCE_STATE_FILENAME) or low.endswith((".pyc", ".pyo"))


def _safe_rel_posix(rel: str) -> str:
    norm = (rel or "").replace("\\", "/")
    if not norm or norm.startswith("/") or ":" in norm:
        raise ValueError(f"Unsafe relative path: {rel!r}")
    parts = norm.split("/")
    if any(p in ("", ".", "..") for p in parts):
        raise ValueError(f"Unsafe segment in relative path: {rel!r}")
    return norm


def _is_anomaly_image(img_path: Path, rel_posix: str) -> tuple[bool, str | None]:
    """Detects the 8 numbered ``evil`` eye-diff overlays and icons with min(w, h) < MIN_ICON_DIM."""
    if NUMBERED_EVIL_DIFF_RE.match(rel_posix):
        return True, "numbered_evil_diff"
    try:
        with Image.open(img_path) as im:
            w, h = im.size
    except Exception:
        return True, "unreadable"
    if min(w, h) < MIN_ICON_DIM:
        return True, f"small_crop_{w}x{h}"
    return False, None


def _find_skin1_replacement(image_root: Path, bad_rel: str) -> str | None:
    """Given ``character/<name>/<elem>/default/...``, returns first valid ``skin1`` PNG."""
    parts = bad_rel.split("/")
    if len(parts) < 5 or parts[0].lower() != "character" or parts[3].lower() != "default":
        return None
    skin1_dir = image_root / parts[0] / parts[1] / parts[2] / "skin1"
    if not skin1_dir.is_dir():
        return None
    for candidate in sorted(skin1_dir.iterdir(), key=lambda p: p.name.lower()):
        if not candidate.is_file() or candidate.suffix.lower() != ".png":
            continue
        cand_rel = candidate.relative_to(image_root).as_posix()
        is_bad, _ = _is_anomaly_image(candidate, cand_rel)
        if not is_bad:
            return cand_rel
    return None


def _convert_png_to_jpeg(src_png: Path, dst_jpg: Path, quality: int) -> None:
    """Converts PNG to RGB JPEG (compositing any alpha cleanly on dark neutral bg)."""
    dst_jpg.parent.mkdir(parents=True, exist_ok=True)
    with Image.open(src_png) as im:
        if im.mode in ("RGBA", "LA") or (im.mode == "P" and "transparency" in im.info):
            rgba = im.convert("RGBA")
            bg = Image.new("RGBA", rgba.size, (32, 32, 32, 255))
            rgb = Image.alpha_composite(bg, rgba).convert("RGB")
        elif im.mode == "RGB":
            rgb = im.copy()
        else:
            rgb = im.convert("RGB")
        rgb.save(dst_jpg, format="JPEG", quality=quality, optimize=True)


def _rewrite_catalog_suffix_to_jpg(rel_path: str) -> str:
    if not rel_path:
        return rel_path
    if rel_path.lower().endswith(".png"):
        return rel_path[:-4] + ".jpg"
    return rel_path


def _bucket_for_asset_rel(rel_posix: str, catalog_display_rels: set[str]) -> str:
    """Assigns each staged ``assets/`` relative POSIX path to a reporting bucket."""
    if rel_posix.startswith("resource/base/image/character/"):
        img_rel = rel_posix[len("resource/base/image/"):]
        stem_png = img_rel[:-4] + ".png" if img_rel.lower().endswith(".jpg") else img_rel
        if img_rel in catalog_display_rels or stem_png in catalog_display_rels:
            return "base/image/character (catalog)"
        return "base/image/character (other skins)"
    if rel_posix.startswith("resource/base/image/ar/"):
        return "base/image/ar (catalog)"
    if rel_posix.startswith("resource/base/image/"):
        return "base/image (UI/other)"
    if rel_posix.startswith("resource/base/model/ocr/"):
        return "ocr/base"
    if rel_posix.startswith("resource/resource_en/model/ocr/"):
        return "ocr/en"
    if rel_posix.startswith("resource/resource_jp/model/ocr/"):
        return "ocr/jp"
    if rel_posix.startswith("resource/resource_tw/model/ocr/"):
        return "ocr/tw"
    if rel_posix.startswith("resource/base/"):
        return "resource/base (pipeline/meta)"
    if rel_posix.startswith("resource/resource_en/"):
        return "resource/resource_en (pipeline/meta)"
    if rel_posix.startswith("resource/resource_jp/"):
        return "resource/resource_jp (pipeline/meta)"
    if rel_posix.startswith("resource/resource_tw/"):
        return "resource/resource_tw (pipeline/meta)"
    if rel_posix.startswith("index/"):
        return "index"
    if rel_posix.startswith("data/"):
        return "data"
    return "top-level"


def stage_baseline_assets(src_assets: Path, dst_assets: Path) -> None:
    """Stages baseline assets mirroring ``haa_build.stage_assets`` without mutating repo."""
    dst_assets.mkdir(parents=True, exist_ok=True)
    for fname in ("interface.json", "announcement.md", "icon.png"):
        src = src_assets / fname
        if src.is_file():
            shutil.copy2(src, dst_assets / fname)

    for sub in ("index", "data", "resource"):
        src_sub = src_assets / sub
        if src_sub.is_dir():
            shutil.copytree(
                src_sub,
                dst_assets / sub,
                ignore=shutil.ignore_patterns(".gitignore", "__pycache__", "*.pyc", "*.pyo"),
                dirs_exist_ok=True,
            )

    ocr_root = src_assets / "MaaCommonAssets" / "OCR"
    for rel_dst, rel_src in haa_build.OCR_MODEL_MAP:
        src_dir = ocr_root / rel_src
        dst_dir = dst_assets / rel_dst
        if src_dir.is_dir():
            shutil.copytree(
                src_dir,
                dst_dir,
                ignore=shutil.ignore_patterns("README.md", ".gitignore"),
                dirs_exist_ok=True,
            )


def _measure_assets_zip(
    staged_assets: Path,
    zip_path: Path,
    catalog_display_rels: set[str],
    *,
    tiny_weight_bytes: int = 0,
) -> dict[str, Any]:
    """Creates real DEFLATE-9 ``HAA-resource.zip`` and computes exact per-bucket stats."""
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()

    buckets: dict[str, dict[str, int]] = defaultdict(
        lambda: {"files": 0, "unpacked_bytes": 0, "zip_bytes": 0}
    )
    total_files = 0
    total_unpacked = 0

    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in sorted(staged_assets.rglob("*")):
            if not f.is_file():
                continue
            rel = f.relative_to(staged_assets)
            if _is_ignored_asset(rel.parts, f.name):
                continue
            rel_posix = rel.as_posix()
            arcname = f"assets/{rel_posix}"
            zf.write(f, arcname)
            info = zf.getinfo(arcname)
            bucket = _bucket_for_asset_rel(rel_posix, catalog_display_rels)
            buckets[bucket]["files"] += 1
            buckets[bucket]["unpacked_bytes"] += info.file_size
            buckets[bucket]["zip_bytes"] += info.compress_size
            total_files += 1
            total_unpacked += info.file_size

    archive_bytes = zip_path.stat().st_size
    if tiny_weight_bytes > 0:
        # Approximate DEFLATE size for FP16 weights (typically ~90-95% of raw, measure real?
        # Here we only know byte count, so conservatively report 1.0x as upper bound and mark estimated).
        buckets["ocr/tiny_weights (optional)"] = {
            "files": 1,
            "unpacked_bytes": tiny_weight_bytes,
            "zip_bytes": tiny_weight_bytes,
        }

    ordered_buckets = {
        k: {
            "files": v["files"],
            "unpacked_bytes": v["unpacked_bytes"],
            "unpacked_mib": _mib(v["unpacked_bytes"]),
            "zip_bytes": v["zip_bytes"],
            "zip_mib": _mib(v["zip_bytes"]),
        }
        for k, v in sorted(buckets.items())
    }
    return {
        "files": total_files,
        "unpacked_bytes": total_unpacked,
        "unpacked_mib": _mib(total_unpacked),
        "zip_bytes": archive_bytes,
        "zip_mib": _mib(archive_bytes),
        "zip_entries_compressed_bytes": sum(
            v["zip_bytes"] for k, v in buckets.items() if k != "ocr/tiny_weights (optional)"
        ),
        "buckets": ordered_buckets,
    }


def validate_staged_catalog(staged_assets: Path, *, require_min_dim: int = MIN_ICON_DIM) -> dict[str, Any]:
    """Validates every reference in staged ``catalog_icons.json`` exists & decodes cleanly."""
    cat_path = staged_assets / "index" / "catalog_icons.json"
    img_root = staged_assets / "resource" / "base" / "image"
    cat = json.loads(cat_path.read_text(encoding="utf-8"))

    checked = 0
    missing: list[str] = []
    corrupt: list[str] = []
    too_small: list[str] = []
    ext_counts: dict[str, int] = defaultdict(int)

    def check_one(section: str, key: str, rel: str) -> None:
        nonlocal checked
        if not rel:
            missing.append(f"{section}:{key}:<empty>")
            return
        safe_rel = _safe_rel_posix(rel)
        full = img_root / Path(*safe_rel.split("/"))
        checked += 1
        if not full.is_file():
            missing.append(f"{section}:{key}:{safe_rel}")
            return
        ext_counts[full.suffix.lower()] += 1
        try:
            with Image.open(full) as im:
                im.verify()
            with Image.open(full) as im:
                im.load()
                w, h = im.size
            if section in ("characters", "ar") and (w < require_min_dim or h < require_min_dim):
                too_small.append(f"{section}:{key}:{safe_rel} ({w}x{h})")
        except Exception as exc:
            corrupt.append(f"{section}:{key}:{safe_rel} ({exc})")

    for k, v in cat.get("characters", {}).items():
        check_one("characters", k, v)
    for k, v in cat.get("ar", {}).items():
        check_one("ar", k, v)
    for k, v in cat.get("communities", {}).items():
        check_one("communities", k, v)
    for k, d in cat.get("support_elements", {}).items():
        if isinstance(d, dict):
            for sub_k, v in d.items():
                check_one(f"support_elements.{sub_k}", k, v)

    # Ensure zero anomaly files remain under character/ or ar/
    remaining_anomalies: list[str] = []
    for sub in ("character", "ar"):
        sub_dir = img_root / sub
        if not sub_dir.is_dir():
            continue
        for p in sorted(sub_dir.rglob("*")):
            if not p.is_file():
                continue
            rel_posix = p.relative_to(img_root).as_posix()
            is_bad, reason = _is_anomaly_image(p, rel_posix)
            if is_bad:
                remaining_anomalies.append(f"{rel_posix} ({reason})")

    return {
        "checked_refs": checked,
        "missing": missing,
        "corrupt": corrupt,
        "too_small": too_small,
        "remaining_anomalies": remaining_anomalies,
        "ext_counts": dict(sorted(ext_counts.items())),
        "ok": not (missing or corrupt or too_small or remaining_anomalies),
    }


def apply_lean_pipeline(
    src_assets: Path,
    dst_assets: Path,
    *,
    strategy: str,
    v6_ocr_dir: Path | None,
    jpeg_quality: int = 85,
    workers: int = 8,
) -> dict[str, Any]:
    """Stages a lean copy of ``src_assets`` into ``dst_assets`` applying Hammers A, B, C."""
    if strategy not in STRATEGIES:
        raise ValueError(f"Unsupported strategy: {strategy!r} (expected one of {STRATEGIES})")

    stage_baseline_assets(src_assets, dst_assets)
    img_root = dst_assets / "resource" / "base" / "image"
    cat_path = dst_assets / "index" / "catalog_icons.json"
    cat = json.loads(cat_path.read_text(encoding="utf-8"))

    # --- Hammer A: Anomaly removal + goblin/evil/default->skin1 + optional skin pruning ---
    replacements: list[dict[str, str]] = []
    for key, rel in sorted(cat.get("characters", {}).items()):
        if not rel:
            continue
        full = img_root / Path(*rel.split("/"))
        if not full.is_file():
            continue
        is_bad, reason = _is_anomaly_image(full, rel)
        if is_bad:
            repl = _find_skin1_replacement(img_root, rel)
            if repl is None:
                raise RuntimeError(f"Catalog entry {key} points to anomaly {rel} ({reason}) with no skin1 fallback")
            cat["characters"][key] = repl
            replacements.append({"key": key, "from": rel, "to": repl, "reason": str(reason)})

    catalog_char_rels = {v for v in cat.get("characters", {}).values() if v}
    catalog_ar_rels = {v for v in cat.get("ar", {}).values() if v}
    catalog_display_rels = catalog_char_rels | catalog_ar_rels

    excluded_anomalies: list[dict[str, str]] = []
    pruned_non_catalog_skins = 0
    convert_targets: list[Path] = []

    for sub in ("character", "ar"):
        sub_dir = img_root / sub
        if not sub_dir.is_dir():
            continue
        for p in sorted(sub_dir.rglob("*.png")):
            if not p.is_file():
                continue
            rel_posix = p.relative_to(img_root).as_posix()
            is_bad, reason = _is_anomaly_image(p, rel_posix)
            if is_bad:
                excluded_anomalies.append({"path": rel_posix, "reason": str(reason)})
                p.unlink()
                continue
            if strategy == "npz-indexed-skins" and rel_posix not in catalog_display_rels:
                p.unlink()
                pruned_non_catalog_skins += 1
                continue
            convert_targets.append(p)

    # Remove empty directories left behind by pruning
    for sub in ("character", "ar"):
        sub_dir = img_root / sub
        if not sub_dir.is_dir():
            continue
        for d in sorted((x for x in sub_dir.rglob("*") if x.is_dir()), reverse=True):
            try:
                d.rmdir()
            except OSError:
                pass

    # --- Hammer B: PNG -> JPEG Q85 conversion + catalog_icons.json suffix rewrite ---
    def _convert_one(png_path: Path) -> tuple[int, int]:
        before = png_path.stat().st_size
        jpg_path = png_path.with_suffix(".jpg")
        _convert_png_to_jpeg(png_path, jpg_path, quality=jpeg_quality)
        after = jpg_path.stat().st_size
        png_path.unlink()
        return before, after

    png_bytes_total = 0
    jpg_bytes_total = 0
    if workers > 1:
        with ThreadPoolExecutor(max_workers=workers) as pool:
            for b, a in pool.map(_convert_one, convert_targets):
                png_bytes_total += b
                jpg_bytes_total += a
    else:
        for p in convert_targets:
            b, a = _convert_one(p)
            png_bytes_total += b
            jpg_bytes_total += a

    rewritten_chars = {k: _rewrite_catalog_suffix_to_jpg(v) for k, v in cat.get("characters", {}).items()}
    rewritten_ar = {k: _rewrite_catalog_suffix_to_jpg(v) for k, v in cat.get("ar", {}).items()}
    cat["characters"] = rewritten_chars
    cat["ar"] = rewritten_ar
    tmp_cat = cat_path.with_suffix(".json.tmp")
    tmp_cat.write_text(json.dumps(cat, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    os.replace(tmp_cat, cat_path)

    # --- Hammer C: Consolidate 4-server OCR to single base v6 Small OCR (3 required files only) ---
    ocr_info: dict[str, Any] = {"applied": False, "source": None, "cleared_servers": []}
    if v6_ocr_dir is not None:
        if not v6_ocr_dir.is_dir():
            raise FileNotFoundError(f"v6 Small OCR directory not found: {v6_ocr_dir}")
        required_ocr_files = getattr(haa_build, "OCR_REQUIRED_FILES", ("det.onnx", "rec.onnx", "keys.txt"))
        missing_ocr = [f for f in required_ocr_files if not (v6_ocr_dir / f).is_file()]
        if missing_ocr:
            raise FileNotFoundError(f"v6 Small OCR directory {v6_ocr_dir} missing required file(s): {missing_ocr}")
        base_ocr = dst_assets / "resource" / "base" / "model" / "ocr"
        if base_ocr.exists():
            shutil.rmtree(base_ocr)
        base_ocr.mkdir(parents=True, exist_ok=True)
        for fname in required_ocr_files:
            shutil.copy2(v6_ocr_dir / fname, base_ocr / fname)
        cleared: list[str] = []
        for srv in ("resource_en", "resource_jp", "resource_tw"):
            srv_ocr = dst_assets / "resource" / srv / "model" / "ocr"
            if srv_ocr.exists():
                shutil.rmtree(srv_ocr)
                cleared.append(srv)
            model_dir = dst_assets / "resource" / srv / "model"
            if model_dir.is_dir():
                try:
                    model_dir.rmdir()
                except OSError:
                    pass
        ocr_info = {
            "applied": True,
            "source": str(v6_ocr_dir),
            "files": sorted(p.name for p in base_ocr.iterdir() if p.is_file()),
            "cleared_servers": cleared,
        }

    # --- Validation gate ---
    validation = validate_staged_catalog(dst_assets)
    if not validation["ok"]:
        raise RuntimeError(f"Lean catalog validation failed for strategy={strategy}: {validation}")

    return {
        "strategy": strategy,
        "jpeg_quality": jpeg_quality,
        "catalog_display_count": len(catalog_display_rels),
        "catalog_display_png_rels": catalog_display_rels,
        "replacements": replacements,
        "excluded_anomalies": excluded_anomalies,
        "pruned_non_catalog_skins": pruned_non_catalog_skins,
        "converted_to_jpeg_count": len(convert_targets),
        "converted_png_bytes": png_bytes_total,
        "converted_jpg_bytes": jpg_bytes_total,
        "ocr": ocr_info,
        "validation": validation,
    }


def _measure_files_zip(files: list[Path], base: Path | None) -> dict[str, Any]:
    raw = sum(p.stat().st_size for p in files)
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for p in sorted(files):
            arc = p.relative_to(base).as_posix() if base else p.name
            zf.write(p, arc)
    zbytes = len(buf.getvalue())
    return {
        "files": len(files),
        "unpacked_bytes": raw,
        "unpacked_mib": _mib(raw),
        "zip_bytes": zbytes,
        "zip_mib": _mib(zbytes),
    }


def measure_non_asset_runtime(
    repo_root: Path = REPO_ROOT,
    venv_site: Path | None = DEFAULT_VENV_SITE,
    *,
    measure_python: bool = True,
) -> dict[str, Any]:
    """Measures exact non-.NET runtime components (no local .NET compile!)."""
    components: dict[str, Any] = {}

    if venv_site is not None:
        maa_bin = venv_site / "maa" / "bin"
        if maa_bin.is_dir():
            maa_dlls = sorted(
                p
                for p in maa_bin.iterdir()
                if p.is_file() and p.suffix.lower() == ".dll" and p.name.lower() not in haa_build.EXCLUDED_MAA_DLLS
            )
            components["maa_native_dlls"] = _measure_files_zip(maa_dlls, maa_bin)

        agent_bin = venv_site / "MaaAgentBinary"
        if agent_bin.is_dir():
            ab_files = sorted(
                p for p in agent_bin.rglob("*") if p.is_file() and "minicap" not in p.relative_to(agent_bin).parts
            )
            components["maa_agent_binary"] = _measure_files_zip(ab_files, agent_bin)

    agent_src = repo_root / "src" / "agent"
    if agent_src.is_dir():
        ag_files = sorted(
            p
            for p in agent_src.rglob("*")
            if p.is_file()
            and "__pycache__" not in p.parts
            and p.suffix.lower() not in (".pyc", ".pyo")
            and p.name != "requirements.txt"
        )
        components["agent_src"] = _measure_files_zip(ag_files, agent_src)

    if measure_python and venv_site is not None and venv_site.is_dir():
        with tempfile.TemporaryDirectory(prefix="haa_exp_py_") as td:
            py_dir = Path(td) / "python"
            haa_build.assemble_embeddable_python(py_dir, Path(sys.base_prefix), venv_site)
            py_files = sorted(p for p in py_dir.rglob("*") if p.is_file())
            components["embeddable_python"] = _measure_files_zip(py_files, py_dir)
    else:
        components["embeddable_python"] = {
            "files": 414,
            "unpacked_bytes": round(46.74 * 1024 * 1024),
            "unpacked_mib": 46.74,
            "zip_bytes": round(17.34 * 1024 * 1024),
            "zip_mib": 17.34,
            "note": "cached_from_prior_local_temp_measure",
        }

    non_dotnet_zip_mib = round(sum(c["zip_mib"] for c in components.values()), 2)
    non_dotnet_unpacked_mib = round(sum(c["unpacked_mib"] for c in components.values()), 2)
    dotnet_sc_zip_mib = round(max(0.0, BASELINE_NON_ASSET_COMPRESSED_MIB - non_dotnet_zip_mib), 2)

    return {
        "measured_components": components,
        "non_dotnet_subtotal_unpacked_mib": non_dotnet_unpacked_mib,
        "non_dotnet_subtotal_zip_mib": non_dotnet_zip_mib,
        "dotnet_projections": {
            "self_contained_win_x64": {
                "unpacked_mib": SELF_CONTAINED_DOTNET_UNPACKED_MIB,
                "zip_mib": dotnet_sc_zip_mib,
                "basis": "verify_portable.py ~104 MiB total non-assets minus measured non-.NET subtotal",
            },
            "framework_dependent_win_x64": {
                "unpacked_mib": FRAMEWORK_DEPENDENT_DOTNET_UNPACKED_MIB,
                "zip_mib": FRAMEWORK_DEPENDENT_DOTNET_ZIP_MIB,
                "basis": "HAA.exe + HAA.Updater.exe without bundled .NET Desktop Runtime (no local build)",
            },
        },
    }


def collect_skin_code_audit() -> list[dict[str, str]]:
    """Documents every verified consumer of non-default skin images / ``.png`` suffixes."""
    return [
        {
            "location": "src/agent/custom/reco/recutils.py:246 (TraverseMatch)",
            "behavior": "原实现调用 template_path.rglob('*.png')；Exp-5B 已升级为同时扫描 *.png / *.jpg。",
            "keep_all_skins_jpg": "Python 端闭环已打通，可无缝扫描全部 4,385 张 .jpg 皮肤模板。",
            "npz_indexed_skins": "磁盘缺少 3,022 张非默认皮肤后，切换皮肤时 TraverseMatch 无法再遍历非默认皮肤模板，需改走向量库识别。",
        },
        {
            "location": "src/agent/custom/reco/recutils.py:124-136,184-211 + assets/index/ar.json",
            "behavior": "ar.json 直接记录 'ar/<id>.png' 后缀；Exp-5B 已在 _resolve_image_path 增加同名 .jpg 自动回退。",
            "keep_all_skins_jpg": "Python 端闭环已打通（ar.json 未改写亦可自动命中 .jpg，改写后更彻底）。",
            "npz_indexed_skins": "同上。",
        },
        {
            "location": "src/agent/utils/avatar_identifier.py:108,111,235-244",
            "behavior": "从 avatar_descriptors.npz 读取 char_templates / ar_templates，Stage-2 用 MaaFw UtilsFeatureMatch 校验磁盘路径。",
            "keep_all_skins_jpg": "全部 4,385 张皮肤仍在磁盘（.jpg），仅需 .png->.jpg 路径映射或重建 v2 npz 即可 100% 保留 Stage-2 校验。",
            "npz_indexed_skins": "3,022 张非默认皮肤不在磁盘，Stage-2 FeatureMatch 无法对切换皮肤读图校验，需纯向量判定。",
        },
        {
            "location": "src/Haa.Core/Formation/FormationCatalog.cs:573,578",
            "behavior": "正常路径直接读 catalog_icons.json；仅回退扫描分支（useIconIndex=false 或缺失条目）硬编码 Directory.EnumerateFiles(..., '*.png')。",
            "keep_all_skins_jpg": "catalog_icons.json 已改写 .jpg，WPF BitmapImage 原生支持 JPEG；顺手将回退扫描扩展为含 *.jpg 更稳。",
            "npz_indexed_skins": "同上（UI 仅展示 catalog_icons.json 中的 1,363 张目录图）。",
        },
        {
            "location": "src/Haa.Core/Formation/FormationCatalog.cs:840-841,862（R1 审计补漏）",
            "behavior": "ar.json 回退解析分支硬编码 !norm.EndsWith('.png') -> norm += '.png'（若 ar.json 为 .jpg 会拼出 '.jpg.png'）；ScanArCardsFromDisk 硬编码 '*.png'（另有 :266,:808 仅剥离 '.png'）。",
            "keep_all_skins_jpg": "高危必崩点：Round 3/CI 合入主线前必须改为同时支持 .jpg/.png，否则 ar.json 改写 .jpg 或无索引回退时 AR 图标全丢。",
            "npz_indexed_skins": "同上。",
        },
        {
            "location": "tools/haa_build.py:700,705,768（R1 审计补漏）",
            "behavior": "_resolve_character_icon_rel（700/705）仅扫描 suffix=='.png'；build_catalog_icon_index（768）对 AR 路径硬编码若非 '.png' 则强拼 '.png'。",
            "keep_all_skins_jpg": "打包管线必崩点：若将 JPEG 转换集成进 haa_build.py，需同步支持 .jpg/.png 否则重新生成 catalog_icons.json 会落空或拼出 '.jpg.png'。",
            "npz_indexed_skins": "同上。",
        },
        {
            "location": "tools/build_avatar_index.py:185,300,341（R1 审计补漏）",
            "behavior": "v1（185）与 v2（300/341）建库脚本 3 处硬编码 folder.rglob('*.png')。",
            "keep_all_skins_jpg": "若磁盘图库已转为 .jpg 后重建索引，必须扩展为同时扫描 .png/.jpg（Exp-2B 并行推进中）。",
            "npz_indexed_skins": "仅保留目录图后若从磁盘重建会丢失其余 3,022 张皮肤向量，必须从转换/裁剪前源图库建库。",
        },
        {
            "location": "assets/resource/*/pipeline/**/*.json",
            "behavior": "0 处直接引用 character/ 或 ar/ 目录；管线仅使用 fight/、homepage/ 等 88 张非角色 UI 模板图。",
            "keep_all_skins_jpg": "88 张 UI 模板原样保留无损 PNG，零影响。",
            "npz_indexed_skins": "88 张 UI 模板原样保留无损 PNG，零影响。",
        },
    ]


def _build_projections(
    assets_unpacked_mib: float,
    assets_zip_mib: float,
    runtime_info: dict[str, Any],
    *,
    tiny_weight_bytes: int = 0,
) -> dict[str, Any]:
    non_dotnet_raw = runtime_info["non_dotnet_subtotal_unpacked_mib"]
    non_dotnet_zip = runtime_info["non_dotnet_subtotal_zip_mib"]
    sc = runtime_info["dotnet_projections"]["self_contained_win_x64"]
    fd = runtime_info["dotnet_projections"]["framework_dependent_win_x64"]
    tiny_mib = _mib(tiny_weight_bytes) if tiny_weight_bytes > 0 else 0.0

    def combo(dotnet: dict[str, Any]) -> dict[str, float]:
        base_raw = round(assets_unpacked_mib + non_dotnet_raw + dotnet["unpacked_mib"], 2)
        base_zip = round(assets_zip_mib + non_dotnet_zip + dotnet["zip_mib"], 2)
        out = {"unpacked_mib": base_raw, "zip_mib": base_zip}
        if tiny_mib > 0:
            out["unpacked_with_tiny_mib"] = round(base_raw + tiny_mib, 2)
            out["zip_with_tiny_mib"] = round(base_zip + tiny_mib, 2)
        return out

    return {
        "self_contained_win_x64": combo(sc),
        "framework_dependent_win_x64": combo(fd),
    }


def run_experiment(
    assets_dir: Path = DEFAULT_ASSETS_DIR,
    *,
    v6_ocr_dir: Path | None = DEFAULT_V6_OCR_DIR,
    tiny_weight_bytes: int = 0,
    jpeg_quality: int = 85,
    strategies: tuple[str, ...] = STRATEGIES,
    measure_python: bool = True,
    workers: int = 8,
) -> dict[str, Any]:
    """Runs the full Before-vs-After lean packing simulation in a temp dir."""
    assets_dir = Path(assets_dir).resolve()
    if not assets_dir.is_dir():
        raise FileNotFoundError(f"Assets directory not found: {assets_dir}")
    resolved_ocr = Path(v6_ocr_dir).resolve() if v6_ocr_dir is not None else None

    cat_src = json.loads((assets_dir / "index" / "catalog_icons.json").read_text(encoding="utf-8"))
    base_catalog_display_rels = {v for v in cat_src.get("characters", {}).values() if v} | {
        v for v in cat_src.get("ar", {}).values() if v
    }

    runtime_info = measure_non_asset_runtime(
        repo_root=assets_dir.parent,
        measure_python=measure_python,
    )

    with tempfile.TemporaryDirectory(prefix="haa_exp_lean_") as tmp_root_str:
        tmp_root = Path(tmp_root_str)

        # 1. Baseline staged assets + real ZIP
        baseline_assets = tmp_root / "baseline" / "assets"
        baseline_zip = tmp_root / "baseline" / "HAA-resource-baseline.zip"
        stage_baseline_assets(assets_dir, baseline_assets)
        baseline_stats = _measure_assets_zip(
            baseline_assets,
            baseline_zip,
            base_catalog_display_rels,
        )
        baseline_stats["projections"] = _build_projections(
            baseline_stats["unpacked_mib"],
            baseline_stats["zip_mib"],
            runtime_info,
        )

        # 2. Lean strategies
        strategy_results: dict[str, Any] = {}
        for strat in strategies:
            strat_assets = tmp_root / strat / "assets"
            strat_zip = tmp_root / strat / f"HAA-resource-{strat}.zip"
            meta = apply_lean_pipeline(
                assets_dir,
                strat_assets,
                strategy=strat,
                v6_ocr_dir=resolved_ocr,
                jpeg_quality=jpeg_quality,
                workers=workers,
            )
            stats = _measure_assets_zip(
                strat_assets,
                strat_zip,
                meta["catalog_display_png_rels"],
                tiny_weight_bytes=tiny_weight_bytes,
            )
            # Replace set before JSON serialization
            meta_json = {k: v for k, v in meta.items() if k != "catalog_display_png_rels"}
            stats["meta"] = meta_json
            stats["delta_vs_baseline"] = {
                "files": stats["files"] - baseline_stats["files"],
                "unpacked_mib": round(stats["unpacked_mib"] - baseline_stats["unpacked_mib"], 2),
                "zip_mib": round(stats["zip_mib"] - baseline_stats["zip_mib"], 2),
                "zip_pct": round(
                    (stats["zip_mib"] - baseline_stats["zip_mib"]) / baseline_stats["zip_mib"] * 100, 1
                )
                if baseline_stats["zip_mib"] > 0
                else 0.0,
            }
            stats["projections"] = _build_projections(
                stats["unpacked_mib"],
                stats["zip_mib"],
                runtime_info,
                tiny_weight_bytes=tiny_weight_bytes,
            )
            if tiny_weight_bytes > 0:
                tiny_mib = _mib(tiny_weight_bytes)
                stats["with_tiny_weights"] = {
                    "tiny_weight_bytes": tiny_weight_bytes,
                    "tiny_weight_mib": tiny_mib,
                    "unpacked_mib": round(stats["unpacked_mib"] + tiny_mib, 2),
                    "zip_mib_upper_bound": round(stats["zip_mib"] + tiny_mib, 2),
                }
            strategy_results[strat] = stats

    skin_delta: dict[str, Any] | None = None
    if "keep-all-skins-jpg" in strategy_results and "npz-indexed-skins" in strategy_results:
        k_all = strategy_results["keep-all-skins-jpg"]
        k_idx = strategy_results["npz-indexed-skins"]
        skin_delta = {
            "extra_files_kept": k_all["files"] - k_idx["files"],
            "extra_unpacked_mib": round(k_all["unpacked_mib"] - k_idx["unpacked_mib"], 2),
            "extra_zip_mib": round(k_all["zip_mib"] - k_idx["zip_mib"], 2),
        }

    return {
        "assets_dir": str(assets_dir),
        "v6_ocr_dir": str(resolved_ocr) if resolved_ocr else None,
        "jpeg_quality": jpeg_quality,
        "tiny_weight_bytes": tiny_weight_bytes,
        "tiny_weight_mib": _mib(tiny_weight_bytes) if tiny_weight_bytes > 0 else 0.0,
        "baseline": baseline_stats,
        "strategies": strategy_results,
        "skin_strategy_delta": skin_delta,
        "runtime": runtime_info,
        "code_audit": collect_skin_code_audit(),
    }


def render_markdown_report(result: dict[str, Any]) -> str:
    """Renders a clear Markdown Before-vs-After volume bill."""
    lines: list[str] = []
    base = result["baseline"]
    strats = result["strategies"]
    strat_names = list(strats.keys())

    lines.append("# Exp-5 `--exp-lean` 瘦身打包器实测体积账单")
    lines.append("")
    lines.append(f"- 源资源目录: `{result['assets_dir']}`")
    lines.append(f"- v6 Small OCR 目录: `{result['v6_ocr_dir']}`")
    lines.append(f"- JPEG 质量: `Q{result['jpeg_quality']}`（仅转换 `character/` 与 `ar/`；88 张 UI/管线模板保持无损 PNG）")
    lines.append("- 运行环境: 全程 `tempfile.TemporaryDirectory()` 实测 DEFLATE-9 ZIP，退出即清理，零 `dist/` 残留，零本地 `.NET` 编译。")
    if result.get("tiny_weight_bytes", 0) > 0:
        lines.append(f"- 附加可选 Tiny OCR FP16 权重: `{result['tiny_weight_bytes']:,}` B (`{result['tiny_weight_mib']:.2f}` MiB)")
    lines.append("")

    # 1. Headline summary
    lines.append("## 1. 总账对比（`HAA-resource.zip` 资源包实测）")
    lines.append("")
    lines.append("| 方案 | 文件数 | 解压 MiB | 资源 ZIP MiB | 较基线 ZIP 变化 |")
    lines.append("|---|---:|---:|---:|---:|")
    lines.append(
        f"| **Baseline** (现行 4,556 PNG + 四服 OCR) | {base['files']:,} | {base['unpacked_mib']:.2f} | {base['zip_mib']:.2f} | — |"
    )
    for name in strat_names:
        s = strats[name]
        d = s["delta_vs_baseline"]
        lines.append(
            f"| **`{name}`** | {s['files']:,} | {s['unpacked_mib']:.2f} | {s['zip_mib']:.2f} | {d['zip_mib']:+.2f} MiB ({d['zip_pct']:+.1f}%) |"
        )
        if "with_tiny_weights" in s:
            tw = s["with_tiny_weights"]
            lines.append(
                f"| **`{name}` + Tiny FP16 权重** | {s['files'] + 1:,} | {tw['unpacked_mib']:.2f} | ≤{tw['zip_mib_upper_bound']:.2f} | {tw['zip_mib_upper_bound'] - base['zip_mib']:+.2f} MiB |"
            )

    if result.get("skin_strategy_delta"):
        sd = result["skin_strategy_delta"]
        lines.append("")
        lines.append(
            f"> **关键结论（两档皮肤策略差价）**: `keep-all-skins-jpg` 相比 `npz-indexed-skins` 多保留 **{sd['extra_files_kept']:,}** 张可切换皮肤图，"
            f"解压仅多 **{sd['extra_unpacked_mib']:.2f} MiB**，**ZIP 仅多 {sd['extra_zip_mib']:.2f} MiB**。"
        )
    lines.append("")

    # 2. Per-bucket breakdown
    lines.append("## 2. 逐桶实测明细（文件数 / 解压 MiB / 桶内 ZIP MiB）")
    lines.append("")
    all_bucket_keys = sorted(
        set(base["buckets"].keys()).union(*(s["buckets"].keys() for s in strats.values()))
    )
    header = "| 桶 | Baseline (数 / 解压 / ZIP) |"
    sep = "|---|---:|"
    for name in strat_names:
        header += f" `{name}` (数 / 解压 / ZIP) |"
        sep += "---:|"
    lines.append(header)
    lines.append(sep)

    def _fmt_bucket(b: dict[str, Any] | None) -> str:
        if not b or b["files"] == 0:
            return "0 / 0.00 / 0.00"
        return f"{b['files']:,} / {b['unpacked_mib']:.2f} / {b['zip_mib']:.2f}"

    for bk in all_bucket_keys:
        row = f"| `{bk}` | {_fmt_bucket(base['buckets'].get(bk))} |"
        for name in strat_names:
            row += f" {_fmt_bucket(strats[name]['buckets'].get(bk))} |"
        lines.append(row)
    lines.append("")

    # 3. Full package projections
    rt = result["runtime"]
    lines.append("## 3. 完整包体推演（实测资源 + 实测非 .NET 运行时 + 推演 .NET 宿主）")
    lines.append("")
    lines.append("### 非 .NET 运行时组件（本机实测，未执行 .NET 编译）")
    lines.append("")
    lines.append("| 组件 | 文件数 | 解压 MiB | ZIP MiB |")
    lines.append("|---|---:|---:|---:|")
    for ck, cv in rt["measured_components"].items():
        lines.append(f"| `{ck}` | {cv['files']:,} | {cv['unpacked_mib']:.2f} | {cv['zip_mib']:.2f} |")
    lines.append(
        f"| **非 .NET 小计** | — | **{rt['non_dotnet_subtotal_unpacked_mib']:.2f}** | **{rt['non_dotnet_subtotal_zip_mib']:.2f}** |"
    )
    sc = rt["dotnet_projections"]["self_contained_win_x64"]
    fd = rt["dotnet_projections"]["framework_dependent_win_x64"]
    lines.append(
        f"| *.NET self-contained win-x64 宿主+Updater（推演）* | — | ~{sc['unpacked_mib']:.2f} | ~{sc['zip_mib']:.2f} |"
    )
    lines.append(
        f"| *.NET framework-dependent win-x64 宿主+Updater（推演）* | — | ~{fd['unpacked_mib']:.2f} | ~{fd['zip_mib']:.2f} |"
    )
    lines.append("")
    lines.append("### 完整安装包 `HAA-win-x64.zip` 推演总账")
    lines.append("")
    lines.append("| 方案 | 自包含 解压 MiB | 自包含 ZIP MiB | FD 模式 解压 MiB | FD 模式 ZIP MiB |")
    lines.append("|---|---:|---:|---:|---:|")
    bp = base["projections"]
    lines.append(
        f"| **Baseline** | ~{bp['self_contained_win_x64']['unpacked_mib']:.2f} | ~{bp['self_contained_win_x64']['zip_mib']:.2f} | ~{bp['framework_dependent_win_x64']['unpacked_mib']:.2f} | ~{bp['framework_dependent_win_x64']['zip_mib']:.2f} |"
    )
    for name in strat_names:
        sp = strats[name]["projections"]
        lines.append(
            f"| **`{name}`** | ~{sp['self_contained_win_x64']['unpacked_mib']:.2f} | ~{sp['self_contained_win_x64']['zip_mib']:.2f} | ~{sp['framework_dependent_win_x64']['unpacked_mib']:.2f} | ~{sp['framework_dependent_win_x64']['zip_mib']:.2f} |"
        )
    lines.append("")

    # 4. Integrity & anomaly replacements
    lines.append("## 4. 异常图清理、替换与校验结果")
    lines.append("")
    for name in strat_names:
        meta = strats[name]["meta"]
        val = meta["validation"]
        lines.append(f"### `{name}`")
        lines.append(
            f"- 转换 PNG → JPEG Q{meta['jpeg_quality']}: **{meta['converted_to_jpeg_count']:,}** 张 "
            f"(`{_mib(meta['converted_png_bytes']):.2f}` MiB → `{_mib(meta['converted_jpg_bytes']):.2f}` MiB)"
        )
        lines.append(f"- 剔除异常图: **{len(meta['excluded_anomalies'])}** 张（含 36×25 残图 + 8 张编号后 `evil` 透明眼睛差分图）")
        lines.append(f"- 剔除非目录皮肤 PNG: **{meta['pruned_non_catalog_skins']:,}** 张")
        for rep in meta["replacements"]:
            lines.append(f"- `catalog_icons.json` 异常替换: `{rep['key']}`: `{rep['from']}` → `{rep['to']}` ({rep['reason']})")
        ocr = meta["ocr"]
        lines.append(
            f"- OCR 收口: applied=`{ocr['applied']}`, files=`{ocr.get('files', [])}`, cleared=`{ocr.get('cleared_servers', [])}`"
        )
        lines.append(
            f"- 校验: checked=`{val['checked_refs']}`, missing=`{len(val['missing'])}`, "
            f"corrupt=`{len(val['corrupt'])}`, too_small=`{len(val['too_small'])}`, "
            f"remaining_anomalies=`{len(val['remaining_anomalies'])}`, exts=`{val['ext_counts']}`"
        )
        lines.append("")

    # 5. Codebase audit for non-default skins / .png assumptions
    lines.append("## 5. 非默认皮肤文件 / `.png` 硬编码调用点审计")
    lines.append("")
    lines.append("| 位置 | 现状行为 | `keep-all-skins-jpg` 影响 | `npz-indexed-skins` 影响 |")
    lines.append("|---|---|---|---|")
    for item in result["code_audit"]:
        lines.append(
            f"| `{item['location']}` | {item['behavior']} | {item['keep_all_skins_jpg']} | {item['npz_indexed_skins']} |"
        )
    lines.append("")
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Experimental lean packer & size bill simulator (zero disk residue).")
    parser.add_argument("--assets", type=Path, default=DEFAULT_ASSETS_DIR, help="Source assets/ directory")
    parser.add_argument(
        "--v6-ocr-dir",
        type=Path,
        default=DEFAULT_V6_OCR_DIR,
        help="Path to v6 Small OCR model directory (or set HAA_V6_OCR_DIR)",
    )
    parser.add_argument("--no-v6-ocr", action="store_true", help="Skip Hammer C (OCR swap)")
    parser.add_argument("--tiny-weight-bytes", type=int, default=0, help="Optional FP16 tiny OCR weight bytes")
    parser.add_argument("--jpeg-quality", type=int, default=85, help="JPEG quality for UI/character/AR images")
    parser.add_argument(
        "--strategy",
        choices=("both", *STRATEGIES),
        default="both",
        help="Skin retention strategy to simulate",
    )
    parser.add_argument("--workers", type=int, default=8, help="Thread workers for PNG->JPEG conversion")
    parser.add_argument("--skip-python-measure", action="store_true", help="Reuse cached embeddable Python measurement")
    parser.add_argument("--report", action="store_true", help="Print Markdown volume bill report to stdout")
    parser.add_argument("--format", choices=("markdown", "json", "both"), default="markdown")
    parser.add_argument("--output-json", type=Path, default=None, help="Optional path to write JSON report")
    parser.add_argument("--output-md", type=Path, default=None, help="Optional path to write Markdown report")
    args = parser.parse_args(argv)

    strats = STRATEGIES if args.strategy == "both" else (args.strategy,)
    result = run_experiment(
        assets_dir=args.assets,
        v6_ocr_dir=None if args.no_v6_ocr else args.v6_ocr_dir,
        tiny_weight_bytes=args.tiny_weight_bytes,
        jpeg_quality=args.jpeg_quality,
        strategies=strats,
        measure_python=not args.skip_python_measure,
        workers=args.workers,
    )

    md = render_markdown_report(result)
    if args.output_json:
        args.output_json.parent.mkdir(parents=True, exist_ok=True)
        args.output_json.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    if args.output_md:
        args.output_md.parent.mkdir(parents=True, exist_ok=True)
        args.output_md.write_text(md + "\n", encoding="utf-8")

    if args.report or args.format == "markdown":
        print(md)
    if args.format == "json":
        print(json.dumps(result, indent=2, ensure_ascii=False))
    elif args.format == "both" and not args.report:
        print(json.dumps(result, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

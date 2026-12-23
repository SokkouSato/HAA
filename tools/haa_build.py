"""Pure Python 3.12 stdlib build, test, and lean portable packaging tool for HAA.

Assembles dist/HAA with:
- Self-contained win-x64 WPF host (HAA.exe, PublishReadyToRun=true, 4 satellite languages, zero WinRT SDK)
- Single-file HAA.Updater.exe (NativeAOT when MSVC linker available, else trimmed compressed single-file)
- Single shared copy of required MaaFramework native DLLs in root (zero duplicate 87 MB copy in Python)
- Lean Embeddable CPython 3.12 runtime (python312.zip + python312._pth + only maa/numpy/hanzidentifier/zhon + .pyc)
- Exact 4 OCR models synced into assets/resource/*/model/ocr (never shipping 262 MB MaaCommonAssets)
"""

from __future__ import annotations

import argparse
import compileall
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import py_compile
import re
import shutil
import subprocess
import sys
from typing import Any
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
DOTNET_EXE = REPO_ROOT / ".tools" / "dotnet" / "dotnet.exe"
NUGET_CACHE = REPO_ROOT / ".tools" / "nuget"
DOTNET_HOME = REPO_ROOT / ".tools" / "dotnet-home"
VENV_PYTHON = REPO_ROOT / ".venv" / "Scripts" / "python.exe"
VENV_SITE = REPO_ROOT / ".venv" / "Lib" / "site-packages"

# Native MaaFramework DLLs in maa/bin that HAA (Android ADB only) never uses.
# NOTE: webgpu_dawn_maa.dll and DirectML.dll are hard-imported by MaaFramework/onnxruntime so MUST be kept!
EXCLUDED_MAA_DLLS = {
    "maawin32controlunit.dll",
    "maaioscontrolunit.dll",
    "maagamepadcontrolunit.dll",
    "maareplaycontrolunit.dll",
    "maarecordcontrolunit.dll",
    "maacustomcontrolunit.dll",
    "maatoolkit.dll",
    "vigemclient.dll",
    "xdb_client.dll",
    "dxcompiler.dll",
    "dxil.dll",
}

# Debug/diagnostic files stripped from self-contained .NET publish output
STRIPPED_DOTNET_FILES = {
    "createdump.exe",
    "mscordaccore.dll",
    "mscordaccore_amd64_amd64_10.0.1526.15703.dll",
    "mscordbi.dll",
    "clrgc.dll",
    "clrgcexp.dll",
}

# Standard library top-level directories/files excluded from python312.zip
EXCLUDED_STDLIB_NAMES = {
    "test",
    "tests",
    "idlelib",
    "tkinter",
    "turtledemo",
    "ensurepip",
    "venv",
    "pydoc_data",
    "site-packages",
    "lib2to3",
    "distutils",
    "__pycache__",
    "turtle.py",
    "antigravity.py",
    "this.py",
}

# DLLs inside host Python\DLLs\ excluded from embeddable runtime
EXCLUDED_PYTHON_DLLS = {
    "_tkinter.pyd",
    "tcl86t.dll",
    "tk86t.dll",
    "zlib1.dll",
    "sqlite3.dll",
    "_sqlite3.pyd",
    "libcrypto-3.dll",
    "libssl-3.dll",
    "_ssl.pyd",
    "_hashlib.pyd",
    "winsound.pyd",
    "py.ico",
    "pyc.ico",
    "pyd.ico",
}

# Exact third-party packages required by src/agent (zero MFW/Qt/test/dev bloat!)
AGENT_SITE_PACKAGES = (
    "maa",
    "strenum",
    "numpy",
    "numpy.libs",
    "hanzidentifier",
    "zhon",
)

OCR_MODEL_MAP = (
    ("resource/base/model/ocr", "ppocr_v5/zh_cn"),
    ("resource/resource_en/model/ocr", "ppocr_v4/en_us"),
    ("resource/resource_jp/model/ocr", "ppocr_v3/ja_jp"),
    ("resource/resource_tw/model/ocr", "ppocr_v3/zh_tw"),
)
OCR_PROFILES = ("legacy", "v6-small")
OCR_REQUIRED_FILES = ("det.onnx", "rec.onnx", "keys.txt")
_V6_OCR_ENV = os.environ.get("HAA_V6_OCR_DIR", "").strip()
DEFAULT_V6_OCR_DIR: Path | None = Path(_V6_OCR_ENV) if _V6_OCR_ENV else None
TINY_OCR_SRC_DIR = REPO_ROOT / "src" / "native" / "ocr_tiny"
TINY_OCR_REL_DST = "model/ocr_tiny"
TINY_OCR_REQUIRED_FILES = ("haa_ocr_tiny.dll", "rec_v6_tiny.f16.bin", "keys_v6_tiny.txt")
_ICON_IMAGE_EXTENSIONS = (".png", ".jpg")

RESOURCE_STATE_FILENAME = "resource-version-state.json"
DEFAULT_BASELINE_MANIFEST = REPO_ROOT / "tools" / "release_baseline.json"
BASELINE_SCHEMA_VERSION = 1
DEFAULT_SMOKE_VERSION = "2.0.0"
CATALOG_ICON_INDEX_FILENAME = "catalog_icons.json"
CATALOG_ICON_INDEX_SCHEMA_VERSION = 1
_SEMVER_RE = re.compile(r"^([vV]?)(\d+)\.(\d+)\.(\d+)(.*)$")
_STRICT_SOFTWARE_SEMVER_RE = re.compile(r"^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?$")
_SHA256_HEX_RE = re.compile(r"^[0-9a-fA-F]{64}$")
_UPDATE_SEMVER_RE = re.compile(r"(\d+(?:\.\d+){1,3})(?:[-_.]?([A-Za-z][A-Za-z0-9.\-_]*))?")
_PRERELEASE_STAGE_RANKS = {
    "canary": 1,
    "nightly": 1,
    "dev": 1,
    "alpha": 2,
    "preview": 2,
    "beta": 3,
    "rc": 4,
}
_IMAGE_REL_PREFIXES = (
    "assets/resource/base/image/",
    "assets/resource/image/",
    "resource/base/image/",
    "resource/image/",
)
_CATALOG_SUPPORT_ELEMENTS = (
    "default",
    "fire",
    "water",
    "wood",
    "light",
    "dark",
    "evil",
    "hero",
    "world",
    "all",
    "zero",
    "infinity",
)


@dataclass(frozen=True)
class ResourceVersionDecision:
    version: str
    previous_version: str | None
    content_hash: str
    previous_hash: str | None
    bumped: bool
    file_count: int
    reason: str


@dataclass(frozen=True)
class ReleaseBaseline:
    schema_version: int
    software_version: str
    resource_version: str
    assets_content_hash: str
    file_count: int | None = None
    git_commit: str | None = None

    def to_dict(self) -> dict:
        payload: dict[str, object] = {
            "schema_version": self.schema_version,
            "software_version": self.software_version,
            "resource_version": self.resource_version,
            "assets_content_hash": self.assets_content_hash,
        }
        if self.file_count is not None:
            payload["file_count"] = self.file_count
        if self.git_commit:
            payload["git_commit"] = self.git_commit
        return payload


def _parse_semver_core(version: str) -> tuple[int, int, int]:
    m = _SEMVER_RE.match((version or "").strip())
    if not m:
        return (0, 0, 0)
    return (int(m.group(2)), int(m.group(3)), int(m.group(4)))


def _parse_update_semver(value: str | None) -> tuple[tuple[int, int, int, int], str]:
    """Mirrors Haa.Core.Update.UpdateService.ParseSemVer semantics."""
    if not value or not str(value).strip():
        return ((0, 0, 0, 0), "")
    clean = str(value).strip()
    if "+" in clean:
        clean = clean.split("+", 1)[0]
    m = _UPDATE_SEMVER_RE.search(clean)
    if not m:
        return ((0, 0, 0, 0), "")
    nums = [int(p) for p in m.group(1).split(".")]
    while len(nums) < 4:
        nums.append(0)
    core = (nums[0], nums[1], nums[2], nums[3])
    pre = m.group(2).strip() if m.group(2) else ""
    return (core, pre)


def compare_versions(left: str, right: str) -> int:
    """Mirrors Haa.Core.Update.UpdateService.CompareVersions semantics."""
    l_core, l_pre = _parse_update_semver(left)
    r_core, r_pre = _parse_update_semver(right)
    if l_core != r_core:
        return -1 if l_core < r_core else 1
    if not l_pre and not r_pre:
        return 0
    if not l_pre:
        return 1
    if not r_pre:
        return -1

    l_parts = re.split(r"[.\-_]", l_pre)
    r_parts = re.split(r"[.\-_]", r_pre)
    max_len = max(len(l_parts), len(r_parts))
    for i in range(max_len):
        if i >= len(l_parts):
            return -1
        if i >= len(r_parts):
            return 1
        lp, rp = l_parts[i], r_parts[i]
        l_num = lp.isdigit()
        r_num = rp.isdigit()
        if l_num and r_num:
            li, ri = int(lp), int(rp)
            if li != ri:
                return -1 if li < ri else 1
            continue
        if i == 0:
            lr = _PRERELEASE_STAGE_RANKS.get(lp.strip().lower(), 5)
            rr = _PRERELEASE_STAGE_RANKS.get(rp.strip().lower(), 5)
            if lr != rr:
                return -1 if lr < rr else 1
        if lp.lower() != rp.lower():
            return -1 if lp.lower() < rp.lower() else 1
    return 0


def validate_software_version(version: str | None) -> str:
    """Validates an explicit release software version string (X.Y.Z or X.Y.Z-prerelease)."""
    cleaned = (version or "").strip()
    if not cleaned:
        raise ValueError("Release mode requires an explicit --version X.Y.Z argument.")
    if not _STRICT_SOFTWARE_SEMVER_RE.match(cleaned):
        raise ValueError(
            f"Invalid software version {version!r}: expected X.Y.Z or X.Y.Z-prerelease (without leading 'v')."
        )
    return cleaned


def load_release_baseline(manifest_path: Path) -> ReleaseBaseline:
    """Strictly loads and validates a tracked release baseline manifest JSON."""
    path = Path(manifest_path)
    if not path.is_file():
        raise FileNotFoundError(f"Release baseline manifest not found: {path}")
    try:
        raw_text = path.read_text(encoding="utf-8")
    except Exception as exc:
        raise ValueError(f"Failed to read release baseline manifest {path}: {exc}") from exc
    try:
        data = json.loads(raw_text)
    except Exception as exc:
        raise ValueError(f"Malformed JSON in release baseline manifest {path}: {exc}") from exc
    if not isinstance(data, dict):
        raise ValueError(f"Release baseline manifest must be a JSON object: {path}")

    required = ("software_version", "resource_version", "assets_content_hash")
    missing = [k for k in required if not isinstance(data.get(k), str) or not data[k].strip()]
    if missing:
        raise ValueError(
            f"Release baseline manifest {path} is missing required field(s): {', '.join(missing)}"
        )

    schema_ver = data.get("schema_version", BASELINE_SCHEMA_VERSION)
    if isinstance(schema_ver, bool) or not isinstance(schema_ver, int) or schema_ver != BASELINE_SCHEMA_VERSION:
        raise ValueError(
            f"Unsupported release baseline schema_version in {path}: {schema_ver!r} (expected {BASELINE_SCHEMA_VERSION})"
        )

    sw_ver = data["software_version"].strip()
    if not _SEMVER_RE.match(sw_ver):
        raise ValueError(f"Invalid baseline software_version in {path}: {sw_ver!r}")

    res_ver = data["resource_version"].strip()
    if not _SEMVER_RE.match(res_ver):
        raise ValueError(f"Invalid baseline resource_version in {path}: {res_ver!r}")

    assets_hash = data["assets_content_hash"].strip().lower()
    if not _SHA256_HEX_RE.match(assets_hash):
        raise ValueError(f"Invalid baseline assets_content_hash in {path}: {assets_hash!r}")

    file_count_raw = data.get("file_count")
    file_count: int | None = None
    if file_count_raw is not None:
        if isinstance(file_count_raw, bool) or not isinstance(file_count_raw, int) or file_count_raw < 0:
            raise ValueError(f"Invalid baseline file_count in {path}: {file_count_raw!r}")
        file_count = file_count_raw

    git_commit_raw = data.get("git_commit")
    git_commit = str(git_commit_raw).strip() if isinstance(git_commit_raw, str) and git_commit_raw.strip() else None

    return ReleaseBaseline(
        schema_version=schema_ver,
        software_version=sw_ver,
        resource_version=res_ver,
        assets_content_hash=assets_hash,
        file_count=file_count,
        git_commit=git_commit,
    )


def write_release_baseline(manifest_path: Path, baseline: ReleaseBaseline) -> Path:
    """Atomically writes a version-controlled release baseline manifest JSON."""
    path = Path(manifest_path)
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = path.with_suffix(path.suffix + ".tmp")
    tmp_path.write_text(
        json.dumps(baseline.to_dict(), indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    os.replace(tmp_path, path)
    return path


def _hash_assets_from_zip(zip_path: Path) -> tuple[str, int, str]:
    """Returns (content_hash, file_count, interface_version) from a full or resource ZIP."""
    if not zip_path.is_file():
        raise FileNotFoundError(f"Baseline ZIP not found: {zip_path}")
    entries: dict[str, str] = {}
    iface_ver: str | None = None
    with zipfile.ZipFile(zip_path, "r") as zf:
        names = zf.namelist()
        if any(n.startswith("HAA/assets/") for n in names):
            prefix = "HAA/assets/"
        elif any(n.startswith("assets/") for n in names):
            prefix = "assets/"
        else:
            raise ValueError(f"Baseline ZIP {zip_path} does not contain HAA/assets/ or assets/ entries")

        for info in zf.infolist():
            if info.is_dir():
                continue
            if not info.filename.startswith(prefix):
                continue
            rel = info.filename[len(prefix):]
            if not rel or "__pycache__" in rel.split("/"):
                continue
            low_name = rel.rsplit("/", 1)[-1].lower()
            if low_name in (".gitignore", RESOURCE_STATE_FILENAME) or low_name.endswith((".pyc", ".pyo")):
                continue
            data = zf.read(info.filename)
            if rel == "interface.json":
                parsed = json.loads(data.decode("utf-8"))
                if not isinstance(parsed, dict):
                    raise ValueError(f"interface.json in {zip_path} is not a JSON object")
                raw_ver = str(parsed.get("version") or "").strip()
                if raw_ver:
                    iface_ver = raw_ver
                canonical_obj = {k: v for k, v in parsed.items() if k != "version"}
                payload = json.dumps(
                    canonical_obj,
                    sort_keys=True,
                    separators=(",", ":"),
                    ensure_ascii=False,
                ).encode("utf-8")
                entries[rel] = hashlib.sha256(payload).hexdigest()
            else:
                entries[rel] = hashlib.sha256(data).hexdigest()

    if not iface_ver:
        raise ValueError(f"Baseline ZIP {zip_path} is missing assets/interface.json 'version'")
    digest = hashlib.sha256()
    for rel_posix in sorted(entries.keys()):
        digest.update(f"{rel_posix}\0{entries[rel_posix]}\n".encode("utf-8"))
    return digest.hexdigest(), len(entries), iface_ver


def load_release_baseline_from_zip(zip_path: Path, *, software_version: str | None = None) -> ReleaseBaseline:
    """Builds a ReleaseBaseline directly from an authentic historical release ZIP."""
    content_hash, file_count, res_ver = _hash_assets_from_zip(zip_path)
    sw_ver = (software_version or "").strip()
    if not sw_ver:
        m = re.match(r"^HAA-(.+)-win-x64\.zip$", zip_path.name, flags=re.IGNORECASE)
        if not m:
            raise ValueError(
                f"Cannot infer baseline software_version from ZIP filename {zip_path.name!r}; pass software_version explicitly."
            )
        sw_ver = m.group(1)
    if not _SEMVER_RE.match(sw_ver):
        raise ValueError(f"Invalid baseline software_version {sw_ver!r} derived from {zip_path.name!r}")
    return ReleaseBaseline(
        schema_version=BASELINE_SCHEMA_VERSION,
        software_version=sw_ver,
        resource_version=res_ver,
        assets_content_hash=content_hash,
        file_count=file_count,
        git_commit=None,
    )


def get_git_head_short(repo_root: Path = REPO_ROOT) -> str | None:
    try:
        proc = subprocess.run(
            ["git", "-C", str(repo_root), "rev-parse", "--short", "HEAD"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        if proc.returncode == 0:
            val = proc.stdout.strip()
            return val or None
    except OSError:
        pass
    return None


def check_git_clean(repo_root: Path = REPO_ROOT) -> tuple[bool, str]:
    """Returns (is_clean, details) for `git status --porcelain`."""
    try:
        proc = subprocess.run(
            ["git", "-C", str(repo_root), "status", "--porcelain"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
    except OSError as exc:
        return False, f"git invocation failed: {exc}"
    if proc.returncode != 0:
        err = (proc.stderr or proc.stdout).strip()
        return False, f"git status failed (rc={proc.returncode}): {err}"
    lines = [ln for ln in proc.stdout.splitlines() if ln.strip()]
    if lines:
        sample = "\n".join(lines[:15])
        extra = f"\n... (+{len(lines) - 15} more)" if len(lines) > 15 else ""
        return False, f"working tree has {len(lines)} uncommitted change(s):\n{sample}{extra}"
    return True, ""


def bump_resource_version(version: str) -> str:
    """Deterministically increments the patch segment of a resource SemVer string, preserving any 'v' prefix."""
    cleaned = (version or "").strip()
    m = _SEMVER_RE.match(cleaned)
    if not m:
        return "v1.0.1"
    prefix, major, minor, patch, _suffix = m.groups()
    return f"{prefix}{int(major)}.{int(minor)}.{int(patch) + 1}"


def build_assets_content_manifest(assets_dir: Path) -> dict[str, str]:
    """Computes a deterministic {posix_rel_path: sha256} map over packaged assets/ files.

    Excludes interface.json's volatile 'version' field so version bumps are strictly idempotent.
    """
    entries: dict[str, str] = {}
    if not assets_dir.is_dir():
        return entries

    for path in sorted(assets_dir.rglob("*")):
        if not path.is_file():
            continue
        rel_parts = path.relative_to(assets_dir).parts
        if any(part == "__pycache__" for part in rel_parts):
            continue
        low_name = path.name.lower()
        if low_name in (".gitignore", RESOURCE_STATE_FILENAME) or low_name.endswith((".pyc", ".pyo")):
            continue

        rel_posix = path.relative_to(assets_dir).as_posix()
        if rel_posix == "interface.json":
            try:
                parsed = json.loads(path.read_text(encoding="utf-8"))
                if isinstance(parsed, dict):
                    canonical_obj = {k: v for k, v in parsed.items() if k != "version"}
                    payload = json.dumps(
                        canonical_obj,
                        sort_keys=True,
                        separators=(",", ":"),
                        ensure_ascii=False,
                    ).encode("utf-8")
                    entries[rel_posix] = hashlib.sha256(payload).hexdigest()
                    continue
            except Exception:
                pass

        h = hashlib.sha256()
        with path.open("rb") as fp:
            for chunk in iter(lambda: fp.read(65536), b""):
                h.update(chunk)
        entries[rel_posix] = h.hexdigest()

    return entries


def compute_assets_content_hash(assets_dir: Path) -> str:
    """Computes a single deterministic SHA-256 digest over all packaged assets/ content."""
    entries = build_assets_content_manifest(assets_dir)
    digest = hashlib.sha256()
    for rel_posix in sorted(entries.keys()):
        digest.update(f"{rel_posix}\0{entries[rel_posix]}\n".encode("utf-8"))
    return digest.hexdigest()


def resolve_resource_version(
    assets_dir: Path,
    state_path: Path | None = None,
    *,
    update_interface_json: bool = True,
    write_state: bool = True,
    baseline_manifest: ReleaseBaseline | None = None,
    require_baseline: bool = False,
) -> ResourceVersionDecision:
    """Resolves the build-time resource version using a deterministic content-hash manifest.

    - require_baseline=True (release mode): MUST receive a valid baseline_manifest or
      state_path pointing to a valid baseline manifest JSON; never silently falls back to
      reason='baseline'.
    - First run with require_baseline=False (smoke/dev mode): establishes baseline without
      spurious increment.
    - Unchanged assets content hash: keeps version unchanged (bumped=False).
    - Mutated/added/removed assets content: increments patch version deterministically
      (or preserves an explicit higher manual bump in interface.json).
    """
    iface_path = assets_dir / "interface.json"
    iface_data: dict | None = None
    current_ver = "v1.0.0"
    if iface_path.is_file():
        try:
            loaded = json.loads(iface_path.read_text(encoding="utf-8"))
            if isinstance(loaded, dict):
                iface_data = loaded
                raw_ver = str(loaded.get("version") or "").strip()
                if raw_ver:
                    current_ver = raw_ver
        except Exception:
            pass

    entries = build_assets_content_manifest(assets_dir)
    digest = hashlib.sha256()
    for rel_posix in sorted(entries.keys()):
        digest.update(f"{rel_posix}\0{entries[rel_posix]}\n".encode("utf-8"))
    current_hash = digest.hexdigest()

    prev_ver: str | None = None
    prev_hash: str | None = None
    if baseline_manifest is not None:
        prev_ver = baseline_manifest.resource_version
        prev_hash = baseline_manifest.assets_content_hash
    elif require_baseline:
        if state_path is None:
            raise ValueError("Release resource version resolution requires a baseline manifest.")
        loaded_baseline = load_release_baseline(state_path)
        prev_ver = loaded_baseline.resource_version
        prev_hash = loaded_baseline.assets_content_hash
    elif state_path is not None and state_path.is_file():
        try:
            state = json.loads(state_path.read_text(encoding="utf-8"))
            if isinstance(state, dict):
                pv = str(state.get("version") or state.get("resource_version") or "").strip()
                ph = str(state.get("content_hash") or state.get("assets_content_hash") or "").strip()
                if pv:
                    prev_ver = pv
                if ph:
                    prev_hash = ph
        except Exception:
            pass

    if require_baseline and (not prev_hash or not prev_ver):
        raise ValueError("Release baseline is missing required resource version or content hash.")

    if prev_hash is None:
        resolved_ver = current_ver
        bumped = False
        reason = "baseline"
    elif current_hash == prev_hash:
        if prev_ver and compare_versions(prev_ver, current_ver) > 0:
            resolved_ver = prev_ver
        else:
            resolved_ver = current_ver
        bumped = False
        reason = "unchanged"
    else:
        if prev_ver and compare_versions(current_ver, prev_ver) > 0:
            resolved_ver = current_ver
            bumped = True
            reason = "content_changed_manual_bump"
        else:
            base_ver = prev_ver if (prev_ver and compare_versions(prev_ver, current_ver) >= 0) else current_ver
            resolved_ver = bump_resource_version(base_ver)
            bumped = True
            reason = "content_changed_auto_bump"

    if update_interface_json and iface_data is not None and resolved_ver != current_ver:
        iface_data["version"] = resolved_ver
        tmp_iface = iface_path.with_suffix(".json.tmp")
        tmp_iface.write_text(json.dumps(iface_data, indent=4, ensure_ascii=False) + "\n", encoding="utf-8")
        os.replace(tmp_iface, iface_path)

    if write_state and state_path is not None:
        resolved_state = state_path.resolve()
        if resolved_state == DEFAULT_BASELINE_MANIFEST.resolve():
            raise ValueError(
                f"Refusing to mutate tracked release baseline {DEFAULT_BASELINE_MANIFEST} implicitly; "
                "use explicit 'record-baseline' after a release succeeds."
            )
        state_path.parent.mkdir(parents=True, exist_ok=True)
        tmp_state = state_path.with_suffix(state_path.suffix + ".tmp")
        tmp_state.write_text(
            json.dumps(
                {
                    "version": resolved_ver,
                    "content_hash": current_hash,
                    "file_count": len(entries),
                },
                indent=2,
                ensure_ascii=False,
            ) + "\n",
            encoding="utf-8",
        )
        os.replace(tmp_state, state_path)

    return ResourceVersionDecision(
        version=resolved_ver,
        previous_version=prev_ver,
        content_hash=current_hash,
        previous_hash=prev_hash,
        bumped=bumped,
        file_count=len(entries),
        reason=reason,
    )


def _normalize_rel_image_path(raw: str) -> str:
    s = (raw or "").replace("\\", "/").lstrip("./")
    low = s.lower()
    for prefix in _IMAGE_REL_PREFIXES:
        if low.startswith(prefix):
            s = s[len(prefix):]
            break
    return s


def _validate_relative_posix_icon_path(rel_path: str) -> str:
    if not rel_path:
        return ""
    if "\\" in rel_path or ":" in rel_path or rel_path.startswith("/"):
        raise ValueError(f"Catalog icon index path must be relative POSIX, got: {rel_path!r}")
    parts = rel_path.split("/")
    if any(p in ("", ".", "..") for p in parts):
        raise ValueError(f"Catalog icon index path contains unsafe segment: {rel_path!r}")
    return rel_path


def _pick_assets_image_root(assets_dir: Path) -> Path:
    for candidate in (
        assets_dir / "resource" / "base" / "image",
        assets_dir / "resource" / "image",
    ):
        if candidate.is_dir():
            return candidate
    return assets_dir / "resource" / "base" / "image"


def _resolve_character_icon_rel(image_root: Path, rel_dir: str) -> str:
    norm = _normalize_rel_image_path(rel_dir)
    if not norm:
        return ""
    full_path = image_root / Path(*norm.split("/"))
    if full_path.is_file():
        return _validate_relative_posix_icon_path(full_path.relative_to(image_root).as_posix())
    if not full_path.is_dir():
        return ""

    def _win_sort_key(p: Path) -> str:
        return p.relative_to(image_root).as_posix().replace("/", "\\").lower()

    def_dir = full_path / "default"
    if def_dir.is_dir():
        def_imgs = [p for p in def_dir.iterdir() if p.is_file() and p.suffix.lower() in _ICON_IMAGE_EXTENSIONS]
        if def_imgs:
            first = min(def_imgs, key=_win_sort_key)
            return _validate_relative_posix_icon_path(first.relative_to(image_root).as_posix())

    all_imgs = [p for p in full_path.rglob("*") if p.is_file() and p.suffix.lower() in _ICON_IMAGE_EXTENSIONS]
    if not all_imgs:
        return ""
    first = min(all_imgs, key=_win_sort_key)
    return _validate_relative_posix_icon_path(first.relative_to(image_root).as_posix())


def build_catalog_icon_index(assets_dir: Path, *, output_path: Path | None = None) -> Path:
    """Builds a deterministic relative-path-only icon index for FormationCatalog.

    Reads assets/index/{characters,characters_lowstar,ar,ui}.json and resolves relative
    POSIX icon paths under assets/resource/base/image/ so runtime FormationCatalog.Load
    avoids thousands of per-entry directory/file syscalls.
    """
    assets_dir = Path(assets_dir).resolve()
    index_dir = assets_dir / "index"
    image_root = _pick_assets_image_root(assets_dir)
    out_path = Path(output_path).resolve() if output_path is not None else (index_dir / CATALOG_ICON_INDEX_FILENAME)

    characters: dict[str, str] = {}
    high_path = index_dir / "characters.json"
    if high_path.is_file():
        high_data = json.loads(high_path.read_text(encoding="utf-8"))
        if isinstance(high_data, dict):
            for key, variants in sorted(high_data.items()):
                if not isinstance(variants, dict):
                    continue
                for vid_str, v in sorted(variants.items()):
                    if not isinstance(v, dict):
                        continue
                    try:
                        vid = int(vid_str)
                    except (TypeError, ValueError):
                        continue
                    if vid <= 0:
                        continue
                    rel_path = v.get("path") if isinstance(v.get("path"), str) else f"character/{key}/{vid:02d}"
                    characters[f"{key}:{vid:02d}"] = _resolve_character_icon_rel(image_root, rel_path)

    low_path = index_dir / "characters_lowstar.json"
    if low_path.is_file():
        low_data = json.loads(low_path.read_text(encoding="utf-8"))
        if isinstance(low_data, dict):
            for key, char_obj in sorted(low_data.items()):
                if not isinstance(char_obj, dict):
                    continue
                for elem_key, v in sorted(char_obj.items()):
                    if not isinstance(v, dict):
                        continue
                    rel_path = v.get("path") if isinstance(v.get("path"), str) else f"character/{key}/{elem_key}"
                    characters[f"{key}:{elem_key}"] = _resolve_character_icon_rel(image_root, rel_path)

    ar_icons: dict[str, str] = {}
    ar_path = index_dir / "ar.json"
    if ar_path.is_file():
        ar_data = json.loads(ar_path.read_text(encoding="utf-8"))
        if isinstance(ar_data, dict):
            for raw_id, v in sorted(ar_data.items()):
                if not isinstance(v, dict):
                    continue
                ar_id = raw_id[:-4] if raw_id.lower().endswith(_ICON_IMAGE_EXTENSIONS) else raw_id
                rel_path = v.get("path") if isinstance(v.get("path"), str) else f"ar/{ar_id}.png"
                norm = _normalize_rel_image_path(rel_path)
                full_file: Path | None = None
                if norm:
                    low_norm = norm.lower()
                    if low_norm.endswith(_ICON_IMAGE_EXTENSIONS):
                        cand = image_root / Path(*norm.split("/"))
                        if cand.is_file():
                            full_file = cand
                        elif low_norm.endswith(".png"):
                            jpg_cand = cand.with_suffix(".jpg")
                            if jpg_cand.is_file():
                                full_file = jpg_cand
                        elif low_norm.endswith(".jpg"):
                            png_cand = cand.with_suffix(".png")
                            if png_cand.is_file():
                                full_file = png_cand
                    else:
                        for ext in _ICON_IMAGE_EXTENSIONS:
                            cand = image_root / Path(*(norm + ext).split("/"))
                            if cand.is_file():
                                full_file = cand
                                break
                if full_file is not None and full_file.is_file():
                    ar_icons[ar_id] = _validate_relative_posix_icon_path(full_file.relative_to(image_root).as_posix())
                else:
                    ar_icons[ar_id] = ""

    communities: dict[str, str] = {}
    seen_comm_lower: set[str] = set()
    ui_path = index_dir / "ui.json"
    if ui_path.is_file():
        ui_data = json.loads(ui_path.read_text(encoding="utf-8"))
        comm_obj = ui_data.get("community") if isinstance(ui_data, dict) else None
        if isinstance(comm_obj, dict):
            for cid, raw_val in sorted(comm_obj.items()):
                if cid.lower() == "empty":
                    continue
                raw_rel = raw_val if isinstance(raw_val, str) else f"fight/community/community_{cid}.png"
                norm = _normalize_rel_image_path(raw_rel)
                full_file = image_root / Path(*norm.split("/")) if norm else None
                if full_file is not None and full_file.is_file():
                    communities[cid] = _validate_relative_posix_icon_path(full_file.relative_to(image_root).as_posix())
                else:
                    communities[cid] = ""
                seen_comm_lower.add(cid.lower())

    comm_dir = image_root / "fight" / "community"
    if comm_dir.is_dir():
        for png in sorted(comm_dir.iterdir(), key=lambda p: p.name.lower()):
            if not png.is_file() or png.suffix.lower() != ".png":
                continue
            stem = png.stem
            if not stem.lower().startswith("community_"):
                continue
            cid = stem[len("community_"):]
            if not cid or cid.lower() == "empty" or cid.lower() in seen_comm_lower:
                continue
            communities[cid] = _validate_relative_posix_icon_path(png.relative_to(image_root).as_posix())
            seen_comm_lower.add(cid.lower())

    support_elements: dict[str, dict[str, str]] = {}
    for key in _CATALOG_SUPPORT_ELEMENTS:
        elem_rel = f"fight/element/element_{'god' if key == 'default' else key}.png"
        tab_rel = f"fight/support/support_{key}.png"
        elem_file = image_root / Path(*elem_rel.split("/"))
        tab_file = image_root / Path(*tab_rel.split("/"))
        support_elements[key] = {
            "element": _validate_relative_posix_icon_path(elem_file.relative_to(image_root).as_posix()) if elem_file.is_file() else "",
            "support": _validate_relative_posix_icon_path(tab_file.relative_to(image_root).as_posix()) if tab_file.is_file() else "",
        }

    payload = {
        "schema_version": CATALOG_ICON_INDEX_SCHEMA_VERSION,
        "characters": dict(sorted(characters.items(), key=lambda kv: kv[0])),
        "ar": dict(sorted(ar_icons.items(), key=lambda kv: kv[0])),
        "communities": dict(sorted(communities.items(), key=lambda kv: kv[0])),
        "support_elements": {k: support_elements[k] for k in sorted(support_elements.keys())},
    }

    out_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = out_path.with_suffix(out_path.suffix + ".tmp")
    tmp_path.write_text(
        json.dumps(payload, indent=2, ensure_ascii=False, sort_keys=False) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    os.replace(tmp_path, out_path)
    return out_path


def dotnet_env() -> dict[str, str]:
    env = os.environ.copy()
    env["NUGET_PACKAGES"] = str(NUGET_CACHE)
    env["DOTNET_CLI_HOME"] = str(DOTNET_HOME)
    env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    return env


def run_cmd(cmd: list[str], *, env: dict[str, str] | None = None, cwd: Path | None = None) -> None:
    print(f"[RUN] {' '.join(cmd)}")
    subprocess.run(cmd, env=env, cwd=str(cwd or REPO_ROOT), check=True)


def has_msvc_linker() -> bool:
    return shutil.which("link.exe") is not None


def cmd_test_core(_args: argparse.Namespace) -> int:
    env = dotnet_env()
    run_cmd([str(DOTNET_EXE), "build", str(REPO_ROOT / "tests" / "Haa.Core.Tests" / "Haa.Core.Tests.csproj"), "-c", "Release", "--source", str(NUGET_CACHE)], env=env)
    run_cmd([str(DOTNET_EXE), "run", "--project", str(REPO_ROOT / "tests" / "Haa.Core.Tests" / "Haa.Core.Tests.csproj"), "-c", "Release", "--no-build"], env=env)
    return 0


def cmd_test_wpf(_args: argparse.Namespace) -> int:
    env = dotnet_env()
    run_cmd([str(DOTNET_EXE), "build", str(REPO_ROOT / "tests" / "Haa.Wpf.Tests" / "Haa.Wpf.Tests.csproj"), "-c", "Release", "--source", str(NUGET_CACHE)], env=env)
    run_cmd([str(DOTNET_EXE), "run", "--project", str(REPO_ROOT / "tests" / "Haa.Wpf.Tests" / "Haa.Wpf.Tests.csproj"), "-c", "Release", "--no-build"], env=env)
    return 0


def assemble_embeddable_python(target_py_dir: Path, base_python_prefix: Path, site_packages_src: Path) -> None:
    """Builds a lean embeddable CPython 3.12 directory with python312.zip + minimal agent packages."""
    target_py_dir.mkdir(parents=True, exist_ok=True)

    # 1. Core Python executables & runtime DLLs
    for name in ("python.exe", "python3.dll", "python312.dll", "vcruntime140.dll", "vcruntime140_1.dll"):
        src = base_python_prefix / name
        if src.is_file():
            shutil.copy2(src, target_py_dir / name)

    # 2. Essential extension modules (.pyd / supporting .dll) from base_prefix/DLLs
    dlls_src = base_python_prefix / "DLLs"
    if dlls_src.is_dir():
        for item in sorted(dlls_src.iterdir()):
            if not item.is_file():
                continue
            low = item.name.lower()
            if low in EXCLUDED_PYTHON_DLLS or low.endswith(".pdb") or low.endswith(".cat"):
                continue
            if low.endswith((".pyd", ".dll")):
                shutil.copy2(item, target_py_dir / item.name)

    # 3. Compress minimal stdlib into python312.zip (eliminates ~4,300 loose files + Doc/test/tcl/idlelib)
    lib_src = base_python_prefix / "Lib"
    stdlib_zip = target_py_dir / "python312.zip"
    with zipfile.ZipFile(stdlib_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for item in sorted(lib_src.rglob("*")):
            if not item.is_file():
                continue
            rel = item.relative_to(lib_src)
            if rel.parts[0] in EXCLUDED_STDLIB_NAMES:
                continue
            if any(part in ("__pycache__", "test", "tests") for part in rel.parts):
                continue
            if item.suffix in (".pyc", ".pyo", ".exe", ".dll", ".pyd", ".chm", ".txt") and rel.parts[0] != "encodings":
                if item.suffix != ".py":
                    continue
            if item.suffix == ".py":
                zf.write(item, rel.as_posix())

    # 4. Write python312._pth so embeddable Python finds python312.zip, site-packages, app root, and agent/
    (target_py_dir / "python312._pth").write_text(
        "python312.zip\n.\nLib\\site-packages\n..\\..\n..\\..\\agent\n",
        encoding="utf-8",
    )

    # 5. Copy ONLY exact agent third-party packages (and EXCLUDE maa/bin + numpy tests/headers/static libs!)
    dst_site = target_py_dir / "Lib" / "site-packages"
    dst_site.mkdir(parents=True, exist_ok=True)
    for pkg in AGENT_SITE_PACKAGES:
        src_pkg = site_packages_src / pkg
        if not src_pkg.exists():
            continue
        dst_pkg = dst_site / pkg
        if src_pkg.is_file():
            shutil.copy2(src_pkg, dst_pkg)
            continue

        def _ignore(directory: str, names: list[str]) -> set[str]:
            ignored: set[str] = set()
            dir_path = Path(directory)
            for n in names:
                low = n.lower()
                # Skip duplicate 87 MB maa/bin native DLLs (shared from dist/HAA root!)
                if dir_path.name == "maa" and low == "bin":
                    ignored.add(n)
                elif low == "lib" and dir_path.name == "_core":
                    ignored.add(n)
                elif low in ("__pycache__", "tests", "testing", "doc", "docs", "include", "f2py", "distutils", "typing"):
                    ignored.add(n)
                elif low.endswith((".pyc", ".pyo", ".pdb", ".h", ".a", ".lib", ".pyi", ".c", ".cpp", ".pxd")):
                    ignored.add(n)
            return ignored

        shutil.copytree(src_pkg, dst_pkg, ignore=_ignore, dirs_exist_ok=True)

    # 6. Pre-compile .pyc bytecode inside site-packages for faster cold Agent start
    compileall.compile_dir(str(dst_site), quiet=2, force=False)


def copy_shared_maa_dlls(maa_bin_src: Path, dist_root: Path) -> list[str]:
    copied: list[str] = []
    for item in sorted(maa_bin_src.iterdir()):
        if not item.is_file():
            continue
        low = item.name.lower()
        if not low.endswith(".dll"):
            continue
        if low in EXCLUDED_MAA_DLLS:
            continue
        shutil.copy2(item, dist_root / item.name)
        copied.append(item.name)
    return copied


def stage_tiny_ocr(
    dist_assets: Path,
    *,
    tiny_ocr_dir: Path | None = None,
    required: bool = False,
) -> list[str]:
    """Copies the 3 PP-OCRv6 Tiny runtime files into dist_assets/model/ocr_tiny/ if present."""
    search_dirs: list[Path]
    if tiny_ocr_dir is not None:
        base = Path(tiny_ocr_dir)
        search_dirs = [base, base.parent] if base.name.lower() == "build" else [base, base / "build"]
    else:
        search_dirs = [TINY_OCR_SRC_DIR / "build", TINY_OCR_SRC_DIR]

    resolved: dict[str, Path] = {}
    missing: list[str] = []
    for fname in TINY_OCR_REQUIRED_FILES:
        found = next((d / fname for d in search_dirs if (d / fname).is_file()), None)
        if found is None:
            missing.append(fname)
        else:
            resolved[fname] = found

    if missing:
        if required:
            raise FileNotFoundError(
                f"Missing Tiny OCR file(s): {', '.join(missing)} (searched {[str(d) for d in search_dirs]})"
            )
        return []

    dst_dir = dist_assets / Path(*TINY_OCR_REL_DST.split("/"))
    dst_dir.mkdir(parents=True, exist_ok=True)
    copied: list[str] = []
    for fname in TINY_OCR_REQUIRED_FILES:
        shutil.copy2(resolved[fname], dst_dir / fname)
        copied.append(f"{TINY_OCR_REL_DST}/{fname}")
    return copied


LEAN_AVATAR_JPEG_QUALITY = 85


def _convert_png_to_jpeg(src_png: Path, dst_jpg: Path, *, quality: int = LEAN_AVATAR_JPEG_QUALITY) -> tuple[int, int]:
    """Converts a staged PNG image to RGB JPEG (compositing alpha over a dark neutral background)."""
    from PIL import Image

    before_bytes = src_png.stat().st_size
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
        rgb.save(dst_jpg, format="JPEG", quality=quality, optimize=True, progressive=False, subsampling=2)
    return before_bytes, dst_jpg.stat().st_size


def _rewrite_avatar_png_refs(obj: Any) -> tuple[Any, bool]:
    """Recursively rewrites character/ or ar/ .png path strings to .jpg inside index JSON payloads."""
    if isinstance(obj, dict):
        changed = False
        out: dict[str, Any] = {}
        for k, v in obj.items():
            new_v, c = _rewrite_avatar_png_refs(v)
            out[k] = new_v
            changed = changed or c
        return out, changed
    if isinstance(obj, list):
        changed = False
        out_list: list[Any] = []
        for item in obj:
            new_item, c = _rewrite_avatar_png_refs(item)
            out_list.append(new_item)
            changed = changed or c
        return out_list, changed
    if isinstance(obj, str) and obj.lower().endswith(".png"):
        norm = _normalize_rel_image_path(obj).lower()
        if norm.startswith(("character/", "ar/")):
            return obj[:-4] + ".jpg", True
    return obj, False


def convert_staged_avatars_to_jpg(
    dist_assets: Path,
    *,
    quality: int = LEAN_AVATAR_JPEG_QUALITY,
    workers: int = 8,
) -> dict[str, int]:
    """Converts staged character/ and ar/ PNGs to JPEG Q85 and rewrites staged avatar index JSONs.

    Never mutates repo source assets; leaves UI templates and assets/icon.png as lossless PNG.
    """
    dist_assets = Path(dist_assets).resolve()
    image_root = _pick_assets_image_root(dist_assets)
    png_targets: list[Path] = []
    for sub in ("character", "ar"):
        sub_dir = image_root / sub
        if sub_dir.is_dir():
            png_targets.extend(
                sorted(p for p in sub_dir.rglob("*") if p.is_file() and p.suffix.lower() == ".png")
            )

    before_total = 0
    after_total = 0
    if png_targets:
        from PIL import Image  # noqa: F401 - preload Pillow before spawning worker threads

        def _convert_one(png_path: Path) -> tuple[int, int]:
            jpg_path = png_path.with_suffix(".jpg")
            before_b, after_b = _convert_png_to_jpeg(png_path, jpg_path, quality=quality)
            png_path.unlink()
            return before_b, after_b

        if workers > 1 and len(png_targets) > 1:
            with ThreadPoolExecutor(max_workers=min(workers, len(png_targets))) as pool:
                for before_b, after_b in pool.map(_convert_one, png_targets):
                    before_total += before_b
                    after_total += after_b
        else:
            for png_path in png_targets:
                before_b, after_b = _convert_one(png_path)
                before_total += before_b
                after_total += after_b

    index_dir = dist_assets / "index"
    rewritten_indexes = 0
    for idx_name in ("characters.json", "characters_lowstar.json", "ar.json"):
        idx_path = index_dir / idx_name
        if not idx_path.is_file():
            continue
        parsed = json.loads(idx_path.read_text(encoding="utf-8"))
        updated, changed = _rewrite_avatar_png_refs(parsed)
        if changed:
            tmp_path = idx_path.with_suffix(idx_path.suffix + ".tmp")
            tmp_path.write_text(
                json.dumps(updated, indent=2, ensure_ascii=False, sort_keys=True) + "\n",
                encoding="utf-8",
                newline="\n",
            )
            os.replace(tmp_path, idx_path)
            rewritten_indexes += 1

    return {
        "converted_count": len(png_targets),
        "before_bytes": before_total,
        "after_bytes": after_total,
        "rewritten_indexes": rewritten_indexes,
    }


def stage_assets(
    repo_assets: Path,
    dist_assets: Path,
    *,
    ocr_profile: str = "legacy",
    v6_ocr_dir: Path | None = None,
    include_tiny_ocr: bool = False,
    tiny_ocr_dir: Path | None = None,
    lean_jpg_avatars: bool = False,
) -> None:
    if ocr_profile not in OCR_PROFILES:
        raise ValueError(f"Unsupported ocr_profile: {ocr_profile!r} (expected one of {OCR_PROFILES})")

    dist_assets.mkdir(parents=True, exist_ok=True)

    # Top-level interface.json, announcement.md & optimized icon.png
    for fname in ("interface.json", "announcement.md", "icon.png"):
        src = repo_assets / fname
        if src.is_file():
            shutil.copy2(src, dist_assets / fname)

    # Copy index/, data/, resource/ (NEVER copy 262 MB MaaCommonAssets!)
    for sub in ("index", "data", "resource"):
        src_sub = repo_assets / sub
        if src_sub.is_dir():
            shutil.copytree(
                src_sub,
                dist_assets / sub,
                ignore=shutil.ignore_patterns(".gitignore", "__pycache__", "*.pyc"),
                dirs_exist_ok=True,
            )

    if ocr_profile == "legacy":
        # Sync exact 4 required OCR models from assets/MaaCommonAssets/OCR
        ocr_root = repo_assets / "MaaCommonAssets" / "OCR"
        for rel_dst, rel_src in OCR_MODEL_MAP:
            src_dir = ocr_root / rel_src
            dst_dir = dist_assets / rel_dst
            if src_dir.is_dir():
                shutil.copytree(
                    src_dir,
                    dst_dir,
                    ignore=shutil.ignore_patterns("README.md", ".gitignore"),
                    dirs_exist_ok=True,
                )
    else:
        # Experimental single shared PP-OCRv6 Small model in resource/base/model/ocr only
        if v6_ocr_dir is not None:
            src_dir = Path(v6_ocr_dir)
        else:
            env_dir = os.environ.get("HAA_V6_OCR_DIR", "").strip()
            src_dir = Path(env_dir) if env_dir else DEFAULT_V6_OCR_DIR
        if src_dir is None:
            raise FileNotFoundError(
                "Missing v6-small OCR directory: pass --v6-ocr-dir or set HAA_V6_OCR_DIR"
            )
        for fname in OCR_REQUIRED_FILES:
            if not (src_dir / fname).is_file():
                raise FileNotFoundError(f"Missing v6-small OCR file: {src_dir / fname}")
        for rel_dst, _ in OCR_MODEL_MAP:
            stale = dist_assets / rel_dst
            if stale.exists():
                shutil.rmtree(stale)
        base_ocr_dst = dist_assets / "resource" / "base" / "model" / "ocr"
        base_ocr_dst.mkdir(parents=True, exist_ok=True)
        for fname in OCR_REQUIRED_FILES:
            shutil.copy2(src_dir / fname, base_ocr_dst / fname)

    if include_tiny_ocr:
        stage_tiny_ocr(dist_assets, tiny_ocr_dir=tiny_ocr_dir, required=False)

    if lean_jpg_avatars:
        stats = convert_staged_avatars_to_jpg(dist_assets)
        print(
            f"[INFO] Lean JPG avatars: converted {stats['converted_count']} files "
            f"({stats['before_bytes'] / (1024 * 1024):.2f} MiB -> "
            f"{stats['after_bytes'] / (1024 * 1024):.2f} MiB), "
            f"rewrote {stats['rewritten_indexes']} index file(s)"
        )

    # Deterministically generate/refresh character & AR relative icon path index inside staged assets/index/
    staged_index = dist_assets / "index"
    if staged_index.is_dir() and any(
        (staged_index / name).is_file()
        for name in ("characters.json", "characters_lowstar.json", "ar.json", "ui.json")
    ):
        build_catalog_icon_index(dist_assets)


def stage_agent(repo_agent: Path, dist_agent: Path) -> None:
    shutil.copytree(
        repo_agent,
        dist_agent,
        ignore=shutil.ignore_patterns("__pycache__", "*.pyc", "*.pyo", "requirements.txt"),
        dirs_exist_ok=True,
    )
    compileall.compile_dir(str(dist_agent), quiet=2, force=False)


def write_docs_and_filelist(dist_root: Path, version: str) -> list[str]:
    lic_src = REPO_ROOT / "LICENSE"
    if lic_src.is_file():
        shutil.copy2(lic_src, dist_root / "LICENSE.txt")
    else:
        (dist_root / "LICENSE.txt").write_text("GNU General Public License v3.0\n", encoding="utf-8")

    (dist_root / "THIRD_PARTY_NOTICES.md").write_text(
        "# Third-Party Notices\n\n"
        "- MAH / MaaAssistantHousamo (MIT)\n"
        "- MaaFramework (LGPL-3.0)\n"
        "- HandyControls (MIT)\n"
        "- gong-wpf-dragdrop (BSD-3-Clause)\n"
        "- Python 3.12 (PSF License)\n"
        "- NumPy (BSD-3-Clause)\n"
        "- hanzidentifier / zhon (MIT)\n\n"
        "## Application Icon Notice\n\n"
        "The application icon (`assets/icon.png`, `src/Haa.Wpf/Assets/haa.png`, "
        "`src/Haa.Wpf/Assets/haa.ico`, and icons embedded in compiled binaries) is cropped "
        "with permission from fanart by 苦咖喱 (https://x.com/bitteracurry), "
        "(C) bitteracurry, All Rights Reserved, and is EXCLUDED from the GNU GPL v3.0 license.\n\n"
        "Permission is granted solely for this official HAA project to use the cropped headshot "
        "as its application icon. Secondary modification (二次修改), splitting/extracting (拆分), "
        "sublicensing/re-authorizing to third parties (再授权给别人), and commercial use (商用) "
        "are strictly prohibited.\n",
        encoding="utf-8",
    )

    (dist_root / "README.txt").write_text(
        f"HAA {version}\n"
        "双击 HAA.exe 启动客户端。\n"
        "用户配置保存在 config/haa.json，周常状态保存在 data/state.json，日志保存在 debug/。\n",
        encoding="utf-8",
    )

    managed = sorted(
        p.relative_to(dist_root).as_posix()
        for p in dist_root.rglob("*")
        if p.is_file() and p.name.lower() != "filelist.txt"
    )
    (dist_root / "filelist.txt").write_text("\n".join(managed) + "\n", encoding="utf-8")
    return managed


def create_zip_archive(dist_root: Path, zip_path: Path) -> Path:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in sorted(dist_root.rglob("*")):
            if f.is_file():
                rel = f.relative_to(dist_root).as_posix()
                zf.write(f, f"HAA/{rel}")
    return zip_path


def create_resource_zip_archive(dist_root: Path, zip_path: Path) -> Path:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()
    assets_dir = dist_root / "assets"
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in sorted(assets_dir.rglob("*")):
            if f.is_file():
                rel = f.relative_to(dist_root).as_posix()
                zf.write(f, rel)
    return zip_path


def prepare_build_context(args: argparse.Namespace) -> tuple[str, str, ReleaseBaseline | None, Path | None]:
    """Validates build mode/version/baseline/git invariants before running any compilation.

    Returns (mode, effective_version, baseline_manifest_or_None, baseline_path_or_None).
    """
    mode = getattr(args, "mode", "smoke") or "smoke"
    raw_version = getattr(args, "version", None)
    baseline_manifest_arg = getattr(args, "baseline_manifest", None)
    baseline_zip_arg = getattr(args, "baseline_zip", None)
    allow_dirty = bool(getattr(args, "allow_dirty", False))

    if baseline_manifest_arg and baseline_zip_arg:
        raise ValueError("Specify at most one of --baseline-manifest or --baseline-zip.")

    if mode == "smoke":
        version = (raw_version or "").strip() or DEFAULT_SMOKE_VERSION
        baseline: ReleaseBaseline | None = None
        baseline_path: Path | None = None
        if baseline_zip_arg:
            baseline_path = Path(baseline_zip_arg).resolve()
            baseline = load_release_baseline_from_zip(baseline_path)
        elif baseline_manifest_arg:
            baseline_path = Path(baseline_manifest_arg).resolve()
            baseline = load_release_baseline(baseline_path)
        return mode, version, baseline, baseline_path

    if mode != "release":
        raise ValueError(f"Unsupported build mode: {mode!r}")

    # Release candidate mode: fail fast on any missing/invalid invariant.
    version = validate_software_version(raw_version)
    if baseline_zip_arg:
        baseline_path = Path(baseline_zip_arg).resolve()
        baseline = load_release_baseline_from_zip(baseline_path)
    else:
        baseline_path = Path(baseline_manifest_arg).resolve() if baseline_manifest_arg else DEFAULT_BASELINE_MANIFEST
        baseline = load_release_baseline(baseline_path)

    if compare_versions(version, baseline.software_version) <= 0:
        raise ValueError(
            f"Release candidate version {version!r} must be strictly greater than "
            f"baseline software_version {baseline.software_version!r} (from {baseline_path})."
        )

    if not allow_dirty:
        is_clean, details = check_git_clean(REPO_ROOT)
        if not is_clean:
            raise ValueError(
                f"Release mode requires a clean git working tree (pass --allow-dirty only for test harnesses): {details}"
            )

    return mode, version, baseline, baseline_path


def cmd_build(args: argparse.Namespace) -> int:
    try:
        mode, version, baseline, baseline_path = prepare_build_context(args)
    except (FileNotFoundError, ValueError) as exc:
        print(f"[FAIL] {exc}", file=sys.stderr)
        return 2

    if mode == "smoke":
        print(
            f"[MODE] SMOKE build (version={version}; local dev/test only — "
            f"tracked baseline {DEFAULT_BASELINE_MANIFEST.name} will NOT be modified)"
        )
    else:
        assert baseline is not None
        print(
            f"[MODE] RELEASE candidate build (software={version} > baseline={baseline.software_version}, "
            f"resource_baseline={baseline.resource_version}, manifest={baseline_path})"
        )

    env = dotnet_env()
    dist_root = Path(args.output).resolve()
    if mode == "release" and (dist_root.parent == REPO_ROOT / "dist" / "smoke"
                              or dist_root.exists() or (dist_root.parent / "SHA256SUMS.txt").exists()
                              or any(dist_root.parent.glob("*.zip"))):
        raise ValueError("Release requires an explicit --output in a fresh version directory")
    if dist_root.exists():
        shutil.rmtree(dist_root)
    dist_root.mkdir(parents=True, exist_ok=True)

    # 1. Publish Haa.Wpf self-contained win-x64 compressed single-file (keeps native DLLs beside HAA.exe for fast startup)
    run_cmd([
        str(DOTNET_EXE), "publish",
        str(REPO_ROOT / "src" / "Haa.Wpf" / "Haa.Wpf.csproj"),
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:PublishSingleFile=true",
        "-p:EnableCompressionInSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=false",
        "-p:PublishReadyToRun=false",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        f"-p:Version={version}",
        "--source", str(NUGET_CACHE),
        "-o", str(dist_root),
    ], env=env)

    # Strip unneeded diagnostic binaries & PDBs from .NET publish output
    for item in list(dist_root.rglob("*")):
        if not item.is_file():
            continue
        low = item.name.lower()
        if low in STRIPPED_DOTNET_FILES or low.endswith(".pdb") or "diasymreader" in low or "mscordaccore" in low:
            item.unlink(missing_ok=True)

    # 2. Publish single-file HAA.Updater.exe (NativeAOT when available, else trimmed compressed single-file)
    updater_dir = dist_root / "updater"
    updater_dir.mkdir(parents=True, exist_ok=True)
    use_aot = bool(args.aot or has_msvc_linker())
    if use_aot:
        run_cmd([
            str(DOTNET_EXE), "publish",
            str(REPO_ROOT / "src" / "Haa.Updater" / "Haa.Updater.csproj"),
            "-c", "Release",
            "-r", "win-x64",
            "--self-contained", "true",
            "-p:PublishAot=true",
            "-p:InvariantGlobalization=true",
            "-p:DebugType=none",
            "-p:DebugSymbols=false",
            "--source", str(NUGET_CACHE),
            "-o", str(updater_dir),
        ], env=env)
    else:
        run_cmd([
            str(DOTNET_EXE), "publish",
            str(REPO_ROOT / "src" / "Haa.Updater" / "Haa.Updater.csproj"),
            "-c", "Release",
            "-r", "win-x64",
            "--self-contained", "true",
            "-p:PublishSingleFile=true",
            "-p:PublishTrimmed=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:EnableCompressionInSingleFile=true",
            "-p:InvariantGlobalization=true",
            "-p:DebugType=none",
            "-p:DebugSymbols=false",
            "--source", str(NUGET_CACHE),
            "-o", str(updater_dir),
        ], env=env)

    # Keep strictly HAA.Updater.exe inside updater/ (strip stray pdbs if any)
    for item in list(updater_dir.iterdir()):
        if item.is_file() and item.name.lower() != "haa.updater.exe":
            item.unlink(missing_ok=True)

    # 3. Copy single shared set of MaaFramework native DLLs into dist/HAA root
    maa_bin = VENV_SITE / "maa" / "bin"
    copied_dlls = copy_shared_maa_dlls(maa_bin, dist_root)
    print(f"[INFO] Copied {len(copied_dlls)} shared MaaFramework native DLLs to {dist_root}")

    # 4. Copy MaaAgentBinary (ADB touch helpers; omit unused 12.3 MB minicap since Default screencap disables it)
    agent_bin_src = VENV_SITE / "MaaAgentBinary"
    if agent_bin_src.is_dir():
        shutil.copytree(
            agent_bin_src,
            dist_root / "MaaAgentBinary",
            ignore=shutil.ignore_patterns("minicap"),
            dirs_exist_ok=True,
        )

    # 5. Stage assets + OCR models + content-hash resource version resolution + agent
    stage_assets(
        REPO_ROOT / "assets",
        dist_root / "assets",
        ocr_profile=getattr(args, "ocr_profile", "legacy"),
        v6_ocr_dir=Path(args.v6_ocr_dir) if getattr(args, "v6_ocr_dir", None) else None,
        include_tiny_ocr=bool(getattr(args, "include_tiny_ocr", False)),
        tiny_ocr_dir=Path(args.tiny_ocr_dir) if getattr(args, "tiny_ocr_dir", None) else None,
        lean_jpg_avatars=bool(getattr(args, "lean_jpg_avatars", False)),
    )
    state_arg = getattr(args, "resource_state_file", None)
    if mode == "release":
        assert baseline is not None
        res_decision = resolve_resource_version(
            dist_root / "assets",
            state_path=None,
            update_interface_json=True,
            write_state=False,
            baseline_manifest=baseline,
            require_baseline=True,
        )
    else:
        state_path = Path(state_arg).resolve() if state_arg else (dist_root.parent / RESOURCE_STATE_FILENAME)
        write_smoke_state = state_path != DEFAULT_BASELINE_MANIFEST.resolve()
        if baseline_path is not None and state_path == baseline_path.resolve():
            write_smoke_state = False
        res_decision = resolve_resource_version(
            dist_root / "assets",
            state_path=state_path if write_smoke_state else None,
            update_interface_json=True,
            write_state=write_smoke_state,
            baseline_manifest=baseline,
            require_baseline=False,
        )
    print(
        f"[INFO] Resource version: {res_decision.version} "
        f"(mode={mode}, bumped={res_decision.bumped}, reason={res_decision.reason}, "
        f"files={res_decision.file_count}, hash={res_decision.content_hash[:16]}...)"
    )
    stage_agent(REPO_ROOT / "src" / "agent", dist_root / "agent")

    # 6. Assemble lean embeddable CPython 3.12 runtime
    base_prefix = Path(sys.base_prefix)
    assemble_embeddable_python(dist_root / "runtime" / "python", base_prefix, VENV_SITE)

    # 7. Docs + filelist.txt
    managed = write_docs_and_filelist(dist_root, version)

    total_bytes = sum(p.stat().st_size for p in dist_root.rglob("*") if p.is_file())
    done_tag = "[SMOKE DONE]" if mode == "smoke" else "[RELEASE DONE]"
    print(f"{done_tag} Unpacked bundle: {len(managed) + 1} files, {total_bytes / (1024 * 1024):.2f} MB -> {dist_root}")

    if not args.no_zip:
        zip_path = dist_root.parent / f"HAA-{version}-win-x64.zip"
        create_zip_archive(dist_root, zip_path)
        zip_mb = zip_path.stat().st_size / (1024 * 1024)
        sha256 = hashlib.sha256(zip_path.read_bytes()).hexdigest()
        print(f"{done_tag} ZIP archive: {zip_mb:.2f} MB -> {zip_path} (sha256={sha256[:16]}...)")

        res_ver = res_decision.version
        res_zip_path = dist_root.parent / f"HAA-resource-{res_ver}.zip"
        create_resource_zip_archive(dist_root, res_zip_path)
        res_mb = res_zip_path.stat().st_size / (1024 * 1024)
        res_sha = hashlib.sha256(res_zip_path.read_bytes()).hexdigest()
        print(f"{done_tag} Resource ZIP: {res_mb:.2f} MB -> {res_zip_path} (sha256={res_sha[:16]}...)")

        sums_path = dist_root.parent / "SHA256SUMS.txt"
        sums_path.write_text(
            f"{sha256}  {zip_path.name}\n{res_sha}  {res_zip_path.name}\n",
            encoding="utf-8",
            newline="\n",
        )
        print(f"{done_tag} Checksums -> {sums_path}")

    return 0


def cmd_record_baseline(args: argparse.Namespace) -> int:
    try:
        sw_ver = validate_software_version(args.software_version)
        dist_assets = Path(args.dist_assets).resolve()
        if not dist_assets.is_dir():
            raise FileNotFoundError(f"Staged assets directory not found: {dist_assets}")
        iface_path = dist_assets / "interface.json"
        if not iface_path.is_file():
            raise FileNotFoundError(f"Missing interface.json in staged assets directory: {iface_path}")
        iface_data = json.loads(iface_path.read_text(encoding="utf-8"))
        if not isinstance(iface_data, dict):
            raise ValueError(f"Invalid interface.json (not a JSON object): {iface_path}")
        res_ver = (args.resource_version or "").strip() or str(iface_data.get("version") or "").strip()
        if not res_ver or not _SEMVER_RE.match(res_ver):
            raise ValueError(f"Invalid or missing resource version: {res_ver!r}")

        entries = build_assets_content_manifest(dist_assets)
        digest = hashlib.sha256()
        for rel_posix in sorted(entries.keys()):
            digest.update(f"{rel_posix}\0{entries[rel_posix]}\n".encode("utf-8"))
        content_hash = digest.hexdigest()

        git_commit = (args.git_commit or "").strip() or get_git_head_short(REPO_ROOT)
        baseline = ReleaseBaseline(
            schema_version=BASELINE_SCHEMA_VERSION,
            software_version=sw_ver,
            resource_version=res_ver,
            assets_content_hash=content_hash,
            file_count=len(entries),
            git_commit=git_commit,
        )
        out_path = Path(args.baseline_manifest).resolve() if args.baseline_manifest else DEFAULT_BASELINE_MANIFEST
        write_release_baseline(out_path, baseline)
    except (FileNotFoundError, ValueError, json.JSONDecodeError) as exc:
        print(f"[FAIL] {exc}", file=sys.stderr)
        return 2

    print(
        f"[DONE] Recorded release baseline -> {out_path} "
        f"(software={baseline.software_version}, resource={baseline.resource_version}, "
        f"files={baseline.file_count}, hash={baseline.assets_content_hash[:16]}..., "
        f"commit={baseline.git_commit})"
    )
    return 0


def cmd_build_catalog_index(args: argparse.Namespace) -> int:
    assets_dir = Path(args.assets).resolve()
    out_path = build_catalog_icon_index(assets_dir)
    data = json.loads(out_path.read_text(encoding="utf-8"))
    print(
        f"[DONE] Catalog icon index -> {out_path} "
        f"(chars={len(data.get('characters', {}))}, ar={len(data.get('ar', {}))}, "
        f"communities={len(data.get('communities', {}))}, support_elements={len(data.get('support_elements', {}))})"
    )
    return 0


def cmd_test_all(args: argparse.Namespace) -> int:
    cmd_test_core(args)
    cmd_test_wpf(args)
    run_cmd([str(DOTNET_EXE), "build", str(REPO_ROOT / "src/Haa.Updater/Haa.Updater.csproj"),
             "-c", "Release", "--source", str(NUGET_CACHE)], env=dotnet_env())
    # MaaFramework registers process-wide actions. Keep files isolated, as in Windows CI.
    agent_dir = REPO_ROOT / "tests" / "agent"
    cases = sorted(agent_dir.glob("test_*.py"))
    if not cases:
        raise RuntimeError("No Agent tests found")
    for case in cases:
        run_cmd([str(VENV_PYTHON), "-m", "pytest", "-q", str(case)],
                env={**os.environ, "PYTHONPATH": str(agent_dir)})
    run_cmd([str(VENV_PYTHON), "-m", "unittest", "discover", "-s", str(REPO_ROOT / "tests" / "Haa.Updater.Tests"), "-q"])
    run_cmd([str(VENV_PYTHON), "-m", "unittest", "discover", "-s", str(REPO_ROOT / "tests" / "tools"), "-p", "test_*.py", "-q"])
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="HAA pure Python build & test CLI")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("test-core", help="Build and run Haa.Core.Tests")
    sub.add_parser("test-wpf", help="Build and run Haa.Wpf.Tests")
    sub.add_parser("test-all", help="Run all C# and Python test suites")

    p_idx = sub.add_parser("build-catalog-index", help="Generate deterministic assets/index/catalog_icons.json")
    p_idx.add_argument("--assets", default=str(REPO_ROOT / "assets"), help="Path to assets directory")

    p_build = sub.add_parser("build", help="Build lean portable HAA distribution")
    p_build.add_argument(
        "--mode",
        choices=("smoke", "release"),
        default="smoke",
        help="Build mode: 'smoke' (local dev/test, never mutates tracked baseline) or 'release' (strict candidate build)",
    )
    p_build.add_argument("--version", default=None, help="Package version string (required and > baseline in --mode release)")
    p_build.add_argument("--output", default=str(REPO_ROOT / "dist" / "smoke" / "HAA"), help="Output bundle directory (use a fresh directory for releases)")
    p_build.add_argument("--no-zip", action="store_true", help="Skip creating ZIP archive")
    p_build.add_argument("--aot", action="store_true", help="Force NativeAOT for HAA.Updater")
    p_build.add_argument("--resource-state-file", default=None, help="Path to smoke-mode resource content-hash state JSON")
    p_build.add_argument(
        "--baseline-manifest",
        default=None,
        help=f"Path to version-controlled release baseline manifest JSON (default in release mode: {DEFAULT_BASELINE_MANIFEST})",
    )
    p_build.add_argument(
        "--baseline-zip",
        default=None,
        help="Path to an authentic historical release ZIP to derive the baseline from",
    )
    p_build.add_argument(
        "--allow-dirty",
        action="store_true",
        help="Allow dirty git working tree in --mode release (ONLY for automated release-candidate test harnesses)",
    )
    p_build.add_argument(
        "--ocr-profile",
        choices=OCR_PROFILES,
        default="legacy",
        help="OCR model profile: 'legacy' (4 per-server models) or 'v6-small' (single shared base model)",
    )
    p_build.add_argument(
        "--v6-ocr-dir",
        default=None,
        help="Path to PP-OCRv6 Small OCR directory (det.onnx, rec.onnx, keys.txt) for --ocr-profile v6-small (or set HAA_V6_OCR_DIR)",
    )
    p_build.add_argument(
        "--include-tiny-ocr",
        action="store_true",
        help="Experimental: bundle haa_ocr_tiny.dll + rec_v6_tiny.f16.bin + keys_v6_tiny.txt into assets/model/ocr_tiny/ when present",
    )
    p_build.add_argument(
        "--tiny-ocr-dir",
        default=None,
        help="Optional directory containing Tiny OCR runtime artifacts (defaults to src/native/ocr_tiny/build)",
    )
    p_build.add_argument(
        "--lean-jpg-avatars",
        action="store_true",
        help="Experimental: convert staged character/ and ar/ PNG templates to RGB JPEG Q85 and rewrite staged indexes to .jpg",
    )

    p_rec = sub.add_parser(
        "record-baseline",
        help="Explicitly update tools/release_baseline.json after a release succeeds",
    )
    p_rec.add_argument("--software-version", required=True, help="Released software version (X.Y.Z)")
    p_rec.add_argument(
        "--dist-assets",
        default=str(REPO_ROOT / "dist" / "HAA" / "assets"),
        help="Path to staged assets directory from the released build",
    )
    p_rec.add_argument("--resource-version", default=None, help="Override resource version (defaults to dist interface.json version)")
    p_rec.add_argument(
        "--baseline-manifest",
        default=None,
        help=f"Target baseline manifest path (default: {DEFAULT_BASELINE_MANIFEST})",
    )
    p_rec.add_argument("--git-commit", default=None, help="Optional git short commit SHA (defaults to HEAD)")

    args = parser.parse_args(argv)
    if args.command == "test-core":
        return cmd_test_core(args)
    if args.command == "test-wpf":
        return cmd_test_wpf(args)
    if args.command == "test-all":
        return cmd_test_all(args)
    if args.command == "build-catalog-index":
        return cmd_build_catalog_index(args)
    if args.command == "build":
        return cmd_build(args)
    if args.command == "record-baseline":
        return cmd_record_baseline(args)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())

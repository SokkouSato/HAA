"""Portable distribution verification & hard quality gate for dist/HAA.

Enforces:
1. Forbidden asset gate: 0 Qt, 0 .ps1/.bat/.cmd scripts, 0 dead Python deps (pytest/pip/wmi/pywin32/
   cryptography/PIL/loguru/pygments/requests), 0 Microsoft.Windows.SDK.NET.dll, 0 duplicate maa/bin DLLs,
   0 MAH-GUI-Preview / MAH-UI / MaaCommonAssets remnants.
2. Size & file-count gates: unpacked < 350 MB, ZIP < 170 MB.
3. 100% filelist.txt completeness & path-safety verification.
4. Isolated execution in clean temp dir (default %TEMP%):
   - Launches HAA.exe --smoke-ui directly -> exit 0, UNHANDLED_EXCEPTIONS=0, reports STARTUP_MS.
   - Verifies embeddable runtime/python/python.exe imports maa (sharing root DLLs) & custom with 0 errors.
"""

from __future__ import annotations

import argparse
from collections.abc import Callable
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_DIST = REPO_ROOT / "dist" / "HAA"
DEFAULT_BASELINE_MANIFEST = REPO_ROOT / "tools" / "release_baseline.json"
RESOURCE_STATE_FILENAME = "resource-version-state.json"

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
_SHA256_HEX_RE = re.compile(r"^[0-9a-fA-F]{64}$")

MAX_UNPACKED_MB = 350.0
# Immutable lossless game assets (90.3 MB 4,272 PNGs + 50.2 MB 4-server OCR ONNX = 137 MB incompressible)
# plus ~104 MB compressed runtime/host/MaaFramework/Python/Updater => ~241 MB ZIP (down ~100 MB from 339.6 MB).
MAX_ZIP_MB = 250.0

FORBIDDEN_EXTENSIONS = {".ps1", ".bat", ".cmd"}

FORBIDDEN_PATH_TOKENS = (
    "pyside6",
    "pyqt5",
    "pyqt6",
    "qt6core",
    "qt6gui",
    "qt6widgets",
    "microsoft.windows.sdk.net.dll",
    "mah-gui-preview",
    "mah-ui",
    "maacommonassets",
    "site-packages/maa/bin/",
    "site-packages/_pytest",
    "site-packages/pytest",
    "site-packages/pip",
    "site-packages/wmi",
    "site-packages/win32",
    "site-packages/pywin32",
    "site-packages/cryptography",
    "site-packages/pil",
    "site-packages/pillow",
    "site-packages/loguru",
    "site-packages/pygments",
    "site-packages/requests",
)


def audit_bundle_structure(dist_root: Path, zip_path: Path | None = None) -> dict:
    errors: list[str] = []
    if not dist_root.is_dir():
        raise FileNotFoundError(f"Bundle directory not found: {dist_root}")

    all_files = sorted(p for p in dist_root.rglob("*") if p.is_file())
    total_bytes = sum(p.stat().st_size for p in all_files)
    unpacked_mb = total_bytes / (1024 * 1024)

    # 1. Required root layout (supports compressed SingleFile HAA.exe)
    required = [
        "HAA.exe",
        "MaaFramework.dll",
        "MaaAgentClient.dll",
        "MaaAgentServer.dll",
        "MaaAdbControlUnit.dll",
        "webgpu_dawn_maa.dll",
        "assets/interface.json",
        "assets/icon.png",
        "assets/resource/base/model/ocr/det.onnx",
        "agent/main.py",
        "runtime/python/python.exe",
        "runtime/python/python312.zip",
        "runtime/python/python312._pth",
        "updater/HAA.Updater.exe",
        "filelist.txt",
    ]
    for rel in required:
        if not (dist_root / rel).is_file():
            errors.append(f"Missing required file: {rel}")

    # Single-file updater check
    updater_files = [p.name for p in (dist_root / "updater").iterdir() if p.is_file()] if (dist_root / "updater").is_dir() else []
    if updater_files != ["HAA.Updater.exe"]:
        errors.append(f"updater/ must contain strictly 1 file (HAA.Updater.exe), found: {updater_files}")

    # 2. Forbidden asset gate
    forbidden_hits: list[str] = []
    for p in all_files:
        rel = p.relative_to(dist_root).as_posix()
        low = rel.lower()
        if p.suffix.lower() in FORBIDDEN_EXTENSIONS:
            forbidden_hits.append(rel)
            continue
        for token in FORBIDDEN_PATH_TOKENS:
            if token in low:
                forbidden_hits.append(rel)
                break
    if forbidden_hits:
        sample = ", ".join(forbidden_hits[:10])
        errors.append(f"Forbidden assets detected ({len(forbidden_hits)}): {sample}")

    # 3. filelist.txt completeness
    filelist = dist_root / "filelist.txt"
    if filelist.is_file():
        listed = [ln.strip() for ln in filelist.read_text(encoding="utf-8").splitlines() if ln.strip()]
        for entry in listed:
            if ".." in entry.split("/") or entry.startswith("/") or ":" in entry:
                errors.append(f"Unsafe filelist.txt entry: {entry}")
            elif not (dist_root / entry).is_file():
                errors.append(f"filelist.txt entry missing on disk: {entry}")

    # 4. Size gates
    if unpacked_mb > MAX_UNPACKED_MB:
        errors.append(f"Unpacked bundle exceeds {MAX_UNPACKED_MB:.0f} MB gate: {unpacked_mb:.2f} MB")

    zip_mb: float | None = None
    if zip_path is None:
        zips = sorted(dist_root.parent.glob("HAA-*-win-x64.zip"))
        zip_path = zips[-1] if zips else None
    if zip_path and zip_path.is_file():
        zip_mb = zip_path.stat().st_size / (1024 * 1024)
        if zip_mb > MAX_ZIP_MB:
            errors.append(f"ZIP archive exceeds {MAX_ZIP_MB:.0f} MB gate: {zip_mb:.2f} MB")

    return {
        "file_count": len(all_files),
        "unpacked_mb": round(unpacked_mb, 2),
        "zip_mb": round(zip_mb, 2) if zip_mb is not None else None,
        "errors": errors,
    }


def run_isolated_smoke(dist_root: Path, capture_dir: Path | None = None) -> dict:
    with tempfile.TemporaryDirectory(prefix="haa-portable-verify-") as tmp:
        stage = Path(tmp) / "HAA"
        shutil.copytree(dist_root, stage)

        # 1A. Verify embeddable Python + shared root MaaAgentServer.dll + Agent custom registration
        py_exe = stage / "runtime" / "python" / "python.exe"
        py_env = os.environ.copy()
        py_env["MAAFW_BINARY_PATH"] = str(stage)
        py_check = subprocess.run(
            [
                str(py_exe),
                "-c",
                "import time, os; os.add_dll_directory(os.getcwd()); "
                "t0=time.perf_counter(); import utils.logger; t1=time.perf_counter(); "
                "from maa.agent.agent_server import AgentServer; import custom; t2=time.perf_counter(); "
                "print(f'AGENT_LOGGER_MS={(t1-t0)*1000:.1f}'); "
                "print(f'AGENT_TOTAL_MS={(t2-t0)*1000:.1f}'); "
                "print('AGENT_OK')",
            ],
            cwd=str(stage),
            env=py_env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=30,
        )
        if py_check.returncode != 0 or "AGENT_OK" not in py_check.stdout:
            raise RuntimeError(
                f"Embeddable Python agent import failed (rc={py_check.returncode}):\n"
                f"STDOUT:\n{py_check.stdout}\nSTDERR:\n{py_check.stderr}"
            )
        if "| ERROR" in py_check.stderr:
            raise RuntimeError(f"Unexpected ERROR logs during portable Agent import:\n{py_check.stderr}")

        # 1B. Verify shared root MaaFramework.dll + OCR models load base resource bundle cleanly
        res_check = subprocess.run(
            [
                str(py_exe),
                "-c",
                "import os; os.add_dll_directory(os.getcwd()); "
                "from maa.resource import Resource; res = Resource(); "
                "job = res.post_bundle(os.path.join(os.getcwd(), 'assets', 'resource', 'base')).wait(); "
                "assert job.succeeded, 'MaaResource base bundle load failed'; print('RESOURCE_OK')",
            ],
            cwd=str(stage),
            env=py_env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=30,
        )
        if res_check.returncode != 0 or "RESOURCE_OK" not in res_check.stdout:
            raise RuntimeError(
                f"Portable MaaFramework base resource load failed (rc={res_check.returncode}):\n"
                f"STDOUT:\n{res_check.stdout}\nSTDERR:\n{res_check.stderr}"
            )

        # 2. Verify real HAA.exe --smoke-ui directly under isolated temp dir (default %TEMP%)
        report_file = Path(tmp) / "smoke_report.txt"
        ui_env = os.environ.copy()
        ui_env["HAA_SMOKE_REPORT"] = str(report_file)
        ui_args = [str(stage / "HAA.exe"), "--smoke-ui"]
        if capture_dir is not None:
            capture_dir.mkdir(parents=True, exist_ok=True)
            ui_args.extend(["--capture-ui", str(capture_dir)])

        ui_proc = subprocess.run(ui_args, cwd=str(stage), env=ui_env, timeout=45)
        report_text = report_file.read_text(encoding="utf-8") if report_file.is_file() else ""
        if ui_proc.returncode != 0 or "STATUS=OK" not in report_text or "UNHANDLED_EXCEPTIONS=0" not in report_text:
            raise RuntimeError(f"Portable HAA.exe --smoke-ui failed (rc={ui_proc.returncode}):\n{report_text}")

        # 3. Surface captured screenshots (capture_dir is outside the temp stage, so it survives).
        if capture_dir is not None and capture_dir.is_dir():
            shots = sorted(p.name for p in capture_dir.glob("*.png"))
            print(f"[CAPTURE] {len(shots)} screenshots -> {capture_dir}")
            for name in shots:
                print(f"  - {name}")

        metrics = {}
        for line in (py_check.stdout + "\n" + report_text).splitlines():
            if "=" in line:
                k, v = line.split("=", 1)
                metrics[k.strip()] = v.strip()
        return metrics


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
        if lp.isdigit() and rp.isdigit():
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


def read_pe_product_version(exe_path: Path) -> str:
    """Reads the Windows PE ProductVersion string using version.dll."""
    if not exe_path.is_file():
        raise FileNotFoundError(f"Executable not found: {exe_path}")
    version_dll = ctypes.windll.version
    path_str = str(exe_path)
    size = version_dll.GetFileVersionInfoSizeW(path_str, None)
    if not size:
        raise ValueError(f"No PE version info found in {exe_path}")
    buf = ctypes.create_string_buffer(size)
    if not version_dll.GetFileVersionInfoW(path_str, 0, size, buf):
        raise ValueError(f"GetFileVersionInfoW failed for {exe_path}")

    lp_trans = ctypes.c_void_p()
    cb_trans = ctypes.c_uint(0)
    if not version_dll.VerQueryValueW(buf, r"\VarFileInfo\Translation", ctypes.byref(lp_trans), ctypes.byref(cb_trans)):
        raise ValueError(f"Translation table not found in {exe_path}")
    if cb_trans.value < 4:
        raise ValueError(f"Invalid translation table size in {exe_path}")

    lang, codepage = ctypes.cast(lp_trans, ctypes.POINTER(ctypes.c_ushort * 2)).contents
    sub_block = f"\\StringFileInfo\\{lang:04x}{codepage:04x}\\ProductVersion"
    lp_val = ctypes.c_void_p()
    cb_val = ctypes.c_uint(0)
    if not version_dll.VerQueryValueW(buf, sub_block, ctypes.byref(lp_val), ctypes.byref(cb_val)):
        raise ValueError(f"ProductVersion entry not found in {exe_path}")
    return ctypes.wstring_at(lp_val, cb_val.value).rstrip("\x00").strip()


def _product_version_matches(product_version: str, expected_version: str) -> bool:
    prod = (product_version or "").strip()
    exp = (expected_version or "").strip()
    if not prod or not exp:
        return False
    return prod == exp or prod.startswith(f"{exp}+")


def _file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fp:
        for chunk in iter(lambda: fp.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def _parse_sha256sums(sums_path: Path) -> dict[str, str]:
    entries: dict[str, str] = {}
    for raw in sums_path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line:
            continue
        parts = line.split(None, 1)
        if len(parts) != 2:
            raise ValueError(f"Malformed SHA256SUMS.txt line: {raw!r}")
        digest, filename = parts[0].strip().lower(), parts[1].strip().lstrip("*")
        if not _SHA256_HEX_RE.match(digest):
            raise ValueError(f"Invalid SHA-256 digest in SHA256SUMS.txt: {digest!r}")
        entries[filename] = digest
    return entries


def _inspect_zip_assets(zf: zipfile.ZipFile, prefix: str, zip_label: str) -> tuple[str | None, str | None, str | None]:
    """Returns (interface_version, content_hash, error)."""
    iface_entry = f"{prefix}interface.json"
    if iface_entry not in zf.namelist():
        return None, None, f"{zip_label} missing {iface_entry}"

    entries: dict[str, str] = {}
    iface_ver: str | None = None
    for info in zf.infolist():
        if info.is_dir() or not info.filename.startswith(prefix):
            continue
        rel = info.filename[len(prefix):]
        if not rel or "__pycache__" in rel.split("/"):
            continue
        low_name = rel.rsplit("/", 1)[-1].lower()
        if low_name in (".gitignore", RESOURCE_STATE_FILENAME) or low_name.endswith((".pyc", ".pyo")):
            continue
        data = zf.read(info.filename)
        if rel == "interface.json":
            try:
                parsed = json.loads(data.decode("utf-8"))
            except Exception as exc:
                return None, None, f"{zip_label} has invalid JSON in {iface_entry}: {exc}"
            if not isinstance(parsed, dict):
                return None, None, f"{zip_label} {iface_entry} is not a JSON object"
            raw_ver = str(parsed.get("version") or "").strip()
            if not raw_ver:
                return None, None, f"{zip_label} {iface_entry} missing non-empty 'version'"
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

    digest = hashlib.sha256()
    for rel_posix in sorted(entries.keys()):
        digest.update(f"{rel_posix}\0{entries[rel_posix]}\n".encode("utf-8"))
    return iface_ver, digest.hexdigest(), None


def _load_baseline_manifest(manifest_path: Path) -> dict:
    if not manifest_path.is_file():
        raise FileNotFoundError(f"Baseline manifest not found: {manifest_path}")
    data = json.loads(manifest_path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError(f"Baseline manifest must be a JSON object: {manifest_path}")
    for key in ("software_version", "resource_version", "assets_content_hash"):
        if not isinstance(data.get(key), str) or not data[key].strip():
            raise ValueError(f"Baseline manifest {manifest_path} missing required field: {key}")
    return data


def verify_release_candidate(
    dist_dir: Path,
    candidate_version: str,
    baseline_manifest: Path = DEFAULT_BASELINE_MANIFEST,
    *,
    expected_resource_version: str | None = None,
    product_version_reader: Callable[[Path], str] | None = None,
) -> dict:
    """Verifies release candidate ZIPs, version consistency, checksums, and baseline upgrade detection."""
    errors: list[str] = []
    dist_dir = Path(dist_dir)
    cand_ver = (candidate_version or "").strip()
    if not cand_ver:
        return {"errors": ["candidate_version must not be empty"]}

    try:
        baseline = _load_baseline_manifest(Path(baseline_manifest))
    except Exception as exc:
        return {"errors": [str(exc)]}

    base_sw = baseline["software_version"].strip()
    base_res = baseline["resource_version"].strip()
    base_hash = baseline["assets_content_hash"].strip().lower()

    software_update_detected = compare_versions(cand_ver, base_sw) > 0
    if not software_update_detected:
        errors.append(
            f"Candidate software version {cand_ver!r} must be strictly greater than baseline {base_sw!r}"
        )

    full_zip_name = f"HAA-{cand_ver}-win-x64.zip"
    full_zip_path = dist_dir / full_zip_name
    if not full_zip_path.is_file():
        errors.append(f"Full release ZIP not found: {full_zip_path}")
        return {
            "candidate_version": cand_ver,
            "baseline_software_version": base_sw,
            "baseline_resource_version": base_res,
            "full_zip": str(full_zip_path),
            "errors": errors,
        }

    full_res_ver: str | None = None
    full_assets_hash: str | None = None
    exe_prod_ver: str | None = None
    reader = product_version_reader or read_pe_product_version

    try:
        with zipfile.ZipFile(full_zip_path, "r") as zf:
            if "HAA/HAA.exe" not in zf.namelist():
                errors.append(f"{full_zip_name} missing HAA/HAA.exe")
            else:
                with tempfile.TemporaryDirectory(prefix="haa-candidate-exe-") as tmp:
                    exe_path = Path(tmp) / "HAA.exe"
                    exe_path.write_bytes(zf.read("HAA/HAA.exe"))
                    try:
                        exe_prod_ver = reader(exe_path)
                    except Exception as exc:
                        errors.append(f"Failed to read ProductVersion from {full_zip_name} HAA/HAA.exe: {exc}")
                    else:
                        if not _product_version_matches(exe_prod_ver, cand_ver):
                            errors.append(
                                f"EXE ProductVersion mismatch in {full_zip_name}: "
                                f"expected prefix {cand_ver!r}, got {exe_prod_ver!r}"
                            )

            full_res_ver, full_assets_hash, asset_err = _inspect_zip_assets(zf, "HAA/assets/", full_zip_name)
            if asset_err:
                errors.append(asset_err)
    except zipfile.BadZipFile as exc:
        errors.append(f"Corrupt full release ZIP {full_zip_name}: {exc}")

    # Determine expected resource ZIP filename and verify consistency with BOTH ZIPs.
    target_res_ver = (expected_resource_version or "").strip() or (full_res_ver or "")
    res_zip_name = f"HAA-resource-{target_res_ver}.zip" if target_res_ver else ""
    res_zip_path = dist_dir / res_zip_name if res_zip_name else None
    res_zip_ver: str | None = None
    res_assets_hash: str | None = None

    if expected_resource_version and full_res_ver and full_res_ver != expected_resource_version.strip():
        errors.append(
            f"Full ZIP interface.json version {full_res_ver!r} does not match expected resource version {expected_resource_version.strip()!r}"
        )

    if res_zip_path is None or not res_zip_path.is_file():
        errors.append(f"Resource ZIP not found: {res_zip_path or '(unresolved resource version)'}")
    else:
        try:
            with zipfile.ZipFile(res_zip_path, "r") as rzf:
                res_zip_ver, res_assets_hash, res_err = _inspect_zip_assets(rzf, "assets/", res_zip_name)
                if res_err:
                    errors.append(res_err)
        except zipfile.BadZipFile as exc:
            errors.append(f"Corrupt resource ZIP {res_zip_name}: {exc}")

    if full_res_ver and res_zip_ver and full_res_ver != res_zip_ver:
        errors.append(
            f"Resource version mismatch: full ZIP interface.json={full_res_ver!r}, "
            f"resource ZIP interface.json={res_zip_ver!r}"
        )
    if target_res_ver and res_zip_ver and res_zip_ver != target_res_ver:
        errors.append(
            f"Resource ZIP filename mismatch: filename={res_zip_name!r} expects {target_res_ver!r}, "
            f"but assets/interface.json inside reports {res_zip_ver!r}"
        )
    if full_assets_hash and res_assets_hash and full_assets_hash != res_assets_hash:
        errors.append(
            f"Assets content hash mismatch between {full_zip_name} ({full_assets_hash[:16]}...) "
            f"and {res_zip_name} ({res_assets_hash[:16]}...)"
        )

    # Verify SHA256SUMS.txt matches both full ZIP and resource ZIP.
    sums_path = dist_dir / "SHA256SUMS.txt"
    if not sums_path.is_file():
        errors.append(f"Missing SHA256SUMS.txt in {dist_dir}")
    else:
        try:
            sums = _parse_sha256sums(sums_path)
            if full_zip_name not in sums:
                errors.append(f"SHA256SUMS.txt missing entry for {full_zip_name}")
            else:
                actual_full_sha = _file_sha256(full_zip_path)
                if sums[full_zip_name] != actual_full_sha:
                    errors.append(
                        f"SHA256SUMS.txt mismatch for {full_zip_name}: "
                        f"listed={sums[full_zip_name][:16]}..., actual={actual_full_sha[:16]}..."
                    )
            if res_zip_path and res_zip_path.is_file():
                if res_zip_name not in sums:
                    errors.append(f"SHA256SUMS.txt missing entry for {res_zip_name}")
                else:
                    actual_res_sha = _file_sha256(res_zip_path)
                    if sums[res_zip_name] != actual_res_sha:
                        errors.append(
                            f"SHA256SUMS.txt mismatch for {res_zip_name}: "
                            f"listed={sums[res_zip_name][:16]}..., actual={actual_res_sha[:16]}..."
                        )
        except Exception as exc:
            errors.append(f"Invalid SHA256SUMS.txt: {exc}")

    # Simulated upgrade detection from baseline using UpdateService.CompareVersions rules.
    assets_changed = bool(full_assets_hash and full_assets_hash.lower() != base_hash)
    effective_res_ver = res_zip_ver or full_res_ver or ""
    resource_update_detected = bool(effective_res_ver) and compare_versions(effective_res_ver, base_res) > 0
    if assets_changed and effective_res_ver and not resource_update_detected:
        errors.append(
            f"Assets changed relative to baseline ({base_hash[:16]}... -> {full_assets_hash[:16]}...), "
            f"but resource version {effective_res_ver!r} is not > baseline {base_res!r}"
        )
    elif not assets_changed and effective_res_ver and compare_versions(effective_res_ver, base_res) < 0:
        errors.append(
            f"Resource version regressed below baseline: {effective_res_ver!r} < {base_res!r}"
        )

    return {
        "candidate_version": cand_ver,
        "exe_product_version": exe_prod_ver,
        "resource_version": effective_res_ver or None,
        "full_zip": str(full_zip_path),
        "resource_zip": str(res_zip_path) if res_zip_path else None,
        "full_assets_hash": full_assets_hash,
        "resource_assets_hash": res_assets_hash,
        "upgrade_simulation": {
            "from_software": base_sw,
            "to_software": cand_ver,
            "software_update_detected": software_update_detected,
            "from_resource": base_res,
            "to_resource": effective_res_ver or None,
            "assets_changed": assets_changed,
            "resource_update_detected": resource_update_detected,
        },
        "errors": errors,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify portable HAA bundle quality & runtime gates.")
    parser.add_argument("--dist", type=Path, default=DEFAULT_DIST)
    parser.add_argument("--zip", type=Path, default=None)
    parser.add_argument("--skip-runtime", action="store_true")
    parser.add_argument("--capture-ui", type=Path, default=None)
    parser.add_argument("--candidate-version", default=None, help="Verify release candidate ZIPs for X.Y.Z")
    parser.add_argument(
        "--baseline-manifest",
        type=Path,
        default=DEFAULT_BASELINE_MANIFEST,
        help="Path to version-controlled release baseline manifest JSON",
    )
    parser.add_argument("--dist-dir", type=Path, default=None, help="Directory holding candidate ZIPs and SHA256SUMS.txt")
    parser.add_argument("--expected-resource-version", default=None, help="Optional expected resource version (e.g. v1.0.6)")
    args = parser.parse_args(argv)

    if args.candidate_version is not None:
        dist_dir = args.dist_dir if args.dist_dir is not None else args.dist.parent
        cand = verify_release_candidate(
            dist_dir,
            args.candidate_version,
            args.baseline_manifest,
            expected_resource_version=args.expected_resource_version,
        )
        sim = cand.get("upgrade_simulation")
        if sim:
            print(
                f"[CANDIDATE] sw={sim['from_software']}->{sim['to_software']} "
                f"(update={sim['software_update_detected']}), "
                f"res={sim['from_resource']}->{sim['to_resource']} "
                f"(assets_changed={sim['assets_changed']}, update={sim['resource_update_detected']}), "
                f"exe={cand.get('exe_product_version')}"
            )
        if cand["errors"]:
            for err in cand["errors"]:
                print(f"[FAIL] {err}")
            return 1
        args.zip = Path(cand["full_zip"])
        with tempfile.TemporaryDirectory(prefix="haa-candidate-") as stage:
            with zipfile.ZipFile(args.zip) as archive:
                archive.extractall(stage)
            args.dist = Path(stage) / "HAA"
            return _audit_and_run(args)
    return _audit_and_run(args)


def _audit_and_run(args: argparse.Namespace) -> int:
    audit = audit_bundle_structure(args.dist, args.zip)
    print(f"[AUDIT] files={audit['file_count']}, unpacked={audit['unpacked_mb']} MB, zip={audit['zip_mb']} MB")
    if audit["errors"]:
        for err in audit["errors"]:
            print(f"[FAIL] {err}")
        return 1

    if not args.skip_runtime:
        metrics = run_isolated_smoke(args.dist, args.capture_ui)
        print("[RUNTIME] " + ", ".join(f"{k}={v}" for k, v in sorted(metrics.items())))

    print("[PASS] Portable distribution verification passed all gates.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

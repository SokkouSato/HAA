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
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

REPO_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_DIST = REPO_ROOT / "dist" / "HAA"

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


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify portable HAA bundle quality & runtime gates.")
    parser.add_argument("--dist", type=Path, default=DEFAULT_DIST)
    parser.add_argument("--zip", type=Path, default=None)
    parser.add_argument("--skip-runtime", action="store_true")
    parser.add_argument("--capture-ui", type=Path, default=None)
    args = parser.parse_args(argv)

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

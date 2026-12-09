"""End-to-end pending update probe exercising dist/HAA/updater/HAA.Updater.exe in isolation.

Verifies both FULL and OTA update flows against a temporary copy of dist/HAA:
- Stages HAA.Updater.exe into update/runner-<guid>/
- Preserves user config/haa.json, data/state.json, and unmanaged data/auto_combat/custom.json
- Applies updated files & removes OTA removelist entries
- Clears config/update-pending.json and writes update/pending-update-success.txt
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import uuid
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_DIST = REPO_ROOT / "dist" / "HAA"


def _make_zip(zip_path: Path, files: dict[str, str]) -> None:
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for rel, content in files.items():
            zf.writestr(rel, content.encode("utf-8"))


def _run_updater(stage: Path, package_path: Path, package_type: str) -> subprocess.CompletedProcess:
    runner_dir = stage / "update" / f"runner-{uuid.uuid4().hex}"
    runner_dir.mkdir(parents=True, exist_ok=True)
    src_exe = stage / "updater" / "HAA.Updater.exe"
    dst_exe = runner_dir / "HAA.Updater.exe"
    shutil.copy2(src_exe, dst_exe)

    success_file = stage / "update" / "pending-update-success.txt"
    failure_file = stage / "update" / "pending-update-failure.txt"

    # Use a harmless dummy relaunch target (cmd? NO — zero scripts; use a tiny non-existent or noop path?
    # HAA.Updater.exe launches RelaunchExecutable only if File.Exists, so point to a marker-safe dummy or skip.)
    relaunch_dummy = stage / "__no_relaunch_in_probe__.exe"

    return subprocess.run(
        [
            str(dst_exe),
            "--ParentProcessId", "0",
            "--RootDirectory", str(stage),
            "--PackagePath", str(package_path),
            "--SuccessFile", str(success_file),
            "--FailureFile", str(failure_file),
            "--RelaunchExecutable", str(relaunch_dummy),
            "--PackageType", package_type,
        ],
        cwd=str(runner_dir),
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=30,
    )


def run_probe(dist_root: Path) -> None:
    updater_exe = dist_root / "updater" / "HAA.Updater.exe"
    if not updater_exe.is_file():
        raise FileNotFoundError(f"Missing updater binary: {updater_exe}")

    with tempfile.TemporaryDirectory(prefix="haa-update-probe-") as tmp:
        stage = Path(tmp) / "HAA"
        stage.mkdir(parents=True)

        # Minimal isolated copy mirroring dist/HAA layout (fast copy)
        (stage / "HAA.exe").write_text("host-v1", encoding="utf-8")
        (stage / "HAA.dll").write_text("dll-v1", encoding="utf-8")
        (stage / "HAA.runtimeconfig.json").write_text("{}", encoding="utf-8")
        (stage / "obsolete.txt").write_text("remove-me", encoding="utf-8")
        (stage / "updater").mkdir()
        shutil.copy2(updater_exe, stage / "updater" / "HAA.Updater.exe")
        (stage / "filelist.txt").write_text("HAA.exe\nHAA.dll\nHAA.runtimeconfig.json\nobsolete.txt\nupdater/HAA.Updater.exe\n", encoding="utf-8")

        # Seed user runtime state that MUST survive both OTA and FULL updates
        (stage / "config").mkdir()
        (stage / "config" / "haa.json").write_text('{"version":1,"activeProfileId":"user-keep"}', encoding="utf-8")
        (stage / "data" / "auto_combat").mkdir(parents=True)
        (stage / "data" / "state.json").write_text('{"HAA":{"weekly_missions":{"m1":5}}}', encoding="utf-8")
        (stage / "data" / "auto_combat" / "my_custom.json").write_text('{"custom":true}', encoding="utf-8")

        # --- Test 1: OTA update ---
        ota_pkg = stage / "update" / "packages" / "haa-ota.zip"
        ota_pkg.parent.mkdir(parents=True, exist_ok=True)
        _make_zip(ota_pkg, {
            "HAA.dll": "dll-v2-ota",
            "removelist.txt": "obsolete.txt\n",
            "filelist.txt": "HAA.exe\nHAA.dll\nHAA.runtimeconfig.json\nupdater/HAA.Updater.exe\n",
        })
        (stage / "config" / "update-pending.json").write_text(
            json.dumps({"targetVersion": "2.0.1", "packagePath": str(ota_pkg), "packageType": "ota"}),
            encoding="utf-8",
        )

        res1 = _run_updater(stage, ota_pkg, "ota")
        if res1.returncode != 0:
            raise RuntimeError(f"OTA update failed (rc={res1.returncode}): {res1.stderr}")
        assert (stage / "HAA.dll").read_text(encoding="utf-8") == "dll-v2-ota"
        assert not (stage / "obsolete.txt").exists(), "OTA removelist entry should be removed"
        assert not (stage / "config" / "update-pending.json").exists(), "pending marker should be cleared"
        assert (stage / "update" / "pending-update-success.txt").is_file()
        assert "user-keep" in (stage / "config" / "haa.json").read_text(encoding="utf-8")
        assert '"m1":5' in (stage / "data" / "state.json").read_text(encoding="utf-8")
        assert (stage / "data" / "auto_combat" / "my_custom.json").is_file()
        print("[PASS] OTA pending update probe passed (files updated, obsolete removed, user data preserved).")

        # --- Test 2: FULL update with HAA/ prefix ---
        full_pkg = stage / "update" / "packages" / "haa-full.zip"
        _make_zip(full_pkg, {
            "HAA/HAA.exe": "host-v3-full",
            "HAA/HAA.dll": "dll-v3-full",
            "HAA/HAA.runtimeconfig.json": '{"v":3}',
            "HAA/filelist.txt": "HAA.exe\nHAA.dll\nHAA.runtimeconfig.json\n",
        })
        (stage / "config" / "update-pending.json").write_text(
            json.dumps({"targetVersion": "3.0.0", "packagePath": str(full_pkg), "packageType": "full"}),
            encoding="utf-8",
        )

        res2 = _run_updater(stage, full_pkg, "full")
        if res2.returncode != 0:
            raise RuntimeError(f"FULL update failed (rc={res2.returncode}): {res2.stderr}")
        assert (stage / "HAA.dll").read_text(encoding="utf-8") == "dll-v3-full"
        assert "user-keep" in (stage / "config" / "haa.json").read_text(encoding="utf-8")
        assert '"m1":5' in (stage / "data" / "state.json").read_text(encoding="utf-8")
        assert (stage / "data" / "auto_combat" / "my_custom.json").is_file()
        print("[PASS] FULL pending update probe passed (HAA/ prefix stripped, user data preserved).")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Probe packaged HAA.Updater.exe OTA & FULL flows.")
    parser.add_argument("--dist", type=Path, default=DEFAULT_DIST)
    args = parser.parse_args(argv)
    run_probe(args.dist)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

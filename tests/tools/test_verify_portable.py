"""Unit tests for tools/verify_portable.py hard quality gates."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import verify_portable


def _seed_valid_bundle(root: Path) -> None:
    files = [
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
    ]
    for rel in files:
        p = root / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(b"ok")
    (root / "filelist.txt").write_text("\n".join(files) + "\n", encoding="utf-8")


class VerifyPortableTests(unittest.TestCase):
    def test_valid_minimal_bundle_passes_audit(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_bundle(dist)
            res = verify_portable.audit_bundle_structure(dist)
            self.assertEqual(res["errors"], [])

    def test_forbidden_qt_scripts_and_duplicate_maa_bin_are_rejected(self):
        cases = [
            "runtime/python/Lib/site-packages/PySide6/Qt6Core.dll",
            "launch.bat",
            "install.ps1",
            "Microsoft.Windows.SDK.NET.dll",
            "runtime/python/Lib/site-packages/maa/bin/MaaFramework.dll",
            "runtime/python/Lib/site-packages/pytest/__init__.py",
            "runtime/python/Lib/site-packages/loguru/__init__.py",
            "MAH-GUI-Preview/app/main.py",
        ]
        for bad_rel in cases:
            with self.subTest(bad_rel=bad_rel):
                with tempfile.TemporaryDirectory() as tmp:
                    dist = Path(tmp) / "HAA"
                    _seed_valid_bundle(dist)
                    bad = dist / bad_rel
                    bad.parent.mkdir(parents=True, exist_ok=True)
                    bad.write_bytes(b"bad")
                    res = verify_portable.audit_bundle_structure(dist)
                    self.assertTrue(
                        any("Forbidden assets" in e for e in res["errors"]),
                        f"Expected forbidden asset error for {bad_rel}, got {res['errors']}",
                    )

    def test_multi_file_updater_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            _seed_valid_bundle(dist)
            (dist / "updater" / "coreclr.dll").write_bytes(b"extra")
            res = verify_portable.audit_bundle_structure(dist)
            self.assertTrue(any("updater/" in e for e in res["errors"]))


if __name__ == "__main__":
    unittest.main()

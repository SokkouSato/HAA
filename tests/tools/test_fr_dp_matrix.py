"""Unit tests for tools/check_fr_dp_matrix.py architecture matrix gate."""

from __future__ import annotations

import copy
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "tools"
sys.path.insert(0, str(TOOLS_DIR))

import check_fr_dp_matrix

MATRIX_PATH = REPO_ROOT / "docs" / "architecture" / "fr_dp_matrix.json"
BASELINE_PATH = REPO_ROOT / "docs" / "architecture" / "fr_dp_baseline.json"
LOCK_PATH = REPO_ROOT / "docs" / "architecture" / "fr_dp_baseline.sha256"
CHECKER_SCRIPT = TOOLS_DIR / "check_fr_dp_matrix.py"


def _write_json(path: Path, data: dict) -> None:
    path.write_text(
        json.dumps(data, indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
        newline="\n",
    )


def _write_lock(lock_path: Path, baseline_path: Path, digest: str | None = None) -> str:
    sha = digest or check_fr_dp_matrix.compute_baseline_sha256(baseline_path)
    lock_path.write_text(
        f"{sha}  {baseline_path.name}\n",
        encoding="utf-8",
        newline="\n",
    )
    return sha


def _load_repo_baseline() -> dict:
    return json.loads(BASELINE_PATH.read_text(encoding="utf-8"))


class FrDpMatrixTests(unittest.TestCase):
    def test_repo_matrix_and_baseline_lock_pass(self):
        proc = subprocess.run(
            [
                sys.executable,
                "-X",
                "utf8",
                str(CHECKER_SCRIPT),
                str(MATRIX_PATH),
                "--base",
                str(BASELINE_PATH),
                "--baseline-lock",
                str(LOCK_PATH),
                "--require-ids",
                "live_monitor,debug_cleanup,heartpick",
            ],
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )
        self.assertEqual(proc.returncode, 0, msg=proc.stderr or proc.stdout)
        self.assertIn("FR-DP matrix valid", proc.stdout)
        self.assertIn("core=6", proc.stdout)
        self.assertIn("tool=3", proc.stdout)

        data = _load_repo_baseline()
        ids = [item["id"] for item in data["items"]]
        self.assertEqual(
            ids,
            [
                "startup",
                "dungeon",
                "combat",
                "weekly",
                "reward",
                "post_action",
                "live_monitor",
                "debug_cleanup",
            ],
        )

    def test_new_tool_depending_downward_passes(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            cand_data = copy.deepcopy(base_data)
            cand_data["items"].append(
                {
                    "id": "log_exporter",
                    "kind": "tool",
                    "fr": "FR-T3 诊断日志导出",
                    "dp": "DP-T3 日志导出器",
                    "depends_on": ["startup", "debug_cleanup"],
                }
            )
            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_json(cand_path, cand_data)
            _write_lock(lock_path, base_path)

            errors = check_fr_dp_matrix.validate_matrix(
                cand_path,
                base_path,
                baseline_lock_path=lock_path,
                require_ids=["live_monitor", "debug_cleanup", "log_exporter"],
            )
            self.assertEqual(errors, [])

    def test_core_row_adding_dependency_on_new_tool_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            cand_data = copy.deepcopy(base_data)
            cand_data["items"].append(
                {
                    "id": "perf_probe",
                    "kind": "tool",
                    "fr": "FR-T3 性能探针",
                    "dp": "DP-T3 性能探针工具",
                    "depends_on": [],
                }
            )
            for item in cand_data["items"]:
                if item["id"] == "combat":
                    item["depends_on"].append("perf_probe")
                    break

            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_json(cand_path, cand_data)
            _write_lock(lock_path, base_path)

            errors = check_fr_dp_matrix.validate_matrix(
                cand_path, base_path, baseline_lock_path=lock_path
            )
            self.assertTrue(errors)
            joined = "\n".join(errors)
            self.assertIn("combat", joined)
            self.assertIn("perf_probe", joined)
            self.assertIn("upper-right", joined)

    def test_cycle_between_two_tools_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            cand_data = copy.deepcopy(base_data)
            cand_data["items"].extend(
                [
                    {
                        "id": "tool_alpha",
                        "kind": "tool",
                        "fr": "FR-T3 Alpha",
                        "dp": "DP-T3 Alpha",
                        "depends_on": ["tool_beta"],
                    },
                    {
                        "id": "tool_beta",
                        "kind": "tool",
                        "fr": "FR-T4 Beta",
                        "dp": "DP-T4 Beta",
                        "depends_on": ["tool_alpha"],
                    },
                ]
            )

            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_json(cand_path, cand_data)
            _write_lock(lock_path, base_path)

            errors = check_fr_dp_matrix.validate_matrix(
                cand_path, base_path, baseline_lock_path=lock_path
            )
            self.assertTrue(errors)
            joined = "\n".join(errors)
            self.assertIn("cycle", joined)
            self.assertIn("tool_alpha", joined)
            self.assertIn("tool_beta", joined)

    def test_unknown_dependency_id_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            cand_data = copy.deepcopy(base_data)
            cand_data["items"].append(
                {
                    "id": "broken_tool",
                    "kind": "tool",
                    "fr": "FR-T3 Broken",
                    "dp": "DP-T3 Broken",
                    "depends_on": ["nonexistent_dep"],
                }
            )

            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_json(cand_path, cand_data)
            _write_lock(lock_path, base_path)

            errors = check_fr_dp_matrix.validate_matrix(
                cand_path, base_path, baseline_lock_path=lock_path
            )
            self.assertTrue(errors)
            joined = "\n".join(errors)
            self.assertIn("unknown id", joined)
            self.assertIn("nonexistent_dep", joined)

    def test_tampered_baseline_without_lock_update_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_lock(lock_path, base_path)

            # Silently mutate both baseline and matrix without updating lock file.
            tampered = copy.deepcopy(base_data)
            tampered["items"][0]["fr"] = "FR-1 篡改后的描述"
            _write_json(base_path, tampered)
            _write_json(cand_path, tampered)

            # Explicit lock check rejects tampering.
            errors = check_fr_dp_matrix.validate_matrix(
                cand_path, base_path, baseline_lock_path=lock_path
            )
            self.assertTrue(errors)
            self.assertIn("baseline lock mismatch", "\n".join(errors))

            # Auto-discovered co-located lock file also rejects tampering.
            auto_errors = check_fr_dp_matrix.validate_matrix(cand_path, base_path)
            self.assertTrue(auto_errors)
            self.assertIn("baseline lock mismatch", "\n".join(auto_errors))

    def test_require_ids_missing_tool_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_json(cand_path, base_data)
            _write_lock(lock_path, base_path)

            errors = check_fr_dp_matrix.validate_matrix(
                cand_path,
                base_path,
                baseline_lock_path=lock_path,
                require_ids=["live_monitor", "unregistered_tool"],
            )
            self.assertTrue(errors)
            joined = "\n".join(errors)
            self.assertIn("missing from matrix", joined)
            self.assertIn("unregistered_tool", joined)

    def test_explicit_self_dependency_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_data = _load_repo_baseline()
            cand_data = copy.deepcopy(base_data)
            cand_data["items"].append(
                {
                    "id": "self_dep_tool",
                    "kind": "tool",
                    "fr": "FR-T3 SelfDep",
                    "dp": "DP-T3 SelfDep",
                    "depends_on": ["self_dep_tool"],
                }
            )

            base_path = root / "fr_dp_baseline.json"
            cand_path = root / "fr_dp_matrix.json"
            lock_path = root / "fr_dp_baseline.sha256"
            _write_json(base_path, base_data)
            _write_json(cand_path, cand_data)
            _write_lock(lock_path, base_path)

            errors = check_fr_dp_matrix.validate_matrix(
                cand_path, base_path, baseline_lock_path=lock_path
            )
            self.assertTrue(errors)
            self.assertIn("implicit", "\n".join(errors))


if __name__ == "__main__":
    unittest.main()

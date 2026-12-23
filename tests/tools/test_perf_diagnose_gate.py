"""Tests for exp-release.yml Agent-Friendly perf telemetry gate and workflow coverage."""

from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "tools"
EXP_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "exp-release.yml"
TINY_OCR_PATH = REPO_ROOT / "src" / "agent" / "utils" / "tiny_ocr_ctypes.py"
PERF_DIAGNOSE_PATH = TOOLS_DIR / "perf_diagnose.py"
COVERAGE_SCRIPT = TOOLS_DIR / "check_workflow_coverage.py"

if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import check_workflow_coverage  # noqa: E402


def _extract_probe_script(workflow_text: str) -> str:
    match = re.search(
        r"\$probe\s*=\s*@'\r?\n(.*?)\r?\n[ \t]*'@",
        workflow_text,
        flags=re.DOTALL,
    )
    if not match:
        raise AssertionError("Could not find $probe = @' ... '@ block in exp-release.yml")
    raw_lines = match.group(1).splitlines()
    non_empty = [len(line) - len(line.lstrip(" ")) for line in raw_lines if line.strip()]
    indent = min(non_empty) if non_empty else 0
    return "\n".join(line[indent:] if len(line) >= indent else "" for line in raw_lines) + "\n"


def _is_tiny_ocr_ready() -> bool:
    spec = importlib.util.spec_from_file_location("gate_test_tiny_ocr", TINY_OCR_PATH)
    if spec is None or spec.loader is None:
        return False
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return bool(mod.is_available())


class PerfDiagnoseGateTests(unittest.TestCase):
    def test_workflow_coverage_passes_and_requires_perf_diagnose_gate(self) -> None:
        items = {item.id: item for item in check_workflow_coverage.EXP_REQUIRED_CHECKS}
        self.assertIn("perf_diagnose_gate", items)
        self.assertEqual(items["perf_diagnose_gate"].tokens, ("perf_diagnose.py", "HAA_PERF_TRACE"))
        self.assertEqual(check_workflow_coverage.check_coverage(), [])

        proc = subprocess.run(
            [sys.executable, "-X", "utf8", str(COVERAGE_SCRIPT)],
            cwd=REPO_ROOT,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )
        self.assertEqual(proc.returncode, 0, msg=proc.stderr or proc.stdout)
        self.assertIn("[OK] Workflow coverage verified", proc.stdout)

        exp_text = EXP_WORKFLOW.read_text(encoding="utf-8")
        with tempfile.TemporaryDirectory() as tmpdir:
            broken_exp = Path(tmpdir) / "exp-release.yml"
            broken_exp.write_text(
                exp_text.replace("perf_diagnose.py", "removed_tool.py"),
                encoding="utf-8",
            )
            errors = check_workflow_coverage.check_coverage(exp_workflow=broken_exp)
            self.assertTrue(any("perf_diagnose_gate" in err and "perf_diagnose.py" in err for err in errors))

    def test_exp_release_workflow_wires_perf_gate_after_tests(self) -> None:
        exp_text = EXP_WORKFLOW.read_text(encoding="utf-8")
        self.assertIn("Run Agent-Friendly perf telemetry gate", exp_text)
        self.assertIn("HAA_PERF_TRACE", exp_text)
        self.assertIn("tools/perf_diagnose.py .tools/perf_trace.jsonl --max-p50-ms 35 --max-fallback-rate 0.0", exp_text)
        self.assertIn("GITHUB_STEP_SUMMARY", exp_text)
        self.assertIn("Remove-Item -LiteralPath $tracePath", exp_text)

        tests_idx = exp_text.index("Run Core, WPF, Updater, Agent and tools tests")
        gate_idx = exp_text.index("Run Agent-Friendly perf telemetry gate")
        build_idx = exp_text.index("Build experimental release from clean checkout")
        self.assertLess(tests_idx, gate_idx)
        self.assertLess(gate_idx, build_idx)

        try:
            import yaml
        except ImportError:
            return
        parsed = yaml.safe_load(exp_text)
        step_names = [s.get("name") for s in parsed["jobs"]["build"]["steps"] if isinstance(s, dict)]
        self.assertIn("Run Agent-Friendly perf telemetry gate", step_names)

    def test_offline_probe_and_perf_diagnose_real_run(self) -> None:
        if not _is_tiny_ocr_ready():
            self.skipTest("haa_ocr_tiny.dll / rec_v6_tiny.f16.bin unavailable")

        probe_code = _extract_probe_script(EXP_WORKFLOW.read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory() as tmpdir:
            trace_path = Path(tmpdir) / "perf_trace.jsonl"
            env = dict(os.environ)
            env["HAA_PERF_TRACE"] = str(trace_path)

            probe_proc = subprocess.run(
                [sys.executable, "-X", "utf8", "-"],
                input=probe_code,
                cwd=REPO_ROOT,
                env=env,
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(probe_proc.returncode, 0, msg=probe_proc.stderr or probe_proc.stdout)
            self.assertTrue(trace_path.is_file())

            events = [json.loads(line) for line in trace_path.read_text(encoding="utf-8").splitlines() if line.strip()]
            self.assertEqual(len(events), 10)
            for ev in events:
                self.assertEqual(ev["stage"], "select_support_page_scan")
                self.assertEqual(ev["backend"], "tiny_dll")
                self.assertFalse(ev["meta"].get("fallback"))

            diag_proc = subprocess.run(
                [
                    sys.executable,
                    "-X",
                    "utf8",
                    str(PERF_DIAGNOSE_PATH),
                    str(trace_path),
                    "--max-p50-ms",
                    "35",
                    "--max-fallback-rate",
                    "0.0",
                ],
                cwd=REPO_ROOT,
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(diag_proc.returncode, 0, msg=diag_proc.stderr or diag_proc.stdout)
            report = json.loads(diag_proc.stdout.strip())
            self.assertEqual(report["mode"], "single")
            self.assertEqual(report["status"], "ok")
            self.assertEqual(report["total_events"], 10)
            self.assertEqual(report["alerts"], [])

            stage = report["stages"]["select_support_page_scan"]
            self.assertEqual(stage["count"], 10)
            self.assertEqual(stage["ok_count"], 10)
            self.assertEqual(stage["fallback_rate"], 0.0)
            self.assertLessEqual(stage["p50_ms"], 35.0)
            self.assertIn("tiny_dll", stage["backends"])

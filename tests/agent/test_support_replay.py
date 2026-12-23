"""Tests for sanitized blackbox support replay recording and offline CLI replay/diff."""

from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

from agent_modules import ROOT, load_agent_module


def _load_module(name: str, rel_path: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / rel_path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


srp = _load_module("haa_test_support_replay", "src/agent/utils/support_replay.py")
sr = _load_module("haa_test_support_rules_for_replay", "src/agent/utils/support_rules.py")
replay_cli = _load_module("haa_test_replay_cli", "tools/replay_support.py")

EXPECTED_CARD_KEYS = {
    "character_id",
    "ar_id",
    "element",
    "Level",
    "HP",
    "ATK",
    "S.A.Lv",
    "Skill",
    "AR_Lv",
    "is_friend",
    "page_index",
    "slot_index",
}


class SupportReplayTests(unittest.TestCase):
    def test_unset_or_blank_env_performs_zero_disk_io(self):
        rule = sr.normalize_support_rule({"rule": {"sort": {"mode": "atk"}}})
        cands = [{"Level": 80, "HP": 9000, "ATK": 8500}]
        for env_val in (None, "", "   "):
            patch_env = {} if env_val is None else {"HAA_REPLAY_DUMP": env_val}
            with patch.dict(os.environ, patch_env, clear=False):
                if env_val is None:
                    os.environ.pop("HAA_REPLAY_DUMP", None)
                with (
                    patch("builtins.open", side_effect=AssertionError("open must not be called")),
                    patch("os.makedirs", side_effect=AssertionError("makedirs must not be called")),
                ):
                    res = srp.record_support_decision(
                        rule=rule,
                        candidates=cands,
                        selected=cands[0],
                        pages_scanned=1,
                    )
                    self.assertIsNone(res)
                    self.assertFalse(srp.is_replay_enabled())

    def test_sanitized_recording_format_and_pii_stripping(self):
        rule = sr.normalize_support_rule({
            "rule": {
                "search_level": "preferred",
                "filters": [{"field": "character", "op": "eq", "value": "masakado", "variant_id": 2}],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        cands = [
            {
                "character_name": "kyouma",
                "character_id": 1,
                "ar_name": "ar_7thAnniversary_gift",
                "element": "fire",
                "Level": 70,
                "HP": 8100,
                "ATK": 9999,
                "S.A.Lv": 5,
                "Skill": 100,
                "AR_Lv": 10,
                "is_friend": False,
                "tab": "default",
                "_scan_page": 0,
                "pos": 0,
                "box": [730, 175, 220, 90],
                "_band": [165, 315],
                "avatar_roi": [488, 165, 104, 150],
                "ar_roi": [611, 165, 104, 150],
                "_identity": {"player": "SecretUserA", "rank": 111},
            },
            {
                "character_name": "masakado",
                "character_id": 2,
                "ar_name": "ar_7thAnniversary_exchange",
                "element": "world",
                "Level": 85,
                "HP": 11240,
                "ATK": 9200,
                "S.A.Lv": 10,
                "Skill": 100,
                "AR_Lv": 50,
                "is_friend": True,
                "tab": "world",
                "_scan_page": 0,
                "pos": 1,
                "box": [730, 335, 220, 90],
                "_band": [325, 475],
                "_identity": {"player": "SecretUserB", "rank": 222},
            },
        ]

        with tempfile.TemporaryDirectory() as tmpdir:
            dump_path = Path(tmpdir) / "nested" / "replay.jsonl"
            with patch.dict(os.environ, {"HAA_REPLAY_DUMP": str(dump_path)}):
                self.assertTrue(srp.is_replay_enabled())
                rec = srp.record_support_decision(
                    rule=rule,
                    candidates=cands,
                    selected=cands[1],
                    pages_scanned=2,
                    backend_summary={"fast": False, "tabs": ["default", "world"]},
                )
            self.assertIsNotNone(rec)
            raw_text = dump_path.read_text(encoding="utf-8")
            for forbidden in ("SecretUserA", "SecretUserB", "_identity", "avatar_roi", "ar_roi", "_band"):
                self.assertNotIn(forbidden, raw_text)

            lines = [json.loads(line) for line in raw_text.splitlines() if line.strip()]
            self.assertEqual(len(lines), 1)
            entry = lines[0]
            self.assertEqual(entry["pages_scanned"], 2)
            self.assertEqual(len(entry["candidates"]), 2)
            for c in entry["candidates"]:
                self.assertEqual(set(c.keys()), EXPECTED_CARD_KEYS)
            self.assertEqual(entry["candidates"][0]["character_id"], "kyouma_01")
            self.assertEqual(entry["candidates"][0]["ar_id"], "ar_7thAnniversary_gift")
            self.assertEqual(entry["candidates"][0]["page_index"], 0)
            self.assertEqual(entry["candidates"][0]["slot_index"], 0)
            self.assertEqual(entry["candidates"][1]["character_id"], "masakado_02")
            self.assertEqual(entry["candidates"][1]["page_index"], 1)
            self.assertEqual(entry["candidates"][1]["slot_index"], 0)
            self.assertEqual(entry["selected"], entry["candidates"][1])

    def test_internal_exceptions_are_silently_swallowed(self):
        rule = sr.normalize_support_rule({"rule": {"sort": {"mode": "atk"}}})
        cands = [{"Level": 80, "HP": 9000, "ATK": 8500}]
        with tempfile.TemporaryDirectory() as tmpdir:
            # Pointing to a directory triggers PermissionError/IsADirectoryError on open("a")
            with patch.dict(os.environ, {"HAA_REPLAY_DUMP": tmpdir}):
                res = srp.record_support_decision(
                    rule=rule, candidates=cands, selected=cands[0], pages_scanned=1
                )
                self.assertIsNone(res)

            bad_path = Path(tmpdir) / "ok.jsonl"
            with patch.dict(os.environ, {"HAA_REPLAY_DUMP": str(bad_path)}):
                with patch("builtins.open", side_effect=OSError("disk full")):
                    res2 = srp.record_support_decision(
                        rule=rule, candidates=cands, selected=cands[0], pages_scanned=1
                    )
                    self.assertIsNone(res2)

    def test_select_support_v2_rule_integration_and_graceful_degradation(self):
        import numpy as np

        shared = NS(select_support_fast=False)
        helper = load_agent_module("agent/utils/action_helpers.py", info_share=shared)
        mod = load_agent_module(
            "agent/custom/action/select_support.py",
            info_share=shared,
            act_mgr=helper.act_mgr,
            proj_path=NS(AUTO_COMBAT_DIR="unused", UI_FILE="unused", CHAR_FILE="unused", IMAGE_DIR=Path("unused")),
        )
        action = mod.SelectSupport()
        action.UI_DATA = {"support": {"default": "fight/support/support_default.png"}}

        ctx = Mock()
        ctx.tasker.stopping = False
        ctx.tasker.controller.cached_image = np.zeros((720, 1280, 3), dtype=np.uint8)
        ctx.tasker.controller.post_screencap.return_value.wait.return_value = None
        ctx.tasker.controller.post_click.return_value.wait.return_value = None

        page0 = [
            {
                "Level": 75, "Skill": 100, "S.A.Lv": 1, "HP": 8000, "ATK": 7100, "AR_Lv": 0,
                "box": [730, 200, 220, 90], "_band": [180, 300],
                "_identity": {"player": "PrivatePlayer0", "HP": 8000, "ATK": 7100, "Level": 75},
            },
            {
                "Level": 80, "Skill": 100, "S.A.Lv": 5, "HP": 9000, "ATK": 8200, "AR_Lv": 0,
                "box": [730, 350, 220, 90], "_band": [330, 450],
                "_identity": {"player": "PrivatePlayer1", "HP": 9000, "ATK": 8200, "Level": 80},
            },
        ]
        page1 = [
            {
                "Level": 85, "Skill": 100, "S.A.Lv": 10, "HP": 10500, "ATK": 9800, "AR_Lv": 0,
                "box": [730, 200, 220, 90], "_band": [180, 300],
                "_identity": {"player": "PrivatePlayer2", "HP": 10500, "ATK": 9800, "Level": 85},
            }
        ]
        scan_returns = [
            ([dict(c) for c in page0], ["PrivatePlayer0", "PrivatePlayer1"]),
            ([dict(c) for c in page1], ["PrivatePlayer2"]),
        ]
        rule_hit = sr.normalize_support_rule({
            "rule": {
                "search_level": "free",
                "max_pages_per_tab": 2,
                "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })
        rule_miss = sr.normalize_support_rule({
            "rule": {
                "search_level": "free",
                "max_pages_per_tab": 1,
                "filters": [{"field": "ATK", "op": "gte", "value": 99999}],
                "sort": {"mode": "atk"},
                "fallback": "fail",
            }
        })

        with tempfile.TemporaryDirectory() as tmpdir:
            dump_path = Path(tmpdir) / "live.jsonl"
            with patch.dict(os.environ, {"HAA_REPLAY_DUMP": str(dump_path)}):
                with (
                    patch.object(action, "_click_support_tab", return_value=True),
                    patch.object(action, "_ensure_info_view", return_value=True),
                    patch.object(action, "_scroll_support_to_top"),
                    patch.object(action, "_swipe_support_list"),
                    patch.object(action, "_relocate_selected_box", return_value=[730, 200, 220, 90]),
                    patch.object(action, "_scan_live_page_cards", side_effect=scan_returns),
                    patch.object(action, "_identify_winner_card_if_needed"),
                ):
                    self.assertTrue(action._run_v2_rule(ctx, rule_hit, {}))

                with (
                    patch.object(action, "_click_support_tab", return_value=True),
                    patch.object(action, "_ensure_info_view", return_value=True),
                    patch.object(action, "_scan_live_page_cards", return_value=([dict(page0[0])], ["PrivatePlayer0"])),
                ):
                    self.assertFalse(action._run_v2_rule(ctx, rule_miss, {}))

            raw_text = dump_path.read_text(encoding="utf-8")
            self.assertNotIn("PrivatePlayer", raw_text)
            records = [json.loads(line) for line in raw_text.splitlines() if line.strip()]
            self.assertEqual(len(records), 2)
            self.assertEqual(records[0]["pages_scanned"], 2)
            self.assertEqual(len(records[0]["candidates"]), 3)
            self.assertEqual(records[0]["selected"]["ATK"], 9800)
            self.assertEqual(records[0]["selected"]["page_index"], 1)
            self.assertIsNone(records[1]["selected"])

            # Verify replay CLI matches live select_support decisions 100%
            report, rc = replay_cli.verify_replay(dump_path)
            self.assertEqual(rc, 0)
            self.assertEqual(report["mismatch_count"], 0)
            self.assertEqual(report["matched_count"], 2)

            # Graceful degradation when utils.support_replay is unavailable
            with (
                patch.object(mod, "support_replay", None),
                patch.object(action, "_click_support_tab", return_value=True),
                patch.object(action, "_ensure_info_view", return_value=True),
                patch.object(action, "_scan_live_page_cards", return_value=([dict(page1[0])], ["PrivatePlayer2"])),
                patch.object(action, "_identify_winner_card_if_needed"),
            ):
                self.assertTrue(action._run_v2_rule(ctx, rule_miss | {"filters": []}, {}))

    def _build_session_dump(self, dump_path: Path, count: int = 10) -> None:
        rules = [
            sr.normalize_support_rule({
                "rule": {
                    "filters": [{"field": "ATK", "op": "gte", "value": 8000}],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }),
            sr.normalize_support_rule({
                "rule": {
                    "filters": [
                        {"field": "character", "op": "eq", "value": "masakado", "variant_id": 2},
                        {"field": "HP", "op": "gte", "value": 8000},
                    ],
                    "sort": {"mode": "expression", "expression": "0.4 * HP + 0.6 * ATK"},
                    "fallback": "highest_atk",
                }
            }),
            sr.normalize_support_rule({
                "rule": {
                    "custom_filter": True,
                    "filter_expression": "atk >= 7500 and (elem == 'water' or friend)",
                    "sort": {"mode": "weighted", "weights": {"ATK": 1.0, "AR_Lv": 200.0}},
                    "fallback": "fail",
                }
            }),
            sr.normalize_support_rule({
                "rule": {
                    "filters": [{"field": "ar_effect", "op": "eq", "value": "flower"}],
                    "sort": {"mode": "atk"},
                    "fallback": "fail",
                }
            }),
        ]
        ar_data = {"ar_8thAnniversary_exchange": {"effect": {"flower": "self"}}}

        with patch.dict(os.environ, {"HAA_REPLAY_DUMP": str(dump_path)}):
            for idx in range(count):
                rule = rules[idx % len(rules)]
                cands = []
                for p in range(4):
                    for s in range(3):
                        base = idx * 10 + p * 3 + s
                        cands.append({
                            "character_name": "masakado" if (p == 1 and s == 1) else "kyouma",
                            "character_id": 2 if (p == 1 and s == 1) else 1,
                            "ar_name": "ar_8thAnniversary_exchange" if (p == 2 and s == 0) else "ar_7thAnniversary_gift",
                            "element": "water" if s % 2 == 0 else "world",
                            "Level": 75 + ((base * 3) % 16),
                            "HP": 7500 + ((base * 317) % 5000),
                            "ATK": 7200 + ((base * 419) % 4500),
                            "S.A.Lv": 1 + (base % 10),
                            "Skill": 100,
                            "AR_Lv": (base * 7) % 60,
                            "is_friend": (p + s + idx) % 3 == 0,
                            "_scan_page": p,
                            "pos": p * 3 + s,
                        })
                best, _ = sr.select_best_by_rule(cands, rule, ar_data)
                srp.record_support_decision(
                    rule=rule,
                    candidates=cands,
                    selected=best,
                    pages_scanned=4,
                    backend_summary={"session_idx": idx},
                )

    def test_cli_verify_consistency_rc0_and_mismatch_rc2_and_diff_under_50ms(self):
        cli_path = str(ROOT / "tools" / "replay_support.py")
        with tempfile.TemporaryDirectory() as tmpdir:
            tmp = Path(tmpdir)
            dump_path = tmp / "session.jsonl"
            self._build_session_dump(dump_path, count=10)

            # 1. Consistency verify CLI (rc=0, < 50ms)
            proc_ok = subprocess.run(
                [sys.executable, cli_path, str(dump_path), "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(proc_ok.returncode, 0, msg=proc_ok.stderr or proc_ok.stdout)
            verify_payload = json.loads(proc_ok.stdout)
            self.assertEqual(verify_payload["mode"], "verify")
            self.assertEqual(verify_payload["status"], "ok")
            self.assertEqual(verify_payload["total_decisions"], 10)
            self.assertEqual(verify_payload["matched_count"], 10)
            self.assertEqual(verify_payload["mismatch_count"], 0)
            self.assertEqual(verify_payload["consistency_rate"], 1.0)
            self.assertLess(verify_payload["replay_elapsed_ms"], 50.0)

            # 2. Tamper one record -> mismatch detection (rc=2)
            tampered_path = tmp / "tampered.jsonl"
            lines = [json.loads(line) for line in dump_path.read_text(encoding="utf-8").splitlines() if line.strip()]
            lines[0]["selected"] = lines[0]["candidates"][0] if lines[0]["selected"] != lines[0]["candidates"][0] else lines[0]["candidates"][-1]
            tampered_path.write_text("\n".join(json.dumps(x) for x in lines) + "\n", encoding="utf-8")

            proc_bad = subprocess.run(
                [sys.executable, cli_path, str(tampered_path), "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(proc_bad.returncode, 2, msg=proc_bad.stderr or proc_bad.stdout)
            bad_payload = json.loads(proc_bad.stdout)
            self.assertEqual(bad_payload["status"], "mismatch")
            self.assertGreaterEqual(bad_payload["mismatch_count"], 1)
            self.assertTrue(bad_payload["decisions"][0]["diff_fields"])

            # 3. New rule diff CLI (--rule, < 50ms)
            new_rule_path = tmp / "new_rule.json"
            new_rule_path.write_text(
                json.dumps({
                    "rule": {
                        "filters": [{"field": "HP", "op": "gte", "value": 11000}],
                        "sort": {"mode": "expression", "expression": "0.7 * HP + 0.3 * ATK"},
                        "fallback": "best_score",
                    }
                }),
                encoding="utf-8",
            )
            proc_diff = subprocess.run(
                [sys.executable, cli_path, str(dump_path), "--rule", str(new_rule_path), "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(proc_diff.returncode, 0, msg=proc_diff.stderr or proc_diff.stdout)
            diff_payload = json.loads(proc_diff.stdout)
            self.assertEqual(diff_payload["mode"], "diff")
            self.assertEqual(diff_payload["total_decisions"], 10)
            self.assertGreaterEqual(diff_payload["changed_count"], 1)
            self.assertLess(diff_payload["replay_elapsed_ms"], 50.0)
            sample = diff_payload["decisions"][0]
            self.assertIn("score_delta", sample)
            self.assertIn("hit_transition", sample)

            # 4. Human-readable mode without --json also succeeds cleanly
            proc_text = subprocess.run(
                [sys.executable, cli_path, str(dump_path), "--rule", str(new_rule_path)],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(proc_text.returncode, 0)
            self.assertIn("mode=diff", proc_text.stdout)
            self.assertNotIn("\u00b7", proc_text.stdout)


if __name__ == "__main__":
    unittest.main()

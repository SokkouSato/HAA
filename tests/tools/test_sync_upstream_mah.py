"""Unit tests for tools/sync_upstream_mah.py."""

from __future__ import annotations

import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock
import zipfile

from PIL import Image

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import sync_upstream_mah as sync_tool


def _make_sample_png(path: Path, color: tuple[int, int, int, int] = (20, 120, 220, 255)) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    Image.new("RGBA", (32, 32), color).save(path, compress_level=0)


class CompatibilizeInterfaceTests(unittest.TestCase):
    def test_enforces_identity_agent_options_custom_daily_weekly_and_clears_json_defaults(self):
        upstream = {
            "interface_version": 2,
            "name": "MAH",
            "version": "v0.9.0",
            "agent": {"child_exec": "./python/python.exe", "child_args": ["main.py"], "identifier": "MAH"},
            "task": [
                {"name": "地城作战", "entry": "Dungeon.Entry", "option": ["choose_stage_dungeon", "json_load"]},
                {"name": "体力作战", "entry": "Combat.Entry", "option": ["choose_stage_AP"]},
            ],
            "option": {
                "choose_stage_AP": {
                    "type": "select",
                    "cases": [
                        {
                            "name": "自定义每日任务",
                            "label": "$custom_stage_AP",
                            "option": ["custom_stage_AP"],
                            "pipeline_override": {"Combat.Entry": {"next": "Wrong.Entry"}},
                        }
                    ],
                },
                "show_progress": {
                    "type": "show",
                    "shows": [
                        {
                            "name": "当前进度",
                            "path": "$current_progress_show_path",
                            "json_path": "MAH.weekly_missions",
                        }
                    ],
                },
                "select_json": {
                    "type": "input",
                    "inputs": [{"name": "全部文件名", "default": "default.json", "pipeline_type": "string"}],
                },
                "select_json_support": {
                    "type": "input",
                    "inputs": [{"name": "助战文件名", "default": "default.json", "pipeline_type": "string"}],
                },
                "select_combat_list": {
                    "type": "input",
                    "inputs": [{"name": "战斗列表文件名", "default": "flower.json", "pipeline_type": "string"}],
                },
                "play_times": {
                    "type": "input",
                    "inputs": [{"name": "次数", "default": "999", "pipeline_type": "int"}],
                },
            },
        }
        snapshot = json.loads(json.dumps(upstream))

        result = sync_tool.compatibilize_interface_doc(upstream, version_override="v1.2.3")

        # Input dict must not be mutated in place
        self.assertEqual(upstream, snapshot)

        self.assertEqual(result["name"], "HAA")
        self.assertEqual(result["version"], "v1.2.3")
        self.assertEqual(
            result["agent"],
            {"child_exec": "python", "child_args": ["agent/main.py"], "identifier": "HAA"},
        )

        dungeon_task, combat_task = result["task"]
        self.assertEqual(dungeon_task["option"], ["choose_stage_dungeon", "select_support_fast", "json_load"])
        self.assertEqual(combat_task["option"], ["choose_stage_AP", "select_support_fast"])
        self.assertIn("select_support_fast", result["option"])

        custom_case = result["option"]["choose_stage_AP"]["cases"][0]
        self.assertEqual(
            custom_case["pipeline_override"],
            {
                "Combat.Entry": {"next": "DailyRes.Entry"},
                "Global.AutoCombat.BacktoEntry": {"next": "DailyRes.Entry"},
                "DailyRes.Go1": {"next": "DailyRes.Custom.Entry"},
            },
        )

        self.assertEqual(result["option"]["show_progress"]["shows"][0]["json_path"], "HAA.weekly_missions")
        self.assertEqual(result["option"]["select_json"]["inputs"][0]["default"], "")
        self.assertEqual(result["option"]["select_json_support"]["inputs"][0]["default"], "")
        self.assertEqual(result["option"]["select_combat_list"]["inputs"][0]["default"], "")
        self.assertEqual(result["option"]["play_times"]["inputs"][0]["default"], "999")

    def test_interface_compatibilizer_is_idempotent_on_current_haa_interface(self):
        current = sync_tool.load_json_doc(REPO_ROOT / "assets" / "interface.json")
        self.assertEqual(sync_tool.compatibilize_interface_doc(current), current)


class CompatibilizeLocaleTests(unittest.TestCase):
    def test_rewrites_progress_path_and_preserves_v2_select_support_fast_per_lang(self):
        for lang, expected in sync_tool.LOCALE_SELECT_SUPPORT_FAST.items():
            with self.subTest(lang=lang):
                upstream = {
                    "current_progress_show_path": "./config/config.json",
                    "select_support_fast": "upstream old label",
                    "select_support_fast_description": "upstream old description",
                    "unrelated_key": "keep me",
                }
                result = sync_tool.compatibilize_locale_doc(upstream, lang)
                self.assertEqual(result["current_progress_show_path"], "./data/state.json")
                self.assertEqual(result["select_support_fast"], expected["select_support_fast"])
                self.assertEqual(
                    result["select_support_fast_description"],
                    expected["select_support_fast_description"],
                )
                self.assertEqual(result["unrelated_key"], "keep me")

    def test_locale_compatibilizer_is_idempotent_on_all_current_haa_locales(self):
        for lang, rel_path in sync_tool.LOCALE_FILE_MAP:
            with self.subTest(lang=lang):
                doc = sync_tool.load_json_doc(REPO_ROOT / "assets" / rel_path)
                self.assertEqual(sync_tool.compatibilize_locale_doc(doc, lang), doc)

    def test_rejects_unknown_locale_lang(self):
        with self.assertRaises(ValueError):
            sync_tool.compatibilize_locale_doc({}, "fr_fr")


class CompatibilizeGlobalCombatPipelineTests(unittest.TestCase):
    def test_strips_error_masking_on_error_and_preserves_first_clear_and_back_support(self):
        upstream = {
            "Global.AutoCombat.Entry": {"next": ["Global.AutoCombat.PreDrink"], "on_error": ["Global.AutoCombat.Back0"]},
            "Global.AutoCombat.SelectSupport": {"action": {"type": "Custom"}, "on_error": ["Global.AutoCombat.Back0"]},
            "Global.AutoCombat.TeamSelect": {"action": {"type": "Custom"}, "on_error": ["Global.GoBackToHomePage"]},
            "Global.AutoCombat.Formation": {"action": {"type": "Custom"}, "on_error": ["Global.AutoCombat.Back0"]},
            "Global.AutoCombat.PreDrink": {"action": {"type": "Custom"}, "on_error": ["Global.AutoCombat.Back0"]},
            "Global.AutoCombat.Count": {"next": ["Global.AutoCombat.Replay"], "on_error": ["Global.AutoCombat.Back0"]},
            "Global.AutoCombat.Drink1": {"next": ["Global.AutoCombat.Wait"], "on_error": ["Global.AutoCombat.Back0"]},
            "Global.AutoCombat.Back0": {"next": ["Global.AutoCombat.Back1", "Global.AutoCombat.BackSupport"]},
            "Global.AutoCombat.BackSupport": {
                "recognition": {"type": "ColorMatch", "param": {"roi": [0, 0, 1280, 720], "count": 100}},
                "action": {"type": "Click"},
            },
        }
        target_haa = sync_tool.load_json_doc(
            REPO_ROOT / "assets" / "resource" / "base" / "pipeline" / "combat" / "global_combat.json"
        )

        result = sync_tool.compatibilize_global_combat_pipeline(upstream, target_pipeline=target_haa)

        for node_name in sync_tool.STRIP_ON_ERROR_NODES:
            self.assertNotIn("on_error", result[node_name], f"{node_name} should not retain on_error")

        # Legitimate non-masking error transitions must remain intact
        self.assertEqual(result["Global.AutoCombat.Count"]["on_error"], ["Global.AutoCombat.Back0"])
        self.assertEqual(result["Global.AutoCombat.Drink1"]["on_error"], ["Global.AutoCombat.Back0"])

        # HAA FirstClear nodes and wiring preserved
        for fc_node in sync_tool.FIRST_CLEAR_NODES:
            self.assertEqual(result[fc_node], target_haa[fc_node])
        self.assertIn("Global.AutoCombat.FirstClear", result["Global.AutoCombat.Count"]["next"])
        self.assertIn("[JumpBack]Global.AutoCombat.FirstClearExit", result["Global.AutoCombat.Back0"]["next"])
        self.assertIn("[JumpBack]Global.AutoCombat.FirstClearBonus", result["Global.AutoCombat.Back0"]["next"])

        # Tightened BackSupport ROI & count preserved
        bs_param = result["Global.AutoCombat.BackSupport"]["recognition"]["param"]
        self.assertEqual(bs_param["roi"], [680, 476, 355, 125])
        self.assertEqual(bs_param["count"], 500)


class SyncMissingImagesAndIndexTests(unittest.TestCase):
    def _build_temp_fixtures(self, root: Path) -> tuple[Path, Path]:
        res_root = root / "mah_res"
        haa_assets = root / "haa_assets"

        (res_root / "index").mkdir(parents=True)
        for fname in ("ar.json", "characters.json", "characters_lowstar.json", "ui.json"):
            (res_root / "index" / fname).write_text("{}", encoding="utf-8")

        (res_root / "index" / "characters.json").write_text(
            json.dumps({"hero": {"1": {"path": "character/hero", "element": "fire"}}}),
            encoding="utf-8",
        )
        (res_root / "index" / "ar.json").write_text(
            json.dumps({"ar_one": {"path": "ar/ar_one.png"}}),
            encoding="utf-8",
        )

        _make_sample_png(res_root / "image" / "character" / "hero" / "01.png")
        _make_sample_png(res_root / "image" / "ar" / "ar_one.png")
        _make_sample_png(res_root / "image" / "ui" / "existing.png", color=(99, 99, 99, 255))

        # Existing HAA assets already has ui/existing.png (different color) and forbidden presets
        existing_dst = haa_assets / "resource" / "base" / "image" / "ui" / "existing.png"
        _make_sample_png(existing_dst, color=(1, 2, 3, 255))

        auto_combat = haa_assets / "data" / "auto_combat"
        auto_combat.mkdir(parents=True)
        (auto_combat / ".gitkeep").write_text("", encoding="utf-8")
        (auto_combat / "default.json").write_text("{}", encoding="utf-8")
        (auto_combat / "flower.json").write_text("{}", encoding="utf-8")
        (auto_combat / "user_custom.json").write_text("{}", encoding="utf-8")
        return res_root, haa_assets

    def test_sync_dry_run_reports_changes_without_mutating(self):
        with tempfile.TemporaryDirectory() as tmp:
            res_root, haa_assets = self._build_temp_fixtures(Path(tmp))
            summary = sync_tool.sync_missing_images_and_index(res_root, haa_assets, dry_run=True)

            self.assertEqual(
                sorted(summary["copied_indexes"]),
                ["ar.json", "characters.json", "characters_lowstar.json", "ui.json"],
            )
            self.assertEqual(
                sorted(summary["added_images"]),
                ["ar/ar_one.png", "character/hero/01.png"],
            )
            self.assertEqual(
                sorted(summary["removed_presets"]),
                ["data/auto_combat/default.json", "data/auto_combat/flower.json"],
            )
            self.assertFalse(summary["rebuilt_avatar_index"])
            self.assertFalse((haa_assets / "index" / "characters.json").exists())
            self.assertTrue((haa_assets / "data" / "auto_combat" / "default.json").exists())

    def test_sync_copies_missing_images_optimizes_removes_presets_and_rebuilds_avatar_index(self):
        with tempfile.TemporaryDirectory() as tmp:
            res_root, haa_assets = self._build_temp_fixtures(Path(tmp))
            existing_dst = haa_assets / "resource" / "base" / "image" / "ui" / "existing.png"
            existing_bytes = existing_dst.read_bytes()

            summary = sync_tool.sync_missing_images_and_index(res_root, haa_assets, dry_run=False)

            self.assertEqual(
                sorted(summary["added_images"]),
                ["ar/ar_one.png", "character/hero/01.png"],
            )
            self.assertEqual(
                sorted(summary["optimized_images"]),
                ["ar/ar_one.png", "character/hero/01.png"],
            )
            self.assertTrue(summary["rebuilt_avatar_index"])
            self.assertTrue((haa_assets / "index" / "avatar_descriptors.npz").is_file())
            for fname in sync_tool.INDEX_FILES:
                self.assertTrue((haa_assets / "index" / fname).is_file())

            # Existing PNG must not be overwritten, added PNGs converted to RGB by optimize_pngs
            self.assertEqual(existing_dst.read_bytes(), existing_bytes)
            with Image.open(haa_assets / "resource" / "base" / "image" / "ar" / "ar_one.png") as im:
                self.assertEqual(im.mode, "RGB")

            # Built-in presets removed while user custom JSON & .gitkeep preserved
            self.assertFalse((haa_assets / "data" / "auto_combat" / "default.json").exists())
            self.assertFalse((haa_assets / "data" / "auto_combat" / "flower.json").exists())
            self.assertTrue((haa_assets / "data" / "auto_combat" / "user_custom.json").is_file())
            self.assertTrue((haa_assets / "data" / "auto_combat" / ".gitkeep").is_file())

            # Second run with no new missing images should not rebuild avatar index
            summary2 = sync_tool.sync_missing_images_and_index(res_root, haa_assets, dry_run=False)
            self.assertEqual(summary2["added_images"], [])
            self.assertFalse(summary2["rebuilt_avatar_index"])


class CliAndCheckCurrentTests(unittest.TestCase):
    def test_check_current_passes_against_live_haa_assets(self):
        buf = io.StringIO()
        with mock.patch("sys.stdout", buf):
            rc = sync_tool.main(["--check-current"])
        self.assertEqual(rc, 0)
        self.assertIn("[OK]", buf.getvalue())

    def test_check_current_reports_violations_on_broken_assets(self):
        with tempfile.TemporaryDirectory() as tmp:
            broken_assets = Path(tmp) / "assets"
            broken_assets.mkdir()
            sync_tool.dump_json_doc(broken_assets / "interface.json", {"name": "MAH"})

            err_buf = io.StringIO()
            with mock.patch("sys.stderr", err_buf):
                rc = sync_tool.main(["--check-current", "--assets-dir", str(broken_assets)])
            self.assertEqual(rc, 1)
            self.assertIn("[ERR]", err_buf.getvalue())

    def test_fetch_downloads_zipballs_and_cleans_temp_via_mocked_urlopen(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            haa_assets = root / "haa_assets"
            # Seed HAA-specific FirstClear & BackSupport in target assets so post-sync check passes
            gc_dst = haa_assets / "resource" / "base" / "pipeline" / "combat" / "global_combat.json"
            live_gc = sync_tool.load_json_doc(
                REPO_ROOT / "assets" / "resource" / "base" / "pipeline" / "combat" / "global_combat.json"
            )
            sync_tool.dump_json_doc(gc_dst, live_gc)

            mah_zip_bytes = io.BytesIO()
            with zipfile.ZipFile(mah_zip_bytes, "w") as zf:
                live_iface = sync_tool.load_json_doc(REPO_ROOT / "assets" / "interface.json")
                live_iface["name"] = "MAH"
                live_iface["option"]["show_progress"]["shows"][0]["json_path"] = "MAH.weekly_missions"
                zf.writestr("MAH-main/assets/interface.json", json.dumps(live_iface, ensure_ascii=False))
                for lang, rel_path in sync_tool.LOCALE_FILE_MAP:
                    loc = sync_tool.load_json_doc(REPO_ROOT / "assets" / rel_path)
                    loc["current_progress_show_path"] = "./config/config.json"
                    loc["select_support_fast"] = "OLD"
                    zf.writestr(f"MAH-main/assets/{rel_path.as_posix()}", json.dumps(loc, ensure_ascii=False))
                upstream_gc = json.loads(json.dumps(live_gc))
                upstream_gc["Global.AutoCombat.Entry"]["on_error"] = ["Global.AutoCombat.Back0"]
                zf.writestr(
                    "MAH-main/assets/resource/base/pipeline/combat/global_combat.json",
                    json.dumps(upstream_gc, ensure_ascii=False),
                )

            res_zip_bytes = io.BytesIO()
            with zipfile.ZipFile(res_zip_bytes, "w") as zf:
                for fname in sync_tool.INDEX_FILES:
                    zf.writestr(f"mah_res-main/index/{fname}", "{}")
                img_buf = io.BytesIO()
                Image.new("RGBA", (16, 16), (10, 20, 30, 255)).save(img_buf, format="PNG")
                zf.writestr("mah_res-main/image/ar/new_ar.png", img_buf.getvalue())

            def fake_urlopen(req, timeout=60):
                url = req.full_url if hasattr(req, "full_url") else str(req)
                payload = mah_zip_bytes.getvalue() if "Quartewe/MAH" in url else res_zip_bytes.getvalue()
                resp = io.BytesIO(payload)
                resp.__enter__ = lambda s=resp: s
                resp.__exit__ = lambda *a: None
                return resp

            out_buf = io.StringIO()
            with mock.patch("urllib.request.urlopen", side_effect=fake_urlopen), mock.patch("sys.stdout", out_buf):
                rc = sync_tool.main(
                    ["--fetch", "--assets-dir", str(haa_assets), "--bump-version", "v2.5.0"]
                )

            self.assertEqual(rc, 0)
            self.assertIn("[OK] Post-sync compatibility checks passed.", out_buf.getvalue())
            synced_iface = sync_tool.load_json_doc(haa_assets / "interface.json")
            self.assertEqual(synced_iface["version"], "v2.5.0")
            self.assertEqual(synced_iface["name"], "HAA")
            self.assertTrue((haa_assets / "resource" / "base" / "image" / "ar" / "new_ar.png").is_file())


if __name__ == "__main__":
    unittest.main()

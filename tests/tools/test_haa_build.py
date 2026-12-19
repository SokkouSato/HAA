"""Unit tests for Stage 4 lean tools/haa_build.py & tools/optimize_pngs.py."""

from __future__ import annotations

import json
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import haa_build
import optimize_pngs


class HaaBuildTests(unittest.TestCase):
    def test_copy_shared_maa_dlls_excludes_unused_control_units(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "bin"
            dst = Path(tmp) / "dist"
            src.mkdir()
            dst.mkdir()
            for name in (
                "MaaFramework.dll",
                "MaaAdbControlUnit.dll",
                "MaaAgentClient.dll",
                "MaaAgentServer.dll",
                "MaaWin32ControlUnit.dll",
                "MaaIOSControlUnit.dll",
                "MaaGamepadControlUnit.dll",
                "ViGEmClient.dll",
                "xdb_client.dll",
            ):
                (src / name).write_bytes(b"dll")

            copied = haa_build.copy_shared_maa_dlls(src, dst)
            self.assertEqual(
                sorted(copied),
                ["MaaAdbControlUnit.dll", "MaaAgentClient.dll", "MaaAgentServer.dll", "MaaFramework.dll"],
            )
            self.assertFalse((dst / "MaaWin32ControlUnit.dll").exists())
            self.assertFalse((dst / "ViGEmClient.dll").exists())

    def test_stage_assets_syncs_ocr_and_omits_maacommonassets(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo_assets = Path(tmp) / "assets"
            dist_assets = Path(tmp) / "dist_assets"
            (repo_assets / "resource" / "base" / "pipeline").mkdir(parents=True)
            (repo_assets / "MaaCommonAssets" / "OCR" / "ppocr_v5" / "zh_cn").mkdir(parents=True)
            (repo_assets / "MaaCommonAssets" / "OCR" / "ppocr_v5" / "zh_cn-server").mkdir(parents=True)
            (repo_assets / "interface.json").write_text('{"interface_version":2}', encoding="utf-8")
            (repo_assets / "icon.png").write_bytes(b"png")
            (repo_assets / "MaaCommonAssets" / "OCR" / "ppocr_v5" / "zh_cn" / "det.onnx").write_bytes(b"v5")
            (repo_assets / "MaaCommonAssets" / "OCR" / "ppocr_v5" / "zh_cn-server" / "det.onnx").write_bytes(b"huge")

            haa_build.stage_assets(repo_assets, dist_assets)
            self.assertTrue((dist_assets / "interface.json").is_file())
            self.assertTrue((dist_assets / "resource" / "base" / "model" / "ocr" / "det.onnx").is_file())
            self.assertFalse((dist_assets / "MaaCommonAssets").exists())

    def test_write_docs_and_filelist_and_zip_prefix(self):
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "HAA"
            dist.mkdir()
            (dist / "HAA.exe").write_bytes(b"exe")
            (dist / "assets").mkdir()
            (dist / "assets" / "interface.json").write_text("{}", encoding="utf-8")

            managed = haa_build.write_docs_and_filelist(dist, "2.0.0")
            self.assertIn("HAA.exe", managed)
            self.assertIn("assets/interface.json", managed)
            self.assertNotIn("filelist.txt", managed)

            zip_path = Path(tmp) / "HAA-2.0.0-win-x64.zip"
            haa_build.create_zip_archive(dist, zip_path)
            with zipfile.ZipFile(zip_path) as zf:
                names = set(zf.namelist())
                self.assertIn("HAA/HAA.exe", names)
                self.assertIn("HAA/filelist.txt", names)

    def test_optimize_pngs_shrinks_rgba_icon_and_template(self):
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            icon = Path(tmp) / "icon.png"
            tpl_dir = Path(tmp) / "ar"
            tpl_dir.mkdir()
            tpl = tpl_dir / "sample.png"

            Image.new("RGBA", (1024, 1024), (240, 160, 32, 255)).save(icon, compress_level=0)
            Image.new("RGBA", (128, 128), (10, 20, 30, 255)).save(tpl, compress_level=0)

            b_icon, a_icon = optimize_pngs.optimize_icon(icon, max_size=256)
            self.assertLess(a_icon, b_icon)
            with Image.open(icon) as im:
                self.assertLessEqual(im.width, 256)

            cnt, changed, b_dir, a_dir = optimize_pngs.optimize_directory(tpl_dir, workers=2)
            self.assertEqual(cnt, 1)
            self.assertEqual(changed, 1)
            self.assertLess(a_dir, b_dir)
            with Image.open(tpl) as im:
                self.assertEqual(im.mode, "RGB")

    def test_bump_resource_version_preserves_prefix(self):
        self.assertEqual(haa_build.bump_resource_version("v1.0.5"), "v1.0.6")
        self.assertEqual(haa_build.bump_resource_version("1.2.9"), "1.2.10")
        self.assertEqual(haa_build.bump_resource_version("v2.0.0-beta.1"), "v2.0.1")

    def test_assets_content_hash_is_deterministic_and_ignores_interface_version(self):
        with tempfile.TemporaryDirectory() as tmp:
            assets_dir = Path(tmp) / "assets"
            (assets_dir / "resource" / "base" / "pipeline").mkdir(parents=True)
            (assets_dir / "interface.json").write_text(
                json.dumps({"interface_version": 2, "name": "HAA", "version": "v1.0.5"}),
                encoding="utf-8",
            )
            (assets_dir / "resource" / "base" / "pipeline" / "combat.json").write_text(
                '{"Combat.Entry": {"next": []}}',
                encoding="utf-8",
            )

            hash1 = haa_build.compute_assets_content_hash(assets_dir)
            hash2 = haa_build.compute_assets_content_hash(assets_dir)
            self.assertEqual(len(hash1), 64)
            self.assertEqual(hash1, hash2)

            # Mutating ONLY interface.json's "version" must NOT change the content hash (prevents bump loops)
            (assets_dir / "interface.json").write_text(
                json.dumps({"interface_version": 2, "name": "HAA", "version": "v1.0.99"}),
                encoding="utf-8",
            )
            hash_after_ver_only = haa_build.compute_assets_content_hash(assets_dir)
            self.assertEqual(hash1, hash_after_ver_only)

            # Mutating any packaged asset file MUST change the content hash deterministically
            (assets_dir / "resource" / "base" / "pipeline" / "combat.json").write_text(
                '{"Combat.Entry": {"next": ["Attack"]}}',
                encoding="utf-8",
            )
            hash_after_content_change = haa_build.compute_assets_content_hash(assets_dir)
            self.assertNotEqual(hash1, hash_after_content_change)

    def test_resolve_resource_version_no_spurious_bump_and_deterministic_increment(self):
        with tempfile.TemporaryDirectory() as tmp:
            assets_dir = Path(tmp) / "assets"
            state_path = Path(tmp) / "resource-version-state.json"
            pipe_dir = assets_dir / "resource" / "base" / "pipeline"
            pipe_dir.mkdir(parents=True)

            iface_path = assets_dir / "interface.json"
            combat_path = pipe_dir / "combat.json"
            iface_path.write_text(
                json.dumps({"interface_version": 2, "name": "HAA", "version": "v1.0.5"}),
                encoding="utf-8",
            )
            combat_path.write_text('{"Combat": 1}', encoding="utf-8")

            # 1. Baseline run: records state without spurious increment
            d1 = haa_build.resolve_resource_version(assets_dir, state_path)
            self.assertEqual(d1.version, "v1.0.5")
            self.assertFalse(d1.bumped)
            self.assertEqual(d1.reason, "baseline")
            self.assertTrue(state_path.is_file())

            # 2. Unchanged assets: NO spurious bump
            d2 = haa_build.resolve_resource_version(assets_dir, state_path)
            self.assertEqual(d2.version, "v1.0.5")
            self.assertFalse(d2.bumped)
            self.assertEqual(d2.reason, "unchanged")
            self.assertEqual(d2.content_hash, d1.content_hash)

            # 3. Asset content changes without manual version edit -> deterministic auto patch bump + interface.json updated
            combat_path.write_text('{"Combat": 2}', encoding="utf-8")
            d3 = haa_build.resolve_resource_version(assets_dir, state_path)
            self.assertEqual(d3.version, "v1.0.6")
            self.assertTrue(d3.bumped)
            self.assertEqual(d3.reason, "content_changed_auto_bump")
            self.assertNotEqual(d3.content_hash, d1.content_hash)
            self.assertEqual(json.loads(iface_path.read_text(encoding="utf-8"))["version"], "v1.0.6")

            # 4. Subsequent build with identical asset content (even if staged interface.json still says v1.0.5) -> NO extra bump, preserves v1.0.6
            iface_path.write_text(
                json.dumps({"interface_version": 2, "name": "HAA", "version": "v1.0.5"}),
                encoding="utf-8",
            )
            d4 = haa_build.resolve_resource_version(assets_dir, state_path)
            self.assertEqual(d4.version, "v1.0.6")
            self.assertFalse(d4.bumped)
            self.assertEqual(d4.reason, "unchanged")
            self.assertEqual(json.loads(iface_path.read_text(encoding="utf-8"))["version"], "v1.0.6")

            # 5. Asset added + explicit manual bump to v1.1.0 -> respects manual bump without double-incrementing
            extra_file = pipe_dir / "event.json"
            extra_file.write_text('{"Event": true}', encoding="utf-8")
            iface_path.write_text(
                json.dumps({"interface_version": 2, "name": "HAA", "version": "v1.1.0"}),
                encoding="utf-8",
            )
            d5 = haa_build.resolve_resource_version(assets_dir, state_path)
            self.assertEqual(d5.version, "v1.1.0")
            self.assertTrue(d5.bumped)
            self.assertEqual(d5.reason, "content_changed_manual_bump")

            # 6. Asset deleted without manual bump -> deterministic auto bump v1.1.0 -> v1.1.1
            extra_file.unlink()
            d6 = haa_build.resolve_resource_version(assets_dir, state_path)
            self.assertEqual(d6.version, "v1.1.1")
            self.assertTrue(d6.bumped)
            self.assertEqual(d6.reason, "content_changed_auto_bump")
            self.assertEqual(json.loads(iface_path.read_text(encoding="utf-8"))["version"], "v1.1.1")

    def test_build_catalog_icon_index_deterministic_and_relative_only(self):
        import hashlib

        repo_assets = REPO_ROOT / "assets"
        checked_in = repo_assets / "index" / haa_build.CATALOG_ICON_INDEX_FILENAME
        self.assertTrue(checked_in.is_file(), f"Missing checked-in index: {checked_in}")

        with tempfile.TemporaryDirectory() as tmp:
            out1 = Path(tmp) / "idx1.json"
            out2 = Path(tmp) / "idx2.json"
            haa_build.build_catalog_icon_index(repo_assets, output_path=out1)
            haa_build.build_catalog_icon_index(repo_assets, output_path=out2)

            b1 = out1.read_bytes()
            b2 = out2.read_bytes()
            self.assertEqual(hashlib.sha256(b1).hexdigest(), hashlib.sha256(b2).hexdigest())
            self.assertEqual(
                hashlib.sha256(checked_in.read_bytes()).hexdigest(),
                hashlib.sha256(b1).hexdigest(),
                "Checked-in assets/index/catalog_icons.json must match build_catalog_icon_index() output byte-for-byte",
            )

            data = json.loads(b1.decode("utf-8"))
            self.assertEqual(data["schema_version"], 1)
            self.assertGreaterEqual(len(data["characters"]), 1000)
            self.assertGreaterEqual(len(data["ar"]), 250)
            self.assertGreaterEqual(len(data["communities"]), 18)
            self.assertEqual(len(data["support_elements"]), 12)

            image_root = repo_assets / "resource" / "base" / "image"
            all_paths: list[str] = []
            all_paths.extend(data["characters"].values())
            all_paths.extend(data["ar"].values())
            all_paths.extend(data["communities"].values())
            for pair in data["support_elements"].values():
                all_paths.append(pair["element"])
                all_paths.append(pair["support"])

            for rel in all_paths:
                self.assertIsInstance(rel, str)
                if not rel:
                    continue
                self.assertNotIn("\\", rel)
                self.assertNotIn(":", rel)
                self.assertFalse(rel.startswith("/"))
                self.assertNotIn("..", rel.split("/"))
                self.assertTrue((image_root / Path(*rel.split("/"))).is_file(), f"Indexed icon missing: {rel}")

    def test_stage_assets_generates_catalog_icon_index_and_ships_in_resource_zip(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo_assets = Path(tmp) / "assets"
            dist_root = Path(tmp) / "dist"
            dist_assets = dist_root / "assets"
            img_root = repo_assets / "resource" / "base" / "image"
            idx_root = repo_assets / "index"
            idx_root.mkdir(parents=True)
            (repo_assets / "interface.json").write_text(
                json.dumps({"interface_version": 2, "name": "HAA", "version": "v1.0.0"}),
                encoding="utf-8",
            )

            # High-star char with default/ + high-star char with non-default skin dir + low-star char + AR + community + support element
            (img_root / "character" / "hero" / "01" / "default").mkdir(parents=True)
            (img_root / "character" / "hero" / "01" / "default" / "icon_hero01.png").write_bytes(b"png")
            (img_root / "character" / "hero" / "02" / "skin1").mkdir(parents=True)
            (img_root / "character" / "hero" / "02" / "skin1" / "icon_hero02_s1.png").write_bytes(b"png")
            (img_root / "character" / "mob" / "fire" / "default").mkdir(parents=True)
            (img_root / "character" / "mob" / "fire" / "default" / "icon_mob_fire.png").write_bytes(b"png")
            (img_root / "ar").mkdir(parents=True)
            (img_root / "ar" / "ar_demo.png").write_bytes(b"png")
            (img_root / "fight" / "community").mkdir(parents=True)
            (img_root / "fight" / "community" / "community_agents.png").write_bytes(b"png")
            (img_root / "fight" / "element").mkdir(parents=True)
            (img_root / "fight" / "element" / "element_fire.png").write_bytes(b"png")
            (img_root / "fight" / "support").mkdir(parents=True)
            (img_root / "fight" / "support" / "support_fire.png").write_bytes(b"png")

            (idx_root / "characters.json").write_text(
                json.dumps({
                    "hero": {
                        "01": {"rarity": 5, "element": "fire", "weapon": "slash", "path": "character/hero/01"},
                        "02": {"rarity": 4, "element": "water", "weapon": "magic", "path": "character/hero/02"},
                    }
                }),
                encoding="utf-8",
            )
            (idx_root / "characters_lowstar.json").write_text(
                json.dumps({"mob": {"rarity": 2, "weapon": "shoot", "fire": {"path": "character/mob/fire"}}}),
                encoding="utf-8",
            )
            (idx_root / "ar.json").write_text(
                json.dumps({"ar_demo": {"jp_rawname": "Demo", "rarity": 4, "path": "ar/ar_demo.png"}}),
                encoding="utf-8",
            )
            (idx_root / "ui.json").write_text(
                json.dumps({"community": {"agents": "fight/community/community_agents.png"}}),
                encoding="utf-8",
            )

            haa_build.stage_assets(repo_assets, dist_assets)
            staged_idx = dist_assets / "index" / haa_build.CATALOG_ICON_INDEX_FILENAME
            self.assertTrue(staged_idx.is_file())
            parsed = json.loads(staged_idx.read_text(encoding="utf-8"))
            self.assertEqual(parsed["characters"]["hero:01"], "character/hero/01/default/icon_hero01.png")
            self.assertEqual(parsed["characters"]["hero:02"], "character/hero/02/skin1/icon_hero02_s1.png")
            self.assertEqual(parsed["characters"]["mob:fire"], "character/mob/fire/default/icon_mob_fire.png")
            self.assertEqual(parsed["ar"]["ar_demo"], "ar/ar_demo.png")
            self.assertEqual(parsed["communities"]["agents"], "fight/community/community_agents.png")
            self.assertEqual(parsed["support_elements"]["fire"]["element"], "fight/element/element_fire.png")
            self.assertEqual(parsed["support_elements"]["fire"]["support"], "fight/support/support_fire.png")

            res_zip = Path(tmp) / "HAA-resource-v1.0.0.zip"
            haa_build.create_resource_zip_archive(dist_root, res_zip)
            with zipfile.ZipFile(res_zip) as zf:
                self.assertIn(f"assets/index/{haa_build.CATALOG_ICON_INDEX_FILENAME}", set(zf.namelist()))

            # Resource version resolution remains idempotent with generated index included
            state_path = Path(tmp) / "state.json"
            d1 = haa_build.resolve_resource_version(dist_assets, state_path)
            d2 = haa_build.resolve_resource_version(dist_assets, state_path)
            self.assertFalse(d1.bumped)
            self.assertFalse(d2.bumped)
            self.assertEqual(d1.content_hash, d2.content_hash)

    def test_tracked_baseline_drives_current_asset_version_without_mutation(self):
        path = haa_build.DEFAULT_BASELINE_MANIFEST
        original = path.read_bytes()
        baseline = haa_build.load_release_baseline(path)
        self.assertEqual(baseline.schema_version, 1)
        self.assertGreater(baseline.file_count, 0)
        self.assertRegex(baseline.assets_content_hash, r"^[0-9a-f]{64}$")
        self.assertRegex(baseline.git_commit or "", r"^[0-9a-f]{7,40}$")

        with tempfile.TemporaryDirectory() as tmp:
            staged = Path(tmp) / "assets"
            haa_build.stage_assets(REPO_ROOT / "assets", staged)
            current = json.loads((staged / "interface.json").read_text(encoding="utf-8"))["version"]
            digest = haa_build.compute_assets_content_hash(staged)
            changed = digest != baseline.assets_content_hash
            decision = haa_build.resolve_resource_version(
                staged, state_path=path, update_interface_json=True,
                write_state=False, require_baseline=True,
            )
            previous = baseline.resource_version
            expected = current if haa_build.compare_versions(current, previous) > 0 else (
                haa_build.bump_resource_version(previous) if changed else previous
            )
            self.assertEqual(decision.previous_version, previous)
            self.assertEqual(decision.version, expected)
            self.assertEqual(decision.bumped, changed)
            self.assertEqual(decision.content_hash, digest)
            self.assertEqual(decision.file_count, len(haa_build.build_assets_content_manifest(staged)))
            self.assertEqual(json.loads((staged / "interface.json").read_text(encoding="utf-8"))["version"], expected)
            if not changed:
                self.assertEqual(decision.reason, "unchanged")
                self.assertEqual(decision.file_count, baseline.file_count)
        self.assertEqual(path.read_bytes(), original)

    def test_v105_text_change_bumps_to_v106_independent_of_latest_release(self):
        with tempfile.TemporaryDirectory() as tmp:
            staged = Path(tmp) / "assets"
            staged.mkdir()
            (staged / "interface.json").write_text('{"version":"v1.0.5"}', encoding="utf-8")
            text = staged / "announcement.md"
            text.write_text("before", encoding="utf-8")
            baseline = Path(tmp) / "v213.json"
            self.assertEqual(haa_build.main([
                "record-baseline", "--software-version", "2.1.3", "--dist-assets", str(staged),
                "--baseline-manifest", str(baseline), "--git-commit", "abc1234",
            ]), 0)
            text.write_text("after", encoding="utf-8")
            decision = haa_build.resolve_resource_version(
                staged, state_path=baseline, update_interface_json=True,
                write_state=False, require_baseline=True,
            )
            self.assertTrue(decision.bumped)
            self.assertEqual(decision.version, "v1.0.6")
            self.assertEqual(decision.reason, "content_changed_auto_bump")

    def test_release_mode_rejects_missing_or_corrupt_baseline(self):
        with tempfile.TemporaryDirectory() as tmp:
            missing = Path(tmp) / "missing.json"
            rc = haa_build.main([
                "build",
                "--mode", "release",
                "--version", "2.1.4",
                "--baseline-manifest", str(missing),
                "--allow-dirty",
            ])
            self.assertNotEqual(rc, 0)

            corrupt_cases = [
                ("malformed_json", "{not-json"),
                ("not_object", "[]"),
                ("missing_fields", json.dumps({"software_version": "2.1.3"})),
                ("bad_hash", json.dumps({
                    "schema_version": 1,
                    "software_version": "2.1.3",
                    "resource_version": "v1.0.5",
                    "assets_content_hash": "deadbeef",
                })),
                ("bad_schema", json.dumps({
                    "schema_version": 99,
                    "software_version": "2.1.3",
                    "resource_version": "v1.0.5",
                    "assets_content_hash": "a" * 64,
                })),
            ]
            for name, payload in corrupt_cases:
                with self.subTest(case=name):
                    bad = Path(tmp) / f"{name}.json"
                    bad.write_text(payload, encoding="utf-8")
                    rc = haa_build.main([
                        "build",
                        "--mode", "release",
                        "--version", "2.1.4",
                        "--baseline-manifest", str(bad),
                        "--allow-dirty",
                    ])
                    self.assertNotEqual(rc, 0)

                    assets_dir = Path(tmp) / f"assets_{name}"
                    assets_dir.mkdir()
                    (assets_dir / "interface.json").write_text('{"version":"v1.0.5"}', encoding="utf-8")
                    with self.assertRaises((FileNotFoundError, ValueError)):
                        haa_build.resolve_resource_version(
                            assets_dir,
                            state_path=bad,
                            write_state=False,
                            require_baseline=True,
                        )

    def test_release_mode_rejects_missing_or_non_increasing_version(self):
        for argv in (
            ["build", "--mode", "release", "--allow-dirty"],
            ["build", "--mode", "release", "--version", "2.0.0", "--allow-dirty"],
            ["build", "--mode", "release", "--version", "2.1.3", "--allow-dirty"],
            ["build", "--mode", "release", "--version", "2.1.3-rc.1", "--allow-dirty"],
            ["build", "--mode", "release", "--version", "v2.1.4", "--allow-dirty"],
        ):
            with self.subTest(argv=argv):
                rc = haa_build.main(argv)
                self.assertNotEqual(rc, 0)

    def test_release_mode_rejects_dirty_git_without_allow_dirty(self):
        from unittest.mock import patch

        baseline = haa_build.load_release_baseline(haa_build.DEFAULT_BASELINE_MANIFEST)
        version = f"{int(baseline.software_version.split('.')[0]) + 1}.0.0"
        with patch.object(haa_build, "check_git_clean", return_value=(False, "M tools/haa_build.py")) as check:
            rc = haa_build.main(["build", "--mode", "release", "--version", version])
            check.assert_called_once()
            self.assertNotEqual(rc, 0)

    def test_smoke_and_release_never_mutate_tracked_baseline(self):
        import argparse

        baseline_path = haa_build.DEFAULT_BASELINE_MANIFEST
        before_bytes = baseline_path.read_bytes()

        # Smoke prepare succeeds without requiring version or clean git
        smoke_args = argparse.Namespace(
            mode="smoke",
            version=None,
            baseline_manifest=None,
            baseline_zip=None,
            allow_dirty=False,
        )
        mode, ver, baseline, _bpath = haa_build.prepare_build_context(smoke_args)
        self.assertEqual(mode, "smoke")
        self.assertEqual(ver, haa_build.DEFAULT_SMOKE_VERSION)
        self.assertIsNone(baseline)

        # Select a higher version for either a stable or prerelease baseline.
        previous = json.loads(before_bytes)["software_version"]
        candidate = f"{int(previous.split('.')[0]) + 1}.0.0"
        rel_args = argparse.Namespace(
            mode="release",
            version=candidate,
            baseline_manifest=None,
            baseline_zip=None,
            allow_dirty=True,
        )
        mode, ver, baseline, bpath = haa_build.prepare_build_context(rel_args)
        self.assertEqual(mode, "release")
        self.assertEqual(ver, candidate)
        self.assertEqual(bpath, baseline_path)
        self.assertIsNotNone(baseline)
        assert baseline is not None
        self.assertEqual(baseline.software_version, previous)

        # Direct write attempt to tracked baseline via resolve_resource_version is refused
        with tempfile.TemporaryDirectory() as tmp:
            assets_dir = Path(tmp) / "assets"
            assets_dir.mkdir()
            (assets_dir / "interface.json").write_text('{"version":"v1.0.5"}', encoding="utf-8")
            with self.assertRaises(ValueError):
                haa_build.resolve_resource_version(
                    assets_dir,
                    state_path=baseline_path,
                    write_state=True,
                )

        self.assertEqual(baseline_path.read_bytes(), before_bytes)

    def test_record_baseline_subcommand_and_baseline_zip_loader(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            dist_assets = tmp_path / "dist" / "HAA" / "assets"
            (dist_assets / "data").mkdir(parents=True)
            (dist_assets / "interface.json").write_text(
                json.dumps({"interface_version": 2, "version": "v1.0.6"}),
                encoding="utf-8",
            )
            (dist_assets / "data" / "task_capabilities.json").write_text('{"tasks":{}}', encoding="utf-8")

            out_manifest = tmp_path / "release_baseline.json"
            rc = haa_build.main([
                "record-baseline",
                "--software-version", "2.1.4",
                "--dist-assets", str(dist_assets),
                "--baseline-manifest", str(out_manifest),
                "--git-commit", "abc1234",
            ])
            self.assertEqual(rc, 0)
            recorded = haa_build.load_release_baseline(out_manifest)
            self.assertEqual(recorded.schema_version, 1)
            self.assertEqual(recorded.software_version, "2.1.4")
            self.assertEqual(recorded.resource_version, "v1.0.6")
            self.assertEqual(recorded.file_count, 2)
            self.assertEqual(recorded.git_commit, "abc1234")
            self.assertEqual(recorded.assets_content_hash, haa_build.compute_assets_content_hash(dist_assets))

            # Verify load_release_baseline_from_zip computes identical hash & version
            full_zip = tmp_path / "HAA-2.1.4-win-x64.zip"
            haa_build.create_zip_archive(tmp_path / "dist" / "HAA", full_zip)
            from_zip = haa_build.load_release_baseline_from_zip(full_zip)
            self.assertEqual(from_zip.software_version, "2.1.4")
            self.assertEqual(from_zip.resource_version, "v1.0.6")
            self.assertEqual(from_zip.file_count, 2)
            self.assertEqual(from_zip.assets_content_hash, recorded.assets_content_hash)

    def test_compare_versions_matches_update_service_rules(self):
        self.assertGreater(haa_build.compare_versions("2.1.4", "2.1.3"), 0)
        self.assertEqual(haa_build.compare_versions("2.1.3", "v2.1.3"), 0)
        self.assertLess(haa_build.compare_versions("2.0.0", "2.1.3"), 0)
        self.assertGreater(haa_build.compare_versions("2.1.4", "2.1.4-rc.1"), 0)
        self.assertGreater(haa_build.compare_versions("2.1.4-rc.1", "2.1.4-beta.2"), 0)
        self.assertGreater(haa_build.compare_versions("2.1.4-beta.1", "2.1.4-canary.9"), 0)
        self.assertEqual(haa_build.compare_versions("2.1.4+abc123", "2.1.4"), 0)


if __name__ == "__main__":
    unittest.main()

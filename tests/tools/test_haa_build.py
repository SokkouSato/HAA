"""Unit tests for Stage 4 lean tools/haa_build.py & tools/optimize_pngs.py."""

from __future__ import annotations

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


if __name__ == "__main__":
    unittest.main()

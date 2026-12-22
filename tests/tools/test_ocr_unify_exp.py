"""Exp-1: Unify 4-server OCR models to a single shared PP-OCRv6 Small in resource/base/model/ocr."""

from __future__ import annotations

import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import haa_build

_V6_OCR_ENV = os.environ.get("HAA_V6_OCR_DIR", "").strip()
V6_OCR_DIR: Path | None = Path(_V6_OCR_ENV) if _V6_OCR_ENV else None
LEGACY_OCR_ROOT = REPO_ROOT / "assets" / "MaaCommonAssets" / "OCR"


def _dir_metrics(root: Path, zip_path: Path) -> tuple[int, int, int]:
    """Return (file_count, unpacked_bytes, zip_deflate9_bytes)."""
    files = sorted(p for p in root.rglob("*") if p.is_file())
    unpacked = sum(p.stat().st_size for p in files)
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in files:
            zf.write(f, f.relative_to(root).as_posix())
    return len(files), unpacked, zip_path.stat().st_size


def _ocr_tree_metrics(assets_dir: Path, zip_path: Path) -> tuple[int, int, int, list[str]]:
    ocr_files = sorted(
        p
        for rel_dst, _ in haa_build.OCR_MODEL_MAP
        for p in ((assets_dir / rel_dst).rglob("*") if (assets_dir / rel_dst).is_dir() else ())
        if p.is_file()
    )
    unpacked = sum(p.stat().st_size for p in ocr_files)
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in ocr_files:
            zf.write(f, f.relative_to(assets_dir).as_posix())
    rel_list = [f.relative_to(assets_dir).as_posix() for f in ocr_files]
    return len(ocr_files), unpacked, zip_path.stat().st_size, rel_list


def _render_text_bgr(text: str, font_path: str, size: int = 36):
    import numpy as np
    from PIL import Image, ImageDraw, ImageFont

    img = Image.new("RGB", (640, 120), (39, 57, 73))
    draw = ImageDraw.Draw(img)
    font = ImageFont.truetype(font_path, size)
    draw.text((28, 36), text, font=font, fill="#F8FBFF")
    return np.ascontiguousarray(np.asarray(img)[:, :, ::-1])


class OcrUnifyExpTests(unittest.TestCase):
    def _require_v6_ocr_dir(self) -> Path:
        if V6_OCR_DIR is None or not V6_OCR_DIR.is_dir():
            self.skipTest(f"HAA_V6_OCR_DIR is not set or missing: {V6_OCR_DIR!r}")
        return V6_OCR_DIR

    def test_stage_assets_v6_small_and_size_delta(self):
        v6_ocr_dir = self._require_v6_ocr_dir()
        self.assertTrue(LEGACY_OCR_ROOT.is_dir(), f"Missing legacy OCR dir: {LEGACY_OCR_ROOT}")

        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            legacy_assets = tmp_path / "legacy_assets"
            v6_assets = tmp_path / "v6_assets"

            haa_build.stage_assets(REPO_ROOT / "assets", legacy_assets, ocr_profile="legacy")
            haa_build.stage_assets(
                REPO_ROOT / "assets",
                v6_assets,
                ocr_profile="v6-small",
                v6_ocr_dir=v6_ocr_dir,
            )

            # Verify only base/model/ocr exists with exact 3 files
            self.assertEqual(
                sorted(p.name for p in (v6_assets / "resource" / "base" / "model" / "ocr").iterdir()),
                sorted(haa_build.OCR_REQUIRED_FILES),
            )
            for server in ("resource_en", "resource_jp", "resource_tw"):
                self.assertFalse((v6_assets / "resource" / server / "model" / "ocr").exists())

            # Per-directory unpacked breakdown for legacy vs v6-small
            print("\n=== Per-model OCR breakdown (unpacked) ===")
            for rel_dst, rel_src in haa_build.OCR_MODEL_MAP:
                d = legacy_assets / rel_dst
                b = sum(p.stat().st_size for p in d.rglob("*") if p.is_file())
                names = sorted(p.name for p in d.rglob("*") if p.is_file())
                print(f"  legacy {rel_src:15s} -> {rel_dst:32s}: {b / 1048576:6.2f} MiB ({len(names)} files: {names})")
            v6_dir_files = sorted(p.name for p in v6_ocr_dir.iterdir() if p.is_file())
            v6_dir_total = sum(p.stat().st_size for p in v6_ocr_dir.iterdir() if p.is_file())
            v6_used_total = sum((v6_ocr_dir / n).stat().st_size for n in haa_build.OCR_REQUIRED_FILES)
            print(f"  v6-small source dir (incl .yml): {v6_dir_total / 1048576:6.2f} MiB ({len(v6_dir_files)} files: {v6_dir_files})")
            print(f"  v6-small staged (3 req files)  : {v6_used_total / 1048576:6.2f} MiB ({len(haa_build.OCR_REQUIRED_FILES)} files)")

            l_ocr_n, l_ocr_u, l_ocr_z, _ = _ocr_tree_metrics(legacy_assets, tmp_path / "legacy_ocr.zip")
            v_ocr_n, v_ocr_u, v_ocr_z, _ = _ocr_tree_metrics(v6_assets, tmp_path / "v6_ocr.zip")

            l_all_n, l_all_u, l_all_z = _dir_metrics(legacy_assets, tmp_path / "legacy_all.zip")
            v_all_n, v_all_u, v_all_z = _dir_metrics(v6_assets, tmp_path / "v6_all.zip")

            print("\n=== OCR-only Before vs After (DEFLATE-9) ===")
            print(f"  legacy  : {l_ocr_n:2d} files | {l_ocr_u / 1048576:6.2f} MiB unpacked | {l_ocr_z / 1048576:6.2f} MiB ZIP")
            print(f"  v6-small: {v_ocr_n:2d} files | {v_ocr_u / 1048576:6.2f} MiB unpacked | {v_ocr_z / 1048576:6.2f} MiB ZIP")
            print(
                f"  delta   : {v_ocr_n - l_ocr_n:+d} files | "
                f"{(v_ocr_u - l_ocr_u) / 1048576:+.2f} MiB unpacked | "
                f"{(v_ocr_z - l_ocr_z) / 1048576:+.2f} MiB ZIP"
            )

            print("\n=== Full assets/ Before vs After (DEFLATE-9) ===")
            print(f"  legacy  : {l_all_n:4d} files | {l_all_u / 1048576:6.2f} MiB unpacked | {l_all_z / 1048576:6.2f} MiB ZIP")
            print(f"  v6-small: {v_all_n:4d} files | {v_all_u / 1048576:6.2f} MiB unpacked | {v_all_z / 1048576:6.2f} MiB ZIP")
            print(
                f"  delta   : {v_all_n - l_all_n:+d} files | "
                f"{(v_all_u - l_all_u) / 1048576:+.2f} MiB unpacked | "
                f"{(v_all_z - l_all_z) / 1048576:+.2f} MiB ZIP"
            )

            self.assertLess(v_ocr_n, l_ocr_n)
            self.assertLess(v_ocr_u, l_ocr_u)
            self.assertLess(v_ocr_z, l_ocr_z)
            self.assertLess(v_all_u, l_all_u)
            self.assertLess(v_all_z, l_all_z)

    def test_v6_small_strips_stale_overlay_ocr_dirs(self):
        v6_ocr_dir = self._require_v6_ocr_dir()
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            repo_assets = tmp_path / "repo_assets"
            dist_assets = tmp_path / "dist_assets"
            for server in ("base", "resource_en", "resource_jp", "resource_tw"):
                d = repo_assets / "resource" / server / "model" / "ocr"
                d.mkdir(parents=True)
                (d / "det.onnx").write_bytes(b"stale")
            (repo_assets / "interface.json").write_text('{"interface_version":2}', encoding="utf-8")

            haa_build.stage_assets(
                repo_assets,
                dist_assets,
                ocr_profile="v6-small",
                v6_ocr_dir=v6_ocr_dir,
            )
            self.assertEqual(
                sorted(p.name for p in (dist_assets / "resource" / "base" / "model" / "ocr").iterdir()),
                sorted(haa_build.OCR_REQUIRED_FILES),
            )
            for server in ("resource_en", "resource_jp", "resource_tw"):
                self.assertFalse((dist_assets / "resource" / server / "model" / "ocr").exists())

    def test_maafw_loads_all_four_servers_sharing_base_v6_small(self):
        v6_ocr_dir = self._require_v6_ocr_dir()
        from maa.controller import CustomController
        from maa.pipeline import JOCR
        from maa.resource import Resource
        from maa.tasker import Tasker
        from maa.toolkit import Toolkit
        import numpy as np

        class _OfflineController(CustomController):
            def connect(self):
                return True

            def request_uuid(self):
                return "exp1-offline-ocr"

            def screencap(self):
                return np.zeros((720, 1280, 3), np.uint8)

            def _deny(self, *args):
                return False

            start_app = stop_app = swipe = click = touch_down = touch_move = touch_up = click_key = input_text = key_down = key_up = _deny

        def _resolve_font(candidates: tuple[str, ...]) -> str | None:
            fonts_dir = Path("C:/Windows/Fonts")
            for name in candidates:
                cand = fonts_dir / name
                if cand.is_file():
                    return str(cand)
            return None

        samples = {
            "zh_cn": ("Official_CN", "体力不足", ("msyh.ttc", "msyhbd.ttc", "simhei.ttf", "simsun.ttc"), "体力"),
            "en_us": ("Official_EN", "SKIP ALL", ("arialbd.ttf", "segoeuib.ttf", "tahomabd.ttf", "arial.ttf"), "SKIP"),
            "ja_jp": ("Official_JP", "クエスト", ("meiryo.ttc", "meiryob.ttc", "msgothic.ttc", "yugothr.ttc"), "クエスト"),
            "zh_tw": ("Official_TW", "體力不足", ("msjh.ttc", "msjhbd.ttc", "mingliu.ttc"), "體力"),
        }

        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            v6_assets = tmp_path / "assets"
            log_dir = tmp_path / "log"
            log_dir.mkdir()

            haa_build.stage_assets(
                REPO_ROOT / "assets",
                v6_assets,
                ocr_profile="v6-small",
                v6_ocr_dir=v6_ocr_dir,
            )

            iface = json.loads((v6_assets / "interface.json").read_text(encoding="utf-8"))
            res_by_name = {entry["name"]: entry["path"] for entry in iface["resource"]}

            Toolkit.init_option(log_dir, {"logging": False, "show_hit_draw": False, "stdout_level": 2})

            ctrl = _OfflineController()
            self.assertTrue(ctrl.post_connection().wait().succeeded)

            print("\n=== MaaFw 4-server layered load + OCR (shared base v6-small) ===")
            for locale, (server_name, text, font_candidates, expected_substr) in samples.items():
                paths = res_by_name[server_name]
                for p in paths:
                    if p != "resource/base":
                        self.assertFalse((v6_assets / p / "model" / "ocr").exists())

                res = Resource()
                self.assertTrue(res.use_cpu())
                for rel_layer in paths:
                    bundle_dir = v6_assets / rel_layer
                    job = res.post_bundle(bundle_dir).wait()
                    self.assertTrue(job.succeeded, f"{locale} ({server_name}) failed loading {rel_layer}")

                font_path = _resolve_font(font_candidates)
                if font_path is None:
                    print(f"  {locale} ({server_name}) layers={paths} -> bundle load OK (synthetic OCR skipped: missing font)")
                    continue

                tasker = Tasker()
                self.assertTrue(tasker.bind(res, ctrl))

                img = _render_text_bgr(text, font_path)
                reco_job = tasker.post_recognition(
                    "OCR",
                    JOCR(roi=(0, 0, img.shape[1], img.shape[0]), only_rec=False, threshold=0.5),
                    img,
                ).wait()
                self.assertTrue(reco_job.succeeded, f"{locale} OCR job failed")
                detail = reco_job.get()
                rec = detail.nodes[0].recognition if (detail and detail.nodes) else None
                recognized = "".join(item.text for item in rec.filtered_results) if (rec and rec.filtered_results) else ""
                print(f"  {locale} ({server_name}) layers={paths} -> target={text!r} ocr={recognized!r}")
                self.assertIn(expected_substr, recognized, f"{locale}: expected {expected_substr!r} in {recognized!r}")


if __name__ == "__main__":
    unittest.main()

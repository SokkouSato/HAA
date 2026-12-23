"""End-to-end tests for tools/exp_lean_pack.py (both skin retention strategies)."""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from PIL import Image
import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "tools"
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import exp_lean_pack as elp  # noqa: E402
import haa_build  # noqa: E402


def _make_rgb_png(path: Path, size: tuple[int, int] = (100, 100), color=(120, 80, 200)) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    # Use a simple gradient/pattern so PNG is realistic and JPEG compresses meaningfully
    im = Image.new("RGB", size)
    px = im.load()
    w, h = size
    for y in range(h):
        for x in range(w):
            px[x, y] = ((color[0] + x * 2) % 256, (color[1] + y * 2) % 256, (color[2] + x + y) % 256)
    im.save(path, format="PNG")


def _make_rgba_png(path: Path, size: tuple[int, int] = (100, 100)) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    im = Image.new("RGBA", size, (100, 150, 200, 255))
    px = im.load()
    px[0, 0] = (0, 0, 0, 0)
    im.save(path, format="PNG")


def _build_synthetic_assets(root: Path) -> tuple[Path, Path]:
    assets = root / "assets"
    img = assets / "resource" / "base" / "image"
    # Normal character with default + 2 switchable skins
    _make_rgb_png(img / "character" / "hero" / "01" / "default" / "icon_hero01.png")
    _make_rgb_png(img / "character" / "hero" / "01" / "skin1" / "icon_hero01_skin1.png", color=(40, 190, 90))
    _make_rgb_png(img / "character" / "hero" / "01" / "skin2" / "icon_hero01_skin2.png", color=(220, 60, 60))
    # Character with RGBA alpha edge
    _make_rgba_png(img / "character" / "masanori" / "01" / "default" / "icon_masanori01.png")
    # Goblin evil anomaly (36x25) + valid skin1 fallback
    _make_rgb_png(img / "character" / "goblin" / "evil" / "default" / "icon_goblinevil01.png", size=(36, 25))
    _make_rgb_png(img / "character" / "goblin" / "evil" / "skin1" / "icon_goblinevil01_skin1.png", size=(100, 100))
    # Numbered evil differential overlay (must be excluded in BOTH strategies)
    _make_rgb_png(img / "character" / "caitsith" / "01" / "evil" / "icon_caitsith01_evil.png", size=(100, 100))
    # AR image
    _make_rgb_png(img / "ar" / "ar_sample.png", size=(140, 140), color=(200, 140, 50))
    # Non-character UI images (must remain lossless PNG)
    _make_rgb_png(img / "fight" / "community" / "community_agents.png", size=(64, 64))
    _make_rgb_png(img / "fight" / "element" / "element_fire.png", size=(64, 64))
    _make_rgb_png(img / "fight" / "support" / "support_fire.png", size=(64, 64))
    _make_rgb_png(img / "homepage" / "btn.png", size=(64, 64))

    # Index
    idx = assets / "index"
    idx.mkdir(parents=True, exist_ok=True)
    catalog = {
        "schema_version": 1,
        "characters": {
            "hero:01": "character/hero/01/default/icon_hero01.png",
            "masanori:01": "character/masanori/01/default/icon_masanori01.png",
            "goblin:evil": "character/goblin/evil/default/icon_goblinevil01.png",
        },
        "ar": {
            "ar_sample": "ar/ar_sample.png",
        },
        "communities": {
            "agents": "fight/community/community_agents.png",
        },
        "support_elements": {
            "fire": {
                "element": "fight/element/element_fire.png",
                "support": "fight/support/support_fire.png",
            }
        },
    }
    (idx / "catalog_icons.json").write_text(json.dumps(catalog, indent=2), encoding="utf-8")

    # Top-level + data + server pipelines
    (assets / "interface.json").write_text('{"version": "v1.0.0"}\n', encoding="utf-8")
    (assets / "data").mkdir(parents=True, exist_ok=True)
    (assets / "data" / "task_capabilities.json").write_text("{}\n", encoding="utf-8")
    for srv in ("resource_en", "resource_jp", "resource_tw"):
        d = assets / "resource" / srv
        d.mkdir(parents=True, exist_ok=True)
        (d / "interface.json").write_text("{}\n", encoding="utf-8")

    # Baseline 4-server OCR models in MaaCommonAssets/OCR (large incompressible dummy blobs)
    ocr_root = assets / "MaaCommonAssets" / "OCR"
    for _dst, sub in elp.haa_build.OCR_MODEL_MAP:
        d = ocr_root / sub
        d.mkdir(parents=True, exist_ok=True)
        (d / "rec.onnx").write_bytes(b"X" * 4096 + sub.encode("utf-8"))
        (d / "keys.txt").write_text("a\nb\nc\n", encoding="utf-8")

    # Fake v6 Small OCR dir
    v6 = root / "v6_small"
    v6.mkdir(parents=True, exist_ok=True)
    (v6 / "det.onnx").write_bytes(b"D" * 1024)
    (v6 / "rec.onnx").write_bytes(b"R" * 2048)
    (v6 / "keys.txt").write_text("0\n1\n2\n", encoding="utf-8")
    return assets, v6


def test_apply_lean_pipeline_both_strategies_in_tempdir():
    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        assets, v6 = _build_synthetic_assets(root)

        # Strategy 1: keep-all-skins-jpg
        out_all = root / "out_all"
        meta_all = elp.apply_lean_pipeline(assets, out_all, strategy="keep-all-skins-jpg", v6_ocr_dir=v6, workers=1)
        assert meta_all["validation"]["ok"] is True
        assert meta_all["validation"]["missing"] == []
        assert meta_all["validation"]["corrupt"] == []
        assert meta_all["validation"]["remaining_anomalies"] == []
        assert meta_all["pruned_non_catalog_skins"] == 0
        # 2 excluded anomalies: 36x25 goblin/evil/default + numbered caitsith/01/evil
        assert len(meta_all["excluded_anomalies"]) == 2
        # Replaced goblin:evil -> skin1
        assert len(meta_all["replacements"]) == 1
        assert meta_all["replacements"][0]["key"] == "goblin:evil"
        assert "skin1" in meta_all["replacements"][0]["to"]
        # All 6 non-anomaly char/ar images (hero default+skin1+skin2, masanori, goblin skin1, ar_sample) converted to JPG
        assert meta_all["converted_to_jpeg_count"] == 6
        img_all = out_all / "resource" / "base" / "image"
        assert (img_all / "character" / "hero" / "01" / "skin1" / "icon_hero01_skin1.jpg").is_file()
        assert (img_all / "character" / "hero" / "01" / "skin2" / "icon_hero01_skin2.jpg").is_file()
        assert not (img_all / "character" / "caitsith" / "01" / "evil" / "icon_caitsith01_evil.png").exists()
        assert not (img_all / "character" / "goblin" / "evil" / "default" / "icon_goblinevil01.png").exists()
        # Non-character UI template stays PNG
        assert (img_all / "homepage" / "btn.png").is_file()
        # OCR consolidated to base only
        assert (out_all / "resource" / "base" / "model" / "ocr" / "det.onnx").is_file()
        for srv in ("resource_en", "resource_jp", "resource_tw"):
            assert not (out_all / "resource" / srv / "model" / "ocr").exists()
        # Catalog JSON rewritten to .jpg
        cat_all = json.loads((out_all / "index" / "catalog_icons.json").read_text(encoding="utf-8"))
        assert cat_all["characters"]["goblin:evil"] == "character/goblin/evil/skin1/icon_goblinevil01_skin1.jpg"
        assert cat_all["ar"]["ar_sample"] == "ar/ar_sample.jpg"
        assert cat_all["communities"]["agents"] == "fight/community/community_agents.png"

        # Strategy 2: npz-indexed-skins
        out_idx = root / "out_idx"
        meta_idx = elp.apply_lean_pipeline(assets, out_idx, strategy="npz-indexed-skins", v6_ocr_dir=v6, workers=1)
        assert meta_idx["validation"]["ok"] is True
        assert meta_idx["pruned_non_catalog_skins"] == 2  # hero skin1 + skin2 pruned
        assert meta_idx["converted_to_jpeg_count"] == 4  # hero default, masanori, goblin skin1, ar_sample
        img_idx = out_idx / "resource" / "base" / "image"
        assert not (img_idx / "character" / "hero" / "01" / "skin1" / "icon_hero01_skin1.jpg").exists()
        assert (img_idx / "character" / "goblin" / "evil" / "skin1" / "icon_goblinevil01_skin1.jpg").is_file()

    # Temp dir cleaned up automatically on exit
    assert not root.exists()


def test_real_repo_assets_end_to_end_and_zero_residue():
    assets = REPO_ROOT / "assets"
    v6_env = os.environ.get("HAA_V6_OCR_DIR", "").strip()
    if not v6_env:
        pytest.skip("HAA_V6_OCR_DIR is not set")
    v6 = Path(v6_env)
    if not assets.is_dir() or not v6.is_dir():
        pytest.skip("Real assets or HAA_V6_OCR_DIR directory not present")

    result = elp.run_experiment(
        assets_dir=assets,
        v6_ocr_dir=v6,
        tiny_weight_bytes=2_254_438,  # ~2.15 MiB illustrative FP16 weight slot
        measure_python=False,
    )
    base = result["baseline"]
    assert base["files"] >= 4547  # 4,547 clean baseline (+ optional avatar_descriptors_v2.npz in worktree)

    keep_all = result["strategies"]["keep-all-skins-jpg"]
    npz_idx = result["strategies"]["npz-indexed-skins"]

    # Both strategies pass strict integrity validation (0 missing, 0 corrupt, 0 anomalies)
    for strat in (keep_all, npz_idx):
        val = strat["meta"]["validation"]
        assert val["ok"] is True
        assert val["missing"] == []
        assert val["corrupt"] == []
        assert val["too_small"] == []
        assert val["remaining_anomalies"] == []
        assert strat["meta"]["excluded_anomalies"] == []
        assert strat["meta"]["replacements"] == []
        assert strat["meta"]["ocr"]["applied"] is True
        assert strat["meta"]["ocr"]["cleared_servers"] == ["resource_en", "resource_jp", "resource_tw"]
        assert strat["zip_mib"] < base["zip_mib"] * 0.55

    # Exact file counts match user business rules
    assert keep_all["meta"]["converted_to_jpeg_count"] == 4385
    assert keep_all["meta"]["pruned_non_catalog_skins"] == 0
    assert npz_idx["meta"]["converted_to_jpeg_count"] == 1363
    assert npz_idx["meta"]["pruned_non_catalog_skins"] == 3022
    assert keep_all["files"] - npz_idx["files"] == 3022

    # Report renders all key sections + unified MIN_ICON_DIM + R1 audit additions
    assert elp.MIN_ICON_DIM == 64
    md = elp.render_markdown_report(result)
    assert "keep-all-skins-jpg" in md
    assert "npz-indexed-skins" in md
    assert "TraverseMatch" in md
    assert "framework-dependent" in md
    assert "FormationCatalog.cs:840-841,862" in md
    assert "haa_build.py:700,705,768" in md
    assert "build_avatar_index.py:185,300,341" in md

    # Zero residue in dist/ inside worktree
    assert not (REPO_ROOT / "dist").exists()


def test_traversematch_jpg_skins_and_ar_fallback():
    """Verify recutils.TraverseMatch scans *.jpg/*.png and falls back ar.json .png -> .jpg.

    Runs inside a clean subprocess so importing custom.reco.recutils (which pulls
    in AgentServer) never switches the parent pytest process's Library.framework()
    to MaaAgentServer.dll.
    """
    with tempfile.TemporaryDirectory(prefix="haa_exp_tm_jpg_") as td:
        img_root = Path(td) / "image"
        char_dir = img_root / "character" / "hero" / "01"
        for sub, color in (("default", (120, 80, 200)), ("skin1", (40, 190, 90)), ("skin2", (220, 60, 60))):
            tmp_png = char_dir / sub / f"icon_hero01_{sub}.png"
            _make_rgb_png(tmp_png, size=(100, 100), color=color)
            elp._convert_png_to_jpeg(tmp_png, tmp_png.with_suffix(".jpg"), quality=85)
            tmp_png.unlink()

        ar_png = img_root / "ar" / "ar_sample.png"
        _make_rgb_png(ar_png, size=(120, 120), color=(200, 140, 50))
        elp._convert_png_to_jpeg(ar_png, ar_png.with_suffix(".jpg"), quality=85)
        ar_png.unlink()

        worker_code = r'''
import importlib
import json
from pathlib import Path
import sys
from types import SimpleNamespace

agent_dir = sys.argv[1]
img_root = Path(sys.argv[2])
if agent_dir not in sys.path:
    sys.path.insert(0, agent_dir)

recutils = importlib.import_module("custom.reco.recutils")

char_dir = img_root / "character" / "hero" / "01"
tm = object.__new__(recutils.TraverseMatch)
tm.BASE_PATH = img_root
tm.ELEMENTS = ["fire", "water", "wood", "light", "dark", "evil", "hero", "world", "all", "zero", "infinity", "god", "none"]
tm.CHAR_DATA = {"hero": {"01": {"path": "character/hero/01"}}}
tm.CHAR_LOWSTAR_DATA = {}
# ar.json still records .png while only .jpg exists on disk
tm.AR_DATA = {"ar_sample": {"path": "ar/ar_sample.png"}}

# Clear cache for test isolation
recutils._TEMPLATE_DIR_CACHE.pop(str(char_dir.resolve()), None)

seen_templates = []

class _FakeCtx:
    def run_recognition(self, name, image, pipeline_override=None):
        assert name == "UtilsFeatureMatch"
        tpl = pipeline_override["UtilsFeatureMatch"]["recognition"]["param"]["template"]
        seen_templates.append(tpl.replace("\\", "/"))
        if tpl.endswith("icon_hero01_skin2.jpg") or tpl.endswith("ar_sample.jpg"):
            fr = SimpleNamespace(box=[120, 80, 100, 100], count=48)
            return SimpleNamespace(hit=True, box=[120, 80, 100, 100], best_result=fr, filtered_results=[fr])
        return SimpleNamespace(hit=False, box=None, best_result=None, filtered_results=[])

argv_char = SimpleNamespace(custom_recognition_param=json.dumps({"name": "hero", "id": 1}), image=None)
res_char = tm.analyze(_FakeCtx(), argv_char)
assert res_char.box == [120, 80, 100, 100]
assert res_char.detail["skin"] == "skin2"
assert res_char.detail["path"].replace("\\", "/").endswith("skin2/icon_hero01_skin2.jpg")
assert len(seen_templates) == 3
assert all(t.endswith(".jpg") for t in seen_templates)

# Direct _resolve_image_path fallback
resolved_ar = tm._resolve_image_path("ar/ar_sample.png")
assert resolved_ar == img_root / "ar" / "ar_sample.jpg"

# AR mode matches using fallback .jpg path
seen_templates.clear()
argv_ar = SimpleNamespace(custom_recognition_param=json.dumps({"AR": {"name": "ar_sample"}}), image=None)
res_ar = tm.analyze(_FakeCtx(), argv_ar)
assert res_ar.box == [120, 80, 100, 100]
assert seen_templates == ["ar/ar_sample.jpg"]
'''
        proc = subprocess.run(
            [sys.executable, "-c", worker_code, str(REPO_ROOT / "src" / "agent"), str(img_root)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
        )
        if proc.stdout:
            print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        assert proc.returncode == 0, f"TraverseMatch subprocess failed (rc={proc.returncode})"


def _pick_real_featurematch_samples(img_root: Path) -> list[tuple[str, Path]]:
    """Selects real high-star multi-skin, low-star mob, and AR templates."""
    index_dir = REPO_ROOT / "assets" / "index"
    samples: list[tuple[str, Path]] = []

    def _valid(p: Path) -> bool:
        if not p.is_file():
            return False
        rel = p.relative_to(img_root).as_posix()
        bad, _ = elp._is_anomaly_image(p, rel)
        return not bad

    # 1. High-star multi-skin (include masanori for RGBA-to-JPG alpha edge check)
    chars = json.loads((index_dir / "characters.json").read_text(encoding="utf-8"))
    preferred_high = ["masanori", "horkeu", "moritaka", "kengo", "tsathoggua"]
    picked_high = 0
    for cname in preferred_high + sorted(chars.keys()):
        if picked_high >= 3:
            break
        variants = chars.get(cname)
        if not isinstance(variants, dict):
            continue
        info = variants.get("01") or variants.get("1")
        if not isinstance(info, dict):
            continue
        folder = img_root / str(info.get("path", "")).replace("\\", "/")
        if not folder.is_dir():
            continue
        pngs = [p for p in sorted(folder.rglob("*.png")) if _valid(p)]
        if len(pngs) >= 3:
            for p in pngs[:3]:
                samples.append(("high_star_skin", p))
            picked_high += 1

    # 2. Low-star mobs (include goblin/evil/skin1 fallback + others)
    low = json.loads((index_dir / "characters_lowstar.json").read_text(encoding="utf-8"))
    goblin_skin1 = img_root / "character" / "goblin" / "evil" / "skin1" / "icon_goblinevil01_skin1.png"
    if _valid(goblin_skin1):
        samples.append(("low_star_mob", goblin_skin1))
    for cname in sorted(low.keys()):
        if sum(1 for c, _ in samples if c == "low_star_mob") >= 4:
            break
        for elem_key, einfo in sorted(low[cname].items()):
            if not isinstance(einfo, dict):
                continue
            folder = img_root / str(einfo.get("path", "")).replace("\\", "/")
            if not folder.is_dir():
                continue
            pngs = [p for p in sorted(folder.rglob("*.png")) if _valid(p)]
            if pngs and pngs[0] != goblin_skin1:
                samples.append(("low_star_mob", pngs[0]))
                break

    # 3. AR cards
    ar_data = json.loads((index_dir / "ar.json").read_text(encoding="utf-8"))
    for ar_key in sorted(ar_data.keys()):
        if sum(1 for c, _ in samples if c == "ar_card") >= 4:
            break
        raw_path = str(ar_data[ar_key].get("path", "")).replace("\\", "/")
        p = img_root / raw_path
        if _valid(p):
            samples.append(("ar_card", p))

    return samples


def test_maafw_featurematch_jpg_vs_png_real_templates():
    """Real MaaFw UtilsFeatureMatch parity: original .png vs Q85 .jpg templates.

    Runs MaaFw in a clean subprocess so Library.framework() is never switched to
    AgentServer mode by the earlier recutils.TraverseMatch import test.
    """
    import subprocess

    img_root = REPO_ROOT / "assets" / "resource" / "base" / "image"
    if not img_root.is_dir():
        pytest.skip("Real assets image directory not present")

    samples = _pick_real_featurematch_samples(img_root)
    assert len(samples) >= 12, f"Expected >= 12 real templates, got {len(samples)}"

    with tempfile.TemporaryDirectory(prefix="haa_exp_fm_") as td:
        tmp = Path(td)
        bundle_dir = tmp / "bundle"
        tpl_dir = bundle_dir / "image"
        (bundle_dir / "pipeline").mkdir(parents=True, exist_ok=True)
        (bundle_dir / "pipeline" / "dummy.json").write_text("{}", encoding="utf-8")
        tpl_dir.mkdir(parents=True, exist_ok=True)
        log_dir = tmp / "log"
        log_dir.mkdir()

        entries: list[dict[str, str]] = []
        for idx, (cat, src_png) in enumerate(samples):
            rel_png = f"tpl_{idx:02d}.png"
            rel_jpg = f"tpl_{idx:02d}.jpg"
            (tpl_dir / rel_png).write_bytes(src_png.read_bytes())
            elp._convert_png_to_jpeg(src_png, tpl_dir / rel_jpg, quality=85)
            entries.append(
                {
                    "cat": cat,
                    "orig_rel": src_png.relative_to(img_root).as_posix(),
                    "rel_png": rel_png,
                    "rel_jpg": rel_jpg,
                    "src_png": str(src_png),
                }
            )

        manifest = tmp / "manifest.json"
        manifest.write_text(
            json.dumps({"bundle": str(bundle_dir), "log": str(log_dir), "entries": entries}, ensure_ascii=False),
            encoding="utf-8",
        )

        worker_code = r'''
import io, json, sys
from pathlib import Path
import numpy as np
from PIL import Image
from maa.controller import CustomController
from maa.pipeline import JFeatureMatch
from maa.resource import Resource
from maa.tasker import Tasker
from maa.toolkit import Toolkit

cfg = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))

class _OfflineController(CustomController):
    def connect(self): return True
    def request_uuid(self): return "exp5b-fm-jpg-vs-png"
    def screencap(self): return np.zeros((720, 1280, 3), np.uint8)
    def _deny(self, *args): return False
    start_app = stop_app = swipe = click = touch_down = touch_move = touch_up = click_key = input_text = key_down = key_up = _deny

Toolkit.init_option(Path(cfg["log"]), {"logging": False, "show_hit_draw": False, "stdout_level": 2})
ctrl = _OfflineController()
assert ctrl.post_connection().wait().succeeded
res = Resource()
assert res.post_bundle(Path(cfg["bundle"])).wait().succeeded
tasker = Tasker()
assert tasker.bind(res, ctrl)

def make_scene(src_png, reencode_jpg):
    canvas = Image.new("RGB", (1280, 720), (24, 34, 52))
    with Image.open(src_png) as card:
        if card.mode in ("RGBA", "LA") or (card.mode == "P" and "transparency" in card.info):
            rgba = card.convert("RGBA")
            bg = Image.new("RGBA", rgba.size, (32, 32, 32, 255))
            rgb = Image.alpha_composite(bg, rgba).convert("RGB")
        else:
            rgb = card.convert("RGB")
        canvas.paste(rgb, (472, 240))
    if reencode_jpg:
        buf = io.BytesIO()
        canvas.save(buf, format="JPEG", quality=85)
        buf.seek(0)
        canvas = Image.open(buf).convert("RGB")
    return np.ascontiguousarray(np.asarray(canvas)[:, :, ::-1])

def run_fm(scene_bgr, tpl_name):
    job = tasker.post_recognition(
        "FeatureMatch",
        JFeatureMatch(template=[tpl_name], order_by="Score", ratio=0.6, count=4, green_mask=False),
        scene_bgr,
    ).wait()
    assert job.succeeded, f"FeatureMatch job failed for {tpl_name}"
    detail = job.get()
    rec = detail.nodes[0].recognition if (detail and detail.nodes) else None
    if not rec or not rec.hit:
        return False, 0
    best = rec.best_result
    return True, int(getattr(best, "count", 0) or 0)

entries = cfg["entries"]
for mode_name, reencode in (("clean_scene", False), ("jpg_q85_scene", True)):
    print(f"\n=== MaaFw UtilsFeatureMatch .png vs Q85 .jpg ({mode_name}, n={len(entries)}) ===")
    png_hits = jpg_hits = 0
    ratios = []
    for e in entries:
        scene = make_scene(e["src_png"], reencode)
        ph, pc = run_fm(scene, e["rel_png"])
        jh, jc = run_fm(scene, e["rel_jpg"])
        png_hits += int(ph)
        jpg_hits += int(jh)
        r = (jc / pc) if pc > 0 else 1.0
        ratios.append(r)
        print(
            f"  [{e['cat']:14s}] {e['orig_rel']:52s} "
            f"png={int(ph)}({pc:3d}) jpg={int(jh)}({jc:3d}) "
            f"delta={jc - pc:+4d} ({(r - 1.0) * 100:+5.1f}%)"
        )
    pr, jr = png_hits / len(entries), jpg_hits / len(entries)
    print(
        f"  SUMMARY ({mode_name}): png_hit={png_hits}/{len(entries)} ({pr:.1%}), "
        f"jpg_hit={jpg_hits}/{len(entries)} ({jr:.1%}), "
        f"hit_diff={(jr - pr):.2%}, mean_count_ratio={sum(ratios)/len(ratios):.3f}"
    )
    assert abs(pr - jr) <= 0.01, f"Hit rate delta > 1%: {pr:.2%} vs {jr:.2%}"
    assert jpg_hits == len(entries), f"Expected all Q85 JPG templates to hit, got {jpg_hits}/{len(entries)}"
'''
        proc = subprocess.run(
            [sys.executable, "-c", worker_code, str(manifest)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=120,
        )
        print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        assert proc.returncode == 0, f"MaaFw FeatureMatch subprocess failed (rc={proc.returncode})"


def _snapshot_tree_hashes(root: Path) -> dict[str, str]:
    out: dict[str, str] = {}
    for p in sorted(root.rglob("*")):
        if p.is_file():
            out[p.relative_to(root).as_posix()] = hashlib.sha256(p.read_bytes()).hexdigest()
    return out


def test_haa_build_stage_assets_lean_jpg_avatars_tempdir():
    with tempfile.TemporaryDirectory(prefix="haa_stage_lean_jpg_") as td:
        root = Path(td)
        assets, _v6 = _build_synthetic_assets(root)
        img_src = assets / "resource" / "base" / "image"
        # Add UI subdir template, RGBA AR image, low-star char, icon.png, and full index files
        _make_rgb_png(img_src / "ui" / "panel.png", size=(64, 64), color=(80, 120, 160))
        _make_rgba_png(img_src / "ar" / "ar_alpha.png", size=(120, 120))
        _make_rgb_png(img_src / "character" / "mob" / "fire" / "default" / "icon_mob_fire.png", size=(96, 96))
        _make_rgba_png(assets / "icon.png", size=(128, 128))

        idx_src = assets / "index"
        (idx_src / "characters.json").write_text(
            json.dumps(
                {
                    "hero": {"01": {"rarity": 5, "element": "fire", "weapon": "slash", "path": "character/hero/01"}},
                    "masanori": {
                        "01": {
                            "rarity": 5,
                            "element": "light",
                            "weapon": "slash",
                            "path": "character/masanori/01/default/icon_masanori01.png",
                        }
                    },
                    "caitsith": {"01": {"rarity": 4, "element": "dark", "weapon": "magic", "path": "character/caitsith/01"}},
                },
                indent=2,
            )
            + "\n",
            encoding="utf-8",
            newline="\n",
        )
        (idx_src / "characters_lowstar.json").write_text(
            json.dumps(
                {
                    "goblin": {"rarity": 2, "weapon": "knock", "evil": {"path": "character/goblin/evil"}},
                    "mob": {"rarity": 2, "weapon": "shoot", "fire": {"path": "character/mob/fire"}},
                },
                indent=2,
            )
            + "\n",
            encoding="utf-8",
            newline="\n",
        )
        (idx_src / "ar.json").write_text(
            json.dumps(
                {
                    "ar_sample": {"rarity": 4, "path": "ar/ar_sample.png"},
                    "ar_alpha": {"rarity": 5, "path": "ar/ar_alpha.png"},
                },
                indent=2,
            )
            + "\n",
            encoding="utf-8",
            newline="\n",
        )
        (idx_src / "ui.json").write_text(
            json.dumps({"community": {"agents": "fight/community/community_agents.png"}}, indent=2) + "\n",
            encoding="utf-8",
            newline="\n",
        )

        src_snapshot = _snapshot_tree_hashes(assets)
        expected_avatar_pngs = sorted(
            p.relative_to(img_src).as_posix()
            for sub in ("character", "ar")
            for p in (img_src / sub).rglob("*.png")
        )
        assert len(expected_avatar_pngs) == 10  # 8 character + 2 AR

        out_default = root / "out_default"
        out1 = root / "out1"
        out2 = root / "out2"

        haa_build.stage_assets(assets, out_default)
        haa_build.stage_assets(assets, out1, lean_jpg_avatars=True)
        haa_build.stage_assets(assets, out2, lean_jpg_avatars=True)

        # Source repo_assets must never be modified
        assert _snapshot_tree_hashes(assets) == src_snapshot

        # Default behavior (lean_jpg_avatars=False) keeps PNGs untouched for backward compatibility
        def_img = out_default / "resource" / "base" / "image"
        assert len(list((def_img / "character").rglob("*.jpg"))) == 0
        assert len(list((def_img / "ar").rglob("*.jpg"))) == 0
        assert len(list((def_img / "character").rglob("*.png"))) + len(list((def_img / "ar").rglob("*.png"))) == 10
        assert '"ar/ar_sample.png"' in (out_default / "index" / "ar.json").read_text(encoding="utf-8")

        # Lean JPG staging checks
        img1 = out1 / "resource" / "base" / "image"
        for sub in ("character", "ar"):
            assert list((img1 / sub).rglob("*.png")) == []
        actual_jpgs = sorted(
            p.relative_to(img1).as_posix()
            for sub in ("character", "ar")
            for p in (img1 / sub).rglob("*.jpg")
        )
        expected_jpgs = [rel[:-4] + ".jpg" for rel in expected_avatar_pngs]
        assert actual_jpgs == expected_jpgs  # zero skins lost

        for rel in actual_jpgs:
            jpg_file = img1 / Path(*rel.split("/"))
            with Image.open(jpg_file) as im:
                im.verify()
            with Image.open(jpg_file) as im:
                im.load()
                assert im.format == "JPEG"
                assert im.mode == "RGB"
                assert not im.info.get("progressive"), f"Expected baseline non-progressive JPEG: {rel}"

        # UI templates and assets/icon.png remain lossless PNG byte-for-byte
        for ui_rel in (
            "resource/base/image/ui/panel.png",
            "resource/base/image/fight/community/community_agents.png",
            "resource/base/image/fight/element/element_fire.png",
            "resource/base/image/fight/support/support_fire.png",
            "resource/base/image/homepage/btn.png",
            "icon.png",
        ):
            assert (out1 / Path(*ui_rel.split("/"))).is_file()
            assert hashlib.sha256((out1 / Path(*ui_rel.split("/"))).read_bytes()).hexdigest() == src_snapshot[ui_rel]

        # Staged index JSONs rewritten to .jpg with LF newlines and zero .jpg.png
        for idx_name in ("characters.json", "characters_lowstar.json", "ar.json"):
            raw_bytes = (out1 / "index" / idx_name).read_bytes()
            text = raw_bytes.decode("utf-8")
            assert ".png" not in text
            assert ".jpg.png" not in text
            assert b"\r\n" not in raw_bytes
        ar_parsed = json.loads((out1 / "index" / "ar.json").read_text(encoding="utf-8"))
        assert ar_parsed["ar_sample"]["path"] == "ar/ar_sample.jpg"
        assert ar_parsed["ar_alpha"]["path"] == "ar/ar_alpha.jpg"

        # Generated catalog_icons.json uses .jpg for characters/ar, keeps .png for UI, sorted & LF
        cat_bytes = (out1 / "index" / haa_build.CATALOG_ICON_INDEX_FILENAME).read_bytes()
        assert b"\r\n" not in cat_bytes
        cat_text = cat_bytes.decode("utf-8")
        assert ".jpg.png" not in cat_text
        cat_data = json.loads(cat_text)
        assert list(cat_data["characters"].keys()) == sorted(cat_data["characters"].keys())
        assert list(cat_data["ar"].keys()) == sorted(cat_data["ar"].keys())
        for rel in cat_data["characters"].values():
            assert rel.endswith(".jpg")
            assert (img1 / Path(*rel.split("/"))).is_file()
        for rel in cat_data["ar"].values():
            assert rel.endswith(".jpg")
            assert (img1 / Path(*rel.split("/"))).is_file()
        assert cat_data["communities"]["agents"] == "fight/community/community_agents.png"
        assert cat_data["support_elements"]["fire"]["element"] == "fight/element/element_fire.png"
        assert cat_data["support_elements"]["fire"]["support"] == "fight/support/support_fire.png"

        # Repeatability / determinism across repeated runs
        assert (out1 / "index" / "catalog_icons.json").read_bytes() == (
            out2 / "index" / "catalog_icons.json"
        ).read_bytes()
        assert (out1 / "index" / "ar.json").read_bytes() == (out2 / "index" / "ar.json").read_bytes()
        assert haa_build.compute_assets_content_hash(out1) == haa_build.compute_assets_content_hash(out2)

    assert not (REPO_ROOT / "dist").exists()


def test_haa_build_stage_assets_lean_jpg_avatars_real_repo_tempdir():
    repo_assets = REPO_ROOT / "assets"
    char_dir = repo_assets / "resource" / "base" / "image" / "character"
    ar_dir = repo_assets / "resource" / "base" / "image" / "ar"
    if not (char_dir.is_dir() and ar_dir.is_dir()):
        pytest.skip("Real repo character/ar assets not present")

    src_cat_hash = hashlib.sha256((repo_assets / "index" / "catalog_icons.json").read_bytes()).hexdigest()
    src_ar_hash = hashlib.sha256((repo_assets / "index" / "ar.json").read_bytes()).hexdigest()
    expected_char_count = sum(1 for p in char_dir.rglob("*.png") if p.is_file())
    expected_ar_count = sum(1 for p in ar_dir.rglob("*.png") if p.is_file())

    with tempfile.TemporaryDirectory(prefix="haa_real_lean_jpg_") as td:
        root = Path(td)
        default_staged = root / "default_assets"
        lean_staged = root / "lean_assets"

        haa_build.stage_assets(repo_assets, default_staged, lean_jpg_avatars=False)
        haa_build.stage_assets(repo_assets, lean_staged, lean_jpg_avatars=True)

        lean_img = lean_staged / "resource" / "base" / "image"
        assert list((lean_img / "character").rglob("*.png")) == []
        assert list((lean_img / "ar").rglob("*.png")) == []
        lean_char_jpgs = [p for p in (lean_img / "character").rglob("*.jpg") if p.is_file()]
        lean_ar_jpgs = [p for p in (lean_img / "ar").rglob("*.jpg") if p.is_file()]
        assert len(lean_char_jpgs) == expected_char_count
        assert len(lean_ar_jpgs) == expected_ar_count
        assert len(lean_char_jpgs) == 4091
        assert len(lean_ar_jpgs) == 294

        # Verify every converted .jpg is baseline non-progressive JPEG and >= 64px (zero <64px corrupt icons)
        for jpg_file in lean_char_jpgs + lean_ar_jpgs:
            with Image.open(jpg_file) as im:
                assert im.format == "JPEG"
                assert im.mode == "RGB"
                assert not im.info.get("progressive"), f"Expected baseline non-progressive JPEG: {jpg_file}"
                assert min(im.size) >= 64, f"Unexpected <64px avatar JPEG: {jpg_file} ({im.size})"

        # UI templates and icon.png remain untouched lossless PNG
        assert hashlib.sha256((lean_staged / "icon.png").read_bytes()).hexdigest() == hashlib.sha256(
            (repo_assets / "icon.png").read_bytes()
        ).hexdigest()
        assert hashlib.sha256((lean_img / "homepage").joinpath("btn_menu.png").read_bytes()).hexdigest() if (
            lean_img / "homepage" / "btn_menu.png"
        ).is_file() else True
        for ui_png in sorted((repo_assets / "resource" / "base" / "image").rglob("*.png")):
            rel_parts = ui_png.relative_to(repo_assets / "resource" / "base" / "image").parts
            if rel_parts[0] in ("character", "ar"):
                continue
            staged_ui_png = lean_img.joinpath(*rel_parts)
            assert staged_ui_png.is_file()
            assert staged_ui_png.read_bytes() == ui_png.read_bytes()

        ar_json_text = (lean_staged / "index" / "ar.json").read_text(encoding="utf-8")
        assert ".png" not in ar_json_text
        assert ".jpg.png" not in ar_json_text

        cat_bytes = (lean_staged / "index" / "catalog_icons.json").read_bytes()
        assert b"\r\n" not in cat_bytes
        cat_text = cat_bytes.decode("utf-8")
        assert ".jpg.png" not in cat_text
        cat_data = json.loads(cat_text)
        assert cat_data["characters"]["goblin:evil"] == "character/goblin/evil/skin1/icon_goblinevil01_skin1.jpg"
        for rel in cat_data["characters"].values():
            assert rel.endswith(".jpg")
            assert (lean_img / Path(*rel.split("/"))).is_file()
        for rel in cat_data["ar"].values():
            assert rel.endswith(".jpg")
            assert (lean_img / Path(*rel.split("/"))).is_file()

        default_bytes = sum(p.stat().st_size for p in default_staged.rglob("*") if p.is_file())
        lean_bytes = sum(p.stat().st_size for p in lean_staged.rglob("*") if p.is_file())
        assert lean_bytes < default_bytes

    # Repo source files untouched and zero dist/ residue
    assert hashlib.sha256((repo_assets / "index" / "catalog_icons.json").read_bytes()).hexdigest() == src_cat_hash
    assert hashlib.sha256((repo_assets / "index" / "ar.json").read_bytes()).hexdigest() == src_ar_hash
    assert not (REPO_ROOT / "dist").exists()

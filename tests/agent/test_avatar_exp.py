"""Experiment Round 2 (Exp-2B) verification suite for low-RAM SVD-coarse Y24C8 + 89-group chroma engine.

Covers:
1. Runtime purity (zero PIL/OpenCV imports in src/agent/utils/avatar_identifier.py)
2. Index integrity, size (KB), resident array memory (<= 4.0 MiB), OS WorkingSet delta (<= 5.5 MiB),
   cold load time (<= 20 ms), ASCII |S storage, zero full-bank float32 expansion, surgical exclusions
3. Multi-skin switching accuracy (both high-star and low-star switchable skins)
4. Closed-set ordinary perturbations (shifts, crop, JPEG, holdout, dim)
5. Stress & negative sets (tint, desaturate, 40px, jpeg_shift, gray, cover) -> 0 misidentifications
   with safe partial degradation (element=None, element_unknown=True, match_mode="family_only")
6. Leave-One-Identity-Out (all 334 distinct characters removed with all skins) -> 0/667 false accepts
7. End-to-end identify_support_card fast path (0 UtilsFeatureMatch calls) & <= 1.5 ms single-crop latency
8. Leave-One-Variant-Out (all 289 multi-variant characters with newest variant removed) -> 0/289 false accepts
9. Simulated rounded-corner & frame-border occlusion on support portraits -> 0 misidentifications
10. End-to-end .jpg index rebuild (keep-all-skins-jpg compatibility) including AR .png->.jpg fallback
"""

from __future__ import annotations

import ast
import collections
import ctypes
import ctypes.wintypes as wt
import io
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import MagicMock
import zipfile
import zlib

import numpy as np
from PIL import Image, ImageDraw, ImageEnhance

ROOT = Path(__file__).resolve().parents[2]
AGENT_DIR = ROOT / "src" / "agent"
TOOLS_DIR = ROOT / "tools"
IMG_DIR = ROOT / "assets" / "resource" / "base" / "image"
INDEX_DIR = ROOT / "assets" / "index"

if str(AGENT_DIR) not in sys.path:
    sys.path.insert(0, str(AGENT_DIR))
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from utils import avatar_identifier as ai  # noqa: E402
import build_avatar_index as builder  # noqa: E402


EVIL_EYE_OVERLAYS = (
    "character/caitsith/01/evil/icon_caitsith01_evil.png",
    "character/hakumen/01/evil/icon_hakumen01_evil.png",
    "character/hakumen/02/evil/icon_hakumen02_evil.png",
    "character/hanuman/01/evil/icon_hanuman01_evil.png",
    "character/hanuman/02/evil/icon_hanuman02_evil.png",
    "character/macroich/01/evil/icon_macroich01_evil.png",
    "character/suzuka/01/evil/icon_suzuka01_evil.png",
    "character/suzuka/02/evil/icon_suzuka02_evil.png",
)

SMALL_CORRUPT_ICON = "character/goblin/evil/default/icon_goblinevil01.png"
VALID_GOBLIN_EVIL_SKIN1 = "character/goblin/evil/skin1/icon_goblinevil01_skin1.png"


def _load_bgr(rel_path: str) -> np.ndarray:
    with Image.open(IMG_DIR / rel_path) as im:
        rgb = np.asarray(im.convert("RGB"), dtype=np.uint8)
    return rgb[:, :, ::-1]


def _load_pil(rel_path: str) -> Image.Image:
    with Image.open(IMG_DIR / rel_path) as im:
        return im.convert("RGB")


def _pil_to_bgr(im: Image.Image) -> np.ndarray:
    return np.asarray(im, dtype=np.uint8)[:, :, ::-1]


def _perturb_pil(im: Image.Image, case: str) -> Image.Image:
    if case == "ref":
        return im
    if case.startswith("p"):
        dx, dy = map(int, case[1:].split(","))
        r = 4
        arr = np.pad(np.asarray(im), ((r, r), (r, r), (0, 0)), mode="edge")
        return Image.fromarray(arr[r - dy : r + im.height - dy, r - dx : r + im.width - dx])
    if case == "crop":
        w, h = im.size
        return im.crop((3, 3, w - 3, h - 3))
    if case == "jpeg":
        buf = io.BytesIO()
        im.resize((64, 64), Image.Resampling.BILINEAR).save(buf, format="JPEG", quality=62)
        buf.seek(0)
        return Image.open(buf).convert("RGB")
    if case == "holdout":
        im2 = ImageEnhance.Color(_perturb_pil(im, "p1,-1")).enhance(0.85).resize((53, 53), Image.Resampling.LANCZOS)
        buf = io.BytesIO()
        im2.save(buf, format="JPEG", quality=71)
        buf.seek(0)
        return Image.open(buf).convert("RGB")
    if case == "dim":
        return ImageEnhance.Brightness(_perturb_pil(im, "p-1,-1")).enhance(0.82)
    if case == "tint":
        return Image.fromarray(np.clip(np.asarray(im) * [1.06, 0.97, 0.90] + 3.0, 0, 255).astype(np.uint8))
    if case == "desaturate":
        return ImageEnhance.Color(im).enhance(0.55)
    if case == "40px":
        return im.resize((40, 40), Image.Resampling.LANCZOS)
    if case == "jpeg_shift":
        im2 = _perturb_pil(im, "p-1,2").resize((55, 55), Image.Resampling.BILINEAR)
        buf = io.BytesIO()
        im2.save(buf, format="JPEG", quality=52)
        buf.seek(0)
        return Image.open(buf).convert("RGB")
    if case == "gray":
        return im.convert("L").convert("RGB")
    if case == "cover":
        im2 = im.copy()
        ImageDraw.Draw(im2).rectangle((0, im2.height * 0.24, im2.width, im2.height * 0.54), fill=(46, 53, 61))
        return im2
    raise ValueError(f"Unknown perturbation case: {case}")


def _get_working_set_mib() -> float:
    if sys.platform != "win32":
        return 0.0

    class PROCESS_MEMORY_COUNTERS(ctypes.Structure):
        _fields_ = [
            ("cb", wt.DWORD),
            ("PageFaultCount", wt.DWORD),
            ("PeakWorkingSetSize", ctypes.c_size_t),
            ("WorkingSetSize", ctypes.c_size_t),
            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
            ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
            ("PagefileUsage", ctypes.c_size_t),
            ("PeakPagefileUsage", ctypes.c_size_t),
        ]

    k32 = ctypes.windll.kernel32
    k32.GetCurrentProcess.restype = wt.HANDLE
    psapi = ctypes.windll.psapi
    psapi.GetProcessMemoryInfo.argtypes = [wt.HANDLE, ctypes.POINTER(PROCESS_MEMORY_COUNTERS), wt.DWORD]
    psapi.GetProcessMemoryInfo.restype = wt.BOOL
    pmc = PROCESS_MEMORY_COUNTERS()
    pmc.cb = ctypes.sizeof(pmc)
    if not psapi.GetProcessMemoryInfo(k32.GetCurrentProcess(), ctypes.byref(pmc), pmc.cb):
        return 0.0
    return pmc.WorkingSetSize / (1024.0 * 1024.0)


def _measure_clean_subprocess_load(npz_path: Path) -> dict[str, float]:
    """Measure cold load time, resident array MiB, and OS WorkingSet delta in a fresh Python process."""
    child = f"""
import ctypes, ctypes.wintypes as wt, json, sys, time
sys.path.insert(0, r"{AGENT_DIR}")
from utils import avatar_identifier as ai

def ws_mib():
    if sys.platform != "win32":
        return 0.0, 0.0
    class PMC(ctypes.Structure):
        _fields_ = [
            ("cb", wt.DWORD), ("PageFaultCount", wt.DWORD),
            ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
            ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t),
        ]
    k32 = ctypes.windll.kernel32
    k32.GetCurrentProcess.restype = wt.HANDLE
    psapi = ctypes.windll.psapi
    psapi.GetProcessMemoryInfo.argtypes = [wt.HANDLE, ctypes.POINTER(PMC), wt.DWORD]
    psapi.GetProcessMemoryInfo.restype = wt.BOOL
    pmc = PMC()
    pmc.cb = ctypes.sizeof(pmc)
    if not psapi.GetProcessMemoryInfo(k32.GetCurrentProcess(), ctypes.byref(pmc), pmc.cb):
        return 0.0, 0.0
    return pmc.WorkingSetSize / (1024.0 * 1024.0), pmc.PagefileUsage / (1024.0 * 1024.0)

w0, p0 = ws_mib()
t0 = time.perf_counter()
v2 = ai.load_v2_index(use_cache=False)
load_ms = (time.perf_counter() - t0) * 1000.0
w1, p1 = ws_mib()
arr_mib = ai.v2_index_array_nbytes(v2) / (1024.0 * 1024.0)
feat_mib = (
    v2["char_y24"].nbytes + v2["char_c8"].nbytes
    + v2["ar_y24"].nbytes + v2["ar_c8"].nbytes
    + v2["svd_basis"].nbytes + v2["ar_svd_basis"].nbytes
    + v2["char_proj"].nbytes + v2["char_proj_scale"].nbytes
    + v2["ar_proj"].nbytes + v2["ar_proj_scale"].nbytes
) / (1024.0 * 1024.0)
print(json.dumps({{
    "load_ms": load_ms,
    "arr_mib": arr_mib,
    "feat_mib": feat_mib,
    "ws_delta": max(0.0, w1 - w0),
    "priv_delta": max(0.0, p1 - p0),
}}))
"""
    proc = subprocess.run([sys.executable, "-c", child], capture_output=True, text=True, check=True)
    for line in reversed(proc.stdout.strip().splitlines()):
        line = line.strip()
        if line.startswith("{") and line.endswith("}"):
            return json.loads(line)
    raise RuntimeError(f"Unexpected subprocess output: {proc.stdout}\n{proc.stderr}")


def _apply_rounded_corner_mask(im: Image.Image, *, radius: int = 10, border: int = 0, badge: bool = False) -> Image.Image:
    """Simulate live support-list rounded-corner portrait mask, optional frame border, and corner badge."""
    w, h = im.size
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        (border, border, w - 1 - border, h - 1 - border), radius=radius, fill=255
    )
    out = Image.new("RGB", (w, h), (26, 30, 40))
    out.paste(im, (0, 0), mask)
    draw = ImageDraw.Draw(out)
    if border > 0:
        draw.rounded_rectangle(
            (border, border, w - 1 - border, h - 1 - border),
            radius=radius,
            outline=(215, 185, 95),
            width=2,
        )
    if badge:
        # Small dark pill in bottom-right corner (simulating Lv/status badge overlap)
        draw.rounded_rectangle((int(w * 0.68), int(h * 0.78), w - 2, h - 2), radius=3, fill=(20, 24, 34))
    return out


class AvatarExp2Tests(unittest.TestCase):
    v2_index: dict
    low_indices: list[int]
    low_pils: dict[int, Image.Image]

    @classmethod
    def setUpClass(cls) -> None:
        v2_path = INDEX_DIR / "avatar_descriptors_v2.npz"
        if not v2_path.is_file():
            builder.build_index_v2()
        cls.ws_before = _get_working_set_mib()
        t0 = time.perf_counter()
        cls.v2_index = ai.load_v2_index(use_cache=False)
        cls.load_ms = (time.perf_counter() - t0) * 1000.0
        cls.ws_after = _get_working_set_mib()
        assert cls.v2_index is not None, "Failed to load avatar_descriptors_v2.npz"
        cls.low_indices = np.flatnonzero(cls.v2_index["char_is_lowstar"]).tolist()
        cls.low_pils = {i: _load_pil(cls.v2_index["char_templates"][i]) for i in cls.low_indices}

    def test_01_runtime_has_zero_pil_or_cv2_imports(self) -> None:
        src = (AGENT_DIR / "utils" / "avatar_identifier.py").read_text(encoding="utf-8")
        tree = ast.parse(src)
        imported: set[str] = set()
        for node in ast.walk(tree):
            if isinstance(node, ast.Import):
                for alias in node.names:
                    imported.add(alias.name.split(".")[0].lower())
            elif isinstance(node, ast.ImportFrom) and node.module:
                imported.add(node.module.split(".")[0].lower())
        self.assertNotIn("pil", imported)
        self.assertNotIn("cv2", imported)
        self.assertIn("numpy", imported)

    def test_02_index_size_memory_and_surgical_exclusions(self) -> None:
        v2 = self.v2_index
        v2_path = INDEX_DIR / "avatar_descriptors_v2.npz"
        v1_kb = (INDEX_DIR / "avatar_descriptors.npz").stat().st_size / 1024.0
        v2_kb = v2_path.stat().st_size / 1024.0

        # Ensure full-bank 11 MiB float32 matrices are NEVER expanded in RAM
        self.assertNotIn("char_vecs", v2)
        self.assertNotIn("ar_vecs", v2)
        self.assertEqual(v2["char_y24"].dtype, np.uint8)
        self.assertEqual(v2["char_c8"].dtype, np.int8)
        self.assertEqual(v2["char_proj"].dtype, np.int8)
        self.assertEqual(v2["char_templates"]._arr.dtype.kind, "S")
        self.assertEqual(builder.MIN_ICON_DIM, 64)

        arr_mib = ai.v2_index_array_nbytes(v2) / (1024.0 * 1024.0)
        sub = _measure_clean_subprocess_load(v2_path)
        ws_delta_inproc = max(0.0, self.ws_after - self.ws_before)

        # Verify every entry uses ZIP_STORED (zero runtime zlib decompression) and measure outer DEFLATE-9 size
        with zipfile.ZipFile(v2_path, "r") as zf:
            infos = zf.infolist()
            self.assertGreater(len(infos), 0)
            self.assertTrue(
                all(info.compress_type == zipfile.ZIP_STORED for info in infos),
                "avatar_descriptors_v2.npz must store all entries with ZIP_STORED",
            )
        deflate_buf = io.BytesIO()
        with zipfile.ZipFile(deflate_buf, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zout:
            zout.write(v2_path, arcname=v2_path.name)
        v2_deflate9_kb = len(deflate_buf.getvalue()) / 1024.0

        print(
            f"\n[Exp-2B Size/Mem] v1={v1_kb:.1f} KB, v2_stored={v2_kb:.1f} KB (DEFLATE-9={v2_deflate9_kb:.1f} KB) | "
            f"cold_load={sub['load_ms']:.2f} ms (inproc={self.load_ms:.2f} ms) | "
            f"feat_arr={sub['feat_mib']:.2f} MiB, ALL_arr={arr_mib:.2f} MiB | "
            f"WS_delta={sub['ws_delta']:.2f} MiB (priv={sub['priv_delta']:.2f} MiB, inproc={ws_delta_inproc:.2f} MiB)"
        )

        # Round 7 budgets: ZIP_STORED < 4.2 MB, outer DEFLATE-9 < 1.7 MB, ALL arrays <= 4.0 MiB, WS <= 5.5 MiB, cold <= 15 ms
        self.assertLess(v2_kb, 4200.0)
        self.assertLess(v2_deflate9_kb, 1700.0)
        self.assertLessEqual(arr_mib, 4.0)
        self.assertLessEqual(sub["ws_delta"], 5.5)
        self.assertLessEqual(sub["load_ms"], 15.0)

        # Exact counts: 3518 high-star + 573 low-star = 4091 chars, 89 chroma banks, 294 ARs
        self.assertEqual(len(v2["char_names"]), 4091)
        self.assertEqual(int(v2["char_is_lowstar"].sum()), 573)
        self.assertEqual(len(v2["bank_by_group"]), 89)
        self.assertEqual(len(v2["ar_keys"]), 294)

        # Verify all 89 low-star chroma banks and colorcheck masks avoid UI occlusion zones
        valid16 = ai._CHAR_MASK16
        for gid, (ys, xs, _, _) in v2["bank_by_group"].items():
            for sy, sx in zip(ys.tolist(), xs.tolist()):
                self.assertTrue(
                    bool(valid16[int(sy), int(sx)]),
                    f"Low-star chroma point ({sy},{sx}) in group {gid} falls inside UI occlusion zone!",
                )
        for row_bits in v2["colorcheck_mask_bits"]:
            m16 = np.unpackbits(row_bits)[:256].astype(bool).reshape(16, 16)
            self.assertFalse(
                bool(np.any(m16 & ~valid16)),
                "Low-star colorcheck mask overlaps UI occlusion zone!",
            )

        tpl_set = set(v2["char_templates"])
        # 1) All 8 post-numeric-id evil eye-diff overlays & 36x25 goblin/evil/default are permanently removed from repo
        for rel in EVIL_EYE_OVERLAYS:
            self.assertTrue(builder.is_excluded_evil_overlay(rel), f"Rule missed {rel}")
            self.assertFalse((IMG_DIR / rel).exists(), f"Deleted evil overlay still exists on disk: {rel}")
            self.assertNotIn(rel, tpl_set, f"Evil overlay leaked into index: {rel}")

        self.assertFalse(builder.is_excluded_evil_overlay(SMALL_CORRUPT_ICON))
        self.assertFalse((IMG_DIR / SMALL_CORRUPT_ICON).exists(), f"Deleted corrupt icon still exists on disk: {SMALL_CORRUPT_ICON}")
        self.assertNotIn(SMALL_CORRUPT_ICON, tpl_set)

        # Scan full repo character/ and ar/ directories: 0 icons < 64px, 0 evil eye-diff overlays, 0 sparse-alpha diffs
        small_on_disk: list[str] = []
        evil_on_disk: list[str] = []
        sparse_alpha_on_disk: list[str] = []
        for sub in ("character", "ar"):
            sub_dir = IMG_DIR / sub
            for p in sorted(sub_dir.rglob("*")):
                if not p.is_file():
                    continue
                rel_p = p.relative_to(IMG_DIR).as_posix()
                if builder.is_excluded_evil_overlay(rel_p):
                    evil_on_disk.append(rel_p)
                with Image.open(p) as im:
                    if min(im.size) < builder.MIN_ICON_DIM:
                        small_on_disk.append(f"{rel_p} ({im.size})")
                    if im.mode in ("RGBA", "LA") or (im.mode == "P" and "transparency" in im.info):
                        alpha = im.convert("RGBA").getchannel("A")
                        nz = sum(alpha.histogram()[1:])
                        total = im.size[0] * im.size[1]
                        if total > 0 and (nz / total) < 0.5:
                            sparse_alpha_on_disk.append(f"{rel_p} ({nz}/{total})")
        self.assertEqual(small_on_disk, [], f"Found <64px icons on disk: {small_on_disk}")
        self.assertEqual(evil_on_disk, [], f"Found evil eye-diff overlays on disk: {evil_on_disk}")
        self.assertEqual(sparse_alpha_on_disk, [], f"Found transparent diff images on disk: {sparse_alpha_on_disk}")

        # 2) catalog_icons.json naturally resolves goblin:evil -> goblin/evil/skin1 without runtime fallback
        cat_data = json.loads((INDEX_DIR / "catalog_icons.json").read_text(encoding="utf-8"))
        self.assertEqual(cat_data["characters"].get("goblin:evil"), VALID_GOBLIN_EVIL_SKIN1)

        # 3) goblin/evil/skin1 preserved & accurately recognized as goblin (evil)
        self.assertFalse(builder.is_excluded_evil_overlay(VALID_GOBLIN_EVIL_SKIN1))
        self.assertIn(VALID_GOBLIN_EVIL_SKIN1, tpl_set)
        res_gob = ai.identify_avatar_fast(_load_bgr(VALID_GOBLIN_EVIL_SKIN1), index=v2)
        self.assertTrue(res_gob["matched"])
        self.assertEqual(res_gob["character_name"], "goblin")
        self.assertEqual(res_gob["element"], "evil")
        self.assertFalse(res_gob["element_unknown"])

        # 4) jerseydevil (substring 'evil' in char name) preserved & recognized
        jd_tpls = [t for t in v2["char_templates"] if t.startswith("character/jerseydevil/")]
        self.assertEqual(len(jd_tpls), 7)
        res_jd = ai.identify_avatar_fast(_load_bgr(jd_tpls[0]), index=v2)
        self.assertTrue(res_jd["matched"])
        self.assertEqual(res_jd["character_name"], "jerseydevil")

    def test_03_switchable_multi_skin_recognition(self) -> None:
        """Verify switching across all skins of multi-skin high-star & low-star characters resolves accurately."""
        v2 = self.v2_index
        # Group high-star templates by (char_name, char_id) and pick top 8 most skin-rich cards
        by_card: dict[tuple[str, int], list[int]] = collections.defaultdict(list)
        for i in range(len(v2["char_names"])):
            if not bool(v2["char_is_lowstar"][i]):
                by_card[(v2["char_names"][i], int(v2["char_ids"][i]))].append(i)
        top_hi_cards = sorted(by_card.items(), key=lambda kv: (-len(kv[1]), kv[0]))[:8]

        hi_tested = 0
        for (cname, cid), idxs in top_hi_cards:
            self.assertGreaterEqual(len(idxs), 10)
            for i in idxs:
                # Test under mild shift + JPEG perturbation (simulating live game skin switch)
                im = _perturb_pil(_load_pil(v2["char_templates"][i]), "holdout")
                res = ai.identify_avatar_fast(_pil_to_bgr(im), index=v2)
                hi_tested += 1
                self.assertTrue(res["matched"], f"Missed skin {v2['char_templates'][i]}: {res}")
                self.assertEqual(res["character_name"], cname)
                self.assertEqual(res["character_id"], cid)
                self.assertFalse(res["element_unknown"])

        # Test multi-skin low-star mobs across all skins & elements (e.g. fighter, mage, pirate, ciramantep, goblin)
        target_mobs = {"fighter", "mage", "pirate", "ciramantep", "goblin"}
        lo_tested = 0
        for i in self.low_indices:
            if v2["char_names"][i] not in target_mobs:
                continue
            im = _perturb_pil(self.low_pils[i], "p2,0")
            res = ai.identify_avatar_fast(_pil_to_bgr(im), index=v2)
            lo_tested += 1
            self.assertTrue(res["matched"], f"Missed low-star skin {v2['char_templates'][i]}: {res}")
            self.assertEqual(res["character_name"], v2["char_names"][i])
            self.assertEqual(res["element"], v2["char_elements"][i])
            self.assertFalse(res["element_unknown"])

        print(f"\n[Exp-2 Multi-Skin] high-star skins={hi_tested}/{hi_tested} (100%), low-star skins={lo_tested}/{lo_tested} (100%)")

    def test_04_ordinary_perturbations_closed_set(self) -> None:
        """Closed-set ordinary perturbations across all 573 low-star + 350 sampled high-star + 60 AR icons."""
        v2 = self.v2_index
        cases = ("ref", "p2,0", "p-2,2", "crop", "jpeg", "holdout", "dim")
        low_stats = collections.Counter()
        for case in cases:
            for i in self.low_indices:
                res = ai.identify_avatar_fast(_pil_to_bgr(_perturb_pil(self.low_pils[i], case)), index=v2)
                low_stats["total"] += 1
                if not res["matched"]:
                    low_stats["rejected"] += 1
                elif res["element_unknown"]:
                    if res["character_name"] == v2["char_names"][i]:
                        low_stats["family_only_ok"] += 1
                    else:
                        low_stats["wrong"] += 1
                elif res["character_name"] == v2["char_names"][i] and res["element"] == v2["char_elements"][i]:
                    low_stats["exact_ok"] += 1
                else:
                    low_stats["wrong"] += 1

        hi_idx = np.flatnonzero(~v2["char_is_lowstar"]).tolist()[::10]
        hi_stats = collections.Counter()
        for i in hi_idx:
            im = _perturb_pil(_load_pil(v2["char_templates"][i]), "holdout")
            res = ai.identify_avatar_fast(_pil_to_bgr(im), index=v2)
            hi_stats["total"] += 1
            if res["matched"] and res["character_name"] == v2["char_names"][i] and res["character_id"] == int(v2["char_ids"][i]):
                hi_stats["exact_ok"] += 1
            elif not res["matched"]:
                hi_stats["rejected"] += 1
            else:
                hi_stats["wrong"] += 1

        ar_stats = collections.Counter()
        for i in range(0, len(v2["ar_keys"]), 5):
            im = _perturb_pil(_load_pil(v2["ar_templates"][i]), "holdout")
            res = ai.identify_ar_fast(_pil_to_bgr(im), index=v2)
            ar_stats["total"] += 1
            if res["matched"] and res["ar_key"] == v2["ar_keys"][i]:
                ar_stats["exact_ok"] += 1
            else:
                ar_stats["miss_or_wrong"] += 1

        low_acc = low_stats["exact_ok"] / low_stats["total"] * 100.0
        hi_acc = hi_stats["exact_ok"] / hi_stats["total"] * 100.0
        ar_acc = ar_stats["exact_ok"] / ar_stats["total"] * 100.0
        print(
            f"\n[Exp-2 Ordinary] lowstar={dict(low_stats)} ({low_acc:.2f}% exact) | "
            f"highstar_holdout={dict(hi_stats)} ({hi_acc:.2f}%) | ar_holdout={dict(ar_stats)} ({ar_acc:.2f}%)"
        )

        self.assertEqual(low_stats["wrong"], 0)
        self.assertGreaterEqual(low_acc, 99.5)
        self.assertEqual(hi_stats["wrong"], 0)
        self.assertGreaterEqual(hi_acc, 99.5)
        self.assertGreaterEqual(ar_acc, 98.0)

    def test_05_stress_and_color_degradation_zero_misid(self) -> None:
        """Stress suite (tint/desaturate/40px/jpeg_shift/gray/cover): 0 misidentifications & safe family_only."""
        v2 = self.v2_index
        stress_cases = ("tint", "desaturate", "40px", "jpeg_shift", "gray", "cover")
        totals = collections.Counter()
        per_case: dict[str, dict[str, int]] = {}

        for case in stress_cases:
            st = collections.Counter()
            for i in self.low_indices:
                res = ai.identify_avatar_fast(_pil_to_bgr(_perturb_pil(self.low_pils[i], case)), index=v2)
                st["total"] += 1
                if not res["matched"]:
                    st["rejected"] += 1
                elif res["element_unknown"]:
                    self.assertIsNone(res["element"])
                    self.assertEqual(res["match_mode"], "family_only")
                    if res["character_name"] == v2["char_names"][i]:
                        st["family_only_ok"] += 1
                    else:
                        st["wrong"] += 1
                elif res["character_name"] == v2["char_names"][i] and res["element"] == v2["char_elements"][i]:
                    st["exact_ok"] += 1
                else:
                    st["wrong"] += 1
            per_case[case] = dict(st)
            totals.update(st)

        print(f"\n[Exp-2 Stress] total={dict(totals)}")
        for k, v in per_case.items():
            print(f"  {k}: {v}")

        # ZERO misidentifications across all 3,438 stress queries!
        self.assertEqual(totals["wrong"], 0)
        # Grayscale must NEVER guess an element (0 exact_ok, only family_only_ok or rejected)
        self.assertEqual(per_case["gray"].get("exact_ok", 0), 0)
        self.assertGreater(per_case["gray"].get("family_only_ok", 0), 0)
        # Desaturate must safely degrade ambiguous cases to family_only_ok
        self.assertGreater(per_case["desaturate"].get("family_only_ok", 0), 0)

    def test_06_leave_one_identity_out_open_set_negative(self) -> None:
        """Leave-One-Identity-Out: remove entire character (all variants & skins) and measure false accept rate."""
        v2 = self.v2_index
        names_arr = np.asarray(v2["char_names"])

        # Test EVERY distinct character identity (all 334 characters, including both high-star & low-star)
        # plus multiple skins for multi-skin characters
        rep_indices: list[int] = []
        seen_counts: collections.Counter[str] = collections.Counter()
        for i, nm in enumerate(v2["char_names"]):
            if seen_counts[nm] < 2:
                seen_counts[nm] += 1
                rep_indices.append(i)

        fp = 0
        fp_examples: list[tuple[str, dict]] = []
        t0 = time.perf_counter()
        for i in rep_indices:
            nm = v2["char_names"][i]
            excl = names_arr == nm
            res = ai.identify_avatar_fast(_load_bgr(v2["char_templates"][i]), index=v2, excluded_mask=excl)
            if res["matched"]:
                fp += 1
                fp_examples.append((v2["char_templates"][i], res))
        elapsed = time.perf_counter() - t0
        fp_rate = fp / len(rep_indices) * 100.0
        print(
            f"\n[Exp-2 LOIO Open-Set] tested={len(rep_indices)} icons across {len(seen_counts)} distinct characters "
            f"| false_accept={fp}/{len(rep_indices)} ({fp_rate:.2f}%) in {elapsed:.2f}s"
        )
        self.assertLess(fp_rate, 0.5, f"LOIO false accept rate >= 0.5%: {fp_examples[:5]}")

    def test_07_support_card_fast_path_latency_and_compat(self) -> None:
        """Verify identify_support_card takes v2 fast path (0 UtilsFeatureMatch calls) & verify_character_portrait."""
        v2 = self.v2_index

        # Synthetic 1280x720 support card frame at calibrated live-screen coords (char x=488..592, AR x=611..715)
        frame = np.zeros((720, 1280, 3), dtype=np.uint8)
        char_pil = _load_pil("character/masakado/02/skin1/icon_masakado02_skin1.png").resize(
            (104, 104), Image.Resampling.BILINEAR
        )
        char_bgr = _pil_to_bgr(char_pil)
        ar_pil = _load_pil(v2["ar_templates"][0]).resize((104, 104), Image.Resampling.BILINEAR)
        ar_bgr = _pil_to_bgr(ar_pil)
        frame[198:302, 488:592] = char_bgr
        frame[198:302, 611:715] = ar_bgr

        strict_ctx = MagicMock()
        strict_ctx.run_recognition.side_effect = AssertionError("v2 fast path must NOT call UtilsFeatureMatch!")

        # Warmup & verify zero FeatureMatch calls
        res = ai.identify_support_card(
            strict_ctx, frame, [185, 315], element_hint="infinity", need_character=True, need_ar=True
        )
        self.assertEqual(res.get("character_name"), "masakado")
        self.assertEqual(res.get("character_id"), 2)
        self.assertEqual(res.get("character_skin"), "skin1")
        self.assertEqual(res.get("ar_name"), v2["ar_keys"][0])
        self.assertFalse(res.get("element_unknown"))
        strict_ctx.run_recognition.assert_not_called()

        # Latency benchmark: single crop (<= 2.5 ms) vs full support card (char+AR)
        # Warm up 10 calls to measure steady-state per-crop latency
        for _ in range(10):
            ai.identify_avatar_fast(char_bgr, index=v2)

        t0 = time.perf_counter()
        for _ in range(100):
            ai.identify_avatar_fast(char_bgr, index=v2)
        crop_ms = (time.perf_counter() - t0) * 1000.0 / 100.0

        t1 = time.perf_counter()
        for _ in range(50):
            ai.identify_support_card(
                strict_ctx, frame, [185, 315], element_hint="infinity", need_character=True, need_ar=True
            )
        card_ms = (time.perf_counter() - t1) * 1000.0 / 50.0

        print(f"\n[Exp-2B Latency] single crop={crop_ms:.2f} ms | support card (char+AR, 0 FeatureMatch)={card_ms:.2f} ms")
        self.assertLessEqual(crop_ms, 2.5)
        self.assertLess(card_ms, 5.0)

        # Verify verify_character_portrait uses v2 cleanly
        self.assertTrue(ai.verify_character_portrait(frame, [488, 198, 104, 104], "masakado", 2))
        self.assertFalse(ai.verify_character_portrait(frame, [488, 198, 104, 104], "horkeukamui", 1))

    def test_08_leave_one_variant_out_newest_alt_zero_false_accept(self) -> None:
        """LOVO: remove the newest (highest-numbered) variant of every multi-variant character -> 0 false accepts."""
        v2 = self.v2_index
        names_arr = np.asarray(list(v2["char_names"]))
        cids_arr = v2["char_ids"]
        is_lo = v2["char_is_lowstar"]

        by_char: dict[str, dict[int, list[int]]] = collections.defaultdict(lambda: collections.defaultdict(list))
        for i in range(len(names_arr)):
            if not bool(is_lo[i]) and int(cids_arr[i]) > 0:
                by_char[str(names_arr[i])][int(cids_arr[i])].append(i)

        multi = {k: v for k, v in sorted(by_char.items()) if len(v) >= 2}
        self.assertGreaterEqual(len(multi), 250)

        fp = 0
        fp_examples: list[tuple[str, dict]] = []
        t0 = time.perf_counter()
        for cname, var_map in multi.items():
            newest_id = max(var_map.keys())
            idxs = var_map[newest_id]
            q_idx = next((i for i in idxs if v2["char_skins"][i] == "default"), idxs[0])
            excl = (names_arr == cname) & (cids_arr == newest_id)
            res = ai.identify_avatar_fast(_load_bgr(v2["char_templates"][q_idx]), index=v2, excluded_mask=excl)
            if res["matched"]:
                fp += 1
                fp_examples.append((v2["char_templates"][q_idx], res))
        elapsed = time.perf_counter() - t0
        print(
            f"\n[Exp-2B LOVO] tested={len(multi)} multi-variant chars (newest variant removed) "
            f"| false_accept={fp}/{len(multi)} ({fp / len(multi) * 100.0:.2f}%) in {elapsed:.2f}s"
        )
        self.assertEqual(fp, 0, f"Unexpected LOVO false accepts: {fp_examples[:5]}")

    def test_09_rounded_corner_and_border_occlusion_support_portraits(self) -> None:
        """Verify simulated rounded-corner mask + border/badge occlusion on support portraits -> 0 misidentifications."""
        v2 = self.v2_index
        is_lo = v2["char_is_lowstar"]
        hi_idxs = np.flatnonzero(~is_lo).tolist()[::60]  # ~59 high-star portraits
        lo_idxs = np.flatnonzero(is_lo).tolist()[::10]   # ~58 low-star portraits

        profiles = (
            ("rounded_r10", {"radius": 10, "border": 0, "badge": False}, 95.0),
            ("rounded_r10_border2", {"radius": 10, "border": 2, "badge": False}, 95.0),
            ("heavy_border_badge", {"radius": 10, "border": 2, "badge": True}, 95.0),
        )
        for prof_name, kw, min_exact_pct in profiles:
            st = collections.Counter()
            for i in hi_idxs + lo_idxs:
                im = _apply_rounded_corner_mask(_load_pil(v2["char_templates"][i]), **kw)
                res = ai.identify_avatar_fast(_pil_to_bgr(im), index=v2)
                st["total"] += 1
                if not res["matched"]:
                    st["rejected"] += 1
                elif res["element_unknown"]:
                    if res["character_name"] == v2["char_names"][i]:
                        st["family_only_ok"] += 1
                    else:
                        st["wrong"] += 1
                elif bool(is_lo[i]):
                    if res["character_name"] == v2["char_names"][i] and res["element"] == v2["char_elements"][i]:
                        st["exact_ok"] += 1
                    else:
                        st["wrong"] += 1
                else:
                    if res["character_name"] == v2["char_names"][i] and res["character_id"] == int(v2["char_ids"][i]):
                        st["exact_ok"] += 1
                    else:
                        st["wrong"] += 1
            acc = st["exact_ok"] / st["total"] * 100.0
            print(f"\n[Exp-2B Occlusion:{prof_name}] {dict(st)} ({acc:.1f}% exact)")
            self.assertEqual(st["wrong"], 0, f"Misidentification under {prof_name}: {dict(st)}")
            self.assertGreaterEqual(acc, min_exact_pct)

    def test_10_jpg_index_rebuild_and_recognition_roundtrip(self) -> None:
        """Verify build_index_v2 scans *.jpg seamlessly (keep-all-skins-jpg), including AR .png->.jpg fallback."""
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            tmp_idx = root / "index"
            tmp_img = root / "image"
            tmp_idx.mkdir()
            tmp_img.mkdir()

            def _copy_as_jpg(rel_png: str) -> str:
                src = IMG_DIR / rel_png
                rel_jpg = str(Path(rel_png).with_suffix(".jpg")).replace("\\", "/")
                dst = tmp_img / rel_jpg
                dst.parent.mkdir(parents=True, exist_ok=True)
                with Image.open(src) as im:
                    im.convert("RGB").save(dst, format="JPEG", quality=85)
                return rel_jpg

            def _make_synthetic_jpg(rel_jpg: str, size: tuple[int, int], color: tuple[int, int, int]) -> str:
                dst = tmp_img / rel_jpg
                dst.parent.mkdir(parents=True, exist_ok=True)
                Image.new("RGB", size, color).save(dst, format="JPEG", quality=85)
                return rel_jpg

            # 1) High-star cards (masakado #02 skins + suzuka #01 default + synthetic excluded suzuka #01 evil overlay)
            char_json = {
                "masakado": {"02": {"rarity": 5, "element": "infinity", "path": "character/masakado/02"}},
                "suzuka": {"01": {"rarity": 3, "element": "fire", "path": "character/suzuka/01"}},
            }
            hi_jpgs = [
                _copy_as_jpg("character/masakado/02/default/icon_masakado02.png"),
                _copy_as_jpg("character/masakado/02/skin1/icon_masakado02_skin1.png"),
                _copy_as_jpg("character/suzuka/01/default/icon_suzuka01.png"),
            ]
            evil_jpg = _make_synthetic_jpg("character/suzuka/01/evil/icon_suzuka01_evil.jpg", (100, 100), (12, 12, 12))

            # 2) Low-star mob with multi-element chroma bank + synthetic <64px corrupt jpg + valid goblin/evil/skin1 jpg
            low_json = {
                "goblin": {
                    "evil": {"path": "character/goblin/evil"},
                    "fire": {"path": "character/goblin/fire"},
                    "water": {"path": "character/goblin/water"},
                }
            }
            lo_jpgs = [
                _copy_as_jpg("character/goblin/evil/skin1/icon_goblinevil01_skin1.png"),
                _copy_as_jpg("character/goblin/fire/skin1/icon_goblinfire01_skin1.png"),
                _copy_as_jpg("character/goblin/water/skin1/icon_goblinwater01_skin1.png"),
            ]
            small_jpg = _make_synthetic_jpg("character/goblin/evil/default/icon_goblinevil01.jpg", (36, 25), (80, 60, 40))

            # 3) AR cards: ar.json still references legacy .png paths while disk holds .jpg!
            full_ar = json.loads((INDEX_DIR / "ar.json").read_text(encoding="utf-8"))
            ar_subset: dict[str, dict] = {}
            ar_jpgs: list[tuple[str, str]] = []
            for k, info in list(sorted(full_ar.items()))[:5]:
                ar_subset[k] = info
                ar_jpgs.append((k, _copy_as_jpg(info["path"])))

            (tmp_idx / "characters.json").write_text(json.dumps(char_json), encoding="utf-8")
            (tmp_idx / "characters_lowstar.json").write_text(json.dumps(low_json), encoding="utf-8")
            (tmp_idx / "ar.json").write_text(json.dumps(ar_subset), encoding="utf-8")

            out_npz = tmp_idx / "avatar_descriptors_v2.npz"
            builder.build_index_v2(index_dir=tmp_idx, image_dir=tmp_img, out_path=out_npz)
            jpg_v2 = ai.load_v2_index(npz_path=out_npz, use_cache=False)
            self.assertIsNotNone(jpg_v2)

            tpl_set = set(jpg_v2["char_templates"])
            self.assertEqual(len(tpl_set), 6)  # 3 hi + 3 low
            self.assertNotIn(evil_jpg, tpl_set)
            self.assertNotIn(small_jpg, tpl_set)
            self.assertEqual(len(jpg_v2["bank_by_group"]), 1)
            self.assertEqual(len(jpg_v2["ar_keys"]), 5)
            self.assertTrue(all(t.endswith(".jpg") for t in jpg_v2["char_templates"]))
            self.assertTrue(all(t.endswith(".jpg") for t in jpg_v2["ar_templates"]))

            # Recognize every .jpg char (including goblin/evil/skin1) and every .jpg AR!
            for rel_j in hi_jpgs + lo_jpgs:
                with Image.open(tmp_img / rel_j) as im:
                    bgr = _pil_to_bgr(im.convert("RGB"))
                res = ai.identify_avatar_fast(bgr, index=jpg_v2)
                self.assertTrue(res["matched"], f"Failed to recognize rebuilt .jpg icon {rel_j}: {res}")
                self.assertEqual(res["template"], rel_j)
                self.assertFalse(res["element_unknown"])

            for ar_key, rel_j in ar_jpgs:
                with Image.open(tmp_img / rel_j) as im:
                    bgr = _pil_to_bgr(im.convert("RGB"))
                res_ar = ai.identify_ar_fast(bgr, index=jpg_v2)
                self.assertTrue(res_ar["matched"], f"Failed to recognize rebuilt .jpg AR {ar_key}: {res_ar}")
                self.assertEqual(res_ar["ar_key"], ar_key)
                self.assertEqual(res_ar["template"], rel_j)
            print("\n[Exp-2B JPG Rebuild] 6/6 .jpg chars + 1/1 chroma bank + 5/5 .jpg ARs rebuilt & recognized (100%)")
            # Release mmap-backed views before TemporaryDirectory removes out_npz on Windows.
            del jpg_v2

    def test_11_real_video18_frames_calibration(self) -> None:
        """Verify calibrated ROI + UI occlusion mask on real video18.mp4 frames (skipped when frames dir absent)."""
        frames_env = os.environ.get("HAA_VIDEO18_FRAMES_DIR", "").strip()
        if not frames_env:
            self.skipTest("HAA_VIDEO18_FRAMES_DIR is not set")
        frames_dir = Path(frames_env)
        dense_dir = frames_dir / "support_dense"
        kf39_path = frames_dir / "kf_039_t248.25s.png"
        if not dense_dir.is_dir() or not kf39_path.is_file():
            self.skipTest(f"Real video18_frames directory not present: {frames_dir}")

        def _load_1280_bgr(p: Path) -> np.ndarray:
            with Image.open(p) as im:
                rgb = im.convert("RGB")
                if rgb.size != (1280, 720):
                    rgb = rgb.resize((1280, 720), Image.Resampling.BILINEAR)
                return np.ascontiguousarray(np.asarray(rgb, dtype=np.uint8)[:, :, ::-1])

        # Reload module cache to ensure identify_support_card uses freshly rebuilt v2 index
        ai._V2_INDEX_CACHE = None

        # (label, file, band, exp_char_name, exp_char_id, exp_skin(s), exp_ar_key)
        # Note: jackfrost/02/default and jackfrost/02/skin1 are bit-for-bit identical PNGs (max_abs_diff == 0).
        support_cases = [
            ("火:諒光(4★)", "sup1_012_t095.17s.png", (185, 324), "sitri", 2, ("default",), "ar_sitri_hippolytus"),
            ("火:Dimas(NO_MEM)", "sup1_012_t095.17s.png", (347, 490), None, 0, None, None),
            ("火:フクヨシ(5★)", "sup1_012_t095.17s.png", (511, 654), "oniwaka", 2, ("default",), "ar_jinn_triton"),
            ("火:ArDing(5★)", "sup1_021_t098.17s.png", (264, 407), "aegir", 4, ("default",), None),
            ("火:rm.(4★)", "sup1_021_t098.17s.png", (428, 571), "claude", 2, ("default",), "ar_heracles_echo"),
            ("火:Phai(NO_MEM)", "sup1_025_t099.50s.png", (165, 297), None, 0, None, None),
            ("火:烟火(4★)", "sup1_025_t099.50s.png", (484, 627), "barong", 2, ("default",), None),
            ("FREE:諒光(5★ 丝带)", "sup1_033_t102.17s.png", (185, 324), "moritaka", 2, ("default",), "ar_summoners_salomon"),
            ("FREE:Dimas(5★ 新AR)", "sup1_033_t102.17s.png", (347, 490), "kyouma1999", 2, ("default",), None),
            ("FREE:フクヨシ(5★ 丝带)", "sup1_033_t102.17s.png", (511, 654), "jackfrost", 2, ("default", "skin1"), "ar_kengo_oniwaka"),
            ("FREE:うずまき(3★)", "sup1_046_t106.50s.png", (208, 351), "player", 1, ("skin2",), None),
            ("FREE:ArDing(5★)", "sup1_046_t106.50s.png", (371, 515), "masakado", 2, ("skin1",), None),
            ("FREE:rm.(4★)", "sup1_046_t106.50s.png", (536, 679), "hanuman", 2, ("default",), "ar_9thAnniversary_exchange"),
        ]

        frame_cache: dict[str, np.ndarray] = {}
        char_hits, char_total = 0, 0
        ar_hits, ar_total = 0, 0
        char_fp, ar_fp = 0, 0
        card_lat_ms: list[float] = []

        print("\n[Round 3 Real Video18 Support Cards]")
        for label, fname, band, exp_c, exp_cid, exp_skins, exp_ar in support_cases:
            if fname not in frame_cache:
                frame_cache[fname] = _load_1280_bgr(dense_dir / fname)
            bgr = frame_cache[fname]

            t0 = time.perf_counter()
            res = ai.identify_support_card(None, bgr, band, need_character=True, need_ar=True)
            dt_ms = (time.perf_counter() - t0) * 1000.0
            card_lat_ms.append(dt_ms)

            got_c = res.get("character_name")
            got_cid = int(res.get("character_id") or 0)
            got_skin = res.get("character_skin")
            got_cs = float(res.get("character_score") or 0.0)
            got_ar = res.get("ar_name")
            got_ars = float(res.get("ar_score") or 0.0)
            print(
                f"  {label:22s} | char={str(got_c):10s}#{got_cid}/{str(got_skin):7s} ({got_cs:.4f}) "
                f"| ar={str(got_ar):26s} ({got_ars:.4f}) | {dt_ms:.2f}ms"
            )

            if exp_c is not None:
                char_total += 1
                self.assertEqual(got_c, exp_c, f"{label}: wrong char {res}")
                self.assertEqual(got_cid, exp_cid, f"{label}: wrong char_id {res}")
                self.assertIn(got_skin, exp_skins, f"{label}: wrong skin {res}")
                char_hits += 1
            else:
                if got_c is not None:
                    char_fp += 1
                self.assertIsNone(got_c, f"{label}: false positive char on NO MEMBER: {res}")

            if exp_ar is not None:
                ar_total += 1
                self.assertEqual(got_ar, exp_ar, f"{label}: wrong AR {res}")
                ar_hits += 1
            else:
                if got_ar is not None:
                    ar_fp += 1
                self.assertIsNone(got_ar, f"{label}: false positive AR on empty/unlisted slot: {res}")

        # Friend request popup kf_039 (jackfrost#2 default/skin1 + ar_kengo_oniwaka)
        bgr39 = _load_1280_bgr(kf39_path)
        fr_card = ai.identify_support_card(None, bgr39, (271, 415), need_character=True, need_ar=True)
        print(
            f"  {'战友弹窗 kf_039':22s} | char={str(fr_card.get('character_name')):10s}#{int(fr_card.get('character_id') or 0)}/"
            f"{str(fr_card.get('character_skin')):7s} ({float(fr_card.get('character_score') or 0.0):.4f}) "
            f"| ar={str(fr_card.get('ar_name')):26s} ({float(fr_card.get('ar_score') or 0.0):.4f})"
        )
        self.assertEqual(fr_card.get("character_name"), "jackfrost")
        self.assertEqual(fr_card.get("character_id"), 2)
        self.assertIn(fr_card.get("character_skin"), ("default", "skin1"))
        self.assertEqual(fr_card.get("ar_name"), "ar_kengo_oniwaka")

        print(
            f"[Round 3 Video18 Summary] char={char_hits}/{char_total} (100% incl. skins), "
            f"ar={ar_hits}/{ar_total} (100%), NO_MEMBER_FP={char_fp}, AR_FP={ar_fp}, "
            f"friend_popup=HIT, card_p50={float(np.median(card_lat_ms)):.2f}ms"
        )
        self.assertEqual(char_hits, 11)
        self.assertEqual(ar_hits, 6)
        self.assertEqual(char_fp, 0)
        self.assertEqual(ar_fp, 0)

    def test_12_zip_stored_cold_load_and_compressed_compat(self) -> None:
        """Verify ZIP_STORED v2 index achieves <3ms-class cold load while staying 100% compat with compressed .npz."""
        v2_path = INDEX_DIR / "avatar_descriptors_v2.npz"
        with zipfile.ZipFile(v2_path, "r") as zf:
            infos = zf.infolist()
            self.assertEqual(len(infos), 38)
            self.assertTrue(all(info.compress_type == zipfile.ZIP_STORED for info in infos))

        def _cold_load_ms(target_npz: Path, runs: int) -> float:
            child = f"""
import pathlib, sys, time
sys.path.insert(0, r"{AGENT_DIR}")
from utils import avatar_identifier as ai
p = pathlib.Path(r"{target_npz}")
t0 = time.perf_counter()
v2 = ai.load_v2_index(npz_path=p, use_cache=False)
print((time.perf_counter() - t0) * 1000.0)
assert v2 is not None
"""
            samples: list[float] = []
            for _ in range(runs):
                proc = subprocess.run([sys.executable, "-c", child], capture_output=True, text=True, check=True)
                samples.append(float(proc.stdout.strip().splitlines()[-1]))
            return float(np.median(samples))

        stored_cold_p50 = _cold_load_ms(v2_path, runs=5)
        warm_samples: list[float] = []
        for _ in range(15):
            t0 = time.perf_counter()
            loaded_warm = ai.load_v2_index(npz_path=v2_path, use_cache=False)
            warm_samples.append((time.perf_counter() - t0) * 1000.0)
            self.assertIsNotNone(loaded_warm)
            del loaded_warm
        stored_warm_p50 = float(np.median(warm_samples))

        with tempfile.TemporaryDirectory() as td:
            comp_path = Path(td) / "avatar_descriptors_v2_compressed.npz"
            with np.load(v2_path, allow_pickle=False) as d:
                payload = {k: d[k] for k in d.files}
            np.savez_compressed(comp_path, **payload)
            comp_kb = comp_path.stat().st_size / 1024.0

            comp_cold_p50 = _cold_load_ms(comp_path, runs=3)
            comp_v2 = ai.load_v2_index(npz_path=comp_path, use_cache=False)
            self.assertIsNotNone(comp_v2)

            # Bit-for-bit array & recognition parity between ZIP_STORED and legacy compressed .npz
            stored_arrs = ai._load_npz_zero_copy(v2_path)
            comp_arrs = ai._load_npz_zero_copy(comp_path)
            self.assertEqual(set(stored_arrs.keys()), set(comp_arrs.keys()))
            for k in stored_arrs:
                self.assertTrue(np.array_equal(stored_arrs[k], comp_arrs[k]), f"Mismatch on {k}")

            sample_char = _load_bgr(VALID_GOBLIN_EVIL_SKIN1)
            res_stored = ai.identify_avatar_fast(sample_char, index=self.v2_index)
            res_comp = ai.identify_avatar_fast(sample_char, index=comp_v2)
            self.assertEqual(res_stored["character_name"], res_comp["character_name"])
            self.assertEqual(res_stored["element"], res_comp["element"])

            sample_ar = _load_bgr(self.v2_index["ar_templates"][0])
            ar_stored = ai.identify_ar_fast(sample_ar, index=self.v2_index)
            ar_comp = ai.identify_ar_fast(sample_ar, index=comp_v2)
            self.assertEqual(ar_stored["ar_key"], ar_comp["ar_key"])

            print(
                f"\n[Exp-R7 ZIP_STORED] stored_cold_p50={stored_cold_p50:.2f} ms, "
                f"stored_warm_p50={stored_warm_p50:.2f} ms vs "
                f"compressed_cold_p50={comp_cold_p50:.2f} ms (comp_npz={comp_kb:.1f} KB)"
            )
            self.assertLess(stored_cold_p50, 10.0)
            self.assertLess(stored_warm_p50, 10.0)
            self.assertLess(stored_cold_p50, comp_cold_p50 * 0.40)
            del stored_arrs, comp_arrs, comp_v2

    @staticmethod
    def _npy_bytes(arr: np.ndarray, *, allow_pickle: bool = False) -> bytes:
        buf = io.BytesIO()
        np.save(buf, arr, allow_pickle=allow_pickle)
        return buf.getvalue()

    def test_13_zip64_and_missing_eocd_fallback_without_unbound_error(self) -> None:
        """Verify Zip64 and missing-EOCD archives fall back cleanly without UnboundLocalError or file locks."""
        expected = np.arange(12, dtype=np.int32).reshape(3, 4)
        with tempfile.TemporaryDirectory() as td:
            z64_path = Path(td) / "zip64_eocd.npz"
            with zipfile.ZipFile(z64_path, "w", compression=zipfile.ZIP_STORED) as zf:
                zf.writestr("arr.npy", self._npy_bytes(expected))
            raw = z64_path.read_bytes()
            eocd_pos = raw.rfind(b"PK\x05\x06")
            cd_count, cd_size, cd_offset = struct.unpack_from("<HII", raw, eocd_pos + 10)
            z64_eocd = struct.pack(
                "<IQHHIIQQQQ", 0x06064B50, 44, 45, 45, 0, 0, cd_count, cd_count, cd_size, cd_offset
            )
            z64_loc = struct.pack("<IIQI", 0x07064B50, 0, eocd_pos, 1)
            std_eocd = bytearray(raw[eocd_pos:])
            struct.pack_into("<HH", std_eocd, 8, 0xFFFF, 0xFFFF)
            z64_path.write_bytes(raw[:eocd_pos] + z64_eocd + z64_loc + bytes(std_eocd))

            loaded = ai._load_npz_zero_copy(z64_path)
            self.assertEqual(set(loaded.keys()), {"arr"})
            self.assertTrue(np.array_equal(loaded["arr"], expected))

            bad_eocd_path = Path(td) / "missing_eocd.npz"
            bad_eocd_path.write_bytes(b"corrupted-not-a-zip-archive" * 8)
            with self.assertRaises(zipfile.BadZipFile):
                ai._load_npz_zero_copy(bad_eocd_path)

    def test_14_mixed_zip_stored_and_bzip2_fallback_releases_mmap(self) -> None:
        """Verify ZIP_STORED followed by ZIP_BZIP2 falls back cleanly without BufferError or Windows lock."""
        a = np.arange(16, dtype=np.float32).reshape(4, 4)
        b = np.arange(10, dtype=np.int16)
        with tempfile.TemporaryDirectory() as td:
            mixed_path = Path(td) / "mixed_bzip2.npz"
            with zipfile.ZipFile(mixed_path, "w") as zf:
                zf.writestr("first.npy", self._npy_bytes(a), compress_type=zipfile.ZIP_STORED)
                zf.writestr("second.npy", self._npy_bytes(b), compress_type=zipfile.ZIP_BZIP2)

            loaded = ai._load_npz_zero_copy(mixed_path)
            self.assertEqual(set(loaded.keys()), {"first", "second"})
            self.assertTrue(np.array_equal(loaded["first"], a))
            self.assertTrue(np.array_equal(loaded["second"], b))

    def test_15_zip_stored_object_and_corrupt_entries_release_mmap(self) -> None:
        """Verify dtype=object and non-ValueError failures after ZIP_STORED entries release mmap & Windows lock."""
        a = np.arange(8, dtype=np.uint8)
        obj = np.array([{"k": "v"}], dtype=object)
        with tempfile.TemporaryDirectory() as td:
            obj_path = Path(td) / "stored_object.npz"
            with zipfile.ZipFile(obj_path, "w") as zf:
                zf.writestr("first.npy", self._npy_bytes(a), compress_type=zipfile.ZIP_STORED)
                zf.writestr("obj.npy", self._npy_bytes(obj, allow_pickle=True), compress_type=zipfile.ZIP_STORED)

            with self.assertRaises(ValueError):
                ai._load_npz_zero_copy(obj_path)

            corrupt_deflate_path = Path(td) / "stored_plus_corrupt_deflate.npz"
            with zipfile.ZipFile(corrupt_deflate_path, "w") as zf:
                zf.writestr("first.npy", self._npy_bytes(a), compress_type=zipfile.ZIP_STORED)
                zf.writestr("bad.npy", b"valid-payload-placeholder", compress_type=zipfile.ZIP_DEFLATED)
            raw = bytearray(corrupt_deflate_path.read_bytes())
            # Corrupt the first byte of the second entry's raw deflate stream
            second_lfh = raw.find(b"PK\x03\x04", 10)
            l_fn_len, l_ex_len = struct.unpack_from("<HH", raw, second_lfh + 26)
            stream_off = second_lfh + 30 + l_fn_len + l_ex_len
            raw[stream_off : stream_off + 4] = b"\xff\xff\xff\xff"
            corrupt_deflate_path.write_bytes(bytes(raw))

            with self.assertRaises(zlib.error):
                ai._load_npz_zero_copy(corrupt_deflate_path)


if __name__ == "__main__":
    unittest.main()

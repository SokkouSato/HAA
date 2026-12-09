"""Developer-only upstream MAH & mah_res sync and compatibilizer tool for HAA.

Pulls updated game assets, pipelines, multi-language locale files, and character/AR
templates from upstream Quartewe/MAH and quartawa/mah_res (from local directories or
GitHub zipballs) and compatibilizes them for HAA's C#/Agent architecture.
"""

from __future__ import annotations

import argparse
import copy
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from types import ModuleType
from typing import Any
import urllib.request
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
TOOLS_DIR = Path(__file__).resolve().parent
DEFAULT_ASSETS_DIR = REPO_ROOT / "assets"

UPSTREAM_MAH_ZIP_URL = "https://github.com/Quartewe/MAH/archive/HEAD.zip"
UPSTREAM_RES_ZIP_URL = "https://github.com/quartawa/mah_res/archive/HEAD.zip"

REQUIRED_AGENT_CONFIG: dict[str, Any] = {
    "child_exec": "python",
    "child_args": ["agent/main.py"],
    "identifier": "HAA",
}

DEFAULT_SELECT_SUPPORT_FAST_OPTION: dict[str, Any] = {
    "type": "switch",
    "label": "$select_support_fast",
    "description": "$select_support_fast_description",
    "default_case": "No",
    "cases": [
        {
            "name": "Yes",
            "pipeline_override": {
                "Global.AutoCombat.SelectSupportInfo": {
                    "action": {
                        "param": {
                            "custom_action_param": {
                                "select_support_fast": True,
                            }
                        }
                    }
                }
            },
        },
        {
            "name": "No",
            "pipeline_override": {
                "Global.AutoCombat.SelectSupportInfo": {
                    "action": {
                        "param": {
                            "custom_action_param": {
                                "select_support_fast": False,
                            }
                        }
                    }
                }
            },
        },
    ],
}

CUSTOM_DAILY_PIPELINE_OVERRIDE: dict[str, Any] = {
    "Combat.Entry": {
        "next": "DailyRes.Entry",
    },
    "Global.AutoCombat.BacktoEntry": {
        "next": "DailyRes.Entry",
    },
    "DailyRes.Go1": {
        "next": "DailyRes.Custom.Entry",
    },
}

LOCALE_SELECT_SUPPORT_FAST: dict[str, dict[str, str]] = {
    "zh_cn": {
        "select_support_fast": "快速筛选",
        "select_support_fast_description": "此设置仅会覆盖 JSON 的筛选等级，只看第一页 FREE 属性。",
    },
    "zh_tw": {
        "select_support_fast": "快速選取最高ATK",
        "select_support_fast_description": (
            "開啟後快速掃描前幾頁助戰，在滿足已填篩選條件（留空跳過）的前提下直接選取 ATK 最高的角色。"
        ),
    },
    "ja_jp": {
        "select_support_fast": "最高ATK高速選択",
        "select_support_fast_description": (
            "上位ページを素早く走査し、指定条件を満たす中で最もATKが高いサポートを選択します（空欄条件はスキップ）。"
        ),
    },
    "en_us": {
        "select_support_fast": "Fast Highest ATK",
        "select_support_fast_description": (
            "Quickly scan top support pages and pick the highest ATK character matching any specified filters "
            "(empty criteria skipped)."
        ),
    },
}

LOCALE_FILE_MAP: tuple[tuple[str, Path], ...] = (
    ("zh_cn", Path("resource/base/interface_zh.json")),
    ("en_us", Path("resource/resource_en/interface_en.json")),
    ("ja_jp", Path("resource/resource_jp/interface_jp.json")),
    ("zh_tw", Path("resource/resource_tw/interface_tw.json")),
)

LANG_ALIASES: dict[str, str] = {
    "zh_cn": "zh_cn",
    "zh-cn": "zh_cn",
    "zh": "zh_cn",
    "cn": "zh_cn",
    "base": "zh_cn",
    "interface_zh": "zh_cn",
    "zh_tw": "zh_tw",
    "zh-tw": "zh_tw",
    "tw": "zh_tw",
    "resource_tw": "zh_tw",
    "interface_tw": "zh_tw",
    "ja_jp": "ja_jp",
    "ja-jp": "ja_jp",
    "ja": "ja_jp",
    "jp": "ja_jp",
    "resource_jp": "ja_jp",
    "interface_jp": "ja_jp",
    "en_us": "en_us",
    "en-us": "en_us",
    "en": "en_us",
    "us": "en_us",
    "resource_en": "en_us",
    "interface_en": "en_us",
}

STRIP_ON_ERROR_NODES: tuple[str, ...] = (
    "Global.AutoCombat.Entry",
    "Global.AutoCombat.SelectSupport",
    "Global.AutoCombat.TeamSelect",
    "Global.AutoCombat.Formation",
    "Global.AutoCombat.PreDrink",
)

FIRST_CLEAR_NODES: tuple[str, ...] = (
    "Global.AutoCombat.FirstClear",
    "Global.AutoCombat.FirstClearExit",
    "Global.AutoCombat.FirstClearBonus",
)

TIGHTENED_BACK_SUPPORT_ROI: list[int] = [680, 476, 355, 125]
TIGHTENED_BACK_SUPPORT_COUNT: int = 500

INDEX_FILES: tuple[str, ...] = (
    "ar.json",
    "characters.json",
    "characters_lowstar.json",
    "ui.json",
)

BUILTIN_PRESET_STEMS: tuple[str, ...] = ("default", "flower")

PIPELINE_BUNDLES: tuple[str, ...] = (
    "base",
    "resource_en",
    "resource_jp",
    "resource_tw",
)


def _strip_jsonc(text: str) -> str:
    """Strip // and /* */ comments outside JSON string literals."""
    out: list[str] = []
    i = 0
    n = len(text)
    in_string = False
    escaped = False
    while i < n:
        ch = text[i]
        if in_string:
            out.append(ch)
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                in_string = False
            i += 1
            continue
        if ch == '"':
            in_string = True
            out.append(ch)
            i += 1
        elif ch == "/" and i + 1 < n and text[i + 1] == "/":
            i += 2
            while i < n and text[i] not in "\r\n":
                i += 1
        elif ch == "/" and i + 1 < n and text[i + 1] == "*":
            i += 2
            while i + 1 < n and not (text[i] == "*" and text[i + 1] == "/"):
                i += 1
            i += 2
        else:
            out.append(ch)
            i += 1
    return "".join(out)


def load_json_doc(path: Path) -> dict[str, Any]:
    """Load a UTF-8 JSON/JSONC file into a dictionary."""
    raw = path.read_text(encoding="utf-8-sig")
    data = json.loads(_strip_jsonc(raw))
    if not isinstance(data, dict):
        raise ValueError(f"Expected JSON object in {path}, got {type(data).__name__}")
    return data


def dump_json_doc(path: Path, data: dict[str, Any]) -> None:
    """Write a dictionary to a UTF-8 JSON file with 4-space indentation."""
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")


def _normalize_lang(lang: str) -> str:
    key = lang.strip().lower()
    if key in LANG_ALIASES:
        return LANG_ALIASES[key]
    raise ValueError(f"Unsupported locale language: {lang!r}")


def _rewrite_weekly_json_paths(node: Any) -> None:
    if isinstance(node, dict):
        for k, v in node.items():
            if k == "json_path" and isinstance(v, str) and v.startswith("MAH.weekly_missions"):
                node[k] = "HAA.weekly_missions" + v[len("MAH.weekly_missions") :]
            else:
                _rewrite_weekly_json_paths(v)
    elif isinstance(node, list):
        for item in node:
            _rewrite_weekly_json_paths(item)


def compatibilize_interface_doc(doc: dict[str, Any], version_override: str | None = None) -> dict[str, Any]:
    """Compatibilize an upstream MAH interface.json dictionary for HAA."""
    out = copy.deepcopy(doc)
    out["name"] = "HAA"
    out["agent"] = copy.deepcopy(REQUIRED_AGENT_CONFIG)
    if version_override:
        out["version"] = version_override

    tasks = out.get("task")
    if isinstance(tasks, list):
        for task in tasks:
            if not isinstance(task, dict):
                continue
            if task.get("entry") not in ("Combat.Entry", "Dungeon.Entry"):
                continue
            opts = task.get("option")
            if not isinstance(opts, list):
                opts = []
            if "select_support_fast" not in opts:
                if "json_load" in opts:
                    opts.insert(opts.index("json_load"), "select_support_fast")
                else:
                    opts.append("select_support_fast")
            task["option"] = opts

    options = out.get("option")
    if not isinstance(options, dict):
        options = {}
        out["option"] = options

    if "select_support_fast" not in options:
        options["select_support_fast"] = copy.deepcopy(DEFAULT_SELECT_SUPPORT_FAST_OPTION)

    choose_stage_ap = options.get("choose_stage_AP")
    if isinstance(choose_stage_ap, dict) and isinstance(choose_stage_ap.get("cases"), list):
        for case in choose_stage_ap["cases"]:
            if not isinstance(case, dict):
                continue
            case_opts = case.get("option") if isinstance(case.get("option"), list) else []
            if (
                case.get("name") == "自定义每日任务"
                or case.get("label") == "$custom_stage_AP"
                or "custom_stage_AP" in case_opts
            ):
                if "custom_stage_AP" not in case_opts:
                    case["option"] = [*case_opts, "custom_stage_AP"]
                po = case.get("pipeline_override")
                if not isinstance(po, dict):
                    po = {}
                    case["pipeline_override"] = po
                for target_node, patch in CUSTOM_DAILY_PIPELINE_OVERRIDE.items():
                    po[target_node] = copy.deepcopy(patch)

    _rewrite_weekly_json_paths(out)

    for opt_name, opt_def in options.items():
        if not isinstance(opt_def, dict):
            continue
        inputs = opt_def.get("inputs")
        if not isinstance(inputs, list):
            continue
        is_select_json = "select_json" in str(opt_name)
        for inp in inputs:
            if not isinstance(inp, dict) or "default" not in inp:
                continue
            default_val = inp.get("default")
            if is_select_json or (
                isinstance(default_val, str) and default_val.strip().lower() in {"default.json", "flower.json"}
            ):
                inp["default"] = ""

    return out


def compatibilize_locale_doc(doc: dict[str, Any], lang: str) -> dict[str, Any]:
    """Compatibilize an upstream MAH locale JSON dictionary for HAA."""
    norm_lang = _normalize_lang(lang)
    out = copy.deepcopy(doc)

    show_path = out.get("current_progress_show_path")
    if isinstance(show_path, str):
        normalized_path = show_path.replace("\\", "/")
        if normalized_path == "./config/config.json" or normalized_path.endswith("config/config.json"):
            out["current_progress_show_path"] = "./data/state.json"

    for key, value in LOCALE_SELECT_SUPPORT_FAST[norm_lang].items():
        out[key] = value

    return out


def _insert_before(items: list[str], value: str, before: str | None = None) -> None:
    if value in items:
        return
    if before and before in items:
        items.insert(items.index(before), value)
    else:
        items.append(value)


def compatibilize_global_combat_pipeline(
    pipeline: dict[str, Any],
    target_pipeline: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Compatibilize Global.AutoCombat pipeline nodes for HAA's error & FirstClear semantics."""
    out = copy.deepcopy(pipeline)

    for node_name in STRIP_ON_ERROR_NODES:
        node = out.get(node_name)
        if isinstance(node, dict):
            node.pop("on_error", None)

    if isinstance(target_pipeline, dict):
        for fc_node in FIRST_CLEAR_NODES:
            if fc_node in target_pipeline and isinstance(target_pipeline[fc_node], dict):
                out[fc_node] = copy.deepcopy(target_pipeline[fc_node])

        if "Global.AutoCombat.FirstClear" in out and isinstance(out.get("Global.AutoCombat.Count"), dict):
            count_next = out["Global.AutoCombat.Count"].get("next")
            if isinstance(count_next, list) and "Global.AutoCombat.FirstClear" not in count_next:
                count_next.append("Global.AutoCombat.FirstClear")

        if isinstance(out.get("Global.AutoCombat.Back0"), dict):
            back0_next = out["Global.AutoCombat.Back0"].get("next")
            if isinstance(back0_next, list):
                if "Global.AutoCombat.FirstClearExit" in out:
                    _insert_before(
                        back0_next,
                        "[JumpBack]Global.AutoCombat.FirstClearExit",
                        before="Global.AutoCombat.BackSupport",
                    )
                if "Global.AutoCombat.FirstClearBonus" in out:
                    _insert_before(
                        back0_next,
                        "[JumpBack]Global.AutoCombat.FirstClearBonus",
                        before="Global.AutoCombat.BackSupport",
                    )

        target_back_support = target_pipeline.get("Global.AutoCombat.BackSupport")
        if isinstance(target_back_support, dict):
            reco_param = (target_back_support.get("recognition") or {}).get("param") or {}
            if (
                reco_param.get("roi") == TIGHTENED_BACK_SUPPORT_ROI
                and reco_param.get("count") == TIGHTENED_BACK_SUPPORT_COUNT
            ):
                if isinstance(out.get("Global.AutoCombat.BackSupport"), dict):
                    out["Global.AutoCombat.BackSupport"]["recognition"] = copy.deepcopy(
                        target_back_support["recognition"]
                    )
                else:
                    out["Global.AutoCombat.BackSupport"] = copy.deepcopy(target_back_support)

    return out


def _load_tool_module(module_name: str) -> ModuleType | None:
    path = TOOLS_DIR / f"{module_name}.py"
    if not path.is_file():
        return None
    spec = importlib.util.spec_from_file_location(f"_haa_tool_{module_name}", path)
    if spec is None or spec.loader is None:
        return None
    module = importlib.util.module_from_spec(spec)
    try:
        spec.loader.exec_module(module)
    except ImportError:
        return None
    return module


def _run_build_avatar_index(haa_assets: Path) -> bool:
    index_dir = haa_assets / "index"
    if not ((index_dir / "characters.json").is_file() and (index_dir / "ar.json").is_file()):
        return False
    script_path = TOOLS_DIR / "build_avatar_index.py"
    if not script_path.is_file():
        return False

    if haa_assets.resolve() == DEFAULT_ASSETS_DIR.resolve():
        subprocess.run([sys.executable, str(script_path)], check=True)
        return True

    mod = _load_tool_module("build_avatar_index")
    if mod is None or not hasattr(mod, "build_index"):
        return False
    orig_index_dir = getattr(mod, "INDEX_DIR", None)
    orig_image_dir = getattr(mod, "IMAGE_DIR", None)
    try:
        mod.INDEX_DIR = index_dir
        mod.IMAGE_DIR = haa_assets / "resource" / "base" / "image"
        mod.build_index()
        return True
    finally:
        if orig_index_dir is not None:
            mod.INDEX_DIR = orig_index_dir
        if orig_image_dir is not None:
            mod.IMAGE_DIR = orig_image_dir


def _resolve_res_subdirs(res_root: Path) -> tuple[Path, Path]:
    index_dir = res_root / "index"
    if not index_dir.is_dir() and (res_root / "resource" / "index").is_dir():
        index_dir = res_root / "resource" / "index"

    image_dir = res_root / "image"
    if not image_dir.is_dir() and (res_root / "resource" / "base" / "image").is_dir():
        image_dir = res_root / "resource" / "base" / "image"

    return index_dir, image_dir


def sync_missing_images_and_index(
    res_root: Path,
    haa_assets: Path,
    dry_run: bool = False,
) -> dict[str, Any]:
    """Sync mah_res indexes & missing PNG templates into HAA assets and clean built-in presets."""
    res_index_dir, res_image_dir = _resolve_res_subdirs(res_root)
    dst_index_dir = haa_assets / "index"
    dst_image_dir = haa_assets / "resource" / "base" / "image"

    copied_indexes: list[str] = []
    for fname in INDEX_FILES:
        src_json = res_index_dir / fname
        if not src_json.is_file():
            continue
        copied_indexes.append(fname)
        if not dry_run:
            dst_index_dir.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src_json, dst_index_dir / fname)

    added_images: list[str] = []
    optimized_images: list[str] = []
    optimize_mod = None if dry_run else _load_tool_module("optimize_pngs")
    optimize_fn = getattr(optimize_mod, "_optimize_one_template", None) if optimize_mod else None

    if res_image_dir.is_dir():
        for src_png in sorted(res_image_dir.rglob("*.png")):
            rel = src_png.relative_to(res_image_dir)
            dst_png = dst_image_dir / rel
            if dst_png.exists():
                continue
            rel_posix = rel.as_posix()
            added_images.append(rel_posix)
            if not dry_run:
                dst_png.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src_png, dst_png)
                if callable(optimize_fn):
                    _, _, did_shrink = optimize_fn(dst_png)
                    if did_shrink:
                        optimized_images.append(rel_posix)

    removed_presets: list[str] = []
    auto_combat_dir = haa_assets / "data" / "auto_combat"
    if auto_combat_dir.is_dir():
        for stem in BUILTIN_PRESET_STEMS:
            preset_file = auto_combat_dir / f"{stem}.json"
            if preset_file.is_file():
                removed_presets.append(preset_file.relative_to(haa_assets).as_posix())
                if not dry_run:
                    preset_file.unlink()
            preset_dir = auto_combat_dir / stem
            if preset_dir.is_dir():
                removed_presets.append(preset_dir.relative_to(haa_assets).as_posix())
                if not dry_run:
                    shutil.rmtree(preset_dir)

    rebuilt_avatar_index = False
    if added_images and not dry_run:
        rebuilt_avatar_index = _run_build_avatar_index(haa_assets)

    return {
        "copied_indexes": copied_indexes,
        "added_images": added_images,
        "optimized_images": optimized_images,
        "removed_presets": removed_presets,
        "rebuilt_avatar_index": rebuilt_avatar_index,
        "dry_run": dry_run,
    }


def _resolve_mah_assets_dir(mah_dir: Path) -> Path:
    if (mah_dir / "assets").is_dir():
        return mah_dir / "assets"
    return mah_dir


def sync_mah_assets(
    mah_dir: Path,
    haa_assets: Path,
    version_override: str | None = None,
    dry_run: bool = False,
) -> dict[str, Any]:
    """Sync and compatibilize interface.json, locales, pipelines, and base images from MAH."""
    mah_assets = _resolve_mah_assets_dir(mah_dir)
    updated_files: list[str] = []

    src_interface = mah_assets / "interface.json"
    if src_interface.is_file():
        compat_interface = compatibilize_interface_doc(load_json_doc(src_interface), version_override=version_override)
        updated_files.append("interface.json")
        if not dry_run:
            dump_json_doc(haa_assets / "interface.json", compat_interface)

    for lang, rel_path in LOCALE_FILE_MAP:
        src_locale = mah_assets / rel_path
        if not src_locale.is_file():
            continue
        compat_locale = compatibilize_locale_doc(load_json_doc(src_locale), lang)
        updated_files.append(rel_path.as_posix())
        if not dry_run:
            dump_json_doc(haa_assets / rel_path, compat_locale)

    for bundle in PIPELINE_BUNDLES:
        src_pipe_dir = mah_assets / "resource" / bundle / "pipeline"
        if not src_pipe_dir.is_dir():
            continue
        dst_pipe_dir = haa_assets / "resource" / bundle / "pipeline"
        for src_json in sorted(src_pipe_dir.rglob("*.json")):
            rel = src_json.relative_to(src_pipe_dir)
            dst_json = dst_pipe_dir / rel
            rel_from_assets = (Path("resource") / bundle / "pipeline" / rel).as_posix()
            if bundle == "base" and rel.as_posix() == "combat/global_combat.json":
                target_doc = load_json_doc(dst_json) if dst_json.is_file() else None
                compat_pipe = compatibilize_global_combat_pipeline(
                    load_json_doc(src_json),
                    target_pipeline=target_doc,
                )
                updated_files.append(rel_from_assets)
                if not dry_run:
                    dump_json_doc(dst_json, compat_pipe)
            else:
                updated_files.append(rel_from_assets)
                if not dry_run:
                    dst_json.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src_json, dst_json)

    src_mah_img_dir = mah_assets / "resource" / "base" / "image"
    dst_mah_img_dir = haa_assets / "resource" / "base" / "image"
    added_mah_images: list[str] = []
    if src_mah_img_dir.is_dir():
        for src_png in sorted(src_mah_img_dir.rglob("*.png")):
            rel = src_png.relative_to(src_mah_img_dir)
            dst_png = dst_mah_img_dir / rel
            if not dst_png.exists():
                added_mah_images.append(rel.as_posix())
                if not dry_run:
                    dst_png.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(src_png, dst_png)

    return {
        "updated_files": updated_files,
        "added_mah_images": added_mah_images,
        "dry_run": dry_run,
    }


def _safe_extract_zip(zip_path: Path, dest_dir: Path) -> Path:
    dest_resolved = dest_dir.resolve()
    with zipfile.ZipFile(zip_path) as zf:
        for member in zf.infolist():
            member_path = (dest_dir / member.filename).resolve()
            if not (member_path == dest_resolved or dest_resolved in member_path.parents):
                raise ValueError(f"Unsafe zip entry path: {member.filename!r}")
        zf.extractall(dest_dir)

    subdirs = [p for p in dest_dir.iterdir() if p.is_dir()]
    if len(subdirs) == 1:
        return subdirs[0]
    return dest_dir


def _download_github_zipball(url: str, dest_dir: Path, name: str) -> Path:
    archive_path = dest_dir / f"{name}.zip"
    extract_dir = dest_dir / name
    extract_dir.mkdir(parents=True, exist_ok=True)
    req = urllib.request.Request(url, headers={"User-Agent": "HAA-sync-upstream/1.0"})
    with urllib.request.urlopen(req, timeout=60) as resp, archive_path.open("wb") as out:
        shutil.copyfileobj(resp, out)
    return _safe_extract_zip(archive_path, extract_dir)


def _find_MAH_weekly_paths(node: Any, prefix: str = "") -> list[str]:
    hits: list[str] = []
    if isinstance(node, dict):
        for k, v in node.items():
            path = f"{prefix}.{k}" if prefix else k
            if k == "json_path" and isinstance(v, str) and v.startswith("MAH.weekly_missions"):
                hits.append(f"{path}={v!r}")
            else:
                hits.extend(_find_MAH_weekly_paths(v, path))
    elif isinstance(node, list):
        for idx, item in enumerate(node):
            hits.extend(_find_MAH_weekly_paths(item, f"{prefix}[{idx}]"))
    return hits


def check_current_assets(haa_assets: Path) -> list[str]:
    """Validate that haa_assets satisfies all HAA compatibility invariants. Returns error list."""
    errors: list[str] = []

    interface_path = haa_assets / "interface.json"
    if not interface_path.is_file():
        errors.append(f"Missing interface.json: {interface_path}")
    else:
        iface = load_json_doc(interface_path)
        if iface.get("name") != "HAA":
            errors.append(f"interface.json name={iface.get('name')!r}, expected 'HAA'")
        if iface.get("agent") != REQUIRED_AGENT_CONFIG:
            errors.append(f"interface.json agent={iface.get('agent')!r}, expected {REQUIRED_AGENT_CONFIG!r}")

        tasks = iface.get("task") or []
        for entry_name in ("Combat.Entry", "Dungeon.Entry"):
            matched = [t for t in tasks if isinstance(t, dict) and t.get("entry") == entry_name]
            if not matched:
                errors.append(f"interface.json missing task with entry={entry_name!r}")
            for task in matched:
                if "select_support_fast" not in (task.get("option") or []):
                    errors.append(f"interface.json task {entry_name!r} missing 'select_support_fast' option")

        options = iface.get("option") or {}
        if "select_support_fast" not in options:
            errors.append("interface.json missing option definition 'select_support_fast'")

        custom_cases = [
            c
            for c in ((options.get("choose_stage_AP") or {}).get("cases") or [])
            if isinstance(c, dict)
            and (
                c.get("name") == "自定义每日任务"
                or c.get("label") == "$custom_stage_AP"
                or "custom_stage_AP" in (c.get("option") or [])
            )
        ]
        if not custom_cases:
            errors.append("interface.json missing choose_stage_AP case '自定义每日任务'")
        else:
            for case in custom_cases:
                po = case.get("pipeline_override") or {}
                for node_key, expected_patch in CUSTOM_DAILY_PIPELINE_OVERRIDE.items():
                    if po.get(node_key) != expected_patch:
                        errors.append(
                            f"interface.json custom_stage_AP pipeline_override[{node_key!r}]={po.get(node_key)!r}, "
                            f"expected {expected_patch!r}"
                        )

        mah_paths = _find_MAH_weekly_paths(iface)
        if mah_paths:
            errors.append(f"interface.json contains unmigrated MAH.weekly_missions json_path: {', '.join(mah_paths)}")

        for opt_name, opt_def in options.items():
            if not isinstance(opt_def, dict):
                continue
            for inp in opt_def.get("inputs") or []:
                if not isinstance(inp, dict):
                    continue
                default_val = inp.get("default")
                if "select_json" in str(opt_name) and default_val not in ("", None):
                    errors.append(
                        f"interface.json option {opt_name!r} input {inp.get('name')!r} has non-empty default {default_val!r}"
                    )

    for lang, rel_path in LOCALE_FILE_MAP:
        loc_path = haa_assets / rel_path
        if not loc_path.is_file():
            errors.append(f"Missing locale file: {loc_path}")
            continue
        loc_doc = load_json_doc(loc_path)
        if loc_doc.get("current_progress_show_path") != "./data/state.json":
            errors.append(
                f"{rel_path.as_posix()} current_progress_show_path="
                f"{loc_doc.get('current_progress_show_path')!r}, expected './data/state.json'"
            )
        for key, expected_val in LOCALE_SELECT_SUPPORT_FAST[lang].items():
            if loc_doc.get(key) != expected_val:
                errors.append(
                    f"{rel_path.as_posix()} {key}={loc_doc.get(key)!r}, expected {expected_val!r}"
                )

    gc_path = haa_assets / "resource" / "base" / "pipeline" / "combat" / "global_combat.json"
    if not gc_path.is_file():
        errors.append(f"Missing global_combat.json: {gc_path}")
    else:
        gc_doc = load_json_doc(gc_path)
        for node_name in STRIP_ON_ERROR_NODES:
            node = gc_doc.get(node_name)
            if isinstance(node, dict) and "on_error" in node:
                errors.append(f"global_combat.json {node_name} still has error-masking 'on_error'")
        for fc_node in FIRST_CLEAR_NODES:
            if fc_node not in gc_doc:
                errors.append(f"global_combat.json missing {fc_node}")
        back_support = gc_doc.get("Global.AutoCombat.BackSupport")
        bs_param = ((back_support or {}).get("recognition") or {}).get("param") or {}
        if bs_param.get("roi") != TIGHTENED_BACK_SUPPORT_ROI or bs_param.get("count") != TIGHTENED_BACK_SUPPORT_COUNT:
            errors.append(
                "global_combat.json Global.AutoCombat.BackSupport expected "
                f"roi={TIGHTENED_BACK_SUPPORT_ROI}, count={TIGHTENED_BACK_SUPPORT_COUNT}; "
                f"got roi={bs_param.get('roi')!r}, count={bs_param.get('count')!r}"
            )

    auto_combat_dir = haa_assets / "data" / "auto_combat"
    if auto_combat_dir.is_dir():
        for stem in BUILTIN_PRESET_STEMS:
            if (auto_combat_dir / f"{stem}.json").exists() or (auto_combat_dir / stem).exists():
                errors.append(f"Found forbidden built-in auto_combat preset: {stem}")

    for fname in INDEX_FILES:
        if not (haa_assets / "index" / fname).is_file():
            errors.append(f"Missing index file: assets/index/{fname}")

    return errors


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Sync and compatibilize upstream MAH & mah_res assets for HAA.",
    )
    parser.add_argument(
        "--assets-dir",
        type=Path,
        default=DEFAULT_ASSETS_DIR,
        help="Target HAA assets directory (default: repo assets/).",
    )
    parser.add_argument(
        "--fetch",
        action="store_true",
        help="Download latest Quartewe/MAH and quartawa/mah_res zipballs into a temp folder and clean up.",
    )
    parser.add_argument(
        "--mah-dir",
        type=Path,
        default=None,
        help="Local upstream Quartewe/MAH repository checkout directory.",
    )
    parser.add_argument(
        "--res-dir",
        type=Path,
        default=None,
        help="Local upstream quartawa/mah_res repository checkout directory.",
    )
    parser.add_argument(
        "--check-current",
        action="store_true",
        help="Verify current assets/ satisfies all HAA compatibility invariants (dry-run).",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Report planned sync changes without writing files.",
    )
    parser.add_argument(
        "--bump-version",
        type=str,
        default=None,
        metavar="vX.Y.Z",
        help="Set interface.json version to vX.Y.Z during sync or standalone.",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)
    haa_assets: Path = args.assets_dir

    if args.check_current:
        errors = check_current_assets(haa_assets)
        if errors:
            for err in errors:
                print(f"[ERR] {err}", file=sys.stderr)
            return 1
        print(f"[OK] {haa_assets} satisfies all HAA compatibility contracts.")
        return 0

    if args.fetch and (args.mah_dir is not None or args.res_dir is not None):
        parser.error("--fetch cannot be combined with --mah-dir or --res-dir")

    if not args.fetch and args.mah_dir is None and args.res_dir is None:
        if args.bump_version:
            iface_path = haa_assets / "interface.json"
            updated = compatibilize_interface_doc(load_json_doc(iface_path), version_override=args.bump_version)
            if not args.dry_run:
                dump_json_doc(iface_path, updated)
            print(
                f"[OK] {'Would bump' if args.dry_run else 'Bumped'} interface.json version to {args.bump_version}."
            )
            return 0
        parser.error("Specify --check-current, --fetch, --mah-dir/--res-dir, or --bump-version.")

    if args.fetch:
        with tempfile.TemporaryDirectory(prefix="haa_sync_") as tmp:
            tmp_root = Path(tmp)
            print(f"[INFO] Downloading {UPSTREAM_MAH_ZIP_URL} ...")
            mah_dir = _download_github_zipball(UPSTREAM_MAH_ZIP_URL, tmp_root, "MAH")
            print(f"[INFO] Downloading {UPSTREAM_RES_ZIP_URL} ...")
            res_dir = _download_github_zipball(UPSTREAM_RES_ZIP_URL, tmp_root, "mah_res")
            mah_summary = sync_mah_assets(
                mah_dir,
                haa_assets,
                version_override=args.bump_version,
                dry_run=args.dry_run,
            )
            res_summary = sync_missing_images_and_index(res_dir, haa_assets, dry_run=args.dry_run)
    else:
        mah_summary = (
            sync_mah_assets(
                args.mah_dir,
                haa_assets,
                version_override=args.bump_version,
                dry_run=args.dry_run,
            )
            if args.mah_dir is not None
            else {"updated_files": [], "added_mah_images": [], "dry_run": args.dry_run}
        )
        res_summary = (
            sync_missing_images_and_index(args.res_dir, haa_assets, dry_run=args.dry_run)
            if args.res_dir is not None
            else {
                "copied_indexes": [],
                "added_images": [],
                "optimized_images": [],
                "removed_presets": [],
                "rebuilt_avatar_index": False,
                "dry_run": args.dry_run,
            }
        )
        if args.mah_dir is None and args.bump_version:
            iface_path = haa_assets / "interface.json"
            updated = compatibilize_interface_doc(load_json_doc(iface_path), version_override=args.bump_version)
            if not args.dry_run:
                dump_json_doc(iface_path, updated)

    mode = "DRY-RUN" if args.dry_run else "SYNCED"
    print(
        f"[{mode}] MAH files={len(mah_summary['updated_files'])}, "
        f"mah_res indexes={len(res_summary['copied_indexes'])}, "
        f"added_images={len(res_summary['added_images'])}, "
        f"optimized_images={len(res_summary['optimized_images'])}, "
        f"removed_presets={len(res_summary['removed_presets'])}, "
        f"rebuilt_avatar_index={res_summary['rebuilt_avatar_index']}"
    )
    if not args.dry_run:
        errors = check_current_assets(haa_assets)
        if errors:
            for err in errors:
                print(f"[ERR] {err}", file=sys.stderr)
            return 1
        print("[OK] Post-sync compatibility checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

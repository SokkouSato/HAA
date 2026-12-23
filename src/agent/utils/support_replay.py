"""Sanitized JSONL blackbox decision recorder for offline support rule replay.

Features:
- Zero overhead and zero disk I/O unless `HAA_REPLAY_DUMP` is set to a file path.
- Strips all user/player PII (player IGN, rank, OCR boxes, raw image ROIs) and
  persists only structured card attributes, normalized rule config, and choice.
- Thread-safe JSONL append with all internal exceptions silently swallowed so
  live automation control flow is never interrupted.
"""

from __future__ import annotations

import json
import math
import os
import threading
import time
from typing import Any

REPLAY_ENV_VAR = "HAA_REPLAY_DUMP"

SANITIZED_CARD_FIELDS: tuple[str, ...] = (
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
)

_LOCK = threading.Lock()


def is_replay_enabled() -> bool:
    """Return True when `HAA_REPLAY_DUMP` is configured to a non-empty path."""
    return bool((os.environ.get(REPLAY_ENV_VAR) or "").strip())


def _to_stat_number(value: Any) -> int | float:
    if value is None or value == "" or isinstance(value, bool):
        return 0
    try:
        num = float(value)
    except (TypeError, ValueError):
        return 0
    if not math.isfinite(num):
        return 0
    iv = int(num)
    return iv if num == iv else num


def _to_index_int(value: Any, default: int = 0) -> int:
    if value is None or value == "" or isinstance(value, bool):
        return default
    try:
        num = float(value)
        if not math.isfinite(num):
            return default
        return max(0, int(num))
    except (TypeError, ValueError):
        return default


def _extract_character_id(card: dict[str, Any]) -> str | int:
    cname = str(card.get("character_name") or "").strip().lower()
    raw_cid = card.get("character_id")
    if cname:
        if isinstance(raw_cid, str):
            stripped = raw_cid.strip().lower()
            if stripped and not stripped.isdigit():
                return stripped
        vid = _to_index_int(raw_cid, 0)
        return f"{cname}_{vid:02d}" if vid > 0 else cname

    if isinstance(raw_cid, str):
        return raw_cid.strip()
    if isinstance(raw_cid, (int, float)) and not isinstance(raw_cid, bool):
        iv = int(raw_cid)
        return iv if iv > 0 else ""
    return ""


def _extract_ar_id(card: dict[str, Any]) -> str:
    raw_ar_id = str(card.get("ar_id") or "").strip()
    if raw_ar_id:
        return raw_ar_id
    ar_name = str(card.get("ar_name") or "").strip()
    if ar_name:
        return ar_name
    ar_info = card.get("AR")
    if isinstance(ar_info, dict):
        if ar_info.get("matched", True) and ar_info.get("name"):
            return str(ar_info["name"]).strip()
        for item in ar_info.get("matched_names") or ():
            text = str(item or "").strip()
            if text:
                return text
    return ""


def _sanitize_card(
    card: dict[str, Any],
    *,
    page_index: int,
    slot_index: int,
) -> dict[str, Any]:
    return {
        "character_id": _extract_character_id(card),
        "ar_id": _extract_ar_id(card),
        "element": str(card.get("element") or "").strip().lower(),
        "Level": _to_stat_number(card.get("Level") or card.get("SLevel")),
        "HP": _to_stat_number(card.get("HP") or card.get("SHP")),
        "ATK": _to_stat_number(card.get("ATK") or card.get("SATK")),
        "S.A.Lv": _to_stat_number(card.get("S.A.Lv")),
        "Skill": _to_stat_number(card.get("Skill") or card.get("SSkill")),
        "AR_Lv": _to_stat_number(card.get("AR_Lv")),
        "is_friend": bool(card.get("is_friend", False)),
        "page_index": int(page_index),
        "slot_index": int(slot_index),
    }


def _sanitize_json_value(value: Any) -> Any:
    if value is None or isinstance(value, (bool, int, str)):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else 0.0
    if isinstance(value, dict):
        return {str(k): _sanitize_json_value(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [_sanitize_json_value(v) for v in value]
    if isinstance(value, set):
        return sorted(_sanitize_json_value(v) for v in value)
    return str(value)


def _sanitize_candidates_and_selected(
    candidates: Any,
    selected: Any,
) -> tuple[list[dict[str, Any]], dict[str, Any] | None]:
    sanitized_list: list[dict[str, Any]] = []
    id_map: dict[int, dict[str, Any]] = {}

    cur_page_key: tuple[str, int] | None = None
    cumulative_page = 0
    page_slot_counts: dict[int, int] = {}

    for raw in candidates or ():
        if not isinstance(raw, dict):
            continue

        if raw.get("page_index") is not None:
            page_index = _to_index_int(raw.get("page_index"), 0)
        else:
            tab_name = str(raw.get("tab") or "")
            if "_scan_page" in raw and raw.get("_scan_page") is not None:
                scan_page = _to_index_int(raw.get("_scan_page"), 0)
            elif isinstance(raw.get("pos"), int) and not isinstance(raw.get("pos"), bool):
                scan_page = max(0, int(raw["pos"]) // 3)
            else:
                scan_page = 0
            key = (tab_name, scan_page)
            if cur_page_key is None:
                cumulative_page = scan_page
                cur_page_key = key
            elif key != cur_page_key:
                if tab_name == cur_page_key[0] and scan_page > cumulative_page:
                    cumulative_page = scan_page
                else:
                    cumulative_page += 1
                cur_page_key = key
            page_index = cumulative_page

        if raw.get("slot_index") is not None:
            slot_index = _to_index_int(raw.get("slot_index"), 0)
        else:
            slot_index = page_slot_counts.get(page_index, 0)
            page_slot_counts[page_index] = slot_index + 1

        clean = _sanitize_card(raw, page_index=page_index, slot_index=slot_index)
        sanitized_list.append(clean)
        id_map[id(raw)] = clean

    if selected is None or not isinstance(selected, dict):
        return sanitized_list, None

    matched = id_map.get(id(selected))
    if matched is not None:
        return sanitized_list, dict(matched)

    sel_page = _to_index_int(
        selected.get("page_index") if selected.get("page_index") is not None else selected.get("_scan_page"),
        0,
    )
    if selected.get("slot_index") is not None:
        sel_slot = _to_index_int(selected.get("slot_index"), 0)
    elif isinstance(selected.get("pos"), int) and not isinstance(selected.get("pos"), bool):
        sel_slot = max(0, int(selected["pos"]) % 3)
    else:
        sel_slot = 0

    return sanitized_list, _sanitize_card(selected, page_index=sel_page, slot_index=sel_slot)


def _append_jsonl_line(dump_path: str, payload: dict[str, Any]) -> None:
    parent = os.path.dirname(dump_path)
    if parent and not os.path.exists(parent):
        os.makedirs(parent, exist_ok=True)
    line = json.dumps(payload, ensure_ascii=False, separators=(",", ":"))
    with open(dump_path, "a", encoding="utf-8") as fh:
        fh.write(line + "\n")


def record_support_decision(
    *,
    rule: dict[str, Any] | None,
    candidates: list[dict[str, Any]] | tuple[dict[str, Any], ...] | None,
    selected: dict[str, Any] | None,
    pages_scanned: int,
    backend_summary: dict[str, Any] | None = None,
) -> dict[str, Any] | None:
    """Append a sanitized JSONL support-selection snapshot when `HAA_REPLAY_DUMP` is set.

    Returns the recorded payload dict when written, or None if disabled or on error.
    All internal exceptions are silently swallowed to protect automation flow.
    """
    dump_path = (os.environ.get(REPLAY_ENV_VAR) or "").strip()
    if not dump_path:
        return None

    try:
        sanitized_candidates, sanitized_selected = _sanitize_candidates_and_selected(
            candidates, selected
        )
        entry: dict[str, Any] = {
            "schema_version": 1,
            "ts": round(time.time(), 6),
            "pages_scanned": _to_index_int(pages_scanned, 0),
            "rule": _sanitize_json_value(rule) if isinstance(rule, dict) else {},
            "candidates": sanitized_candidates,
            "selected": sanitized_selected,
            "backend_summary": (
                _sanitize_json_value(backend_summary)
                if isinstance(backend_summary, dict)
                else {}
            ),
        }
        with _LOCK:
            _append_jsonl_line(dump_path, entry)
        return entry
    except Exception:
        return None

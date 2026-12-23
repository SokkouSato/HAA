"""Agent-friendly offline support decision replayer and rule diff CLI.

Pure Python standard library + `src/agent/utils/support_rules.py` (zero simulator
or MaaFramework dependency).

Usage:
  python tools/replay_support.py dump.jsonl [--rule rule.json] [--json]

Exit codes:
  0: Consistency replay matched 100% (or rule diff completed successfully)
  2: Consistency replay detected >= 1 mismatch against recorded selection
  1: Usage, file, or parse error
"""

from __future__ import annotations

import argparse
import importlib.util
import json
from pathlib import Path
import re
import sys
import time
from typing import Any

ROOT = Path(__file__).resolve().parents[1]
_SUPPORT_RULES_PATH = ROOT / "src" / "agent" / "utils" / "support_rules.py"
_CHAR_VARIANT_RE = re.compile(r"^(.+)_(\d+)$")

_SANITIZED_CARD_FIELDS: tuple[str, ...] = (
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

_SUPPORT_RULES_MOD: Any = None
_AR_DATA_CACHE: dict[str, Any] | None = None


def _get_support_rules() -> Any:
    global _SUPPORT_RULES_MOD
    if _SUPPORT_RULES_MOD is not None:
        return _SUPPORT_RULES_MOD
    if not _SUPPORT_RULES_PATH.is_file():
        raise FileNotFoundError(f"support_rules.py not found: {_SUPPORT_RULES_PATH}")
    spec = importlib.util.spec_from_file_location("haa_replay_support_rules", _SUPPORT_RULES_PATH)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Failed to load spec for {_SUPPORT_RULES_PATH}")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    _SUPPORT_RULES_MOD = mod
    return mod


def _load_default_ar_data() -> dict[str, Any]:
    global _AR_DATA_CACHE
    if _AR_DATA_CACHE is not None:
        return _AR_DATA_CACHE
    for rel in (("assets", "index", "ar.json"), ("resource", "index", "ar.json")):
        candidate = ROOT.joinpath(*rel)
        if candidate.is_file():
            try:
                data = json.loads(candidate.read_text(encoding="utf-8"))
                if isinstance(data, dict):
                    _AR_DATA_CACHE = data
                    return _AR_DATA_CACHE
            except Exception:
                pass
    _AR_DATA_CACHE = {}
    return _AR_DATA_CACHE


def _needs_ar_data(sr: Any, rules: list[dict[str, Any]]) -> bool:
    for r in rules:
        if not isinstance(r, dict):
            continue
        if "ar_effect" in sr.extract_referenced_fields(r):
            return True
    return False


def load_replay_records(path: str | Path) -> tuple[list[dict[str, Any]], int]:
    """Load JSONL decision records from `path`. Returns `(records, skipped_lines)`."""
    dump_path = Path(path)
    if not dump_path.is_file():
        raise FileNotFoundError(f"Replay dump file not found: {dump_path}")

    records: list[dict[str, Any]] = []
    skipped = 0
    with dump_path.open("r", encoding="utf-8") as fh:
        for raw_line in fh:
            line = raw_line.strip()
            if not line:
                continue
            try:
                obj = json.loads(line)
            except json.JSONDecodeError:
                skipped += 1
                continue
            if isinstance(obj, dict) and isinstance(obj.get("candidates"), list):
                records.append(obj)
            else:
                skipped += 1
    if not records and skipped > 0:
        raise ValueError(f"No valid replay records found in {dump_path} (skipped={skipped})")
    return records, skipped


def load_rule_file(path: str | Path) -> dict[str, Any]:
    """Load and normalize a rule JSON file (supports raw rule, `{rule:...}`, or team JSON)."""
    sr = _get_support_rules()
    rule_path = Path(path)
    if not rule_path.is_file():
        raise FileNotFoundError(f"Rule file not found: {rule_path}")
    raw = json.loads(rule_path.read_text(encoding="utf-8"))
    if not isinstance(raw, dict):
        raise ValueError(f"Rule file must contain a JSON object: {rule_path}")

    if isinstance(raw.get("team"), dict) and isinstance(raw["team"].get("SUPPORT"), dict):
        raw_support = raw["team"]["SUPPORT"]
    elif isinstance(raw.get("SUPPORT"), dict):
        raw_support = raw["SUPPORT"]
    elif isinstance(raw.get("rule"), dict):
        raw_support = raw
    else:
        raw_support = {"rule": raw}

    normalized = sr.normalize_support_rule(raw_support)
    if normalized is None:
        raise ValueError(f"Invalid rule object in {rule_path}")
    return normalized


def _normalize_rule_dict(sr: Any, raw_rule: Any) -> dict[str, Any]:
    if isinstance(raw_rule, dict):
        norm = sr.normalize_support_rule({"rule": raw_rule})
        if norm is not None:
            return norm
    return sr.normalize_support_rule({"rule": {}})


def hydrate_candidate(card: dict[str, Any]) -> dict[str, Any]:
    """Convert a sanitized dump card back into a `support_rules`-compatible dict."""
    out = dict(card)

    raw_cid = card.get("character_id")
    if isinstance(raw_cid, str) and raw_cid.strip():
        cid_text = raw_cid.strip()
        match = _CHAR_VARIANT_RE.match(cid_text)
        if match:
            out["character_name"] = match.group(1).lower()
            out["character_id"] = int(match.group(2))
        else:
            out["character_name"] = cid_text.lower()
            out["character_id"] = 0
    else:
        out.setdefault("character_name", str(card.get("character_name") or "").strip().lower())

    ar_id = str(card.get("ar_id") or "").strip()
    if ar_id:
        out["ar_name"] = ar_id
        out["AR"] = {"name": ar_id, "matched": True, "matched_names": [ar_id]}
    else:
        out.setdefault("ar_name", "")
        out.setdefault("AR", {"name": "", "matched": False, "matched_names": []})

    out["element"] = str(card.get("element") or "").strip().lower()
    out["is_friend"] = bool(card.get("is_friend", False))
    return out


def _canonical_card_view(card: dict[str, Any] | None) -> dict[str, Any] | None:
    if not isinstance(card, dict):
        return None
    view: dict[str, Any] = {}
    for key in _SANITIZED_CARD_FIELDS:
        val = card.get(key)
        if key in ("Level", "HP", "ATK", "S.A.Lv", "Skill", "AR_Lv"):
            try:
                num = float(val if val is not None else 0)
                iv = int(num)
                view[key] = iv if num == iv else num
            except (TypeError, ValueError):
                view[key] = 0
        elif key in ("page_index", "slot_index"):
            try:
                view[key] = int(val if val is not None else 0)
            except (TypeError, ValueError):
                view[key] = 0
        elif key == "is_friend":
            view[key] = bool(val)
        elif key == "element":
            view[key] = str(val or "").strip().lower()
        elif key == "ar_id":
            view[key] = str(val or "").strip()
        else:
            view[key] = "" if val is None else (val.strip() if isinstance(val, str) else val)
    return view


def _diff_card_fields(a: dict[str, Any] | None, b: dict[str, Any] | None) -> list[str]:
    va = _canonical_card_view(a)
    vb = _canonical_card_view(b)
    if va is None and vb is None:
        return []
    if va is None or vb is None:
        return ["selection_presence"]
    return [k for k in _SANITIZED_CARD_FIELDS if va.get(k) != vb.get(k)]


def _candidate_matches_rule(
    sr: Any,
    hydrated_card: dict[str, Any],
    rule: dict[str, Any],
    ar_data: dict[str, Any],
) -> bool:
    friend_mode = rule.get("friend_mode", "prefer_friend")
    if friend_mode == "only_friend" and not hydrated_card.get("is_friend"):
        return False
    if rule.get("custom_filter") and rule.get("filter_expression"):
        try:
            return bool(sr.eval_filter_expression(rule["filter_expression"], hydrated_card, ar_data))
        except ValueError:
            return False
    filters_ok, _ = sr.evaluate_filter_tree(hydrated_card, list(rule.get("filters") or []), ar_data)
    return bool(filters_ok)


def _evaluate_rule_on_candidates(
    sr: Any,
    raw_candidates: list[dict[str, Any]],
    rule: dict[str, Any],
    ar_data: dict[str, Any],
) -> tuple[dict[str, Any] | None, float | None, bool, str]:
    hydrated = [hydrate_candidate(c) for c in raw_candidates if isinstance(c, dict)]
    raw_list = [c for c in raw_candidates if isinstance(c, dict)]
    best, reason = sr.select_best_by_rule(hydrated, rule, ar_data)
    if best is None:
        return None, None, False, reason

    chosen_raw: dict[str, Any] | None = None
    for idx, h in enumerate(hydrated):
        if h is best:
            chosen_raw = _canonical_card_view(raw_list[idx])
            break
    if chosen_raw is None:
        chosen_raw = _canonical_card_view(best)

    score = round(float(sr.score_candidate(best, rule)), 4)
    matched = _candidate_matches_rule(sr, best, rule, ar_data)
    return chosen_raw, score, matched, reason


def verify_replay(
    dump_path: str | Path,
    *,
    ar_data: dict[str, Any] | None = None,
) -> tuple[dict[str, Any], int]:
    """Replay recorded decisions with their original rules and verify 100% consistency."""
    sr = _get_support_rules()
    records, skipped = load_replay_records(dump_path)
    norm_rules = [_normalize_rule_dict(sr, rec.get("rule")) for rec in records]
    resolved_ar_data = ar_data if ar_data is not None else (
        _load_default_ar_data() if _needs_ar_data(sr, norm_rules) else {}
    )

    t0 = time.perf_counter()
    decisions: list[dict[str, Any]] = []
    matched_count = 0
    mismatch_count = 0

    for idx, (rec, rule) in enumerate(zip(records, norm_rules)):
        raw_candidates = rec.get("candidates") or []
        recorded_selected = _canonical_card_view(rec.get("selected"))
        replayed_selected, replayed_score, replayed_matched, replayed_reason = (
            _evaluate_rule_on_candidates(sr, raw_candidates, rule, resolved_ar_data)
        )
        diff_fields = _diff_card_fields(recorded_selected, replayed_selected)
        consistent = len(diff_fields) == 0
        if consistent:
            matched_count += 1
        else:
            mismatch_count += 1

        decisions.append({
            "index": idx,
            "consistent": consistent,
            "pages_scanned": int(rec.get("pages_scanned") or 0),
            "candidate_count": len(raw_candidates),
            "recorded_selected": recorded_selected,
            "replayed_selected": replayed_selected,
            "replayed_score": replayed_score,
            "replayed_matched": replayed_matched,
            "replayed_reason": replayed_reason,
            "diff_fields": diff_fields,
        })

    elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 3)
    total = len(records)
    consistency_rate = round(matched_count / total, 4) if total else 1.0
    exit_code = 0 if mismatch_count == 0 else 2

    report: dict[str, Any] = {
        "mode": "verify",
        "status": "ok" if mismatch_count == 0 else "mismatch",
        "file": str(dump_path),
        "total_decisions": total,
        "skipped_lines": skipped,
        "matched_count": matched_count,
        "mismatch_count": mismatch_count,
        "consistency_rate": consistency_rate,
        "replay_elapsed_ms": elapsed_ms,
        "decisions": decisions,
    }
    return report, exit_code


def diff_replay(
    dump_path: str | Path,
    rule_path: str | Path,
    *,
    ar_data: dict[str, Any] | None = None,
) -> tuple[dict[str, Any], int]:
    """Replay recorded decisions against a candidate `--rule` and report per-decision diffs."""
    sr = _get_support_rules()
    records, skipped = load_replay_records(dump_path)
    new_rule = load_rule_file(rule_path)
    old_rules = [_normalize_rule_dict(sr, rec.get("rule")) for rec in records]
    resolved_ar_data = ar_data if ar_data is not None else (
        _load_default_ar_data() if _needs_ar_data(sr, old_rules + [new_rule]) else {}
    )

    t0 = time.perf_counter()
    decisions: list[dict[str, Any]] = []
    changed_count = 0
    hit_improved_count = 0
    hit_regressed_count = 0

    for idx, (rec, old_rule) in enumerate(zip(records, old_rules)):
        raw_candidates = rec.get("candidates") or []
        old_selected = _canonical_card_view(rec.get("selected"))
        new_selected, new_score, new_matched, new_reason = _evaluate_rule_on_candidates(
            sr, raw_candidates, new_rule, resolved_ar_data
        )

        if old_selected is not None:
            old_hyd = hydrate_candidate(old_selected)
            old_score: float | None = round(float(sr.score_candidate(old_hyd, old_rule)), 4)
            old_hit = _candidate_matches_rule(sr, old_hyd, old_rule, resolved_ar_data)
            old_card_new_score: float | None = round(float(sr.score_candidate(old_hyd, new_rule)), 4)
        else:
            old_score = None
            old_hit = False
            old_card_new_score = None

        diff_fields = _diff_card_fields(old_selected, new_selected)
        changed = len(diff_fields) > 0
        if changed:
            changed_count += 1
        if not old_hit and new_matched:
            hit_improved_count += 1
        elif old_hit and not new_matched:
            hit_regressed_count += 1

        score_delta = (
            round(new_score - old_card_new_score, 4)
            if (new_score is not None and old_card_new_score is not None)
            else None
        )

        decisions.append({
            "index": idx,
            "changed": changed,
            "pages_scanned": int(rec.get("pages_scanned") or 0),
            "candidate_count": len(raw_candidates),
            "old_selected": old_selected,
            "new_selected": new_selected,
            "old_hit": old_hit,
            "new_hit": new_matched,
            "hit_changed": old_hit != new_matched,
            "hit_transition": f"{'hit' if old_hit else 'miss'}->{'hit' if new_matched else 'miss'}",
            "old_score": old_score,
            "old_card_new_score": old_card_new_score,
            "new_score": new_score,
            "score_delta": score_delta,
            "new_reason": new_reason,
            "diff_fields": diff_fields,
        })

    elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 3)
    total = len(records)

    report: dict[str, Any] = {
        "mode": "diff",
        "status": "ok",
        "file": str(dump_path),
        "rule_file": str(rule_path),
        "total_decisions": total,
        "skipped_lines": skipped,
        "changed_count": changed_count,
        "unchanged_count": total - changed_count,
        "hit_improved_count": hit_improved_count,
        "hit_regressed_count": hit_regressed_count,
        "replay_elapsed_ms": elapsed_ms,
        "decisions": decisions,
    }
    return report, 0


def _format_card_brief(card: dict[str, Any] | None) -> str:
    if not isinstance(card, dict):
        return "none"
    cid = card.get("character_id") or "-"
    ar = card.get("ar_id") or "-"
    return (
        f"p{card.get('page_index', 0)}s{card.get('slot_index', 0)}"
        f"(char={cid},ar={ar},Lv={card.get('Level', 0)},HP={card.get('HP', 0)},ATK={card.get('ATK', 0)})"
    )


def _emit_output(payload: dict[str, Any], as_json: bool) -> None:
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8")
        except Exception:
            pass
    if as_json:
        sys.stdout.write(json.dumps(payload, ensure_ascii=False, indent=2) + "\n")
        return

    mode = payload.get("mode")
    if mode == "error":
        sys.stdout.write(f"error: {payload.get('error', 'unknown error')}\n")
        return
    if mode == "verify":
        sys.stdout.write(
            f"mode=verify status={payload['status']} decisions={payload['total_decisions']} "
            f"matched={payload['matched_count']} mismatch={payload['mismatch_count']} "
            f"consistency={payload['consistency_rate'] * 100:.1f}% "
            f"elapsed_ms={payload['replay_elapsed_ms']}\n"
        )
        for dec in payload.get("decisions") or []:
            tag = "OK" if dec["consistent"] else "MISMATCH"
            sys.stdout.write(
                f"  [{dec['index']}] {tag} pages={dec['pages_scanned']} cands={dec['candidate_count']} "
                f"recorded={_format_card_brief(dec['recorded_selected'])} "
                f"replayed={_format_card_brief(dec['replayed_selected'])} "
                f"score={dec['replayed_score']}\n"
            )
        return

    sys.stdout.write(
        f"mode=diff status={payload['status']} decisions={payload['total_decisions']} "
        f"changed={payload['changed_count']} unchanged={payload['unchanged_count']} "
        f"hit_improved={payload['hit_improved_count']} hit_regressed={payload['hit_regressed_count']} "
        f"elapsed_ms={payload['replay_elapsed_ms']}\n"
    )
    for dec in payload.get("decisions") or []:
        tag = "CHANGED" if dec["changed"] else "SAME"
        sys.stdout.write(
            f"  [{dec['index']}] {tag} {dec['hit_transition']} "
            f"old={_format_card_brief(dec['old_selected'])} "
            f"new={_format_card_brief(dec['new_selected'])} "
            f"score_delta={dec['score_delta']}\n"
        )


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Offline support decision blackbox replayer and rule diff tool."
    )
    parser.add_argument("dump", help="Path to JSONL dump recorded via HAA_REPLAY_DUMP.")
    parser.add_argument(
        "--rule",
        dest="rule",
        default=None,
        help="Optional candidate rule JSON file to diff against recorded decisions.",
    )
    parser.add_argument(
        "--json",
        dest="as_json",
        action="store_true",
        help="Emit machine-readable JSON output to stdout.",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        if args.rule:
            report, code = diff_replay(args.dump, args.rule)
        else:
            report, code = verify_replay(args.dump)
        _emit_output(report, args.as_json)
        return code
    except Exception as exc:
        _emit_output({"mode": "error", "status": "error", "error": str(exc)}, args.as_json)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())

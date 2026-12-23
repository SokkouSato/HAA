"""Agent-friendly JSONL telemetry health check and regression comparison tool.

Pure Python standard library, zero external dependencies. Outputs compact
machine-readable JSON to stdout.

Modes:
  1. Single-file health check:
       python tools/perf_diagnose.py trace.jsonl [--max-fallback-rate 0.30] [--max-p50-ms 50]
  2. Two-file regression comparison:
       python tools/perf_diagnose.py --baseline base.jsonl candidate.jsonl [--max-p50-regression-pct 20]

Exit codes:
  0: Healthy / no significant regression
  2: Threshold alert or significant regression detected
  1: Usage or I/O error
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys
from typing import Any


def _percentile(sorted_values: list[float], pct: float) -> float:
    if not sorted_values:
        return 0.0
    n = len(sorted_values)
    if n == 1:
        return float(sorted_values[0])
    pos = (n - 1) * (pct / 100.0)
    lo = int(pos)
    hi = min(lo + 1, n - 1)
    frac = pos - lo
    return sorted_values[lo] + (sorted_values[hi] - sorted_values[lo]) * frac


def _is_fallback_event(event: dict[str, Any], backend_name: str) -> bool:
    meta = event.get("meta")
    if isinstance(meta, dict) and "fallback" in meta:
        return bool(meta.get("fallback"))
    return "fallback" in backend_name.lower()


def load_trace_events(path: str | Path) -> tuple[list[dict[str, Any]], int]:
    """Load JSONL telemetry events from `path`. Returns `(events, skipped_lines)`."""
    file_path = Path(path)
    if not file_path.is_file():
        raise FileNotFoundError(f"Trace file not found: {file_path}")

    events: list[dict[str, Any]] = []
    skipped = 0
    with file_path.open("r", encoding="utf-8") as fh:
        for raw_line in fh:
            line = raw_line.strip()
            if not line:
                continue
            try:
                obj = json.loads(line)
            except json.JSONDecodeError:
                skipped += 1
                continue
            if isinstance(obj, dict):
                events.append(obj)
            else:
                skipped += 1
    return events, skipped


def _aggregate_bucket(events: list[dict[str, Any]]) -> dict[str, Any]:
    latencies = sorted(max(0.0, float(e.get("elapsed_ms", 0.0) or 0.0)) for e in events)
    count = len(events)
    ok_count = sum(1 for e in events if e.get("ok", True) is True)
    fallback_count = sum(
        1 for e in events if _is_fallback_event(e, str(e.get("backend") or ""))
    )

    priv_vals: list[float] = []
    for e in events:
        val = e.get("private_mb")
        if isinstance(val, (int, float)) and not isinstance(val, bool):
            priv_vals.append(float(val))

    if len(priv_vals) >= 2:
        private_mb_delta = round(priv_vals[-1] - priv_vals[0], 3)
    else:
        private_mb_delta = 0.0
    last_private_mb = round(priv_vals[-1], 3) if priv_vals else 0.0

    return {
        "count": count,
        "ok_count": ok_count,
        "error_count": count - ok_count,
        "p50_ms": round(_percentile(latencies, 50.0), 4),
        "p95_ms": round(_percentile(latencies, 95.0), 4),
        "max_ms": round(latencies[-1], 4) if latencies else 0.0,
        "fallback_count": fallback_count,
        "fallback_rate": round(fallback_count / count, 4) if count else 0.0,
        "private_mb_delta": private_mb_delta,
        "last_private_mb": last_private_mb,
    }


def _summarize_events(
    events: list[dict[str, Any]],
) -> tuple[dict[str, dict[str, Any]], dict[str, dict[str, Any]]]:
    by_group: dict[tuple[str, str], list[dict[str, Any]]] = {}
    by_stage: dict[str, list[dict[str, Any]]] = {}

    for ev in events:
        stage_name = str(ev.get("stage") or "")
        backend_name = str(ev.get("backend") or "")
        by_group.setdefault((stage_name, backend_name), []).append(ev)
        by_stage.setdefault(stage_name, []).append(ev)

    groups: dict[str, dict[str, Any]] = {}
    for (stage_name, backend_name), evs in sorted(by_group.items()):
        key = f"{stage_name}/{backend_name}" if backend_name else stage_name
        stats = _aggregate_bucket(evs)
        groups[key] = {
            "stage": stage_name,
            "backend": backend_name,
            **stats,
        }

    stages: dict[str, dict[str, Any]] = {}
    for stage_name, evs in sorted(by_stage.items()):
        backends = sorted({str(e.get("backend") or "") for e in evs if str(e.get("backend") or "")})
        stats = _aggregate_bucket(evs)
        stages[stage_name] = {
            **stats,
            "backends": backends,
        }

    return groups, stages


def diagnose_trace(
    trace_path: str | Path,
    *,
    max_fallback_rate: float = 0.30,
    max_p50_ms: float | None = None,
    max_private_mb_delta: float | None = None,
) -> tuple[dict[str, Any], int]:
    """Run single-file telemetry health check and return `(report_dict, exit_code)`."""
    events, skipped = load_trace_events(trace_path)
    groups, stages = _summarize_events(events)

    alerts: list[dict[str, Any]] = []
    for stage_name, st in stages.items():
        if st["fallback_rate"] > max_fallback_rate:
            alerts.append(
                {
                    "stage": stage_name,
                    "metric": "fallback_rate",
                    "value": st["fallback_rate"],
                    "threshold": max_fallback_rate,
                    "message": (
                        f"{stage_name} fallback_rate={st['fallback_rate']:.4f} "
                        f"> max_fallback_rate={max_fallback_rate:.4f}"
                    ),
                }
            )
        if max_p50_ms is not None and st["p50_ms"] > max_p50_ms:
            alerts.append(
                {
                    "stage": stage_name,
                    "metric": "p50_ms",
                    "value": st["p50_ms"],
                    "threshold": max_p50_ms,
                    "message": (
                        f"{stage_name} p50_ms={st['p50_ms']:.4f} "
                        f"> max_p50_ms={max_p50_ms:.4f}"
                    ),
                }
            )
        if max_private_mb_delta is not None and st["private_mb_delta"] > max_private_mb_delta:
            alerts.append(
                {
                    "stage": stage_name,
                    "metric": "private_mb_delta",
                    "value": st["private_mb_delta"],
                    "threshold": max_private_mb_delta,
                    "message": (
                        f"{stage_name} private_mb_delta={st['private_mb_delta']:.3f} "
                        f"> max_private_mb_delta={max_private_mb_delta:.3f}"
                    ),
                }
            )

    exit_code = 2 if alerts else 0
    report: dict[str, Any] = {
        "mode": "single",
        "status": "alert" if alerts else "ok",
        "file": str(trace_path),
        "total_events": len(events),
        "skipped_lines": skipped,
        "thresholds": {
            "max_fallback_rate": max_fallback_rate,
            "max_p50_ms": max_p50_ms,
            "max_private_mb_delta": max_private_mb_delta,
        },
        "groups": groups,
        "stages": stages,
        "alerts": alerts,
    }
    return report, exit_code


def compare_traces(
    baseline_path: str | Path,
    candidate_path: str | Path,
    *,
    max_p50_regression_pct: float = 20.0,
    max_fallback_rate_delta: float = 0.20,
    max_private_mb_delta: float | None = None,
) -> tuple[dict[str, Any], int]:
    """Compare candidate trace against baseline and return `(report_dict, exit_code)`."""
    base_events, base_skipped = load_trace_events(baseline_path)
    cand_events, cand_skipped = load_trace_events(candidate_path)
    _, base_stages = _summarize_events(base_events)
    _, cand_stages = _summarize_events(cand_events)

    all_stage_names = sorted(set(base_stages.keys()) | set(cand_stages.keys()))
    stage_diffs: dict[str, dict[str, Any]] = {}
    alerts: list[dict[str, Any]] = []

    for stage_name in all_stage_names:
        b = base_stages.get(stage_name)
        c = cand_stages.get(stage_name)
        if b is None or c is None:
            stage_diffs[stage_name] = {
                "status": "candidate_only" if b is None else "baseline_only",
                "baseline_count": b["count"] if b else 0,
                "candidate_count": c["count"] if c else 0,
                "p50_delta_pct": None,
                "private_mb_delta": None,
                "fallback_rate_delta": None,
            }
            continue

        b_p50 = b["p50_ms"]
        c_p50 = c["p50_ms"]
        p50_delta_ms = round(c_p50 - b_p50, 4)
        if b_p50 > 0.0:
            p50_delta_pct: float | None = round(((c_p50 - b_p50) / b_p50) * 100.0, 2)
        elif c_p50 == 0.0:
            p50_delta_pct = 0.0
        else:
            p50_delta_pct = None

        private_mb_delta = round(c["last_private_mb"] - b["last_private_mb"], 3)
        fallback_rate_delta = round(c["fallback_rate"] - b["fallback_rate"], 4)

        stage_alerts: list[dict[str, Any]] = []
        if p50_delta_pct is not None and p50_delta_pct > max_p50_regression_pct:
            stage_alerts.append(
                {
                    "stage": stage_name,
                    "metric": "p50_delta_pct",
                    "value": p50_delta_pct,
                    "threshold": max_p50_regression_pct,
                    "message": (
                        f"{stage_name} p50_ms regressed by +{p50_delta_pct:.2f}% "
                        f"({b_p50:.4f} -> {c_p50:.4f} ms, limit +{max_p50_regression_pct:.2f}%)"
                    ),
                }
            )
        if fallback_rate_delta > max_fallback_rate_delta:
            stage_alerts.append(
                {
                    "stage": stage_name,
                    "metric": "fallback_rate_delta",
                    "value": fallback_rate_delta,
                    "threshold": max_fallback_rate_delta,
                    "message": (
                        f"{stage_name} fallback_rate increased by +{fallback_rate_delta:.4f} "
                        f"({b['fallback_rate']:.4f} -> {c['fallback_rate']:.4f}, "
                        f"limit +{max_fallback_rate_delta:.4f})"
                    ),
                }
            )
        if max_private_mb_delta is not None and private_mb_delta > max_private_mb_delta:
            stage_alerts.append(
                {
                    "stage": stage_name,
                    "metric": "private_mb_delta",
                    "value": private_mb_delta,
                    "threshold": max_private_mb_delta,
                    "message": (
                        f"{stage_name} private_mb increased by +{private_mb_delta:.3f} MiB "
                        f"(limit +{max_private_mb_delta:.3f} MiB)"
                    ),
                }
            )

        alerts.extend(stage_alerts)
        stage_diffs[stage_name] = {
            "status": "regression" if stage_alerts else "ok",
            "baseline_count": b["count"],
            "candidate_count": c["count"],
            "baseline_p50_ms": b_p50,
            "candidate_p50_ms": c_p50,
            "p50_delta_ms": p50_delta_ms,
            "p50_delta_pct": p50_delta_pct,
            "baseline_p95_ms": b["p95_ms"],
            "candidate_p95_ms": c["p95_ms"],
            "baseline_private_mb": b["last_private_mb"],
            "candidate_private_mb": c["last_private_mb"],
            "private_mb_delta": private_mb_delta,
            "baseline_fallback_rate": b["fallback_rate"],
            "candidate_fallback_rate": c["fallback_rate"],
            "fallback_rate_delta": fallback_rate_delta,
        }

    exit_code = 2 if alerts else 0
    report: dict[str, Any] = {
        "mode": "compare",
        "status": "regression" if alerts else "ok",
        "baseline_file": str(baseline_path),
        "candidate_file": str(candidate_path),
        "baseline_events": len(base_events),
        "candidate_events": len(cand_events),
        "skipped_lines": {"baseline": base_skipped, "candidate": cand_skipped},
        "thresholds": {
            "max_p50_regression_pct": max_p50_regression_pct,
            "max_fallback_rate_delta": max_fallback_rate_delta,
            "max_private_mb_delta": max_private_mb_delta,
        },
        "stages": stage_diffs,
        "alerts": alerts,
    }
    return report, exit_code


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Inspect or compare HAA perf_telemetry JSONL trace files."
    )
    parser.add_argument(
        "trace",
        nargs="?",
        help="Trace JSONL path (or candidate JSONL path when --baseline is used).",
    )
    parser.add_argument(
        "--baseline",
        dest="baseline",
        default=None,
        help="Baseline trace JSONL path for regression comparison mode.",
    )
    parser.add_argument(
        "--candidate",
        dest="candidate",
        default=None,
        help="Optional explicit candidate JSONL path (alternative to positional arg).",
    )
    parser.add_argument(
        "--json",
        action="store_true",
        default=True,
        help="Emit compact machine-readable JSON to stdout (enabled by default).",
    )
    parser.add_argument(
        "--max-fallback-rate",
        type=float,
        default=0.30,
        help="Maximum allowed stage fallback rate in single-file mode (default: 0.30).",
    )
    parser.add_argument(
        "--max-p50-ms",
        type=float,
        default=None,
        help="Optional maximum allowed stage p50 latency in ms in single-file mode.",
    )
    parser.add_argument(
        "--max-p50-regression-pct",
        type=float,
        default=20.0,
        help="Maximum allowed p50 regression percentage in compare mode (default: 20.0).",
    )
    parser.add_argument(
        "--max-fallback-rate-delta",
        type=float,
        default=0.20,
        help="Maximum allowed fallback rate increase in compare mode (default: 0.20).",
    )
    parser.add_argument(
        "--max-private-mb-delta",
        type=float,
        default=None,
        help="Optional maximum allowed private memory delta in MiB.",
    )
    return parser


def _emit_json(payload: dict[str, Any]) -> None:
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8")
        except Exception:
            pass
    sys.stdout.write(json.dumps(payload, ensure_ascii=False, separators=(",", ":")) + "\n")


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)

    try:
        if args.baseline:
            candidate = args.candidate or args.trace
            if not candidate:
                _emit_json({"status": "error", "error": "Missing candidate trace path for --baseline mode."})
                return 1
            report, code = compare_traces(
                args.baseline,
                candidate,
                max_p50_regression_pct=args.max_p50_regression_pct,
                max_fallback_rate_delta=args.max_fallback_rate_delta,
                max_private_mb_delta=args.max_private_mb_delta,
            )
        else:
            target = args.trace or args.candidate
            if not target:
                _emit_json({"status": "error", "error": "Missing trace JSONL path."})
                return 1
            report, code = diagnose_trace(
                target,
                max_fallback_rate=args.max_fallback_rate,
                max_p50_ms=args.max_p50_ms,
                max_private_mb_delta=args.max_private_mb_delta,
            )
        _emit_json(report)
        return code
    except Exception as exc:
        _emit_json({"status": "error", "error": str(exc)})
        return 1


if __name__ == "__main__":
    raise SystemExit(main())

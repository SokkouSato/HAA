"""Pure Python 3.12 stdlib gate for HAA's declarative FR-DP architecture matrix.

Enforces:
1. Optional (or co-located default) SHA-256 baseline lock verification to prevent
   silent baseline + matrix tampering in the same PR.
2. Strict schema validation (schema_version=1, unique lowercase snake_case ids,
   valid kind in {'core', 'tool'}, implicit diagonal, no unknown dependencies).
3. Baseline row immutability & zero upper-right block (existing rows must remain
   present with identical kind and depends_on sets; core rows must never depend
   on tool rows).
4. Acyclic dependency graph via Kahn's topological sort (reports cycle nodes).
5. Optional --require-ids check ensuring registered tools are declared in matrix.
"""

from __future__ import annotations

import argparse
from collections import deque
import hashlib
import json
from pathlib import Path
import re
import sys
from typing import Any

SCHEMA_VERSION = 1
DEFAULT_LOCK_FILENAME = "fr_dp_baseline.sha256"
VALID_KINDS = frozenset({"core", "tool"})
_ID_RE = re.compile(r"^[a-z][a-z0-9_]*$")
_SHA256_RE = re.compile(r"^[0-9a-fA-F]{64}$")


def compute_baseline_sha256(baseline_path: Path) -> str:
    """Computes the SHA-256 hex digest of LF-normalized baseline file bytes."""
    raw = baseline_path.read_bytes()
    normalized = raw.replace(b"\r\n", b"\n").replace(b"\r", b"\n")
    return hashlib.sha256(normalized).hexdigest()


def parse_lock_file(lock_path: Path) -> str:
    """Reads a SHA-256 lock file supporting `<hex>` or `<hex>  <filename>` format."""
    if not lock_path.is_file():
        raise ValueError(f"Baseline lock file not found: {lock_path}")
    text = lock_path.read_text(encoding="utf-8")
    for raw_line in text.splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        token = line.split()[0]
        if not _SHA256_RE.match(token):
            raise ValueError(
                f"Malformed SHA-256 digest in baseline lock file {lock_path}: {line!r}"
            )
        return token.lower()
    raise ValueError(f"Baseline lock file contains no SHA-256 digest: {lock_path}")


def load_json_object(path: Path, label: str) -> dict[str, Any]:
    if not path.is_file():
        raise ValueError(f"{label} file not found: {path}")
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise ValueError(f"Failed to parse {label} JSON ({path}): {exc}") from exc
    if not isinstance(data, dict):
        raise ValueError(f"{label} must be a JSON object: {path}")
    return data


def _validate_schema(data: dict[str, Any], label: str) -> tuple[dict[str, dict[str, Any]], list[str]]:
    errors: list[str] = []
    schema_version = data.get("schema_version")
    if isinstance(schema_version, bool) or schema_version != SCHEMA_VERSION:
        errors.append(
            f"{label}: unsupported schema_version {schema_version!r} (expected {SCHEMA_VERSION})"
        )

    diagonal = data.get("diagonal", "implicit")
    if diagonal != "implicit":
        errors.append(
            f"{label}: unsupported diagonal mode {diagonal!r} (expected 'implicit')"
        )

    raw_items = data.get("items")
    if not isinstance(raw_items, list) or not raw_items:
        errors.append(f"{label}: 'items' must be a non-empty list")
        return {}, errors

    items: dict[str, dict[str, Any]] = {}
    for idx, entry in enumerate(raw_items):
        if not isinstance(entry, dict):
            errors.append(f"{label}: items[{idx}] must be a JSON object")
            continue

        item_id = entry.get("id")
        if not isinstance(item_id, str) or not item_id or item_id.strip() != item_id:
            errors.append(f"{label}: items[{idx}].id must be a non-empty string without outer whitespace")
            continue
        if not _ID_RE.match(item_id):
            errors.append(
                f"{label}: items[{idx}].id {item_id!r} must match {_ID_RE.pattern}"
            )
            continue
        if item_id in items:
            errors.append(f"{label}: duplicate id {item_id!r}")
            continue

        kind = entry.get("kind")
        if not isinstance(kind, str) or kind not in VALID_KINDS:
            errors.append(
                f"{label}: item {item_id!r} has invalid kind {kind!r} (expected one of {sorted(VALID_KINDS)})"
            )

        fr = entry.get("fr")
        if not isinstance(fr, str) or not fr.strip():
            errors.append(f"{label}: item {item_id!r} must have a non-empty 'fr' string")

        dp = entry.get("dp")
        if not isinstance(dp, str) or not dp.strip():
            errors.append(f"{label}: item {item_id!r} must have a non-empty 'dp' string")

        deps = entry.get("depends_on")
        normalized_deps: list[str] = []
        if not isinstance(deps, list):
            errors.append(f"{label}: item {item_id!r} must have 'depends_on' as a list")
        else:
            seen_deps: set[str] = set()
            for dep in deps:
                if not isinstance(dep, str) or not dep or dep.strip() != dep:
                    errors.append(
                        f"{label}: item {item_id!r} has invalid dependency entry {dep!r}"
                    )
                    continue
                if dep == item_id:
                    errors.append(
                        f"{label}: item {item_id!r} must not list itself in 'depends_on' (diagonal is implicit)"
                    )
                    continue
                if dep in seen_deps:
                    errors.append(
                        f"{label}: item {item_id!r} lists duplicate dependency {dep!r}"
                    )
                    continue
                seen_deps.add(dep)
                normalized_deps.append(dep)

        items[item_id] = {
            "id": item_id,
            "kind": kind,
            "fr": fr,
            "dp": dp,
            "depends_on": normalized_deps,
        }

    # Verify all referenced dependencies exist.
    for item_id, item in items.items():
        for dep in item["depends_on"]:
            if dep not in items:
                errors.append(
                    f"{label}: item {item_id!r} depends on unknown id {dep!r}"
                )

    return items, errors


def find_cycle_nodes(items: dict[str, dict[str, Any]]) -> list[str]:
    """Detects dependency cycles via Kahn's topological sort and returns cycle core nodes."""
    # Directed graph edge: item -> dep (valid only for known deps).
    adj: dict[str, list[str]] = {
        node: sorted(dep for dep in item["depends_on"] if dep in items)
        for node, item in items.items()
    }
    in_degree: dict[str, int] = {node: 0 for node in items}
    for node, deps in adj.items():
        for dep in deps:
            in_degree[dep] += 1

    queue = deque(sorted(node for node, deg in in_degree.items() if deg == 0))
    visited: set[str] = set()
    while queue:
        current = queue.popleft()
        visited.add(current)
        for dep in adj[current]:
            in_degree[dep] -= 1
            if in_degree[dep] == 0:
                queue.append(dep)

    remaining = {node for node in items if node not in visited}
    if not remaining:
        return []

    # Prune nodes with no remaining dependencies (out-degree 0 in induced subgraph)
    # so only nodes actually participating in or feeding cycles remain.
    rev_adj: dict[str, list[str]] = {node: [] for node in remaining}
    out_degree: dict[str, int] = {}
    for node in remaining:
        rem_deps = [dep for dep in adj[node] if dep in remaining]
        out_degree[node] = len(rem_deps)
        for dep in rem_deps:
            rev_adj[dep].append(node)

    prune_q = deque(sorted(node for node, deg in out_degree.items() if deg == 0))
    pruned: set[str] = set()
    while prune_q:
        current = prune_q.popleft()
        pruned.add(current)
        for parent in rev_adj[current]:
            out_degree[parent] -= 1
            if out_degree[parent] == 0:
                prune_q.append(parent)

    return sorted(remaining - pruned)


def validate_matrix(
    matrix_path: Path,
    baseline_path: Path,
    *,
    baseline_lock_path: Path | None = None,
    require_ids: list[str] | None = None,
) -> list[str]:
    """Validates candidate FR-DP matrix against baseline and returns a list of errors."""
    errors: list[str] = []

    effective_lock: Path | None = baseline_lock_path
    if effective_lock is None:
        default_lock = baseline_path.parent / DEFAULT_LOCK_FILENAME
        if default_lock.is_file():
            effective_lock = default_lock

    if effective_lock is not None:
        try:
            expected_sha = parse_lock_file(effective_lock)
            if not baseline_path.is_file():
                errors.append(f"baseline file not found: {baseline_path}")
                return errors
            actual_sha = compute_baseline_sha256(baseline_path)
            if actual_sha != expected_sha:
                errors.append(
                    "baseline lock mismatch: "
                    f"{baseline_path.name} SHA-256 {actual_sha} != locked {expected_sha} "
                    f"({effective_lock})"
                )
        except (OSError, ValueError) as exc:
            errors.append(str(exc))

    try:
        baseline_data = load_json_object(baseline_path, "baseline")
    except ValueError as exc:
        errors.append(str(exc))
        return errors

    try:
        matrix_data = load_json_object(matrix_path, "matrix")
    except ValueError as exc:
        errors.append(str(exc))
        return errors

    baseline_items, base_errors = _validate_schema(baseline_data, "baseline")
    matrix_items, matrix_errors = _validate_schema(matrix_data, "matrix")
    errors.extend(base_errors)
    errors.extend(matrix_errors)
    if base_errors or matrix_errors:
        return errors

    # Rule 3: Baseline rows are immutable and upper-right block must remain zero.
    for item_id, base_item in baseline_items.items():
        if item_id not in matrix_items:
            errors.append(
                f"baseline item {item_id!r} was removed from matrix (existing rows are immutable)"
            )
            continue

        cand_item = matrix_items[item_id]
        if cand_item["kind"] != base_item["kind"]:
            errors.append(
                f"baseline item {item_id!r} changed kind from {base_item['kind']!r} "
                f"to {cand_item['kind']!r}"
            )

        base_deps = set(base_item["depends_on"])
        cand_deps = set(cand_item["depends_on"])
        added_deps = sorted(cand_deps - base_deps)
        removed_deps = sorted(base_deps - cand_deps)
        if added_deps:
            errors.append(
                f"upper-right / immutability violation: baseline item {item_id!r} "
                f"added forbidden dependencies: {', '.join(added_deps)}"
            )
        if removed_deps:
            errors.append(
                f"immutability violation: baseline item {item_id!r} "
                f"removed dependencies: {', '.join(removed_deps)}"
            )

    # Core rows must never depend on tool rows (zero upper-right coupling block).
    for item_id, cand_item in matrix_items.items():
        if cand_item["kind"] != "core":
            continue
        tool_deps = sorted(
            dep for dep in cand_item["depends_on"] if matrix_items[dep]["kind"] == "tool"
        )
        if tool_deps:
            errors.append(
                f"upper-right coupling violation: core item {item_id!r} "
                f"must not depend on tool(s): {', '.join(tool_deps)}"
            )

    # Rule 4: Acyclic dependency graph (Kahn topological sort).
    cycle_nodes = find_cycle_nodes(matrix_items)
    if cycle_nodes:
        errors.append(
            f"dependency cycle detected involving nodes: {', '.join(cycle_nodes)}"
        )

    # Rule 5: Required IDs must be registered in matrix.
    if require_ids:
        missing_ids = sorted(req for req in set(require_ids) if req not in matrix_items)
        if missing_ids:
            errors.append(
                f"required id(s) missing from matrix: {', '.join(missing_ids)}"
            )

    return errors


def _parse_require_ids(raw_values: list[str] | None) -> list[str]:
    if not raw_values:
        return []
    result: list[str] = []
    for raw in raw_values:
        for token in raw.split(","):
            cleaned = token.strip()
            if cleaned:
                result.append(cleaned)
    return result


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Validate HAA declarative FR-DP architecture matrix against its locked baseline."
    )
    parser.add_argument("matrix_path", help="Path to candidate fr_dp_matrix.json")
    parser.add_argument("--base", required=True, dest="baseline_path", help="Path to fr_dp_baseline.json")
    parser.add_argument(
        "--baseline-lock",
        default=None,
        dest="baseline_lock_path",
        help="Path to fr_dp_baseline.sha256 (auto-detected beside --base if omitted)",
    )
    parser.add_argument(
        "--require-ids",
        action="append",
        default=None,
        help="Comma-separated item IDs that must be registered in the matrix",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)

    matrix_path = Path(args.matrix_path)
    baseline_path = Path(args.baseline_path)
    lock_path = Path(args.baseline_lock_path) if args.baseline_lock_path else None
    require_ids = _parse_require_ids(args.require_ids)

    errors = validate_matrix(
        matrix_path,
        baseline_path,
        baseline_lock_path=lock_path,
        require_ids=require_ids,
    )
    if errors:
        for err in errors:
            print(f"[FAIL] {err}", file=sys.stderr)
        return 1

    matrix_data = load_json_object(matrix_path, "matrix")
    items = matrix_data.get("items", [])
    core_count = sum(1 for item in items if item.get("kind") == "core")
    tool_count = sum(1 for item in items if item.get("kind") == "tool")
    print(
        f"[OK] FR-DP matrix valid: {len(items)} items "
        f"(core={core_count}, tool={tool_count}, acyclic=true)"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

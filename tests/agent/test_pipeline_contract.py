"""Static contract gate for HAA interface, pipeline bundles, and agent overrides."""

import ast
import json
from pathlib import Path
import re
import unittest

REPO_ROOT = Path(__file__).resolve().parents[2]
ASSETS_DIR = REPO_ROOT / "assets"
INTERFACE_PATH = ASSETS_DIR / "interface.json"
AGENT_DIR = REPO_ROOT / "src" / "agent"
RESOURCE_BUNDLES = ("base", "resource_en", "resource_jp", "resource_tw")
# Canonical MaaFramework Pipeline Node properties (self-contained for fresh checkouts).
NODE_ALLOWED_FIELDS = frozenset({
    "action",
    "anchor",
    "attach",
    "enabled",
    "focus",
    "interrupt",
    "inverse",
    "is_sub",
    "max_hit",
    "next",
    "on_error",
    "post_delay",
    "post_wait_freezes",
    "pre_delay",
    "pre_wait_freezes",
    "rate_limit",
    "recognition",
    "repeat",
    "repeat_delay",
    "repeat_wait_freezes",
    "timeout",
})


def _strip_jsonc(text: str) -> str:
    """Strip // and /* */ comments outside JSON string literals."""
    out = []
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


def _reject_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key!r}")
        result[key] = value
    return result


def _load_jsonc(path: Path) -> dict:
    raw = path.read_text(encoding="utf-8-sig")
    return json.loads(_strip_jsonc(raw), object_pairs_hook=_reject_duplicate_keys)


def _iter_timeout_fields(obj, prefix=""):
    if isinstance(obj, dict):
        for key, value in obj.items():
            path = f"{prefix}.{key}" if prefix else key
            if key == "timeout":
                yield path, value
            yield from _iter_timeout_fields(value, path)
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            yield from _iter_timeout_fields(item, f"{prefix}[{idx}]")


def _collect_agent_registrations():
    actions = set()
    recognitions = set()
    for py_file in sorted(AGENT_DIR.rglob("*.py")):
        tree = ast.parse(py_file.read_text(encoding="utf-8-sig"), filename=str(py_file))
        for node in ast.walk(tree):
            if not isinstance(node, ast.ClassDef):
                continue
            for dec in node.decorator_list:
                if (
                    isinstance(dec, ast.Call)
                    and isinstance(dec.func, ast.Attribute)
                    and isinstance(dec.func.value, ast.Name)
                    and dec.func.value.id == "AgentServer"
                    and dec.args
                    and isinstance(dec.args[0], ast.Constant)
                    and isinstance(dec.args[0].value, str)
                ):
                    if dec.func.attr == "custom_action":
                        actions.add(dec.args[0].value)
                    elif dec.func.attr == "custom_recognition":
                        recognitions.add(dec.args[0].value)
    return actions, recognitions


def _iter_dict_keys(node):
    if isinstance(node, ast.Dict):
        for k, v in zip(node.keys, node.values):
            if isinstance(k, ast.Constant) and isinstance(k.value, str):
                yield k.value, v, k.lineno
            yield from _iter_dict_keys(v)
    elif isinstance(node, (ast.List, ast.Tuple)):
        for item in node.elts:
            yield from _iter_dict_keys(item)


class PipelineContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.interface = json.loads(INTERFACE_PATH.read_text(encoding="utf-8-sig"))
        cls.node_allowed_fields = NODE_ALLOWED_FIELDS
        cls.actions, cls.recognitions = _collect_agent_registrations()

    def _load_bundle_nodes(self, bundle_name: str):
        base_dir = ASSETS_DIR / "resource" / "base" / "pipeline"
        merged = {}
        sources = {}

        def ingest(directory: Path):
            if not directory.is_dir():
                return
            for path in sorted(directory.rglob("*.json")):
                data = _load_jsonc(path)
                rel = path.relative_to(REPO_ROOT).as_posix()
                for node_name, node_def in data.items():
                    if node_name in merged and isinstance(merged[node_name], dict) and isinstance(node_def, dict):
                        merged[node_name] = {**merged[node_name], **node_def}
                    else:
                        merged[node_name] = node_def
                    sources[node_name] = rel

        ingest(base_dir)
        if bundle_name != "base":
            ingest(ASSETS_DIR / "resource" / bundle_name / "pipeline")
        return merged, sources

    def test_haa_identity_and_weekly_progress_state_path_are_aligned(self):
        self.assertEqual(self.interface["name"], "HAA")
        self.assertEqual(self.interface["agent"]["identifier"], "HAA")
        shows = self.interface["option"]["show_progress"]["shows"]
        self.assertEqual([item["json_path"] for item in shows], ["HAA.weekly_missions"])

    def test_interface_entries_and_overrides_resolve_in_all_bundles(self):
        for bundle in RESOURCE_BUNDLES:
            nodes, _ = self._load_bundle_nodes(bundle)
            with self.subTest(bundle=bundle):
                for task in self.interface.get("task", []):
                    entry = task.get("entry")
                    if entry:
                        self.assertIn(entry, nodes, f"{bundle}: missing task entry {entry}")
                for opt_name, opt in self.interface.get("option", {}).items():
                    cases = opt.get("cases", [])
                    items = cases if isinstance(cases, list) and cases else [opt]
                    for item in items:
                        override = item.get("pipeline_override") if isinstance(item, dict) else None
                        if not isinstance(override, dict):
                            continue
                        for target_node, patch in override.items():
                            self.assertIn(target_node, nodes, f"{bundle}: option {opt_name} overrides unknown node {target_node}")
                            if isinstance(patch, dict):
                                unknown = set(patch.keys()) - self.node_allowed_fields
                                self.assertFalse(unknown, f"{bundle}: option {opt_name} -> {target_node} invalid fields {unknown}")

    def test_pipeline_references_and_bounded_timeouts(self):
        for bundle in RESOURCE_BUNDLES:
            nodes, sources = self._load_bundle_nodes(bundle)
            anchors = set()
            for node_def in nodes.values():
                if isinstance(node_def, dict):
                    anc = node_def.get("anchor")
                    if isinstance(anc, str):
                        anchors.add(anc)
                    elif isinstance(anc, list):
                        anchors.update(a for a in anc if isinstance(a, str))
                    elif isinstance(anc, dict):
                        anchors.update(k for k in anc.keys() if isinstance(k, str))

            with self.subTest(bundle=bundle):
                for node_name, node_def in nodes.items():
                    if not isinstance(node_def, dict):
                        continue
                    src = sources.get(node_name, bundle)
                    for path, value in _iter_timeout_fields(node_def):
                        self.assertIsInstance(value, int, f"{src}:{node_name} {path} must be int")
                        self.assertNotIsInstance(value, bool, f"{src}:{node_name} {path} must not be bool")
                        self.assertGreater(value, 0, f"{src}:{node_name} {path}={value} must be > 0")

                    for edge_key in ("next", "on_error", "interrupt"):
                        edges = node_def.get(edge_key, [])
                        if isinstance(edges, str):
                            edges = [edges]
                        for edge in edges:
                            if not isinstance(edge, str):
                                continue
                            if edge.startswith("[Anchor]"):
                                target = edge[len("[Anchor]"):]
                                self.assertIn(target, anchors, f"{src}:{node_name} {edge_key} unknown anchor {target}")
                                continue
                            target = re.sub(r"^\[(?:JumpBack)\]", "", edge)
                            self.assertIn(target, nodes, f"{src}:{node_name} {edge_key} dangling target {edge}")

                    action = node_def.get("action")
                    if isinstance(action, dict) and action.get("type") == "Custom":
                        cname = (action.get("param") or {}).get("custom_action")
                        if cname:
                            self.assertIn(cname, self.actions, f"{src}:{node_name} missing custom_action {cname}")
                    reco = node_def.get("recognition")
                    if isinstance(reco, dict) and reco.get("type") == "Custom":
                        rname = (reco.get("param") or {}).get("custom_recognition")
                        if rname:
                            self.assertIn(rname, self.recognitions, f"{src}:{node_name} missing custom_recognition {rname}")

    def test_agent_pipeline_overrides_avoid_invalid_schema_keys(self):
        forbidden = {"expect", "text", "pre_wait_freeze"}
        for py_file in sorted(AGENT_DIR.rglob("*.py")):
            tree = ast.parse(py_file.read_text(encoding="utf-8-sig"), filename=str(py_file))
            rel = py_file.relative_to(REPO_ROOT).as_posix()
            for node in ast.walk(tree):
                if not isinstance(node, ast.Call):
                    continue
                for kw in node.keywords:
                    if kw.arg != "pipeline_override":
                        continue
                    for key, _, lineno in _iter_dict_keys(kw.value):
                        self.assertNotIn(
                            key,
                            forbidden,
                            f"{rel}:{lineno} pipeline_override uses invalid Maa key {key!r}",
                        )

    def test_locale_bundle_ocr_literals_include_canonical_tokens(self):
        expected_tokens = {
            "resource_en": {
                "CheckWeeklyMissions.Select": "Show All",
                "Reward.Gift.Get": "All",
            },
            "resource_jp": {
                "ShowSupporterScreen.Completed": "サポート編成",
                "Reward.Gift": "プレゼント",
            },
            "resource_tw": {
                "Reward.Gift.Get": "一併領取",
            },
        }
        for bundle, checks in expected_tokens.items():
            nodes, _ = self._load_bundle_nodes(bundle)
            for node_name, required_token in checks.items():
                expected = (nodes[node_name].get("recognition") or {}).get("param", {}).get("expected", [])
                self.assertIn(
                    required_token,
                    expected,
                    f"{bundle}:{node_name} should include canonical OCR token {required_token!r}",
                )

    def test_home_mission_roi_and_dungeon_gold_literals(self):
        base_nodes, _ = self._load_bundle_nodes("base")
        for node_name in ("CheckWeeklyMissions.OpenMissionInterface", "Reward.Click"):
            roi = base_nodes[node_name]["recognition"]["param"]["roi"]
            self.assertGreaterEqual(roi[1] + roi[3], 610, f"{node_name} ROI clips home button label")
            self.assertGreaterEqual(roi[0] + roi[2], 195, f"{node_name} ROI clips right edge of label")
        self.assertIn("巴比伦", base_nodes["Dungeon.Gold.Choice"]["recognition"]["param"]["expected"])
        self.assertIn("洞窟", base_nodes["Dungeon.Gold.Episode"]["recognition"]["param"]["expected"])


if __name__ == "__main__":
    unittest.main()

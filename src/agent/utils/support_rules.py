"""Visual-programming-style support rule parser, safe expression scorer, and tab planner."""

from __future__ import annotations

import ast
import math
import operator
import re
from typing import Any

ALL_SUPPORT_TABS: tuple[str, ...] = (
    "default",
    "fire",
    "water",
    "wood",
    "light",
    "dark",
    "evil",
    "hero",
    "world",
    "all",
    "zero",
    "infinity",
)

MAJOR_SUPPORT_TABS: tuple[str, ...] = (
    "default",
    "fire",
    "water",
    "wood",
    "light",
    "dark",
    "all",
    "world",
    "hero",
    "evil",
)

NUMERIC_FIELDS: tuple[str, ...] = (
    "Level",
    "Skill",
    "S.A.Lv",
    "HP",
    "ATK",
    "AR_Lv",
    "SLevel",
    "SSkill",
    "SHP",
    "SATK",
)

INFO1_ONLY_FIELDS: frozenset[str] = frozenset({"AR_Lv"})
INFO2_FIELDS: frozenset[str] = frozenset({"HP", "ATK", "SHP", "SATK", "SLevel", "SSkill"})
SEED_FIELDS: frozenset[str] = frozenset({"SLevel", "SSkill", "SHP", "SATK"})

AR_DROP_EFFECT_KEYS: frozenset[str] = frozenset({
    "coin",
    "flower",
    "seed",
    "ar",
    "point",
    "character_exp",
    "user_exp",
    "community_change",
    "community_update",
})

_VAR_ALIASES: dict[str, str] = {
    "hp": "HP",
    "atk": "ATK",
    "lv": "Level",
    "level": "Level",
    "skl": "Skill",
    "skill": "Skill",
    "sa": "S.A.Lv",
    "sal": "S.A.Lv",
    "salv": "S.A.Lv",
    "sa_lv": "S.A.Lv",
    "s_a_lv": "S.A.Lv",
    "arlv": "AR_Lv",
    "ar_lv": "AR_Lv",
    "slv": "SLevel",
    "slevel": "SLevel",
    "sskl": "SSkill",
    "sskill": "SSkill",
    "shp": "SHP",
    "satk": "SATK",
    "frd": "is_friend",
    "friend": "is_friend",
    "isfriend": "is_friend",
    "is_friend": "is_friend",
}

def _safe_div(a: float, b: float) -> float:
    if b == 0.0:
        raise ValueError("除数不能为零")
    return a / b


def _safe_mod(a: float, b: float) -> float:
    if b == 0.0:
        raise ValueError("取模除数不能为零")
    res = a % b
    return 0.0 if res == 0.0 else res


_BIN_OPS = {
    ast.Add: operator.add,
    ast.Sub: operator.sub,
    ast.Mult: operator.mul,
    ast.Div: _safe_div,
    ast.Mod: _safe_mod,
}

_UNARY_OPS = {
    ast.UAdd: operator.pos,
    ast.USub: operator.neg,
}

_SAFE_FUNCS = {
    "min": min,
    "max": max,
    "abs": abs,
}


def to_number(value: Any, default: float = 0.0) -> float:
    if value is None or value == "" or value is False:
        return default
    if value is True:
        return 1.0
    try:
        return float(str(value).strip())
    except (TypeError, ValueError):
        return default


def normalize_field_name(raw_field: Any) -> str:
    text = str(raw_field or "").strip()
    if not text:
        return ""
    low = text.lower().replace(".", "_")
    if low in ("character", "char", "name"):
        return "character"
    if low in ("ar", "ar_card", "ar_name"):
        return "ar"
    if low in ("ar_effect", "ar_tag"):
        return "ar_effect"
    if low in ("element", "attr", "attribute"):
        return "element"
    if low in ("is_friend", "isfriend", "friend"):
        return "is_friend"
    return _VAR_ALIASES.get(low, text)


def _validate_call_node(node: ast.Call) -> str:
    if not isinstance(node.func, ast.Name):
        raise ValueError("不支持的函数调用形式")
    fn_name = node.func.id.lower()
    if fn_name not in _SAFE_FUNCS or node.keywords:
        raise ValueError(f"仅支持函数: {', '.join(sorted(_SAFE_FUNCS))}")
    if any(isinstance(arg, ast.Starred) for arg in node.args):
        raise ValueError(f"函数 {node.func.id} 不支持解包参数")
    argc = len(node.args)
    if fn_name in ("min", "max"):
        if argc < 2:
            raise ValueError(f"函数 {node.func.id} 至少需要 2 个参数")
    elif fn_name == "abs":
        if argc != 1:
            raise ValueError(f"函数 {node.func.id} 需要且仅需要 1 个参数")
    return fn_name


def _parse_score_ast(expression: str) -> ast.Expression:
    # Normalize embedded newlines/tabs to spaces so whitespace handling matches C# SkipWs().
    normalized = re.sub(r"\s+", " ", expression).strip()
    if re.search(r",\s*\)", normalized):
        raise ValueError("函数参数列表不能以逗号结尾")
    if re.search(r"\b\d+(?:\.\d*)?[eE][+-]?\d+", normalized):
        raise ValueError("不支持科学计数法数字常量")
    try:
        return ast.parse(normalized, mode="eval")
    except SyntaxError as exc:
        raise ValueError(f"公式语法错误: {exc.msg}") from exc


def extract_expression_variables(expression: str) -> set[str]:
    """Parse expression AST and return canonical variable names referenced."""
    expr = str(expression or "").strip()
    if not expr:
        return set()
    tree = _parse_score_ast(expr)
    used: set[str] = set()

    def _visit(node: ast.AST) -> None:
        if isinstance(node, ast.Expression):
            _visit(node.body)
        elif isinstance(node, ast.Constant):
            if not (isinstance(node.value, (int, float)) and not isinstance(node.value, bool)):
                raise ValueError(f"公式仅允许数字常量: {node.value!r}")
        elif isinstance(node, ast.Name):
            canonical = _VAR_ALIASES.get(node.id.lower())
            if canonical is None:
                raise ValueError(f"未知评分变量: {node.id}")
            used.add(canonical)
        elif isinstance(node, ast.UnaryOp):
            if type(node.op) not in _UNARY_OPS:
                raise ValueError(f"不支持的一元运算: {type(node.op).__name__}")
            _visit(node.operand)
        elif isinstance(node, ast.BinOp):
            if type(node.op) not in _BIN_OPS:
                raise ValueError(f"不支持的二元运算: {type(node.op).__name__}")
            _visit(node.left)
            _visit(node.right)
        elif isinstance(node, ast.Call):
            _validate_call_node(node)
            for arg in node.args:
                _visit(arg)
        else:
            raise ValueError(f"公式包含不支持的语法: {type(node).__name__}")

    _visit(tree)
    return used


def eval_score_expression(expression: str, candidate: dict[str, Any]) -> float:
    """Safely evaluate a user arithmetic scoring expression against a candidate dict.

    Unified semantics with C# SupportFormulaEvaluator.Evaluate:
    - Shared 23-entry case-insensitive alias table (including AR_Lv, SA_Lv, S_A_Lv, is_friend).
      Dotted identifiers like S.A.Lv are rejected.
    - Binary operators: +, -, *, /, % (Python floored modulo).
    - Division/modulo by zero and non-finite results raise ValueError.
    - Functions: min/max require >= 2 args; abs requires exactly 1 arg.
    - Empty/whitespace expression raises ValueError.
    """
    expr = str(expression or "").strip()
    if not expr:
        raise ValueError("公式不能为空")
    tree = _parse_score_ast(expr)

    def _eval(node: ast.AST) -> float:
        if isinstance(node, ast.Expression):
            return _eval(node.body)
        if isinstance(node, ast.Constant):
            if isinstance(node.value, (int, float)) and not isinstance(node.value, bool):
                return float(node.value)
            raise ValueError(f"公式仅允许数字常量: {node.value!r}")
        if isinstance(node, ast.Name):
            canonical = _VAR_ALIASES.get(node.id.lower())
            if canonical is None:
                raise ValueError(f"未知评分变量: {node.id}")
            if canonical == "is_friend":
                return 1.0 if candidate.get("is_friend") else 0.0
            val = to_number(candidate.get(canonical))
            if val == 0.0 and canonical in ("ATK", "HP", "Level", "Skill"):
                val = to_number(candidate.get("S" + canonical))
            return val
        if isinstance(node, ast.UnaryOp):
            op_fn = _UNARY_OPS.get(type(node.op))
            if op_fn is None:
                raise ValueError(f"不支持的一元运算: {type(node.op).__name__}")
            return float(op_fn(_eval(node.operand)))
        if isinstance(node, ast.BinOp):
            op_fn = _BIN_OPS.get(type(node.op))
            if op_fn is None:
                raise ValueError(f"不支持的二元运算: {type(node.op).__name__}")
            return float(op_fn(_eval(node.left), _eval(node.right)))
        if isinstance(node, ast.Call):
            fn_name = _validate_call_node(node)
            fn = _SAFE_FUNCS[fn_name]
            args = [_eval(arg) for arg in node.args]
            return float(fn(*args))
        raise ValueError(f"不支持的表达式节点: {type(node).__name__}")

    result = _eval(tree)
    if not math.isfinite(result):
        raise ValueError("公式结果无效")
    return 0.0 if result == 0.0 else float(result)


_STR_EXPR_VARS: dict[str, str] = {
    "char": "character",
    "character": "character",
    "ar": "ar",
    "areff": "ar_effect",
    "elem": "element",
    "element": "element",
}


def _tokenize_filter_expr(expr: str) -> list[tuple[str, str]]:
    tokens: list[tuple[str, str]] = []
    i = 0
    n = len(expr)
    while i < n:
        ch = expr[i]
        if ch.isspace():
            i += 1
            continue
        if ch == "(":
            tokens.append(("LPAREN", "("))
            i += 1
            continue
        if ch == ")":
            tokens.append(("RPAREN", ")"))
            i += 1
            continue
        if ch == "&":
            i += 2 if i + 1 < n and expr[i + 1] == "&" else 1
            tokens.append(("AND", "&&"))
            continue
        if ch == "|":
            i += 2 if i + 1 < n and expr[i + 1] == "|" else 1
            tokens.append(("OR", "||"))
            continue
        if ch == "!":
            if i + 1 < n and expr[i + 1] == "=":
                tokens.append(("OP", "!="))
                i += 2
            elif i + 1 < n and expr[i + 1] == "~":
                tokens.append(("OP", "!~"))
                i += 2
            else:
                tokens.append(("NOT", "!"))
                i += 1
            continue
        if ch == "~":
            if i + 1 < n and expr[i + 1] == "=":
                tokens.append(("OP", "~="))
                i += 2
                continue
            raise ValueError("正则匹配请使用 '~=' 或 '!~'")
        if ch in (">", "<", "="):
            if i + 1 < n and expr[i + 1] == "=":
                tokens.append(("OP", expr[i:i + 2]))
                i += 2
            elif ch == "=":
                tokens.append(("OP", "=="))
                i += 1
            else:
                tokens.append(("OP", ch))
                i += 1
            continue
        if ch in ('"', "'"):
            quote = ch
            i += 1
            buf: list[str] = []
            closed = False
            while i < n:
                if expr[i] == "\\" and i + 1 < n:
                    buf.append(expr[i + 1])
                    i += 2
                    continue
                if expr[i] == quote:
                    closed = True
                    i += 1
                    break
                buf.append(expr[i])
                i += 1
            if not closed:
                raise ValueError("字符串缺少闭合引号")
            tokens.append(("STRING", "".join(buf)))
            continue
        if ch.isdigit():
            start = i
            has_dot = False
            while i < n and (expr[i].isdigit() or (expr[i] == "." and not has_dot)):
                if expr[i] == ".":
                    has_dot = True
                i += 1
            tokens.append(("NUMBER", expr[start:i]))
            continue
        if ch.isalpha() or ch == "_":
            start = i
            while i < n and (expr[i].isalnum() or expr[i] == "_"):
                i += 1
            word = expr[start:i]
            low = word.lower()
            if low == "and":
                tokens.append(("AND", word))
            elif low == "or":
                tokens.append(("OR", word))
            elif low == "not":
                tokens.append(("NOT", word))
            else:
                tokens.append(("IDENT", word))
            continue
        raise ValueError(f"无法识别的字符: {ch!r}")
    tokens.append(("EOF", ""))
    return tokens


def parse_filter_expression_meta(expression: str) -> tuple[set[str], list[tuple[str, str, str]]]:
    """Return (referenced_fields, [(field, op, pattern_or_value), ...]) for planning Info1/Info2 & templates."""
    expr = str(expression or "").strip()
    if not expr:
        return set(), []
    tokens = _tokenize_filter_expr(expr)
    used: set[str] = set()
    str_preds: list[tuple[str, str, str]] = []
    pos = 0

    def cur():
        return tokens[pos]

    def adv():
        nonlocal pos
        t = tokens[pos]
        pos += 1
        return t

    def p_or():
        p_and()
        while cur()[0] == "OR":
            adv()
            p_and()

    def p_and():
        p_not()
        while cur()[0] == "AND":
            adv()
            p_not()

    def p_not():
        if cur()[0] == "NOT":
            adv()
            p_not()
            return
        p_primary()

    def p_primary():
        if cur()[0] == "LPAREN":
            adv()
            p_or()
            if cur()[0] != "RPAREN":
                raise ValueError("缺少右括号 ')'")
            adv()
            return
        if cur()[0] != "IDENT":
            raise ValueError(f"期望字段名，遇到 {cur()[1]!r}")
        ident = adv()[1]
        low = ident.lower()
        if low in _STR_EXPR_VARS:
            fld = _STR_EXPR_VARS[low]
            used.add(fld)
            if cur()[0] != "OP":
                raise ValueError(f"字段 {ident} 缺少运算符")
            op = adv()[1]
            if op not in ("~=", "!~", "==", "!="):
                raise ValueError(f"文本字段 {ident} 不支持运算符 {op!r}")
            if cur()[0] not in ("STRING", "IDENT"):
                raise ValueError(f"字段 {ident} 缺少匹配值")
            val = adv()[1]
            if op in ("~=", "!~"):
                re.compile(val, re.IGNORECASE)
            str_preds.append((fld, op, val))
            return
        if low in _VAR_ALIASES:
            fld = _VAR_ALIASES[low]
            used.add(fld)
            if fld == "is_friend" and cur()[0] != "OP":
                return
            if cur()[0] != "OP":
                raise ValueError(f"数值字段 {ident} 缺少比较符")
            op = adv()[1]
            if op not in (">=", ">", "<=", "<", "==", "!="):
                raise ValueError(f"数值字段 {ident} 不支持运算符 {op!r}")
            if cur()[0] != "NUMBER":
                raise ValueError(f"数值字段 {ident} 缺少数字")
            adv()
            return
        raise ValueError(f"未知字段: {ident}")

    p_or()
    if cur()[0] != "EOF":
        raise ValueError(f"多余符号: {cur()[1]!r}")
    return used, str_preds


def eval_filter_expression(
    expression: str,
    candidate: dict[str, Any],
    ar_data: dict[str, Any] | None = None,
) -> bool:
    """Safely evaluate a custom boolean/regex support filter expression against a candidate."""
    expr = str(expression or "").strip()
    if not expr:
        return True
    tokens = _tokenize_filter_expr(expr)
    pos = 0

    def cur():
        return tokens[pos]

    def adv():
        nonlocal pos
        t = tokens[pos]
        pos += 1
        return t

    def _candidate_str_values(fld: str) -> list[str]:
        if fld == "character":
            cname = str(candidate.get("character_name") or "").strip().lower()
            return [cname] if cname else [""]
        if fld == "ar":
            names: list[str] = []
            ar_info = candidate.get("AR")
            if isinstance(ar_info, dict):
                if ar_info.get("matched") and ar_info.get("name"):
                    names.append(str(ar_info["name"]))
                for n in (ar_info.get("matched_names") or []):
                    if str(n) not in names:
                        names.append(str(n))
            if candidate.get("ar_name") and str(candidate["ar_name"]) not in names:
                names.append(str(candidate["ar_name"]))
            return names or [""]
        if fld == "ar_effect":
            effects: list[str] = []
            ar_map = ar_data if isinstance(ar_data, dict) else {}
            for ar_id in _candidate_str_values("ar"):
                if not ar_id:
                    continue
                eff = (ar_map.get(ar_id) or {}).get("effect") or {}
                if isinstance(eff, dict):
                    for k in eff.keys():
                        sk = str(k).strip().lower()
                        if sk and sk not in effects:
                            effects.append(sk)
            return effects or [""]
        if fld == "element":
            ce = str(candidate.get("element") or "").strip().lower()
            if ce == "god":
                ce = "default"
            return [ce]
        return [""]

    def p_or() -> bool:
        left = p_and()
        while cur()[0] == "OR":
            adv()
            right = p_and()
            left = left or right
        return left

    def p_and() -> bool:
        left = p_not()
        while cur()[0] == "AND":
            adv()
            right = p_not()
            left = left and right
        return left

    def p_not() -> bool:
        if cur()[0] == "NOT":
            adv()
            return not p_not()
        return p_primary()

    def p_primary() -> bool:
        if cur()[0] == "LPAREN":
            adv()
            val = p_or()
            if cur()[0] != "RPAREN":
                raise ValueError("缺少右括号 ')'")
            adv()
            return val
        if cur()[0] != "IDENT":
            raise ValueError(f"期望字段名，遇到 {cur()[1]!r}")
        ident = adv()[1]
        low = ident.lower()

        if low in _STR_EXPR_VARS:
            fld = _STR_EXPR_VARS[low]
            op = adv()[1]
            pattern = adv()[1]
            vals = _candidate_str_values(fld)
            if op in ("~=", "!~"):
                rx = re.compile(pattern, re.IGNORECASE)
                hit = any(bool(rx.search(v)) for v in vals if v)
                return hit if op == "~=" else (not hit)
            hit = any(v.lower() == pattern.lower() for v in vals if v)
            return hit if op == "==" else (not hit)

        if low in _VAR_ALIASES:
            fld = _VAR_ALIASES[low]
            if fld == "is_friend":
                actual = 1.0 if candidate.get("is_friend") else 0.0
                if cur()[0] != "OP":
                    return actual >= 0.5
            else:
                actual = to_number(candidate.get(fld))
                if actual == 0.0 and fld in ("ATK", "HP", "Level", "Skill"):
                    actual = to_number(candidate.get("S" + fld))
            op = adv()[1]
            target = to_number(adv()[1])
            return _compare_numeric(actual, op, target)

        raise ValueError(f"未知字段: {ident}")

    res = p_or()
    if cur()[0] != "EOF":
        raise ValueError(f"多余符号: {cur()[1]!r}")
    return res


def normalize_support_rule(raw_support: dict[str, Any] | None) -> dict[str, Any] | None:
    """Return normalized v2 rule dict if `raw_support` contains a `rule` object; else None."""
    if not isinstance(raw_support, dict):
        return None
    raw_rule = raw_support.get("rule")
    if not isinstance(raw_rule, dict):
        return None

    raw_level = raw_rule.get("search_level")
    search_level: int | str
    if isinstance(raw_level, bool):
        search_level = 1
    elif isinstance(raw_level, int):
        search_level = max(1, min(len(ALL_SUPPORT_TABS), raw_level))
    else:
        s_level = str(raw_level or "preferred").strip().lower()
        if s_level.isdigit():
            search_level = max(1, min(len(ALL_SUPPORT_TABS), int(s_level)))
        elif s_level in ("free", "preferred", "major", "all", "custom"):
            search_level = s_level
        else:
            search_level = "preferred"

    raw_elems = raw_rule.get("search_elements") or []
    search_elements = [
        str(e).strip().lower()
        for e in raw_elems
        if str(e).strip().lower() in ALL_SUPPORT_TABS
    ]

    try:
        max_pages = int(raw_rule.get("max_pages_per_tab") or 4)
    except (TypeError, ValueError):
        max_pages = 4
    max_pages = max(1, min(11, max_pages))

    friend_mode = str(raw_rule.get("friend_mode") or "prefer_friend").strip().lower()
    if friend_mode not in ("prefer_friend", "only_friend", "any"):
        friend_mode = "prefer_friend"

    match_logic = str(raw_rule.get("match_logic") or "AND").strip().upper()
    if match_logic not in ("AND", "OR"):
        match_logic = "AND"

    filters: list[dict[str, Any]] = []
    default_logic = "or" if match_logic == "OR" else "and"
    for idx, item in enumerate(raw_rule.get("filters") or []):
        if not isinstance(item, dict):
            continue
        field = normalize_field_name(item.get("field"))

        try:
            indent = max(0, min(6, int(item.get("indent") or 0)))
        except (TypeError, ValueError):
            indent = 0

        raw_logic = str(item.get("logic") or "").strip().lower()
        if "or" in item or "not" in item:
            is_or = bool(item.get("or"))
            is_not = bool(item.get("not"))
        elif raw_logic in ("is", "and", "or", "not"):
            is_or = raw_logic == "or"
            is_not = raw_logic == "not"
        else:
            is_or = idx > 0 and default_logic == "or"
            is_not = False

        if not field:
            # Pure group node (e.g., standalone `非` or `或` block with indented children)
            if is_or or is_not:
                filters.append({
                    "indent": indent,
                    "or": is_or,
                    "not": is_not,
                    "logic": "not" if is_not else ("or" if is_or else "and"),
                    "field": "",
                    "op": "",
                    "value": "",
                })
            continue

        op = str(item.get("op") or "gte").strip().lower()
        val = item.get("value")
        entry: dict[str, Any] = {
            "indent": indent,
            "or": is_or,
            "not": is_not,
            "logic": "not" if is_not else ("or" if is_or else ("is" if idx == 0 else "and")),
            "field": field,
            "op": op,
            "value": val,
        }
        if field == "character":
            entry["value"] = str(val or "").strip().lower()
            try:
                vid = int(str(item.get("variant_id") or "0").strip() or 0)
            except (TypeError, ValueError):
                vid = 0
            if vid > 0:
                entry["variant_id"] = vid
            elem = str(item.get("element") or "").strip().lower()
            if elem:
                entry["element"] = elem
            if not entry["value"]:
                continue
        elif field == "ar":
            entry["value"] = str(val or "").strip()
            if not entry["value"]:
                continue
        elif field == "ar_effect":
            entry["value"] = str(val or "").strip().lower()
            if not entry["value"]:
                continue
        elif field == "element":
            entry["value"] = str(val or "").strip().lower()
            if not entry["value"]:
                continue
        elif field == "is_friend":
            if val is None or val == "":
                entry["value"] = True
            else:
                entry["value"] = bool(val) if not isinstance(val, str) else val.strip().lower() in ("1", "true", "yes")
        else:
            if val in (None, ""):
                continue
            entry["value"] = to_number(val)
        filters.append(entry)

    custom_filter = bool(raw_rule.get("custom_filter"))
    filter_expression = str(raw_rule.get("filter_expression") or "").strip()

    # If custom filter expression or OR/NOT branching is used, avoid short-circuiting card enrichment
    if (custom_filter and filter_expression) or any(f.get("or") or f.get("not") for f in filters):
        match_logic = "OR"

    raw_sort = raw_rule.get("sort") if isinstance(raw_rule.get("sort"), dict) else {}
    sort_mode = str(raw_sort.get("mode") or raw_sort.get("preset") or "atk").strip().lower()
    sort_expr = str(raw_sort.get("expression") or "").strip()
    raw_weights = raw_sort.get("weights") if isinstance(raw_sort.get("weights"), dict) else {}
    weights = {normalize_field_name(k): to_number(v) for k, v in raw_weights.items() if normalize_field_name(k)}
    descending = bool(raw_sort.get("descending", True))

    fallback = str(raw_rule.get("fallback") or "highest_atk").strip().lower()
    if fallback not in ("best_score", "highest_atk", "best_partial", "first", "fail"):
        fallback = "highest_atk"

    return {
        "search_level": search_level,
        "search_elements": search_elements,
        "max_pages_per_tab": max_pages,
        "friend_mode": friend_mode,
        "match_logic": match_logic,
        "custom_filter": custom_filter,
        "filter_expression": filter_expression,
        "filters": filters,
        "sort": {
            "mode": sort_mode,
            "expression": sort_expr,
            "weights": weights,
            "descending": descending,
        },
        "fallback": fallback,
    }


def extract_referenced_fields(rule: dict[str, Any] | None) -> set[str]:
    """Parse rule filters, custom filter AST/expression, sort formula AST, and modes to return canonical fields."""
    if not isinstance(rule, dict):
        return set()
    referenced: set[str] = set()

    if str(rule.get("friend_mode") or "").strip().lower() == "only_friend":
        referenced.add("is_friend")

    if rule.get("custom_filter") and rule.get("filter_expression"):
        try:
            used_fields, _ = parse_filter_expression_meta(rule["filter_expression"])
            referenced.update(used_fields)
        except ValueError:
            pass
    else:
        for f in rule.get("filters") or []:
            if not isinstance(f, dict):
                continue
            fld = normalize_field_name(f.get("field"))
            if fld:
                referenced.add(fld)

    sort_cfg = rule.get("sort") if isinstance(rule.get("sort"), dict) else {}
    mode = str(sort_cfg.get("mode") or sort_cfg.get("preset") or "atk").strip().lower()
    if mode == "atk":
        referenced.add("ATK")
    elif mode == "hp":
        referenced.add("HP")
    elif mode in ("level", "lv"):
        referenced.add("Level")
    elif mode in ("skill", "skl"):
        referenced.add("Skill")
    elif mode in ("sa_lv", "s.a.lv", "sa", "sal", "salv", "s_a_lv"):
        referenced.add("S.A.Lv")
    elif mode in ("ar_lv", "arlv"):
        referenced.add("AR_Lv")
    elif mode == "hp_plus_atk":
        referenced.update({"HP", "ATK"})
    elif mode == "composite":
        referenced.update({"Level", "Skill", "S.A.Lv", "HP", "ATK"})
    elif mode == "weighted":
        for k, w in (sort_cfg.get("weights") or {}).items():
            if to_number(w) != 0.0:
                nf = normalize_field_name(k)
                if nf:
                    referenced.add(nf)
    elif mode == "expression" and sort_cfg.get("expression"):
        try:
            referenced.update(extract_expression_variables(sort_cfg["expression"]))
        except ValueError:
            referenced.add("ATK")

    if str(rule.get("fallback") or "").strip().lower() == "highest_atk":
        referenced.add("ATK")

    return referenced


def required_info_views(rule: dict[str, Any]) -> tuple[bool, bool, bool]:
    """Return (needs_info1, needs_info2, needs_seed) based on fields referenced by rule."""
    referenced = extract_referenced_fields(rule)
    needs_info1 = bool(referenced & INFO1_ONLY_FIELDS)
    needs_info2 = bool(referenced & INFO2_FIELDS) or not needs_info1
    needs_seed = bool(referenced & SEED_FIELDS)
    return needs_info1, needs_info2, needs_seed


def extract_target_characters(rule: dict[str, Any], char_data: dict[str, Any] | None = None) -> list[dict[str, Any]]:
    """Extract character filter targets from rule (simple filters or custom regex expression)."""
    targets: list[dict[str, Any]] = []
    seen_keys: set[tuple[str, int]] = set()

    def _append_char(name: str, variant_id: int = 0, elem: str = "") -> None:
        key = (name, variant_id)
        if not name or key in seen_keys:
            return
        seen_keys.add(key)
        elements: list[str] = []
        if elem:
            elements.append(elem)
        elif isinstance(char_data, dict):
            cmap = char_data.get(name, {})
            if isinstance(cmap, dict):
                if variant_id > 0:
                    info = cmap.get(f"{variant_id:02d}", {})
                    if isinstance(info, dict) and info.get("element"):
                        elements.append(str(info["element"]).strip().lower())
                else:
                    for info in cmap.values():
                        if isinstance(info, dict) and info.get("element"):
                            ce = str(info["element"]).strip().lower()
                            if ce not in elements:
                                elements.append(ce)
        targets.append({
            "name": name,
            "variant_id": variant_id,
            "elements": elements,
        })

    if rule.get("custom_filter") and rule.get("filter_expression"):
        try:
            _, preds = parse_filter_expression_meta(rule["filter_expression"])
        except ValueError:
            preds = []
        for fld, op, pat in preds:
            if fld != "character":
                continue
            if op in ("==", "!="):
                _append_char(pat.strip().lower())
            elif op in ("~=", "!~") and isinstance(char_data, dict):
                rx = re.compile(pat, re.IGNORECASE)
                for cname in char_data.keys():
                    if rx.search(str(cname)):
                        _append_char(str(cname).strip().lower())
        return targets

    for f in rule.get("filters") or []:
        if f.get("field") != "character":
            continue
        if f.get("not") or str(f.get("logic") or "and").strip().lower() == "not":
            continue
        name = str(f.get("value") or "").strip().lower()
        if not name:
            continue
        variant_id = int(f.get("variant_id") or 0)
        elem = str(f.get("element") or "").strip().lower()
        _append_char(name, variant_id, elem)
    return targets


def resolve_ar_filter_names(rule: dict[str, Any], ar_data: dict[str, Any] | None = None) -> set[str]:
    """Resolve all concrete AR template names required by `ar` or `ar_effect` filters (or custom regex)."""
    ar_names: set[str] = set()
    ar_data = ar_data if isinstance(ar_data, dict) else {}

    if rule.get("custom_filter") and rule.get("filter_expression"):
        try:
            _, preds = parse_filter_expression_meta(rule["filter_expression"])
        except ValueError:
            preds = []
        for fld, op, pat in preds:
            if fld == "ar":
                if op in ("==", "!="):
                    if pat.strip():
                        ar_names.add(pat.strip())
                elif op in ("~=", "!~"):
                    rx = re.compile(pat, re.IGNORECASE)
                    for ar_id in ar_data.keys():
                        if rx.search(str(ar_id)):
                            ar_names.add(str(ar_id))
            elif fld == "ar_effect":
                rx = re.compile(pat, re.IGNORECASE) if op in ("~=", "!~") else None
                for ar_id, info in ar_data.items():
                    if not isinstance(info, dict):
                        continue
                    eff = info.get("effect") or {}
                    if not isinstance(eff, dict):
                        continue
                    for k in eff.keys():
                        sk = str(k).strip().lower()
                        if (rx and rx.search(sk)) or (not rx and sk == pat.strip().lower()):
                            ar_names.add(str(ar_id))
                            break
        return ar_names

    for f in rule.get("filters") or []:
        fld = f.get("field")
        if fld == "ar":
            val = str(f.get("value") or "").strip()
            if val:
                ar_names.add(val)
        elif fld == "ar_effect":
            eff_key = str(f.get("value") or "").strip().lower()
            for ar_id, info in ar_data.items():
                if not isinstance(info, dict):
                    continue
                eff = info.get("effect") or {}
                if not isinstance(eff, dict) or not eff:
                    continue
                if eff_key in ("any", "any_drop", "drop"):
                    if any(k in AR_DROP_EFFECT_KEYS for k in eff.keys()):
                        ar_names.add(ar_id)
                elif eff_key in eff:
                    ar_names.add(ar_id)
    return ar_names


def plan_search_tabs(
    rule: dict[str, Any],
    char_data: dict[str, Any] | None = None,
    preferred_element: str | None = None,
) -> list[str]:
    """Return ordered, deduplicated list of support attribute tabs to scan."""
    level = rule.get("search_level", "preferred")
    target_elems: list[str] = []
    for t in extract_target_characters(rule, char_data):
        for e in t.get("elements") or []:
            tab = "default" if e == "god" else e
            if tab in ALL_SUPPORT_TABS and tab not in target_elems:
                target_elems.append(tab)
    for f in rule.get("filters") or []:
        if f.get("field") == "element" and not f.get("not") and str(f.get("logic") or "and").strip().lower() != "not":
            e = str(f.get("value") or "").strip().lower()
            tab = "default" if e == "god" else e
            if tab in ALL_SUPPORT_TABS and tab not in target_elems:
                target_elems.append(tab)

    pref = None
    if preferred_element:
        pe = "default" if preferred_element == "god" else str(preferred_element).strip().lower()
        if pe in ALL_SUPPORT_TABS:
            pref = pe

    tabs: list[str] = []

    def _add(tab: str) -> None:
        if tab in ALL_SUPPORT_TABS and tab not in tabs:
            tabs.append(tab)

    if isinstance(level, int):
        count = max(1, min(len(ALL_SUPPORT_TABS), level))
        for e in ALL_SUPPORT_TABS[:count]:
            _add(e)
    elif level == "free":
        _add("default")
    elif level == "custom":
        for e in rule.get("search_elements") or []:
            _add("default" if e == "god" else e)
        if not tabs:
            _add("default")
    elif level == "preferred":
        if target_elems:
            _add("default")
            for e in target_elems:
                _add(e)
        else:
            if pref:
                _add(pref)
            _add("default")
    elif level == "major":
        _add("default")
        for e in target_elems:
            _add(e)
        if pref:
            _add(pref)
        for e in MAJOR_SUPPORT_TABS:
            _add(e)
    else:  # "all"
        _add("default")
        for e in target_elems:
            _add(e)
        if pref:
            _add(pref)
        for e in ALL_SUPPORT_TABS:
            _add(e)

    return tabs


def _compare_numeric(actual: float, op: str, target: float) -> bool:
    if op in ("gte", ">="):
        return actual >= target
    if op in ("gt", ">"):
        return actual > target
    if op in ("lte", "<="):
        return actual <= target
    if op in ("lt", "<"):
        return actual < target
    if op in ("eq", "==", "="):
        return actual == target
    if op in ("ne", "!="):
        return actual != target
    return actual >= target


def evaluate_filter(
    candidate: dict[str, Any],
    flt: dict[str, Any],
    ar_data: dict[str, Any] | None = None,
) -> bool:
    field = flt.get("field")
    op = str(flt.get("op") or "gte").lower()
    val = flt.get("value")

    if field == "character":
        cname = str(candidate.get("character_name") or "").strip().lower()
        cid = int(to_number(candidate.get("character_id"), 0))
        want_name = str(val or "").strip().lower()
        want_vid = int(flt.get("variant_id") or 0)
        if not cname or cname != want_name:
            return False
        if want_vid > 0 and cid > 0 and cid != want_vid:
            return False
        return True

    if field == "ar":
        want_ar = str(val or "").strip()
        ar_info = candidate.get("AR")
        if isinstance(ar_info, dict):
            if ar_info.get("matched") and str(ar_info.get("name") or "") == want_ar:
                return True
            matched_set = ar_info.get("matched_names") or []
            return want_ar in matched_set
        return str(candidate.get("ar_name") or "") == want_ar

    if field == "ar_effect":
        eff_key = str(val or "").strip().lower()
        ar_data = ar_data if isinstance(ar_data, dict) else {}
        matched_names: set[str] = set()
        ar_info = candidate.get("AR")
        if isinstance(ar_info, dict):
            if ar_info.get("matched") and ar_info.get("name"):
                matched_names.add(str(ar_info["name"]))
            for n in (ar_info.get("matched_names") or []):
                matched_names.add(str(n))
        if candidate.get("ar_name"):
            matched_names.add(str(candidate["ar_name"]))
        for ar_id in matched_names:
            eff = (ar_data.get(ar_id) or {}).get("effect") or {}
            if not isinstance(eff, dict):
                continue
            if eff_key in ("any", "any_drop", "drop"):
                if any(k in AR_DROP_EFFECT_KEYS for k in eff.keys()):
                    return True
            elif eff_key in eff:
                return True
        return False

    if field == "element":
        ce = str(candidate.get("element") or "").strip().lower()
        want_e = str(val or "").strip().lower()
        if want_e == "god":
            want_e = "default"
        if ce == "god":
            ce = "default"
        return ce == want_e

    if field == "is_friend":
        return bool(candidate.get("is_friend")) == bool(val)

    if field in NUMERIC_FIELDS:
        actual = to_number(candidate.get(field))
        if actual == 0.0 and field in ("ATK", "HP", "Level", "Skill"):
            actual = to_number(candidate.get("S" + field))
        return _compare_numeric(actual, op, to_number(val))

    return True


def score_candidate(candidate: dict[str, Any], rule: dict[str, Any]) -> float:
    sort_cfg = rule.get("sort") or {}
    mode = str(sort_cfg.get("mode") or "atk").lower()
    atk = to_number(candidate.get("ATK")) or to_number(candidate.get("SATK"))
    hp = to_number(candidate.get("HP")) or to_number(candidate.get("SHP"))
    lv = to_number(candidate.get("Level")) or to_number(candidate.get("SLevel"))
    skill = to_number(candidate.get("Skill")) or to_number(candidate.get("SSkill"))
    sa = to_number(candidate.get("S.A.Lv"))
    ar_lv = to_number(candidate.get("AR_Lv"))

    if mode == "atk":
        val = atk
    elif mode == "hp":
        val = hp
    elif mode == "level":
        val = lv
    elif mode == "skill":
        val = skill
    elif mode in ("sa_lv", "s.a.lv"):
        val = sa
    elif mode in ("ar_lv", "arlv"):
        val = ar_lv
    elif mode == "hp_plus_atk":
        val = hp + atk
    elif mode == "weighted":
        weights = sort_cfg.get("weights") or {}
        val = (
            to_number(weights.get("ATK")) * atk
            + to_number(weights.get("HP")) * hp
            + to_number(weights.get("Level")) * lv
            + to_number(weights.get("Skill")) * skill
            + to_number(weights.get("S.A.Lv")) * sa
            + to_number(weights.get("AR_Lv")) * ar_lv
        )
    elif mode == "expression" and sort_cfg.get("expression"):
        try:
            val = eval_score_expression(sort_cfg["expression"], candidate)
        except ValueError:
            val = atk
    else:  # composite
        val = lv * 100.0 + atk + skill * 10.0 + sa * 200.0 + hp * 0.2

    return val if sort_cfg.get("descending", True) else -val


def build_filter_tree(filters: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Build an unambiguous Python-indentation tree from flat filter entries."""
    roots: list[dict[str, Any]] = []
    stack: list[tuple[int, dict[str, Any]]] = []
    for item in filters:
        try:
            indent = max(0, int(item.get("indent") or 0))
        except (TypeError, ValueError):
            indent = 0
        node: dict[str, Any] = {"item": item, "children": []}
        while stack and stack[-1][0] >= indent:
            stack.pop()
        if stack:
            stack[-1][1]["children"].append(node)
        else:
            roots.append(node)
        stack.append((indent, node))
    return roots


def _eval_filter_node(
    node: dict[str, Any],
    candidate: dict[str, Any],
    ar_data: dict[str, Any] | None,
) -> tuple[bool, int]:
    """Evaluate a tree node; returns (matched, passed_leaf_count)."""
    item = node["item"]
    children = node["children"]
    has_cond = bool(item.get("field"))
    is_not = bool(item.get("not"))

    if has_cond:
        raw_ok = evaluate_filter(candidate, item, ar_data)
        self_val = (not raw_ok) if is_not else raw_ok
        passed = 1 if self_val else 0
        if not children:
            return self_val, passed
        if bool(children[0]["item"].get("or")):
            combined = self_val
            for ch in children:
                cv, cp = _eval_filter_node(ch, candidate, ar_data)
                passed += cp
                combined = (combined or cv) if ch["item"].get("or") else (combined and cv)
            return combined, passed
        child_ok, child_passed = _eval_filter_block(children, candidate, ar_data)
        return (self_val and child_ok), (passed + child_passed)

    # Pure group header (e.g., standalone `非` / `或` wrapping indented children)
    if not children:
        return True, 0
    child_ok, child_passed = _eval_filter_block(children, candidate, ar_data)
    res = (not child_ok) if is_not else child_ok
    return res, child_passed


def _eval_filter_block(
    nodes: list[dict[str, Any]],
    candidate: dict[str, Any],
    ar_data: dict[str, Any] | None,
) -> tuple[bool, int]:
    acc: bool | None = None
    total_passed = 0
    for node in nodes:
        val, passed = _eval_filter_node(node, candidate, ar_data)
        total_passed += passed
        if acc is None:
            acc = val
        elif bool(node["item"].get("or")):
            acc = acc or val
        else:
            acc = acc and val
    return (True if acc is None else acc), total_passed


def evaluate_filter_tree(
    candidate: dict[str, Any],
    filters: list[dict[str, Any]],
    ar_data: dict[str, Any] | None = None,
) -> tuple[bool, int]:
    """Evaluate an indented list of normalized filter blocks against a candidate."""
    if not filters:
        return True, 0
    roots = build_filter_tree(filters)
    return _eval_filter_block(roots, candidate, ar_data)


def select_best_by_rule(
    candidates: list[dict[str, Any]],
    rule: dict[str, Any],
    ar_data: dict[str, Any] | None = None,
) -> tuple[dict[str, Any] | None, str]:
    """Filter and rank candidates using a v2 rule. Returns (best_candidate, reason)."""
    if not candidates:
        return None, "无可用助战候选"

    filters = list(rule.get("filters") or [])
    use_custom_expr = bool(rule.get("custom_filter")) and bool(rule.get("filter_expression"))
    custom_expr = str(rule.get("filter_expression") or "").strip()
    friend_mode = rule.get("friend_mode", "prefer_friend")
    fallback = rule.get("fallback", "highest_atk")

    evaluated: list[tuple[dict[str, Any], bool, int, float, int]] = []
    for cand in candidates:
        if friend_mode == "only_friend" and not cand.get("is_friend"):
            friend_ok = False
        else:
            friend_ok = True

        if use_custom_expr:
            try:
                filters_ok = eval_filter_expression(custom_expr, cand, ar_data)
            except ValueError:
                filters_ok = False
            passed_count = 1 if filters_ok else 0
        else:
            filters_ok, passed_count = evaluate_filter_tree(cand, filters, ar_data)

        matched = friend_ok and filters_ok
        sc = score_candidate(cand, rule)
        friend_tie = 1 if (friend_mode == "prefer_friend" and cand.get("is_friend")) else 0
        evaluated.append((cand, matched, passed_count + (1 if friend_ok else 0), sc, friend_tie))

    matched_items = [row for row in evaluated if row[1]]
    if matched_items:
        # Higher score first; tie-break by friend preference, then earlier scan order
        best = max(matched_items, key=lambda r: (r[3], r[4]))
        return best[0], f"命中规则（评分={best[3]:.1f}，共 {len(matched_items)}/{len(candidates)} 个符合）"

    if fallback == "fail":
        return None, f"未找到符合助战规则的候选（共扫描 {len(candidates)} 个）"

    if fallback == "first":
        return candidates[0], "无完全匹配，已兜底选取首位助战"

    if fallback == "best_score":
        best = max(evaluated, key=lambda r: (r[3], r[4]))
        return best[0], f"无完全匹配，已按排序规则兜底选取最优（评分={best[3]:.1f}）"

    if fallback == "best_partial":
        best = max(evaluated, key=lambda r: (r[2], r[3], r[4]))
        return best[0], f"无完全匹配，按最接近条件兜底（满足 {best[2]} 项，评分={best[3]:.1f}）"

    # fallback == "highest_atk"
    best_cand = max(
        candidates,
        key=lambda c: (
            to_number(c.get("ATK")) or to_number(c.get("SATK")),
            to_number(c.get("Level")) or to_number(c.get("SLevel")),
        ),
    )
    return best_cand, "无完全匹配，已兜底选取最高 ATK 助战"

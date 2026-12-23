from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from types import SimpleNamespace
import json
import re
import time
import unicodedata
from utils import logger, timeout_mgr, match_mgr, act_mgr, data_io, proj_path, info_share, ActionContext

try:
    import numpy as np
except (ImportError, ModuleNotFoundError):
    np = None

try:
    from utils import tiny_ocr_ctypes
except (ImportError, ModuleNotFoundError):
    tiny_ocr_ctypes = None


def _load_perf_telemetry():
    try:
        from utils import perf_telemetry as _pt
        return _pt
    except (ImportError, ModuleNotFoundError):
        pass
    import sys as _sys
    for _mod_name in ("utils.perf_telemetry", "perf_telemetry"):
        _existing = _sys.modules.get(_mod_name)
        if _existing is not None:
            return _existing
    try:
        import importlib.util as _ilu
        from pathlib import Path as _Path
        _pt_path = _Path(__file__).resolve().parents[2] / "utils" / "perf_telemetry.py"
        if _pt_path.is_file():
            _spec = _ilu.spec_from_file_location("utils.perf_telemetry", _pt_path)
            if _spec is not None and _spec.loader is not None:
                _mod = _ilu.module_from_spec(_spec)
                _sys.modules["utils.perf_telemetry"] = _mod
                _spec.loader.exec_module(_mod)
                return _mod
    except Exception:
        pass
    return None


perf_telemetry = _load_perf_telemetry()


class _NoopSpan:
    def set(self, **_kwargs):
        return self

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc_val, exc_tb):
        return False


def _perf_span(stage: str, *, backend: str = "", **meta):
    if perf_telemetry is not None:
        return perf_telemetry.span(stage, backend=backend, **meta)
    return _NoopSpan()

try:
    from utils.resource_repo import CONFIRM_BACK_MARKERS
except (ImportError, ModuleNotFoundError):
    CONFIRM_BACK_MARKERS = {
        "jp": ["OK", "戻る"],
        "cn": ["确定", "返回"],
        "tw": ["OK", "返回"],
        "en": ["OK", "Back"],
    }


AP_PRIORITY = ("Mini", "Half", "All")
DEFAULT_RESTORE_AP = {
    "Mini": 10,
    "Half": 36,
    "All": 72,
}
ITEM_DISPLAY_NAMES = {
    "Mini": "微体力",
    "Half": "半体力",
    "All": "全体力",
    "Ranpoil": "灯油(DP)",
}
DIALOG_OCR_ROI = [260, 130, 820, 490]
ROW_MERGE_Y_TOLERANCE = 30
RESTORED_AP_KEY = "RestoredAP"
STAMINA_TINY_ROW_ROIS = (
    [470, 236, 440, 38],
    [470, 324, 440, 38],
    [470, 412, 440, 38],
    [470, 500, 440, 38],
)
STAMINA_TINY_BATCH_WIDTH = 480
STAMINA_TINY_MIN_CONF = 0.70

_STONE_MARKERS = (
    "转光石",
    "轉光石",
    "転光石",
    "transient stone",
    "transientstone",
)
_STONE_WORD_RE = re.compile(r"\bstone\b", re.IGNORECASE)
_MINI_MARKERS = (
    "微体力",
    "微體力",
    "小体力",
    "小體力",
    "スタミナミニ",
    "ミニ",
    "minor",
    "mini",
)
_HALF_MARKERS = (
    "半体力",
    "半體力",
    "中体力",
    "中體力",
    "スタミナハーフ",
    "ハーフ",
    "major",
    "half",
)
_ALL_MARKERS = (
    "全体力",
    "全體力",
    "大体力",
    "大體力",
    "全回復",
    "フル",
    "スタミナドリンク",
    "stamina drink",
    "stamina potion",
    "full",
)

_RESTORE_PLUS_RE = re.compile(r"\+\s*(\d+)")
_RESTORE_LABEL_RE = re.compile(r"(?:体力|體力|スタミナ|stamina|ap)\s*(?:を|[:：])?\s*\+?\s*(\d+)", re.IGNORECASE)
_RESTORE_RECOVER_RE = re.compile(r"\brecover\s*\+?\s*(\d+)", re.IGNORECASE)

_REMAINING_PATTERNS = (
    re.compile(r"(?:剩余|剩餘|残り|残|余)\s*[:：]?\s*(\d+)"),
    re.compile(r"(\d+)\s*(?:left|remaining)\b", re.IGNORECASE),
    re.compile(r"\b(?:left|remaining)\s*[:：]?\s*(\d+)", re.IGNORECASE),
    re.compile(r"\(\s*[xX×]?\s*(\d+)\s*(?:个|個|本)?\s*\)"),
)


def _safe_nonneg_int(value, default: int = 0) -> int:
    if isinstance(value, bool) or value is None:
        return default
    if isinstance(value, int):
        return value if value >= 0 else default
    if isinstance(value, float):
        iv = int(value)
        return iv if iv >= 0 else default
    text = str(value).strip()
    if not text:
        return default
    try:
        iv = int(text)
    except ValueError:
        return default
    return iv if iv >= 0 else default


def _normalize_box(box) -> list[int] | None:
    if box is None:
        return None
    try:
        coords = [int(box[i]) for i in range(4)]
    except (TypeError, IndexError, ValueError):
        return None
    if coords[2] <= 0 or coords[3] <= 0:
        return None
    return coords


def _join_row_texts(parts: list[str]) -> str:
    merged = ""
    for part in parts:
        piece = (part or "").strip()
        if not piece:
            continue
        if merged and merged[-1].isascii() and merged[-1].isalnum() and piece[0].isascii() and piece[0].isalnum():
            merged += " " + piece
        else:
            merged += piece
    return merged


def _group_ocr_rows(results) -> list[dict]:
    """将同一水平行被 OCR 拆散的文字块合并为完整选项行与联合点击框。"""
    entries = []
    unboxed = []
    for item in results or []:
        if isinstance(item, str):
            text = item
            box = None
        else:
            text = getattr(item, "text", "") or ""
            box = _normalize_box(getattr(item, "box", None))
        if not text.strip():
            continue
        if box is None:
            unboxed.append({"text": text.strip(), "box": None})
        else:
            y_center = box[1] + box[3] / 2.0
            entries.append((y_center, box[0], text, box))

    entries.sort(key=lambda row: (row[0], row[1]))
    clusters: list[dict] = []
    for y_center, x_left, text, box in entries:
        placed = False
        for cluster in clusters:
            if abs(y_center - cluster["y_center"]) <= ROW_MERGE_Y_TOLERANCE:
                cluster["items"].append((x_left, text, box))
                n = len(cluster["items"])
                cluster["y_center"] = (cluster["y_center"] * (n - 1) + y_center) / n
                placed = True
                break
        if not placed:
            clusters.append({"y_center": y_center, "items": [(x_left, text, box)]})

    rows = []
    for cluster in sorted(clusters, key=lambda c: c["y_center"]):
        items = sorted(cluster["items"], key=lambda it: it[0])
        min_x = min(it[2][0] for it in items)
        min_y = min(it[2][1] for it in items)
        max_x = max(it[2][0] + it[2][2] for it in items)
        max_y = max(it[2][1] + it[2][3] for it in items)
        rows.append({
            "text": _join_row_texts([it[1] for it in items]),
            "box": [min_x, min_y, max_x - min_x, max_y - min_y],
        })
    rows.extend(unboxed)
    return rows


def classify_potion_row(text: str) -> str | None:
    """识别弹窗选项行所属体力药类别；转光石与标题行一律返回 None。"""
    norm = unicodedata.normalize("NFKC", text or "").strip()
    if not norm:
        return None
    low = norm.lower()
    if any(marker in low for marker in _STONE_MARKERS) or _STONE_WORD_RE.search(low):
        return None
    if any(marker in low for marker in _MINI_MARKERS):
        return "Mini"
    if any(marker in low for marker in _HALF_MARKERS):
        return "Half"
    if any(marker in low for marker in _ALL_MARKERS):
        return "All"
    return None


def parse_restore_ap(text: str) -> int | None:
    """从单行 OCR 文本解析单瓶恢复体力值（如 +10 / +36 / +72）。"""
    norm = unicodedata.normalize("NFKC", text or "")
    for pattern in (_RESTORE_PLUS_RE, _RESTORE_LABEL_RE, _RESTORE_RECOVER_RE):
        match = pattern.search(norm)
        if match:
            val = int(match.group(1))
            if val > 0:
                return val
    return None


def parse_remaining_count(text: str) -> int | None:
    """从单行 OCR 文本解析药水剩余数量（支持简中/繁中/日文/英文）。"""
    norm = unicodedata.normalize("NFKC", text or "")
    for pattern in _REMAINING_PATTERNS:
        match = pattern.search(norm)
        if match:
            return max(0, int(match.group(1)))
    return None


def parse_stamina_dialog(ocr_results) -> dict[str, dict]:
    """解析体力不足弹窗中的微/半/全体力药库存、单瓶恢复量与点击框（绝不包含转光石）。"""
    parsed: dict[str, dict] = {}
    for row in _group_ocr_rows(ocr_results):
        item = classify_potion_row(row["text"])
        if item is None:
            continue
        restore_ap = parse_restore_ap(row["text"])
        remaining = parse_remaining_count(row["text"])
        parsed[item] = {
            "item": item,
            "present": True,
            "restore_ap": restore_ap,
            "remaining": remaining if remaining is not None else 0,
            "box": row["box"],
            "text": row["text"],
        }

    all_ap = parsed.get("All", {}).get("restore_ap")
    half_ap = parsed.get("Half", {}).get("restore_ap")
    fallback_restore = {
        "Mini": DEFAULT_RESTORE_AP["Mini"],
        "Half": max(1, all_ap // 2) if all_ap else DEFAULT_RESTORE_AP["Half"],
        "All": half_ap * 2 if half_ap else DEFAULT_RESTORE_AP["All"],
    }

    inventory: dict[str, dict] = {}
    for item in AP_PRIORITY:
        entry = parsed.get(item)
        if entry is None:
            inventory[item] = {
                "item": item,
                "present": False,
                "restore_ap": fallback_restore[item],
                "remaining": 0,
                "box": None,
                "text": "",
            }
        else:
            if not entry["restore_ap"]:
                entry["restore_ap"] = fallback_restore[item]
            inventory[item] = entry
    return inventory


def _is_stone_row_text(text: str) -> bool:
    norm = unicodedata.normalize("NFKC", text or "").strip().lower()
    if not norm:
        return False
    return any(marker in norm for marker in _STONE_MARKERS) or bool(_STONE_WORD_RE.search(norm))


def try_scan_stamina_dialog_tiny(
    image,
    lang: str = "cn",
    engine=None,
    min_conf: float = STAMINA_TINY_MIN_CONF,
) -> dict[str, dict] | None:
    """CN stamina popup fast-path via single recognize_batch_bgr; returns None on any anomaly to fallback."""
    if lang != "cn":
        return None
    if (
        np is None
        or not isinstance(image, np.ndarray)
        or image.ndim != 3
        or image.shape != (720, 1280, 3)
        or image.dtype != np.uint8
    ):
        return None
    try:
        if engine is None:
            if tiny_ocr_ctypes is None:
                return None
            engine = tiny_ocr_ctypes.try_get_engine(max_w=560)
            if engine is None:
                return None
        crops = [image[y : y + h, x : x + w] for x, y, w, h in STAMINA_TINY_ROW_ROIS]
        batch_results = engine.recognize_batch_bgr(
            crops,
            width=STAMINA_TINY_BATCH_WIDTH,
            digit_only=False,
        )
        if not batch_results or len(batch_results) != len(STAMINA_TINY_ROW_ROIS):
            return None

        synthetic_items = []
        seen_potions: set[str] = set()
        saw_stone = False
        for roi, item in zip(STAMINA_TINY_ROW_ROIS, batch_results):
            text, conf = item
            cleaned = str(text or "").strip()
            if not cleaned or conf is None or float(conf) < min_conf:
                return None
            if _is_stone_row_text(cleaned):
                saw_stone = True
            else:
                kind = classify_potion_row(cleaned)
                if kind is None or kind in seen_potions:
                    return None
                if parse_restore_ap(cleaned) is None or parse_remaining_count(cleaned) is None:
                    return None
                seen_potions.add(kind)
            synthetic_items.append(SimpleNamespace(text=cleaned, box=list(roi)))

        if not saw_stone or seen_potions != set(AP_PRIORITY):
            return None

        inventory = parse_stamina_dialog(synthetic_items)
        if not all(inventory[k]["present"] for k in AP_PRIORITY):
            return None
        if not (
            inventory["All"]["restore_ap"]
            >= inventory["Half"]["restore_ap"]
            >= inventory["Mini"]["restore_ap"]
            > 0
        ):
            return None
        return inventory
    except Exception as exc:
        logger.debug(f"CombatDrink Tiny DLL 直读失败，回退 UtilsOCR: {exc}")
        return None


@AgentServer.custom_action("CombatDrink")
class CombatDrink(CustomAction):
    def __init__(self):
        super().__init__()
        self.all_res = {}
        self.last_fingerprint = []
        self.DATA_PATH = proj_path.AUTO_COMBAT_DIR
        self.IGNORE_LIST = info_share.IGNORE_LIST
        self.DRINK_ITEMS = {
            "All": "apRecoveryAll.png",
            "Half": "apRecoveryHalf.png",
            "Mini": "apRecoveryMini.png",
        }
        self._active_context = None

    def _session(self, context=None):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    @property
    def drink_times(self):
        return self._session(self._active_context).drink_times

    def _get_restored_ap(self, context=None) -> int:
        drinks = self._session(context or self._active_context).drink_times
        return _safe_nonneg_int(drinks.get(RESTORED_AP_KEY, 0), 0)

    def _record_use(self, item, context=None, restore_ap: int | None = None):
        drinks = self._session(context or self._active_context).drink_times
        drinks[item] = drinks.get(item, 0) + 1
        if restore_ap is not None and restore_ap > 0:
            drinks[RESTORED_AP_KEY] = _safe_nonneg_int(drinks.get(RESTORED_AP_KEY, 0), 0) + int(restore_ap)

    @staticmethod
    def _parse_action_param(raw_param) -> dict:
        if isinstance(raw_param, dict):
            return dict(raw_param)
        if not raw_param:
            return {}
        try:
            parsed = json.loads(raw_param)
        except (TypeError, ValueError):
            logger.warning(f"无法解析体力补给参数，已安全回退为不使用: {raw_param!r}")
            return {}
        return parsed if isinstance(parsed, dict) else {}

    @staticmethod
    def _click(context, box):
        box = [box[i] for i in range(4)]
        result = context.run_action(
            "UtilsClick", box,
            pipeline_override={"UtilsClick": {"action": {"param": {"target": box}}}},
        )
        return result is not None and result.success

    @staticmethod
    def _ocr(context, image, roi, expected):
        return context.run_recognition(
            "UtilsOCR", image,
            pipeline_override={"UtilsOCR": {"recognition": {"param": {
                "roi": roi, "expected": expected
            }}}},
        )

    def _scan_stamina_dialog(self, context, lang: str | None = None) -> dict[str, dict]:
        context.tasker.controller.post_screencap().wait()
        image = context.tasker.controller.cached_image
        resolved_lang = lang if lang is not None else getattr(self._session(context), "current_lang", "")
        with _perf_span(
            "combat_drink_parse",
            backend="utils_ocr",
            lang=resolved_lang,
            fallback=False,
        ) as sp:
            tiny_eligible = (
                resolved_lang == "cn"
                and np is not None
                and isinstance(image, np.ndarray)
                and image.ndim == 3
                and image.shape == (720, 1280, 3)
                and image.dtype == np.uint8
            )
            tiny_inventory = try_scan_stamina_dialog_tiny(image, lang=resolved_lang)
            if tiny_inventory is not None:
                sp.set(backend="tiny_dll", fallback=False)
                return tiny_inventory
            sp.set(backend="utils_ocr", fallback=tiny_eligible)
            ocr_res = self._ocr(context, image, list(DIALOG_OCR_ROI), [""])
            results = []
            if ocr_res is not None:
                results = getattr(ocr_res, "filtered_results", None) or getattr(ocr_res, "all_results", None) or []
            return parse_stamina_dialog(results)

    def _dp_transition_seen(self, context, image):
        # 只凭确认文字消失无法确认恢复：DP 提示也必须消失，且已进入后续画面。
        prompt = self._ocr(context, image, [328, 172, 622, 84], "DP")
        if prompt is None or prompt.best_result:
            return False
        loading = self._ocr(context, image, [9, 572, 522, 148], "LOADING")
        if loading is not None and loading.best_result:
            return True
        battle = self._ocr(context, image, [0, 0, 640, 66], "MENU")
        if battle is not None and battle.best_result:
            return True
        support = context.run_recognition(
            "UtilsTemplateMatch", image,
            pipeline_override={"UtilsTemplateMatch": {"recognition": {"param": {
                "template": "fight/support/support_default.png", "roi": [110, 93, 799, 72]
            }}}},
        )
        return support is not None and bool(support.best_result)

    def _close_popup(self, context, markers, is_pre_drink: bool):
        context.run_task(
            "UtilsOCR",
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": [0, 0, 175, 133],
                            "expected": markers[1],
                        }
                    },
                    "action": {
                        "type": "Click",
                    },
                }
            },
        )
        if is_pre_drink and not getattr(getattr(context, "tasker", None), "stopping", False):
            try:
                context.run_task("Global.GoBackToHomePage")
            except Exception:
                pass

    def drink(self, context, item, drink_limit, markers, target_box=None, restore_ap: int | None = None):
        if drink_limit is not None:
            limit_val = _safe_nonneg_int(drink_limit.get(item, 0), 0)
            if limit_val <= self.drink_times.get(item, 0):
                logger.info(f"{ITEM_DISPLAY_NAMES.get(item, item)} 已达到使用上限")
                return False

        click_box = _normalize_box(target_box)
        if click_box is None:
            context.tasker.controller.post_screencap().wait()
            image = context.tasker.controller.cached_image
            if item == "Ranpoil":
                itemin = self._ocr(context, image, [328, 172, 622, 84], "DP")
            else:
                itemin = context.run_recognition(
                    "UtilsTemplateMatch", image,
                    pipeline_override={"UtilsTemplateMatch": {"recognition": {"param": {
                        "roi": [282, 125, 789, 465],
                        "template": f"fight/recovery/{self.DRINK_ITEMS[item]}",
                        "threshold": 0.8, "order_by": "Score"
                    }}}},
                )
            if itemin is None or not itemin.best_result:
                return False
            click_box = itemin.best_result.box

        if not self._click(context, click_box):
            return False

        # DP 的入口点击可能直接消耗药剂；请求已发出即占用额度，后续无法确认
        # 成功时也不能再次发出同一次额度的请求。AP 在确认消耗时记账。
        if item == "Ranpoil":
            self._record_use(item, context=context)
        transition_hits = 0
        for attempt in range(10):
            if context.tasker.stopping:
                return False
            context.tasker.controller.post_screencap().wait()
            image = context.tasker.controller.cached_image
            confirm = self._ocr(context, image, [282, 348, 716, 354], markers[0])
            if confirm is not None and confirm.best_result and confirm.best_result.text in markers:
                if not self._click(context, confirm.best_result.box):
                    return False
                if item != "Ranpoil":
                    self._record_use(item, context=context, restore_ap=restore_ap)
                acknowledgement = context.run_task(
                    "UtilsOCR",
                    pipeline_override={"UtilsOCR": {
                        "recognition": {"param": {"roi": [282, 348, 716, 354], "expected": markers[0]}},
                        "action": {"type": "Click"}
                    }},
                )
                if not act_mgr.task_succeeded(acknowledgement):
                    logger.error(f"{ITEM_DISPLAY_NAMES.get(item, item)} 已提交使用请求，但恢复结果未确认")
                    return False
                logger.info(f"{ITEM_DISPLAY_NAMES.get(item, item)} 使用成功")
                return True
            if item == "Ranpoil":
                transition_hits = transition_hits + 1 if self._dp_transition_seen(context, image) else 0
                if transition_hits >= 2:
                    logger.info("DP 补给后已进入后续画面")
                    return True
            if not ActionContext.sleep_probe(context, attempt):
                return False
        logger.error(f"未能确认 {ITEM_DISPLAY_NAMES.get(item, item)} 恢复成功")
        return False

    def _run_target_ap(self, context, session, target_ap: int, markers, is_pre_drink: bool, lang: str | None = None) -> bool:
        restored = self._get_restored_ap(context)
        remaining_need = max(0, target_ap - restored)

        if target_ap <= 0:
            if is_pre_drink:
                logger.error("体力不足且目标补充体力为 0（未启用体力药），停止本次作战")
            else:
                logger.warning("体力已耗尽且目标补充体力为 0（未启用体力药），结束连刷并返回主页")
            self._close_popup(context, markers, is_pre_drink)
            return False

        if remaining_need <= 0:
            logger.info(f"目标补充体力已达标（累计已补充 {restored}/{target_ap} 体力），停止喝药并结束连刷")
            self._close_popup(context, markers, is_pre_drink)
            return False

        if context.tasker.stopping:
            return False

        inventory = self._scan_stamina_dialog(context, lang=lang)
        mini = inventory["Mini"]
        half = inventory["Half"]
        full = inventory["All"]
        total_available_ap = (
            mini["remaining"] * mini["restore_ap"]
            + half["remaining"] * half["restore_ap"]
            + full["remaining"] * full["restore_ap"]
        )
        logger.info(
            f"当前体力药库存：微体力 {mini['remaining']} 个 (+{mini['restore_ap']}) / "
            f"半体力 {half['remaining']} 个 (+{half['restore_ap']}) / "
            f"全体力 {full['remaining']} 个 (+{full['restore_ap']})，"
            f"总计可补充 {total_available_ap} 体力，本次目标剩余需补充 {remaining_need} 体力"
            f"（已补充 {restored}/{target_ap}）"
        )

        if total_available_ap <= 0:
            if is_pre_drink:
                logger.error(
                    f"三类体力药库存均已耗尽（微/半/全均为 0，累计已补充 {restored}/{target_ap} 体力），停止本次作战"
                )
            else:
                logger.warning(
                    f"三类体力药库存均已耗尽（微/半/全均为 0，累计已补充 {restored}/{target_ap} 体力），结束连刷并返回主页"
                )
            self._close_popup(context, markers, is_pre_drink)
            return False

        for item in AP_PRIORITY:
            if context.tasker.stopping:
                return False
            entry = inventory[item]
            if entry["remaining"] <= 0:
                continue
            used_before = session.drink_times.get(item, 0)
            restore_ap = entry["restore_ap"]
            if self.drink(
                context,
                item,
                None,
                markers,
                target_box=entry["box"],
                restore_ap=restore_ap,
            ):
                new_restored = self._get_restored_ap(context)
                new_remaining = max(0, target_ap - new_restored)
                logger.info(
                    f"已使用 1 瓶{ITEM_DISPLAY_NAMES[item]}补充液，恢复 +{restore_ap} 体力，"
                    f"累计进度 {new_restored}/{target_ap} 体力（剩余目标 {new_remaining} 体力）"
                )
                return True
            # 已发送消耗请求但结果未确认时，立即结束本次补给避免重复消耗。
            if session.drink_times.get(item, 0) > used_before:
                return False

        if is_pre_drink:
            logger.error(f"未能成功使用可用体力药（累计已补充 {restored}/{target_ap} 体力），停止本次作战")
        else:
            logger.warning(f"未能成功使用可用体力药（累计已补充 {restored}/{target_ap} 体力），结束连刷并返回主页")
        self._close_popup(context, markers, is_pre_drink)
        return False

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        prev_ctx = getattr(self, "_active_context", None)
        self._active_context = context
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False

            session = self._session(context)
            param = self._parse_action_param(argv.custom_action_param)
            is_pre_drink = argv.node_name == "Global.AutoCombat.PreDrink"

            # 包含弹窗标题和返回按钮，不能只用道具数量所在的区域判断语言。
            lang = getattr(session, "current_lang", "")
            if lang not in CONFIRM_BACK_MARKERS:
                lang = act_mgr.detect_lang(context, [0, 0, 1070, 595], ignore=session.IGNORE_LIST)
            markers = CONFIRM_BACK_MARKERS.get(lang)
            if markers is None:
                logger.error("无法确定补给界面语言")
                return False

            # 1) 目标补充体力模式（新版体力药配置，含平滑兼容空参默认 0）
            if "target_ap" in param:
                target_ap = _safe_nonneg_int(param.get("target_ap"), 0)
                return self._run_target_ap(context, session, target_ap, markers, is_pre_drink, lang=lang)

            # 2) 地城灯油 (DP) 模式
            if "Ranpoil" in param:
                dp_limit = {"Ranpoil": _safe_nonneg_int(param.get("Ranpoil"), 0)}
                logger.info(f"灯油(DP) 使用上限: {dp_limit['Ranpoil']}")
                if not context.tasker.stopping:
                    used_before = session.drink_times.get("Ranpoil", 0)
                    if self.drink(context, "Ranpoil", dp_limit, markers):
                        return True
                    if session.drink_times.get("Ranpoil", 0) > used_before:
                        return False
                if is_pre_drink:
                    logger.error("DP 不足且未配置或已用完灯油，停止本次地城作战")
                else:
                    logger.warning("DP 已耗尽（灯油使用已达上限），结束连刷并返回主页")
                self._close_popup(context, markers, is_pre_drink)
                return False

            # 3) 兼容旧配置字段（未配置或无法解析时安全回退为 0；优先按 微 -> 半 -> 全 顺序）
            legacy_limits = {
                item: _safe_nonneg_int(param.get(item, 0), 0)
                for item in AP_PRIORITY
            }
            if any(legacy_limits.values()):
                priority = param.get("priority")
                if not isinstance(priority, list) or not priority:
                    priority = list(AP_PRIORITY)
                logger.info(f"兼容旧版体力药次数上限: {legacy_limits}")
                for item in priority:
                    if item not in self.DRINK_ITEMS:
                        continue
                    if context.tasker.stopping:
                        return False
                    used_before = session.drink_times.get(item, 0)
                    if self.drink(context, item, legacy_limits, markers):
                        return True
                    if session.drink_times.get(item, 0) > used_before:
                        return False

            return self._run_target_ap(context, session, 0, markers, is_pre_drink, lang=lang)
        finally:
            self._active_context = prev_ctx
            timeout_mgr.stop_monitoring(argv.node_name)
